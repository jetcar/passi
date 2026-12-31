//! OAuth social enrollment (Google, Facebook, Microsoft Azure) for Passi mobile clients.
//!
//! Verifies email ownership via an external OAuth provider and issues a single-use,
//! device-bound enrollment ticket stored in Redis so mobile clients can complete
//! certificate enrollment without a 6-digit email verification code.
//! Never logs client secrets, authorization codes, access tokens, or enrollment tickets.

use crate::{
    certificate_renewal::{self, Failure},
    http_format,
    http_input::SignupOAuthConfirm,
    http_sessions::{SessionHttpState, parse_guid},
    oidc_login::bounded_response,
    os_rng::OsRng,
};
use axum::{
    body::Body,
    http::{HeaderMap, HeaderValue, StatusCode, header},
    response::{IntoResponse, Response},
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::Utc;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::time::Duration;
use subtle::ConstantTimeEq;
use uuid::Uuid;

const STATE_KEY_PREFIX: &str = "passi:oauth-signup:state:";
const TICKET_KEY_PREFIX: &str = "passi:oauth-signup:ticket:";
const OAUTH_TTL: Duration = Duration::from_secs(600);
const MAX_UPSTREAM_BYTES: usize = 256 * 1024;
const ALLOWED_REDIRECT_SCHEME: &str = "passi";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OAuthProvider {
    Google,
    Facebook,
    Azure,
}

impl OAuthProvider {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Google => "google",
            Self::Facebook => "facebook",
            Self::Azure => "azure",
        }
    }

    pub fn parse(value: &str) -> Option<Self> {
        if value.eq_ignore_ascii_case("google") {
            Some(Self::Google)
        } else if value.eq_ignore_ascii_case("facebook") {
            Some(Self::Facebook)
        } else if value.eq_ignore_ascii_case("azure") {
            Some(Self::Azure)
        } else {
            None
        }
    }
}

#[derive(Debug, Clone)]
pub struct OAuthProviderConfig {
    pub client_id: String,
    pub client_secret: String,
    pub authorize_url: String,
    pub token_url: String,
    pub userinfo_url: String,
    pub callback_url: String,
    pub scope: &'static str,
    pub use_pkce: bool,
}

#[derive(Clone)]
pub struct OAuthSignupConfig {
    google: Option<OAuthProviderConfig>,
    facebook: Option<OAuthProviderConfig>,
    azure: Option<OAuthProviderConfig>,
    client: reqwest::Client,
}

