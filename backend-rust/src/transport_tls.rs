//! Actual TLS transport for explicitly configured loopback contract hosts.
//! Security metadata is derived from the accepted TLS stream, never HTTP headers.
use axum::{
    extract::connect_info::Connected,
    serve::{IncomingStream, Listener},
};
use std::{
    fs::File,
    io::{self, Read},
    net::SocketAddr,
    path::Path,
    sync::Arc,
    time::Duration,
};
use tokio::net::{TcpListener, TcpStream};
use tokio_rustls::{
    TlsAcceptor,
    rustls::{
        self,
        pki_types::{CertificateDer, PrivateKeyDer, PrivatePkcs8KeyDer},
    },
    server::TlsStream,
};

const MAX_CERTIFICATE_BYTES: u64 = 32_768;
const MAX_PRIVATE_KEY_BYTES: u64 = 16_384;
const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(5);

/// Available only on connections accepted by `TlsListener`.
/// The private field prevents construction from an untrusted request value.
#[derive(Clone, Copy, Debug)]
pub struct TransportSecurity {
    peer_address: SocketAddr,
}

impl TransportSecurity {
    pub fn is_secure(&self) -> bool {
        true
    }

    pub fn peer_address(&self) -> SocketAddr {
        self.peer_address
    }
}

impl Connected<IncomingStream<'_, TlsListener>> for TransportSecurity {
    fn connect_info(stream: IncomingStream<'_, TlsListener>) -> Self {
        Self {
            peer_address: *stream.remote_addr(),
        }
    }
}

pub struct TlsListener {
    listener: TcpListener,
    acceptor: TlsAcceptor,
}

impl TlsListener {
    /// Load one DER leaf certificate and its PKCS#8 private key, then bind loopback.
    /// No client certificate is required; application authentication remains separate.
    pub async fn bind(
        address: SocketAddr,
        certificate_path: impl AsRef<Path>,
        private_key_path: impl AsRef<Path>,
    ) -> io::Result<Self> {
        Self::bind_inner(address, certificate_path, private_key_path, true).await
    }

    /// Production listener for explicitly configured public TLS material.
    /// The caller owns the address policy; contract callers still use `bind`.
    pub async fn bind_public(
        address: SocketAddr,
        certificate_path: impl AsRef<Path>,
        private_key_path: impl AsRef<Path>,
    ) -> io::Result<Self> {
        Self::bind_inner(address, certificate_path, private_key_path, false).await
    }

    async fn bind_inner(
        address: SocketAddr,
        certificate_path: impl AsRef<Path>,
        private_key_path: impl AsRef<Path>,
        loopback_only: bool,
    ) -> io::Result<Self> {
        if loopback_only && !address.ip().is_loopback() {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                "Contract TLS must bind loopback",
            ));
        }
        let certificate = bounded_read(certificate_path.as_ref(), MAX_CERTIFICATE_BYTES)?;
        let private_key = bounded_read(private_key_path.as_ref(), MAX_PRIVATE_KEY_BYTES)?;
        let config = rustls::ServerConfig::builder_with_provider(Arc::new(
            rustls::crypto::ring::default_provider(),
        ))
        .with_safe_default_protocol_versions()
        .map_err(|_| {
            io::Error::new(
                io::ErrorKind::InvalidData,
                "Invalid TLS protocol configuration",
            )
        })?
        .with_no_client_auth()
        .with_single_cert(
            vec![CertificateDer::from(certificate)],
            PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(private_key)),
        )
        .map_err(|_| {
            io::Error::new(
                io::ErrorKind::InvalidData,
                "Invalid synthetic TLS certificate or private key",
            )
        })?;
        Ok(Self {
            listener: TcpListener::bind(address).await?,
            acceptor: TlsAcceptor::from(Arc::new(config)),
        })
    }

    pub fn local_addr(&self) -> io::Result<SocketAddr> {
        self.listener.local_addr()
    }
}

impl Listener for TlsListener {
    type Io = TlsStream<TcpStream>;
    type Addr = SocketAddr;

    async fn accept(&mut self) -> (Self::Io, Self::Addr) {
        loop {
            let (socket, peer) = match self.listener.accept().await {
                Ok(accepted) => accepted,
                Err(_) => {
                    // The Listener contract requires internal retry. Back off on
                    // resource errors rather than spinning or terminating the host.
                    tokio::time::sleep(Duration::from_millis(100)).await;
                    continue;
                }
            };
            if let Ok(Ok(stream)) =
                tokio::time::timeout(HANDSHAKE_TIMEOUT, self.acceptor.accept(socket)).await
            {
                return (stream, peer);
            }
            // A failed or timed-out handshake never reaches the HTTP router.
        }
    }

    fn local_addr(&self) -> io::Result<Self::Addr> {
        self.listener.local_addr()
    }
}

fn bounded_read(path: &Path, maximum: u64) -> io::Result<Vec<u8>> {
    let file = File::open(path)?;
    if !file.metadata()?.is_file() {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "TLS material must be a regular file",
        ));
    }
    let mut bytes = Vec::new();
    file.take(maximum + 1).read_to_end(&mut bytes)?;
    if bytes.is_empty() || bytes.len() as u64 > maximum {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "Invalid TLS material size",
        ));
    }
    Ok(bytes)
}
