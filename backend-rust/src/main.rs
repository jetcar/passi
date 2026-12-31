use axum::serve::ListenerExt;
use passi_backend::{
    http, http_sessions::SessionHttpState, postgres_store::PostgresStore, redis_store::RedisStore,
};
use std::net::SocketAddr;
use std::time::Duration;

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let address: SocketAddr = std::env::var("PASSI_RUST_LISTEN")
        .unwrap_or_else(|_| "127.0.0.1:5088".into())
        .parse()?;
    let production = parse_production_mode(environment_value("PASSI_PRODUCTION").as_deref())?;
    let auto_migrate = parse_auto_migrate(environment_value("PASSI_AUTO_MIGRATE").as_deref())?;
    if production
        && std::env::vars_os().any(|(name, _)| {
            name.to_string_lossy()
                .to_ascii_uppercase()
                .starts_with("PASSI_CONTRACT_")
        })
    {
        return Err("Contract configuration is forbidden in production".into());
    }
    let service_name =
        environment_value("PASSI_TRACE_SERVICE_NAME").unwrap_or_else(|| "PassiRust".into());
    let trace_project = environment_value("PASSI_TRACE_PROJECT_ID");
    let trace_exporter =
        match passi_backend::cloud_trace::TraceExporter::from_environment(production)? {
            Some((exporter, worker)) => {
                let project = Some(exporter.project_id().to_owned());
                let name = exporter.service_name().to_owned();
                passi_backend::observability::init_tracing(Some(exporter), name, project);
                tokio::spawn(worker.run());
                true
            }
            None => {
                passi_backend::observability::init_tracing(None, service_name, trace_project);
                false
            }
        };
    let postgres_url = environment_value("PASSI_POSTGRES_URL");
    let redis_url = environment_value("PASSI_REDIS_URL");
    let notification_directory =
        passi_backend::contract_notifications::ContractNotificationDirectory::from_environment(
            address,
            postgres_url.as_deref(),
            redis_url.as_deref(),
        )?;
    let do_not_send_mail = match environment_value("PASSI_DO_NOT_SEND_MAIL") {
        None => false,
        Some(value) if value.trim().eq_ignore_ascii_case("false") => false,
        Some(value) if value.trim().eq_ignore_ascii_case("true") => true,
        _ => return Err("Invalid DoNotSendMail configuration".into()),
    };
    let firebase = passi_backend::firebase_push::FirebaseNotifier::from_environment(production)?;
    let signup_email = passi_backend::signup_email::SmtpSignupSender::from_environment(production)?;
    let oauth_signup =
        passi_backend::http_signup_oauth::OAuthSignupConfig::from_environment(production)?;
    let api_base_url = match environment_value("PASSI_API_BASE_URL") {
        Some(value) => Some(passi_backend::firebase_push::validate_api_base(
            &value, production,
        )?),
        None => None,
    };
    if firebase.is_some() != api_base_url.is_some() {
        return Err("Firebase credentials and PASSI_API_BASE_URL must be supplied together".into());
    }
    if postgres_url.is_none() && (firebase.is_some() || signup_email.is_some()) {
        return Err("Rust PassiAPI transports require PostgreSQL and Redis".into());
    }
    let application = match (postgres_url, redis_url) {
        (None, None) => http::app(),
        (Some(postgres_url), Some(redis_url)) => {
            if auto_migrate {
                let applied = passi_backend::migrations::run_for_url(&postgres_url)
                    .await
                    .map_err(|err| format!("PostgreSQL migrations failed: {err}"))?;
                passi_backend::observability::event(
                    "db_migrations_ready",
                    serde_json::json!({"applied": applied}),
                );
            }
            let seconds: u64 = environment_value("PASSI_SESSION_TIMEOUT_SECONDS")
                .unwrap_or_else(|| "120".into())
                .parse()
                .map_err(|_| "Invalid session timeout")?;
            let (client, connection) =
                passi_backend::pg_pool::connect(&postgres_url, tokio_postgres::NoTls)
                    .await
                    .map_err(|_| "PostgreSQL connection failed")?;
            tokio::spawn(async move {
                if connection.await.is_err() {
                    eprintln!("PostgreSQL connection closed with an error");
                }
            });
            let read_pool = passi_backend::pg_pool::DbPool::connect(
                &postgres_url,
                passi_backend::pg_pool::pool_size(),
            )
            .await
            .map_err(|_| "PostgreSQL pool connection failed")?;
            let redis = RedisStore::connect_pooled(
                &redis_url,
                passi_backend::redis_store::redis_pool_size(),
            )
            .await
            .map_err(|_| "Redis connection failed")?;
            let mut state = SessionHttpState::new(
                PostgresStore::new(client).with_pool(read_pool),
                redis,
                Duration::from_secs(seconds),
            )?
            .with_postgres_transactions(postgres_url.parse()?)
            .with_do_not_send_mail(do_not_send_mail);
            if let Some(directory) = notification_directory {
                state = state.with_contract_notifications(directory);
            }
            if let Some(firebase) = firebase {
                state = state.with_firebase(
                    firebase,
                    api_base_url.expect("Firebase and API base are paired"),
                );
            }
            if let Some(signup_email) = signup_email {
                state = state.with_signup_email(signup_email);
            }
            if let Some(oauth_signup) = oauth_signup {
                state = state.with_oauth_signup(oauth_signup);
            }
            http::app_with_sessions(state)
        }
        _ => return Err("PASSI_POSTGRES_URL and PASSI_REDIS_URL must be supplied together".into()),
    };
    let application = match passi_backend::webapp_static::WebAppStatic::from_environment()? {
        Some(static_files) => {
            passi_backend::webapp_static::with_webapp_static(application, static_files)
        }
        None => application,
    };
    let oidc_database = environment_value("PASSI_OIDC_POSTGRES_URL");
    let login_backend = passi_backend::oidc_login::LoginBackend::from_environment(address)?;
    let check_backend = passi_backend::oidc_check::CheckBackend::from_environment(address).await?;
    let application = match passi_backend::http_oidc::OidcState::from_environment()? {
        Some(mut state) => {
            state = state.with_metadata_environment(address)?;
            state = state.with_wwwroot_environment()?;
            state = state.with_logout_environment(address).await?;
            state = state.with_token_environment(address).await?;
            state = state.with_dynamic_registration_environment().await?;
            if let Some(check) = check_backend {
                state = state.with_check(check);
            }
            if let Some(login) = login_backend {
                state = state.with_login(login);
            }
            if let Some(url) = oidc_database {
                let (client, connection) =
                    passi_backend::pg_pool::connect(&url, tokio_postgres::NoTls)
                        .await
                        .map_err(|_| "OIDC PostgreSQL connection failed")?;
                tokio::spawn(async move {
                    if connection.await.is_err() {
                        eprintln!("OIDC PostgreSQL connection closed with an error");
                    }
                });
                state = state.with_clients(passi_backend::oidc_clients::ClientList::new(
                    client,
                    std::env::var("PASSI_OIDC_CLIENT_MANAGEMENT_CLIENT_IDS")
                        .ok()
                        .as_deref(),
                ));
            }
            passi_backend::http_oidc::with_oidc(application, state)
        }
        None if oidc_database.is_some()
            || login_backend.is_some()
            || check_backend.is_some()
            || environment_value("PASSI_OIDC_METADATA_KEY_ID").is_some()
            || environment_value("PASSI_CONTRACT_METADATA_RUN_ID").is_some()
            || environment_value("PASSI_CONTRACT_LOGOUT_RUN_ID").is_some()
            || environment_value("PASSI_CONTRACT_LOGOUT_REDIS_URL").is_some()
            || passi_backend::oidc_logout_configured()
            || passi_backend::oidc_token::configured() =>
        {
            return Err("OIDC features require explicit OIDC trust configuration".into());
        }
        None => application,
    };
    let application = match passi_backend::http_admin::AdminState::from_environment(address).await?
    {
        Some(state) => passi_backend::http_admin::with_admin(application, state),
        None => application,
    };
    let mut web_login_tls = None;
    let application = match passi_backend::http_news::NewsState::from_environment(address).await? {
        Some(state) => {
            web_login_tls = state.web_login_tls_material();
            passi_backend::http_news::with_news(application, state)
        }
        None if environment_value("PASSI_CONTRACT_WEB_LOGIN_CONFIG").is_some() => {
            return Err("Web login requires News context configuration".into());
        }
        None => application,
    };
    let application =
        match passi_backend::http_mcp_discovery::McpDiscoveryState::from_environment(address)
            .await?
        {
            Some(state) => {
                passi_backend::http_mcp_discovery::with_mcp_discovery(application, state)
            }
            None => application,
        };
    let application =
        match passi_backend::http_mcp_read::McpReadState::from_environment(address).await? {
            Some(state) => passi_backend::http_mcp_read::with_mcp_read(application, state),
            None => application,
        };
    let tls_listener = if let Some((certificate, private_key)) = web_login_tls {
        Some(
            passi_backend::transport_tls::TlsListener::bind(
                std::net::SocketAddr::new(address.ip(), 0),
                certificate,
                private_key,
            )
            .await?,
        )
    } else {
        None
    };
    let web_login_enabled = true;
    let application = if production {
        application
            .route(
                "/health",
                axum::routing::get(passi_backend::observability::health),
            )
            .route(
                "/metrics",
                axum::routing::get(passi_backend::observability::metrics),
            )
    } else {
        application
    };
    let application = passi_backend::observability::with_observability(application);
    let listener = tokio::net::TcpListener::bind(address).await?;
    // Retained for the contract harness address announcement; the structured
    // event below is the production log line.
    eprintln!(
        "Passi Rust foundation listening on {}",
        listener.local_addr()?
    );
    passi_backend::observability::event(
        "startup",
        serde_json::json!({
            "listen": listener.local_addr()?.to_string(),
            "cloud_trace": trace_exporter,
        }),
    );
    if let Some(tls_listener) = tls_listener {
        eprintln!(
            "{} TLS listening on {}",
            if web_login_enabled {
                "WebLogin"
            } else {
                "SmartHome"
            },
            tls_listener.local_addr()?
        );
        passi_backend::observability::event(
            "startup",
            serde_json::json!({
                "tls": tls_listener.local_addr()?.to_string(),
                "kind": if web_login_enabled { "WebLogin" } else { "SmartHome" },
            }),
        );
        let secure_application = application.clone();
        tokio::try_join!(
            async {
                axum::serve(
                    listener.tap_io(|tcp| {
                        let _ = tcp.set_nodelay(true);
                    }),
                    application.into_make_service_with_connect_info::<SocketAddr>(),
                )
                .with_graceful_shutdown(shutdown())
                .await
            },
            async {
                axum::serve(
                    tls_listener,
                    secure_application.into_make_service_with_connect_info::<
                        passi_backend::transport_tls::TransportSecurity,
                    >(),
                )
                .with_graceful_shutdown(shutdown())
                .await
            }
        )?;
    } else {
        axum::serve(
            listener.tap_io(|tcp| {
                let _ = tcp.set_nodelay(true);
            }),
            application.into_make_service_with_connect_info::<SocketAddr>(),
        )
        .with_graceful_shutdown(shutdown())
        .await?;
    }
    passi_backend::observability::flush_logs().await;
    Ok(())
}