impl OAuthSignupConfig {
    pub fn from_environment(_production: bool) -> Result<Option<Self>, &'static str> {
        let env = |key: &str| {
            std::env::var(key)
                .ok()
                .map(|v| v.trim().to_owned())
                .filter(|v| !v.is_empty())
        };
        Self::from_lookup(env)
    }

    fn from_lookup<F>(env: F) -> Result<Option<Self>, &'static str>
    where
        F: Fn(&str) -> Option<String>,
    {
        let callback_base = env("PASSI_OAUTH_CALLBACK_BASE")
            .or_else(|| env("PASSI_API_BASE_URL"))
            .map(|v| v.trim_end_matches('/').to_owned());

        let google = load_provider(
            &env,
            "PASSI_OAUTH_GOOGLE_CLIENT_ID",
            "PASSI_OAUTH_GOOGLE_CLIENT_SECRET",
            callback_base.as_deref(),
            "google",
            "https://accounts.google.com/o/oauth2/v2/auth".to_owned(),
            env("PASSI_OAUTH_GOOGLE_TOKEN_URL")
                .unwrap_or_else(|| "https://oauth2.googleapis.com/token".to_owned()),
            env("PASSI_OAUTH_GOOGLE_USERINFO_URL")
                .unwrap_or_else(|| "https://openidconnect.googleapis.com/v1/userinfo".to_owned()),
            "openid email",
            true,
        )?;

        let facebook = load_provider(
            &env,
            "PASSI_OAUTH_FACEBOOK_CLIENT_ID",
            "PASSI_OAUTH_FACEBOOK_CLIENT_SECRET",
            callback_base.as_deref(),
            "facebook",
            "https://www.facebook.com/v21.0/dialog/oauth".to_owned(),
            env("PASSI_OAUTH_FACEBOOK_TOKEN_URL").unwrap_or_else(|| {
                "https://graph.facebook.com/v21.0/oauth/access_token".to_owned()
            }),
            env("PASSI_OAUTH_FACEBOOK_USERINFO_URL")
                .unwrap_or_else(|| "https://graph.facebook.com/v21.0/me".to_owned()),
            "email",
            false,
        )?;

        let azure_tenant = env("PASSI_OAUTH_AZURE_TENANT").unwrap_or_else(|| "common".to_owned());
        if !valid_tenant(&azure_tenant) {
            return Err("Invalid PASSI_OAUTH_AZURE_TENANT");
        }
        let azure = load_provider(
            &env,
            "PASSI_OAUTH_AZURE_CLIENT_ID",
            "PASSI_OAUTH_AZURE_CLIENT_SECRET",
            callback_base.as_deref(),
            "azure",
            format!("https://login.microsoftonline.com/{azure_tenant}/oauth2/v2.0/authorize"),
            env("PASSI_OAUTH_AZURE_TOKEN_URL").unwrap_or_else(|| {
                format!("https://login.microsoftonline.com/{azure_tenant}/oauth2/v2.0/token")
            }),
            env("PASSI_OAUTH_AZURE_USERINFO_URL")
                .unwrap_or_else(|| "https://graph.microsoft.com/oidc/userinfo".to_owned()),
            "openid email profile",
            true,
        )?;

        if google.is_none() && facebook.is_none() && azure.is_none() {
            return Ok(None);
        }

        let client = reqwest::Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .timeout(Duration::from_secs(15))
            .build()
            .map_err(|_| "Cannot build OAuth signup HTTP client")?;

        Ok(Some(Self {
            google,
            facebook,
            azure,
            client,
        }))
    }

    pub fn enabled_providers(&self) -> Vec<&'static str> {
        let mut out = Vec::with_capacity(3);
        if self.google.is_some() {
            out.push("google");
        }
        if self.facebook.is_some() {
            out.push("facebook");
        }
        if self.azure.is_some() {
            out.push("azure");
        }
        out
    }

    fn provider_config(&self, provider: OAuthProvider) -> Option<&OAuthProviderConfig> {
        match provider {
            OAuthProvider::Google => self.google.as_ref(),
            OAuthProvider::Facebook => self.facebook.as_ref(),
            OAuthProvider::Azure => self.azure.as_ref(),
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn load_provider<F>(
    env: &F,
    id_key: &str,
    secret_key: &str,
    callback_base: Option<&str>,
    slug: &str,
    authorize_url: String,
    token_url: String,
    userinfo_url: String,
    scope: &'static str,
    use_pkce: bool,
) -> Result<Option<OAuthProviderConfig>, &'static str>
where
    F: Fn(&str) -> Option<String>,
{
    match (env(id_key), env(secret_key)) {
        (None, None) => Ok(None),
        (Some(client_id), Some(client_secret)) => {
            let Some(base) = callback_base else {
                return Err(
                    "OAuth signup requires PASSI_OAUTH_CALLBACK_BASE or PASSI_API_BASE_URL",
                );
            };
            validate_http_url(&authorize_url)?;
            validate_http_url(&token_url)?;
            validate_http_url(&userinfo_url)?;
            let callback_url = format!("{base}/api/signup/oauth/callback/{slug}");
            validate_http_url(&callback_url)?;
            Ok(Some(OAuthProviderConfig {
                client_id,
                client_secret,
                authorize_url,
                token_url,
                userinfo_url,
                callback_url,
                scope,
                use_pkce,
            }))
        }
        _ => Err("OAuth provider client ID and client secret must be supplied together"),
    }
}

fn valid_tenant(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 128
        && value
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'.'))
}

