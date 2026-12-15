//! Cryptographically secure OS randomness backed by `getrandom`, providing
//! `fill_bytes` / `try_fill_bytes` and `rsa::rand_core::TryCryptoRng`.
use rsa::rand_core::{TryCryptoRng, TryRng};

#[derive(Clone, Copy, Debug, Default)]
pub(crate) struct OsRng;

impl OsRng {
    pub(crate) fn fill_bytes(&mut self, dest: &mut [u8]) {
        getrandom::fill(dest).expect("OS randomness unavailable");
    }

    pub(crate) fn try_fill_bytes(&mut self, dest: &mut [u8]) -> Result<(), getrandom::Error> {
        getrandom::fill(dest)
    }

    pub(crate) fn next_u32(&mut self) -> u32 {
        let mut bytes = [0u8; 4];
        self.fill_bytes(&mut bytes);
        u32::from_le_bytes(bytes)
    }

    pub(crate) fn next_u64(&mut self) -> u64 {
        let mut bytes = [0u8; 8];
        self.fill_bytes(&mut bytes);
        u64::from_le_bytes(bytes)
    }
}

impl TryRng for OsRng {
    type Error = getrandom::Error;

    fn try_next_u32(&mut self) -> Result<u32, Self::Error> {
        let mut bytes = [0u8; 4];
        getrandom::fill(&mut bytes)?;
        Ok(u32::from_le_bytes(bytes))
    }

    fn try_next_u64(&mut self) -> Result<u64, Self::Error> {
        let mut bytes = [0u8; 8];
        getrandom::fill(&mut bytes)?;
        Ok(u64::from_le_bytes(bytes))
    }

    fn try_fill_bytes(&mut self, dest: &mut [u8]) -> Result<(), Self::Error> {
        getrandom::fill(dest)
    }
}

impl TryCryptoRng for OsRng {}
