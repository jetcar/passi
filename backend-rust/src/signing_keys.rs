//! Bounded signing-key trust: refresh periodically, coalesce concurrent fetches,
//! and throttle unknown-key traffic. Expired keys are never used after fetch failure.
use std::{
    future::Future,
    sync::Arc,
    time::{Duration, Instant},
};
use tokio::sync::Mutex;

pub(crate) struct SigningKeys<T> {
    state: Mutex<State<T>>,
    // Never hold the cache-state lock while doing issuer I/O. A refresh is
    // serialized separately so readers can keep using fresh cached keys.
    refresh: Mutex<()>,
    lifetime: Duration,
    retry: Duration,
}
struct State<T> {
    keys: Option<Arc<Vec<T>>>,
    loaded: Option<Instant>,
    attempted: Option<Instant>,
}
impl<T> Default for SigningKeys<T> {
    fn default() -> Self {
        Self::new(Duration::from_secs(300), Duration::from_secs(30))
    }
}
impl<T> SigningKeys<T> {
    fn new(lifetime: Duration, retry: Duration) -> Self {
        Self {
            state: Mutex::new(State {
                keys: None,
                loaded: None,
                attempted: None,
            }),
            refresh: Mutex::new(()),
            lifetime,
            retry,
        }
    }
    pub(crate) async fn get<F, Fut>(
        &self,
        matches: impl Fn(&T) -> bool,
        load: F,
    ) -> Result<Arc<Vec<T>>, ()>
    where
        F: FnOnce() -> Fut,
        Fut: Future<Output = Result<Vec<T>, ()>>,
    {
        {
            let state = self.state.lock().await;
            if self.has_fresh_match(&state, &matches, Instant::now()) {
                return Ok(Arc::clone(state.keys.as_ref().ok_or(())?));
            }
        }

        // Only refreshes wait on this gate. A valid key in a fresh cache can
        // be returned above even while another request is waiting on the issuer.
        let _refresh = self.refresh.lock().await;
        let mut state = self.state.lock().await;
        let now = Instant::now();
        if self.has_fresh_match(&state, &matches, now) {
            return Ok(Arc::clone(state.keys.as_ref().ok_or(())?));
        }
        if state
            .attempted
            .is_some_and(|at| now.duration_since(at) < self.retry)
        {
            return Err(());
        }
        // Cancellation also spends this cooldown; another caller can retry after 30s.
        state.attempted = Some(now);
        drop(state);

        let keys = load().await?;
        // An empty valid JWKS revokes every previously cached key.
        let mut state = self.state.lock().await;
        state.keys = Some(Arc::new(keys));
        state.loaded = Some(Instant::now());
        let keys = state.keys.as_ref().ok_or(())?;
        if !keys.iter().any(matches) {
            return Err(());
        }
        Ok(Arc::clone(keys))
    }