fn validate_http_url(value: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(value).map_err(|_| "Invalid OAuth endpoint URL")?;
    if !matches!(url.scheme(), "http" | "https")
        || url.host_str().is_none_or(str::is_empty)
        || !url.username().is_empty()
        || url.password().is_some()
        || url.fragment().is_some()
    {
        return Err("Invalid OAuth endpoint URL");
    }
    Ok(())
}

#[derive(Serialize, Deserialize)]
struct OAuthPendingState {
    provider: String,
    device_id: String,
    code_verifier: String,
    redirect_scheme: String,
}

#[derive(Serialize, Deserialize)]
struct OAuthVerifiedTicket {
    email: String,
    provider: String,
    device_id: String,
}

fn sha256_hex(value: &str) -> String {
    Sha256::digest(value.as_bytes())
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect()
}

fn pkce_challenge(verifier: &str) -> String {
    URL_SAFE_NO_PAD.encode(Sha256::digest(verifier.as_bytes()))
}

fn random_secret() -> Result<String, ()> {
    let mut bytes = [0u8; 32];
    OsRng.try_fill_bytes(&mut bytes).map_err(|_| ())?;
    Ok(URL_SAFE_NO_PAD.encode(bytes))
}

fn query_param(query: Option<&str>, key: &str) -> Option<String> {
    url::form_urlencoded::parse(query.unwrap_or("").as_bytes())
        .find(|(k, _)| k.eq_ignore_ascii_case(key))
        .map(|(_, v)| v.into_owned())
}

fn valid_redirect_scheme(scheme: &str) -> bool {
    scheme == ALLOWED_REDIRECT_SCHEME
}

fn redirect_response(location: &str) -> Response {
    let Ok(header_val) = HeaderValue::from_str(location) else {
        return http_format::internal_error();
    };
    let mut response = StatusCode::FOUND.into_response();
    response.headers_mut().insert(header::LOCATION, header_val);
    response
        .headers_mut()
        .insert(header::CACHE_CONTROL, HeaderValue::from_static("no-store"));
    response
}

fn app_error_redirect(scheme: &str, code: &str) -> Response {
    let mut qs = url::form_urlencoded::Serializer::new(String::new());
    qs.append_pair("error", code);
    let url = format!("{scheme}://oauth-signup?{}", qs.finish());
    redirect_response(&url)
}

fn bad_request_json(message: &str) -> Response {
    let mut response = Response::new(Body::from(
        json!({"Data": null, "Succeeded": false, "errors": message}).to_string(),
    ));
    *response.status_mut() = StatusCode::BAD_REQUEST;
    response.headers_mut().insert(
        header::CONTENT_TYPE,
        HeaderValue::from_static("application/json"),
    );
    response
}

pub(crate) async fn providers_endpoint(state: &SessionHttpState, headers: &HeaderMap) -> Response {
    let providers: Vec<&'static str> = state
        .oauth_signup
        .as_ref()
        .map(|cfg| cfg.enabled_providers())
        .unwrap_or_default();
    http_format::json(StatusCode::OK, json!({ "providers": providers }), headers)
}

