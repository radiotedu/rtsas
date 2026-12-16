use base64::{
    engine::general_purpose::{STANDARD as BASE64, URL_SAFE_NO_PAD},
    Engine as _,
};
use hmac::Hmac;
use pbkdf2::pbkdf2;
use rand::{rngs::OsRng, RngCore};
use sha2::Sha256;

const PBKDF2_ITERATIONS: u32 = 100_000;

/// Hashes a password in the exact `PBKDF2:<base64-salt>:<base64-hash>` format used by C# SecurityHelper.
pub fn hash_password(password: &str) -> String {
    let mut salt = [0u8; 16];
    OsRng.fill_bytes(&mut salt);
    let mut hash = [0u8; 32];
    pbkdf2::<Hmac<Sha256>>(password.as_bytes(), &salt, PBKDF2_ITERATIONS, &mut hash)
        .expect("PBKDF2-HMAC-SHA256");
    format!("PBKDF2:{}:{}", BASE64.encode(salt), BASE64.encode(hash))
}

/// Generates a 256-bit CSPRNG session token encoded as 64 lowercase hex characters.
pub fn generate_session_token() -> String {
    let mut bytes = [0u8; 32];
    OsRng.fill_bytes(&mut bytes);
    let mut out = String::with_capacity(64);
    for b in bytes {
        use std::fmt::Write as _;
        let _ = write!(out, "{:02x}", b);
    }
    out
}

/// Generates a high-entropy bootstrap password for initial setup when none is configured.
pub fn generate_random_password() -> String {
    let mut bytes = [0u8; 18];
    OsRng.fill_bytes(&mut bytes);
    URL_SAFE_NO_PAD.encode(bytes)
}

/// Verifies a password against a `PBKDF2:<salt>:<hash>` string or plaintext fallback (constant-time).
pub fn verify_password(entered: &str, stored_hash_or_plain: &str) -> bool {
    if stored_hash_or_plain.is_empty() {
        return false;
    }

    if let Some(rest) = stored_hash_or_plain.strip_prefix("PBKDF2:") {
        let mut parts = rest.splitn(2, ':');
        let Some(salt_b64) = parts.next() else {
            return false;
        };
        let Some(hash_b64) = parts.next() else {
            return false;
        };
        let Ok(salt) = BASE64.decode(salt_b64) else {
            return false;
        };
        let Ok(expected) = BASE64.decode(hash_b64) else {
            return false;
        };
        let mut computed = vec![0u8; expected.len()];
        if pbkdf2::<Hmac<Sha256>>(entered.as_bytes(), &salt, PBKDF2_ITERATIONS, &mut computed)
            .is_err()
        {
            return false;
        }
        return constant_time_eq(&computed, &expected);
    }

    constant_time_eq(entered.as_bytes(), stored_hash_or_plain.as_bytes())
}

fn constant_time_eq(a: &[u8], b: &[u8]) -> bool {
    if a.len() != b.len() {
        return false;
    }
    let mut diff = 0u8;
    for (&x, &y) in a.iter().zip(b.iter()) {
        diff |= x ^ y;
    }
    diff == 0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_pbkdf2_roundtrip() {
        let h = hash_password("super-secret");
        assert!(h.starts_with("PBKDF2:"));
        assert!(verify_password("super-secret", &h));
        assert!(!verify_password("wrong", &h));
    }

    #[test]
    fn test_plain_fallback() {
        assert!(verify_password("hackme", "hackme"));
        assert!(!verify_password("other", "hackme"));
    }

    #[test]
    fn test_session_token_and_random_password() {
        let t1 = generate_session_token();
        let t2 = generate_session_token();
        assert_eq!(t1.len(), 64);
        assert!(t1.chars().all(|c| c.is_ascii_hexdigit()));
        assert_ne!(t1, t2);

        let p1 = generate_random_password();
        let p2 = generate_random_password();
        assert!(p1.len() >= 20);
        assert_ne!(p1, p2);
    }
}