    fn has_fresh_match(
        &self,
        state: &State<T>,
        matches: &impl Fn(&T) -> bool,
        now: Instant,
    ) -> bool {
        state
            .loaded
            .is_some_and(|at| now.duration_since(at) < self.lifetime)
            && state
                .keys
                .as_ref()
                .is_some_and(|keys| keys.iter().any(matches))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use axum::{Json, Router, routing::get};
    use std::sync::atomic::{AtomicUsize, Ordering};

    #[tokio::test]
    async fn concurrent_initial_loads_coalesce_and_cancelled_load_keeps_retry_bound() {
        let cache = Arc::new(SigningKeys::<usize>::default());
        let calls = Arc::new(AtomicUsize::new(0));
        let mut tasks = tokio::task::JoinSet::new();
        for _ in 0..16 {
            let cache = cache.clone();
            let calls = calls.clone();
            tasks.spawn(async move {
                cache
                    .get(
                        |k| *k == 1,
                        || async {
                            calls.fetch_add(1, Ordering::SeqCst);
                            tokio::task::yield_now().await;
                            Ok(vec![1])
                        },
                    )
                    .await
                    .unwrap()
            });
        }
        while let Some(result) = tasks.join_next().await {
            assert_eq!(&*result.unwrap(), &[1]);
        }
        assert_eq!(calls.load(Ordering::SeqCst), 1);
        super::test_support::permit_refresh(&cache, true).await;
        let entered = Arc::new(tokio::sync::Notify::new());
        let task = tokio::spawn({
            let cache = cache.clone();
            let entered = entered.clone();
            async move {
                cache
                    .get(
                        |k| *k == 1,
                        || async {
                            entered.notify_one();
                            std::future::pending::<Result<Vec<usize>, ()>>().await
                        },
                    )
                    .await
            }
        });
        entered.notified().await;
        task.abort();
        let _ = task.await;
        assert!(
            cache
                .get(
                    |k| *k == 1,
                    || async { panic!("cancelled refresh must spend retry cooldown") }
                )
                .await
                .is_err()
        );
        super::test_support::permit_refresh(&cache, false).await;
        assert!(
            cache
                .get(|k| *k == 1, || async { Ok(vec![1]) })
                .await
                .is_ok()
        );
    }

    #[tokio::test]
    async fn pending_unknown_key_refresh_does_not_block_fresh_cached_key() {
        let cache = Arc::new(SigningKeys::<usize>::default());
        assert_eq!(
            &*cache
                .get(|key| *key == 1, || async { Ok(vec![1]) })
                .await
                .unwrap(),
            &[1]
        );
        super::test_support::permit_refresh(&cache, false).await;

        let (refresh_started, refresh_started_rx) = tokio::sync::oneshot::channel();
        let refresh = tokio::spawn({
            let cache = cache.clone();
            async move {
                cache
                    .get(
                        |key| *key == 2,
                        || async move {
                            let _ = refresh_started.send(());
                            std::future::pending::<Result<Vec<usize>, ()>>().await
                        },
                    )
                    .await
            }
        });
        refresh_started_rx.await.unwrap();

        let cached = tokio::time::timeout(
            Duration::from_secs(1),
            cache.get(
                |key| *key == 1,
                || async { panic!("cached key must not refresh") },
            ),
        )
        .await
        .expect("a pending issuer refresh must not block cached-key authentication")
        .unwrap();
        assert_eq!(&*cached, &[1]);

        refresh.abort();
        let _ = refresh.await;
    }

    #[tokio::test]
    async fn rotating_http_issuer_replaces_keys_throttles_misses_and_fails_closed() {
        let version = Arc::new(AtomicUsize::new(1));
        let requests = Arc::new(AtomicUsize::new(0));
        let app = Router::new().route(
            "/jwks",
            get({
                let version = version.clone();
                let requests = requests.clone();
                move || {
                    let version = version.clone();
                    let requests = requests.clone();
                    async move {
                        requests.fetch_add(1, Ordering::SeqCst);
                        Json(vec![version.load(Ordering::SeqCst)])
                    }
                }
            }),
        );
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let url = format!("http://{}/jwks", listener.local_addr().unwrap());
        let server = tokio::spawn(async move { axum::serve(listener, app).await.unwrap() });
        let client = reqwest::Client::builder()
            .no_proxy()
            .timeout(Duration::from_secs(1))
            .build()
            .unwrap();
        let load = || async {
            client
                .get(&url)
                .send()
                .await
                .map_err(|_| ())?
                .json::<Vec<usize>>()
                .await
                .map_err(|_| ())
        };
        let cache = SigningKeys::default();
        assert_eq!(&*cache.get(|k| *k == 1, load).await.unwrap(), &[1]);
        version.store(2, Ordering::SeqCst);
        assert!(cache.get(|k| *k == 2, load).await.is_err());
        assert_eq!(requests.load(Ordering::SeqCst), 1);
        super::test_support::permit_refresh(&cache, false).await;
        assert_eq!(&*cache.get(|k| *k == 2, load).await.unwrap(), &[2]);
        assert!(cache.get(|k| *k == 1, load).await.is_err());
        assert_eq!(requests.load(Ordering::SeqCst), 2);
        server.abort();
        let _ = server.await;
        super::test_support::permit_refresh(&cache, true).await;
        assert!(cache.get(|k| *k == 2, load).await.is_err());
        assert!(cache.get(|k| *k == 2, load).await.is_err());
    }
}

#[cfg(test)]
pub(crate) mod test_support {
    use super::*;
    use axum::{Json, Router, routing::get};
    use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
    use crate::os_rng::OsRng;
    use rsa::{
        Pkcs1v15Sign, RsaPrivateKey, RsaPublicKey,
        sha2::{Digest, Sha256},
        traits::PublicKeyParts,
    };
    use serde_json::{Value, json};
    use std::sync::atomic::{AtomicUsize, Ordering};
    pub(crate) struct Issuer {
        pub origin: String,
        pub document: Arc<Mutex<Value>>,
        pub requests: Arc<AtomicUsize>,
        pub server: tokio::task::JoinHandle<()>,
        pub private: [RsaPrivateKey; 2],
    }
    impl Issuer {
        pub async fn start() -> Self {
            let private = [
                RsaPrivateKey::new(&mut OsRng, 2048).unwrap(),
                RsaPrivateKey::new(&mut OsRng, 2048).unwrap(),
            ];
            let document = Arc::new(Mutex::new(json!({"keys":[]})));
            let requests = Arc::new(AtomicUsize::new(0));
            let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
            let origin = format!("http://{}/", listener.local_addr().unwrap());
            let issuer = format!("{origin}openidc");
            let app =
                Router::new()
                    .route(
                        "/openidc/.well-known/openid-configuration",
                        get(move || {
                            let issuer = issuer.clone();
                            async move {
                                Json(json!({"issuer":issuer,"jwks_uri":format!("{issuer}/jwks")}))
                            }
                        }),
                    )
                    .route(
                        "/openidc/jwks",
                        get({
                            let document = document.clone();
                            let requests = requests.clone();
                            move || {
                                let document = document.clone();
                                let requests = requests.clone();
                                async move {
                                    requests.fetch_add(1, Ordering::SeqCst);
                                    Json(document.lock().await.clone())
                                }
                            }
                        }),
                    );
            let server = tokio::spawn(async move { axum::serve(listener, app).await.unwrap() });
            let result = Self {
                origin,
                document,
                requests,
                server,
                private,
            };
            result.rotate("old").await;
            result
        }
        pub async fn rotate(&self, kid: &str) {
            let public = RsaPublicKey::from(&self.private[usize::from(kid != "old")]);
            *self.document.lock().await = json!({"keys":[{"kty":"RSA","kid":kid,"alg":"RS256","use":"sig","n":URL_SAFE_NO_PAD.encode(public.n().to_be_bytes_trimmed_vartime()),"e":URL_SAFE_NO_PAD.encode(public.e().to_be_bytes_trimmed_vartime())}]});
        }
        pub fn token(&self, kid: &str) -> String {
            let head = URL_SAFE_NO_PAD.encode(json!({"alg":"RS256","kid":kid}).to_string());
            let claims=URL_SAFE_NO_PAD.encode(json!({"iss":format!("{}openidc",self.origin),"aud":"test-client","client_id":"test-client","scope":"openid","exp":chrono::Utc::now().timestamp()+600,"email":"admin@example.test"}).to_string());
            let message = format!("{head}.{claims}");
            let signature = self.private[usize::from(kid != "old")]
                .sign(
                    Pkcs1v15Sign::new::<Sha256>(),
                    &Sha256::digest(message.as_bytes()),
                )
                .unwrap();
            format!("{message}.{}", URL_SAFE_NO_PAD.encode(signature))
        }
        pub fn count(&self) -> usize {
            self.requests.load(Ordering::SeqCst)
        }
    }
    impl Drop for Issuer {
        fn drop(&mut self) {
            self.server.abort();
        }
    }
    pub async fn permit_refresh<T>(cache: &SigningKeys<T>, expire: bool) {
        let mut s = cache.state.lock().await;
        s.attempted = None;
        if expire {
            s.loaded = Some(Instant::now() - Duration::from_secs(301));
        }
    }
}