pub(crate) async fn start_endpoint(
    state: &SessionHttpState,
    query: Option<&str>,
    _headers: &HeaderMap,
) -> Response {
    let Some(cfg) = state.oauth_signup.as_ref() else {
        return bad_request_json("OAuth signup is not configured");
    };
    let Some(provider_raw) = query_param(query, "provider") else {
        return bad_request_json("Missing provider");
    };
    let Some(provider) = OAuthProvider::parse(&provider_raw) else {
        return bad_request_json("Unsupported provider");
    };
    let Some(provider_cfg) = cfg.provider_config(provider) else {
        return bad_request_json("Provider is not configured");
    };
    let device_id = query_param(query, "device_id")
        .map(|v| v.trim().to_owned())
        .unwrap_or_default();
    if device_id.is_empty() || device_id.len() > 256 {
        return bad_request_json("Invalid device_id");
    }
    let redirect_scheme =
        query_param(query, "redirect_scheme").unwrap_or_else(|| ALLOWED_REDIRECT_SCHEME.to_owned());
    if !valid_redirect_scheme(&redirect_scheme) {
        return bad_request_json("Invalid redirect_scheme");
    }

    let Ok(oauth_state) = random_secret() else {
        return http_format::internal_error();
    };
    let Ok(code_verifier) = random_secret() else {
        return http_format::internal_error();
    };

    let pending = OAuthPendingState {
        provider: provider.as_str().to_owned(),
        device_id,
        code_verifier: code_verifier.clone(),
        redirect_scheme,
    };
    let state_key = format!("{STATE_KEY_PREFIX}{}", sha256_hex(&oauth_state));
    if state
        .redis
        .put(&state_key, &pending, OAUTH_TTL)
        .await
        .is_err()
    {
        return http_format::internal_error();
    }

    let mut auth_url = match url::Url::parse(&provider_cfg.authorize_url) {
        Ok(url) => url,
        Err(_) => return http_format::internal_error(),
    };
    {
        let mut pairs = auth_url.query_pairs_mut();
        pairs.append_pair("client_id", &provider_cfg.client_id);
        pairs.append_pair("redirect_uri", &provider_cfg.callback_url);
        pairs.append_pair("response_type", "code");
        pairs.append_pair("scope", provider_cfg.scope);
        pairs.append_pair("state", &oauth_state);
        if provider_cfg.use_pkce {
            pairs.append_pair("code_challenge", &pkce_challenge(&code_verifier));
            pairs.append_pair("code_challenge_method", "S256");
            pairs.append_pair("prompt", "select_account");
        }
    }
    redirect_response(auth_url.as_str())
}

pub(crate) async fn callback_endpoint(
    state: &SessionHttpState,
    provider: OAuthProvider,
    query: Option<&str>,
) -> Response {
    let Some(cfg) = state.oauth_signup.as_ref() else {
        return bad_request_json("OAuth signup is not configured");
    };
    let Some(provider_cfg) = cfg.provider_config(provider) else {
        return bad_request_json("Provider is not configured");
    };
    let Some(oauth_state) = query_param(query, "state").filter(|v| !v.is_empty()) else {
        return bad_request_json("Invalid or expired OAuth state");
    };

    let state_key = format!("{STATE_KEY_PREFIX}{}", sha256_hex(&oauth_state));
    let pending: Option<OAuthPendingState> = match state.redis.consume(&state_key).await {
        Ok(value) => value,
        Err(_) => return http_format::internal_error(),
    };
    let Some(pending) = pending else {
        return bad_request_json("Invalid or expired OAuth state");
    };
    if pending.provider != provider.as_str() || !valid_redirect_scheme(&pending.redirect_scheme) {
        return bad_request_json("Invalid OAuth state");
    }

    if let Some(error) = query_param(query, "error").filter(|v| !v.is_empty()) {
        let mapped = if error.eq_ignore_ascii_case("access_denied") {
            "cancelled"
        } else {
            "provider_error"
        };
        return app_error_redirect(&pending.redirect_scheme, mapped);
    }

    let Some(code) = query_param(query, "code").filter(|v| !v.is_empty()) else {
        return app_error_redirect(&pending.redirect_scheme, "provider_error");
    };

    let email = match exchange_and_fetch_email(
        &cfg.client,
        provider,
        provider_cfg,
        &code,
        &pending.code_verifier,
    )
    .await
    {
        Ok(email) => email,
        Err(err_code) => return app_error_redirect(&pending.redirect_scheme, err_code),
    };

    let Ok(ticket) = random_secret() else {
        return app_error_redirect(&pending.redirect_scheme, "internal_error");
    };
    let record = OAuthVerifiedTicket {
        email: email.clone(),
        provider: provider.as_str().to_owned(),
        device_id: pending.device_id,
    };
    let ticket_key = format!("{TICKET_KEY_PREFIX}{}", sha256_hex(&ticket));
    if state
        .redis
        .put(&ticket_key, &record, OAUTH_TTL)
        .await
        .is_err()
    {
        return app_error_redirect(&pending.redirect_scheme, "internal_error");
    }

    let mut qs = url::form_urlencoded::Serializer::new(String::new());
    qs.append_pair("ticket", &ticket);
    qs.append_pair("email", &email);
    qs.append_pair("provider", provider.as_str());
    let location = format!("{}://oauth-signup?{}", pending.redirect_scheme, qs.finish());
    redirect_response(&location)
}