async fn shutdown() {
    let _ = tokio::signal::ctrl_c().await;
}

fn environment_value(name: &str) -> Option<String> {
    std::env::var(name).ok().filter(|value| !value.is_empty())
}

fn parse_production_mode(value: Option<&str>) -> Result<bool, &'static str> {
    match value {
        None => Ok(false),
        Some(value) if value.eq_ignore_ascii_case("1") || value.eq_ignore_ascii_case("true") => {
            Ok(true)
        }
        Some(value) if value.eq_ignore_ascii_case("0") || value.eq_ignore_ascii_case("false") => {
            Ok(false)
        }
        Some(_) => Err("Invalid PASSI_PRODUCTION"),
    }
}

fn parse_auto_migrate(value: Option<&str>) -> Result<bool, &'static str> {
    match value {
        None => Ok(true),
        Some(value) if value.eq_ignore_ascii_case("1") || value.eq_ignore_ascii_case("true") => {
            Ok(true)
        }
        Some(value) if value.eq_ignore_ascii_case("0") || value.eq_ignore_ascii_case("false") => {
            Ok(false)
        }
        Some(_) => Err("Invalid PASSI_AUTO_MIGRATE"),
    }
}

#[cfg(test)]
mod production_mode_tests {
    use super::{parse_auto_migrate, parse_production_mode};

    #[test]
    fn production_mode_is_explicit() {
        assert_eq!(parse_production_mode(None), Ok(false));
        assert_eq!(parse_production_mode(Some("0")), Ok(false));
        assert_eq!(parse_production_mode(Some("false")), Ok(false));
        assert_eq!(parse_production_mode(Some("1")), Ok(true));
        assert_eq!(parse_production_mode(Some("TRUE")), Ok(true));
        assert!(parse_production_mode(Some("yes")).is_err());
    }

    #[test]
    fn auto_migrate_defaults_on_and_rejects_invalid() {
        assert_eq!(parse_auto_migrate(None), Ok(true));
        assert_eq!(parse_auto_migrate(Some("1")), Ok(true));
        assert_eq!(parse_auto_migrate(Some("TRUE")), Ok(true));
        assert_eq!(parse_auto_migrate(Some("0")), Ok(false));
        assert_eq!(parse_auto_migrate(Some("false")), Ok(false));
        assert!(parse_auto_migrate(Some("maybe")).is_err());
    }
}