#[derive(Deserialize)]
struct TokenResponse {
    access_token: Option<String>,
    id_token: Option<String>,
}

async fn exchange_and_fetch_email(
    client: &reqwest::Client,
    provider: OAuthProvider,
    cfg: &OAuthProviderConfig,
    code: &str,
    code_verifier: &str,
) -> Result<String, &'static str> {
    let form_body = {
        let mut form = url::form_urlencoded::Serializer::new(String::new());
        form.append_pair("client_id", &cfg.client_id);
        form.append_pair("client_secret", &cfg.client_secret);
        form.append_pair("redirect_uri", &cfg.callback_url);
        form.append_pair("code", code);
        match provider {
            OAuthProvider::Google => {
                form.append_pair("grant_type", "authorization_code");
                form.append_pair("code_verifier", code_verifier);
            }
            OAuthProvider::Azure => {
                form.append_pair("grant_type", "authorization_code");
                form.append_pair("code_verifier", code_verifier);
                form.append_pair("scope", cfg.scope);
            }
            OAuthProvider::Facebook => {}
        }
        form.finish()
    };

    let token_res = client
        .post(&cfg.token_url)
        .header(header::CONTENT_TYPE, "application/x-www-form-urlencoded")
        .header(header::ACCEPT, "application/json")
        .body(form_body)
        .send()
        .await
        .map_err(|_| "provider_error")?;
    if !token_res.status().is_success() {
        return Err("provider_error");
    }
    let token_bytes = bounded_response(token_res, MAX_UPSTREAM_BYTES)
        .await
        .map_err(|_| "provider_error")?;
    let tokens: TokenResponse =
        serde_json::from_slice(&token_bytes).map_err(|_| "provider_error")?;
    let access_token = tokens.access_token.filter(|v| !v.is_empty());

    match provider {
        OAuthProvider::Google => {
            let token = access_token.ok_or("provider_error")?;
            let info = fetch_json_userinfo(client, &cfg.userinfo_url, &token).await?;
            let verified = info
                .get("email_verified")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            if !verified {
                return Err("email_unavailable");
            }
            let email = info
                .get("email")
                .and_then(Value::as_str)
                .and_then(normalize_email)
                .ok_or("email_unavailable")?;
            Ok(email)
        }
        OAuthProvider::Facebook => {
            let token = access_token.ok_or("provider_error")?;
            let mut url = url::Url::parse(&cfg.userinfo_url).map_err(|_| "provider_error")?;
            url.query_pairs_mut().append_pair("fields", "id,email");
            let info = fetch_json_userinfo(client, url.as_str(), &token).await?;
            let email = info
                .get("email")
                .and_then(Value::as_str)
                .and_then(normalize_email)
                .ok_or("email_unavailable")?;
            Ok(email)
        }
        OAuthProvider::Azure => {
            if let Some(token) = access_token.as_deref()
                && let Ok(info) = fetch_json_userinfo(client, &cfg.userinfo_url, token).await
                && let Some(email) = info
                    .get("email")
                    .or_else(|| info.get("preferred_username"))
                    .and_then(Value::as_str)
                    .and_then(normalize_email)
            {
                return Ok(email);
            }
            if let Some(id_token) = tokens.id_token.as_deref()
                && let Some(email) = extract_jwt_email(id_token)
            {
                return Ok(email);
            }
            Err("email_unavailable")
        }
    }
}

async fn fetch_json_userinfo(
    client: &reqwest::Client,
    url: &str,
    access_token: &str,
) -> Result<Value, &'static str> {
    let response = client
        .get(url)
        .bearer_auth(access_token)
        .header(header::ACCEPT, "application/json")
        .send()
        .await
        .map_err(|_| "provider_error")?;
    if !response.status().is_success() {
        return Err("provider_error");
    }
    let bytes = bounded_response(response, MAX_UPSTREAM_BYTES)
        .await
        .map_err(|_| "provider_error")?;
    serde_json::from_slice(&bytes).map_err(|_| "provider_error")
}

fn normalize_email(raw: &str) -> Option<String> {
    let trimmed = raw.trim().to_ascii_lowercase();
    if trimmed.len() >= 3 && trimmed.len() <= 320 && trimmed.contains('@') && !trimmed.contains(' ')
    {
        Some(trimmed)
    } else {
        None
    }
}

fn extract_jwt_email(id_token: &str) -> Option<String> {
    let payload_b64 = id_token.split('.').nth(1)?;
    let bytes = URL_SAFE_NO_PAD.decode(payload_b64).ok()?;
    let claims: Value = serde_json::from_slice(&bytes).ok()?;
    claims
        .get("email")
        .or_else(|| claims.get("preferred_username"))
        .and_then(Value::as_str)
        .and_then(normalize_email)
}

pub(crate) async fn confirm_oauth_endpoint(
    state: &SessionHttpState,
    body: Body,
    headers: &HeaderMap,
) -> Response {
    let input: SignupOAuthConfirm = match crate::http_input::json_body(body, headers).await {
        Ok(input) => input,
        Err(response) => return response,
    };
    if let Some(response) = input.validate(headers) {
        return response;
    }
    match confirm_oauth(state, &input).await {
        Ok(guid) => http_format::json(
            StatusCode::OK,
            json!({"accountGuid": guid.to_string()}),
            headers,
        ),
        Err(Failure::Internal) => http_format::internal_error(),
        Err(Failure::BadRequest(message)) => bad_request_json(message),
    }
}

async fn confirm_oauth(
    state: &SessionHttpState,
    input: &SignupOAuthConfirm,
) -> Result<Uuid, Failure> {
    let email = input.email.as_deref().expect("validated").trim();
    let oauth_ticket = input.oauth_ticket.as_deref().expect("validated").trim();
    let public_cert = input.public_cert.as_deref().expect("validated");
    let device_name = input.device_id.as_deref().expect("validated");
    let raw_guid = input.guid.as_deref().expect("validated");

    // Validate certificate structure and email match before consuming the single-use ticket.
    let thumbprint = certificate_renewal::validate_email(public_cert, email)?;

    let ticket_key = format!("{TICKET_KEY_PREFIX}{}", sha256_hex(oauth_ticket));
    let record: Option<OAuthVerifiedTicket> = state
        .redis
        .consume(&ticket_key)
        .await
        .map_err(|_| Failure::Internal)?;
    let Some(record) = record else {
        return Err(Failure::BadRequest("Invalid or expired OAuth verification"));
    };
    let device_matches = bool::from(record.device_id.as_bytes().ct_eq(device_name.as_bytes()));
    if !record.email.eq_ignore_ascii_case(email) || !device_matches {
        return Err(Failure::BadRequest("Invalid or expired OAuth verification"));
    }

    let mut client = state.transaction_client().await?;
    let tx = client.transaction().await?;
    match confirm_in_transaction(&tx, email, device_name, raw_guid, public_cert, &thumbprint).await
    {
        Ok(guid) => {
            tx.commit().await?;
            Ok(guid)
        }
        Err(error) => {
            let _ = tx.rollback().await;
            Err(error)
        }
    }
}

async fn confirm_in_transaction(
    tx: &tokio_postgres::Transaction<'_>,
    email: &str,
    device_name: &str,
    raw_guid: &str,
    public_cert: &str,
    thumbprint: &str,
) -> Result<Uuid, Failure> {
    let now = Utc::now();
    tx.query_one(
        "SELECT pg_advisory_xact_lock(hashtext($1)::bigint)",
        &[&device_name],
    )
    .await?;

    let device = tx
        .query_opt(
            r#"SELECT "Id" FROM "Devices" WHERE "DeviceId"=$1 LIMIT 1"#,
            &[&device_name],
        )
        .await?;
    let device_id: i64 = match device {
        Some(row) => row.try_get(0)?,
        None => tx
            .query_one(
                r#"INSERT INTO "Devices" ("DeviceId","Platform","NotificationToken","ModifiedTime","CreationTime","ModifiedById")
                   VALUES ($1,NULL,NULL,$2,$2,NULL) RETURNING "Id""#,
                &[&device_name, &now],
            )
            .await?
            .try_get(0)?,
    };

    let existing_user = tx
        .query_opt(
            r#"SELECT "Id","Guid","DeviceId" FROM "Users"
               WHERE "EmailHash"=$1 OR lower("EmailHash")=lower($1)
               ORDER BY ("EmailHash"=$1) DESC LIMIT 1"#,
            &[&email],
        )
        .await?;

    let (user_id, guid): (i64, Uuid) = match existing_user {
        Some(row) => {
            let user_id: i64 = row.try_get(0)?;
            let old_guid: Uuid = row.try_get(1)?;
            let old_device: Option<i64> = row.try_get(2)?;
            let guid = if old_guid.is_nil() {
                parse_guid(raw_guid).ok_or(Failure::Internal)?
            } else {
                old_guid
            };
            if old_device != Some(device_id) && old_guid != guid {
                tx.execute(
                    r#"UPDATE "Users" SET "DeviceId"=$1,"Guid"=$2,"ModifiedTime"=$4,"ModifiedById"=NULL WHERE "Id"=$3"#,
                    &[&device_id, &guid, &user_id, &now],
                )
                .await?;
            } else if old_device != Some(device_id) {
                tx.execute(
                    r#"UPDATE "Users" SET "DeviceId"=$1,"ModifiedTime"=$3,"ModifiedById"=NULL WHERE "Id"=$2"#,
                    &[&device_id, &user_id, &now],
                )
                .await?;
            } else if old_guid != guid {
                tx.execute(
                    r#"UPDATE "Users" SET "Guid"=$1,"ModifiedTime"=$3,"ModifiedById"=NULL WHERE "Id"=$2"#,
                    &[&guid, &user_id, &now],
                )
                .await?;
            }
            (user_id, guid)
        }
        None => {
            let guid = parse_guid(raw_guid).ok_or(Failure::Internal)?;
            let normalized = email.to_ascii_lowercase();
            let user_id: i64 = tx
                .query_one(
                    r#"INSERT INTO "Users" ("EmailHash","Guid","DeviceId","ModifiedTime","CreationTime","ModifiedById")
                       VALUES ($1,$2,$3,$4,$4,NULL) RETURNING "Id""#,
                    &[&normalized, &guid, &device_id, &now],
                )
                .await?
                .try_get(0)?;
            let has_service_access: bool = tx
                .query_one(
                    r#"SELECT to_regclass('public."UserServiceAccess"') IS NOT NULL"#,
                    &[],
                )
                .await?
                .try_get(0)?;
            if has_service_access {
                for (service, enabled) in [
                    ("passi", true),
                    ("mailer", false),
                    ("smarthome", false),
                    ("finance", false),
                ] {
                    tx.execute(
                        r#"INSERT INTO "UserServiceAccess" ("UserId","ServiceId","IsEnabled","ModifiedAt","ModifiedBy")
                           VALUES ($1,$2,$3,$4,'system:oauth-signup')"#,
                        &[&user_id, &service, &enabled, &now],
                    )
                    .await?;
                }
            }
            (user_id, guid)
        }
    };

    let links: Vec<i64> = tx
        .query(
            r#"SELECT "DeviceId" FROM "UserDevices" WHERE "UserId"=$1"#,
            &[&user_id],
        )
        .await?
        .iter()
        .map(|r| r.try_get(0))
        .collect::<Result<_, _>>()?;
    if !links.contains(&device_id) {
        tx.execute(
            r#"INSERT INTO "UserDevices" ("UserId","DeviceId","ModifiedTime","CreationTime","ModifiedById")
               VALUES ($1,$2,$3,$3,NULL)"#,
            &[&user_id, &device_id, &now],
        )
        .await?;
    }

    tx.execute(
        r#"INSERT INTO "Certificates" ("Thumbprint","PublicCert","UserId","ParentCertId","PrivateCert","ParentCertSignature","ModifiedTime","CreationTime","ModifiedById")
           VALUES ($1,$2,$3,NULL,NULL,NULL,$4,$4,NULL)"#,
        &[&thumbprint, &public_cert, &user_id, &now],
    )
    .await?;

    Ok(guid)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashMap;

    #[test]
    fn config_rejects_partial_credentials_and_orders_enabled_providers() {
        let mut map: HashMap<&str, &str> = HashMap::new();
        map.insert("PASSI_API_BASE_URL", "https://passi.cloud/passiapi");
        map.insert("PASSI_OAUTH_GOOGLE_CLIENT_ID", "gid");
        assert!(OAuthSignupConfig::from_lookup(|k| map.get(k).map(|v| (*v).to_owned())).is_err());

        map.insert("PASSI_OAUTH_GOOGLE_CLIENT_SECRET", "gsec");
        map.insert("PASSI_OAUTH_AZURE_CLIENT_ID", "aid");
        map.insert("PASSI_OAUTH_AZURE_CLIENT_SECRET", "asec");
        map.insert("PASSI_OAUTH_FACEBOOK_CLIENT_ID", "fid");
        map.insert("PASSI_OAUTH_FACEBOOK_CLIENT_SECRET", "fsec");
        let cfg = OAuthSignupConfig::from_lookup(|k| map.get(k).map(|v| (*v).to_owned()))
            .unwrap()
            .unwrap();
        assert_eq!(cfg.enabled_providers(), vec!["google", "facebook", "azure"]);
        assert_eq!(
            cfg.azure.as_ref().unwrap().authorize_url,
            "https://login.microsoftonline.com/common/oauth2/v2.0/authorize"
        );
        assert_eq!(
            cfg.google.as_ref().unwrap().callback_url,
            "https://passi.cloud/passiapi/api/signup/oauth/callback/google"
        );
    }

    #[test]
    fn config_returns_none_when_no_providers_configured() {
        let cfg = OAuthSignupConfig::from_lookup(|_| None).unwrap();
        assert!(cfg.is_none());
    }

    #[test]
    fn redirect_scheme_blocks_open_redirects() {
        assert!(valid_redirect_scheme("passi"));
        assert!(!valid_redirect_scheme("https"));
        assert!(!valid_redirect_scheme("javascript"));
        assert!(!valid_redirect_scheme("passi://evil"));
    }

    #[test]
    fn pkce_challenge_matches_rfc7636_vector() {
        let verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        assert_eq!(
            pkce_challenge(verifier),
            "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"
        );
    }

    #[test]
    fn azure_id_token_email_fallback_parses_email_and_preferred_username() {
        let header = URL_SAFE_NO_PAD.encode(br#"{"alg":"RS256"}"#);
        let payload = URL_SAFE_NO_PAD.encode(br#"{"preferred_username":"Alice@Example.COM"}"#);
        let jwt = format!("{header}.{payload}.sig");
        assert_eq!(
            extract_jwt_email(&jwt).as_deref(),
            Some("alice@example.com")
        );
    }

    #[test]
    fn signup_oauth_confirm_deserializes_case_insensitively_and_validates() {
        let parsed: SignupOAuthConfirm = serde_json::from_str(
            r#"{"Email":"u@example.com","OAuthTicket":"t1","PublicCert":"c1","Guid":"g1","DeviceId":"d1"}"#,
        )
        .unwrap();
        assert!(parsed.validate(&HeaderMap::new()).is_none());

        let missing: SignupOAuthConfirm =
            serde_json::from_str(r#"{"email":"u@example.com"}"#).unwrap();
        assert!(missing.validate(&HeaderMap::new()).is_some());
    }
}
