//! The Rust port of `IcecastStreamMonitor/Services/SecurityHelper.cs`.

#![forbid(unsafe_code)]

use base64::engine::{GeneralPurpose, GeneralPurposeConfig};
use base64::{Engine, alphabet};
use pbkdf2::pbkdf2_hmac;
use sha2::Sha256;
use subtle::ConstantTimeEq;

const PBKDF2_ITERATIONS: u32 = 100_000;
const HASH_LEN: usize = 32;
const DOTNET_BASE64: GeneralPurpose = GeneralPurpose::new(
    &alphabet::STANDARD,
    GeneralPurposeConfig::new().with_decode_allow_trailing_bits(true),
);

/// Decodes Base64 matching .NET `Convert.FromBase64String`, which ignores ASCII whitespace
/// (`' '`, `'\t'`, `'\r'`, `'\n'`) and non-zero unused trailing bits, and throws
/// `System.FormatException` on invalid input.
fn dotnet_from_base64(input: &str) -> Result<Vec<u8>, String> {
    let cleaned: String = input
        .chars()
        .filter(|&c| !matches!(c, ' ' | '\t' | '\r' | '\n'))
        .collect();
    DOTNET_BASE64.decode(cleaned.as_bytes()).map_err(|_| {
        "System.FormatException: The input is not a valid Base-64 string as it contains a non-base 64 character, more than two padding characters, or an illegal character among the padding characters.".to_string()
    })
}

/// Port of `VerifyPassword` (`IcecastStreamMonitor/Services/SecurityHelper.cs:173`).
pub fn verify_password(
    entered_password: Option<String>,
    stored_hash_or_plain: Option<String>,
) -> Result<bool, String> {
    let stored = match stored_hash_or_plain.as_deref() {
        None | Some("") => {
            return Ok(matches!(entered_password.as_deref(), None | Some("")));
        }
        Some(s) => s,
    };

    if stored.starts_with("PBKDF2:") {
        let parts: Vec<&str> = stored.split(':').collect();
        if parts.len() != 3 {
            return Ok(false);
        }

        let salt = dotnet_from_base64(parts[1])?;
        let expected_hash = dotnet_from_base64(parts[2])?;

        let Some(password) = entered_password.as_deref() else {
            return Err(
                "System.ArgumentNullException: Value cannot be null. (Parameter 'password')"
                    .to_string(),
            );
        };

        let mut actual_hash = [0u8; HASH_LEN];
        pbkdf2_hmac::<Sha256>(
            password.as_bytes(),
            &salt,
            PBKDF2_ITERATIONS,
            &mut actual_hash,
        );

        return Ok(actual_hash.len() == expected_hash.len()
            && bool::from(actual_hash.ct_eq(expected_hash.as_slice())));
    }

    Ok(entered_password.as_deref() == Some(stored))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn make_pbkdf2(password: &str, salt: &[u8]) -> String {
        let mut hash = [0u8; HASH_LEN];
        pbkdf2_hmac::<Sha256>(password.as_bytes(), salt, PBKDF2_ITERATIONS, &mut hash);
        format!(
            "PBKDF2:{}:{}",
            DOTNET_BASE64.encode(salt),
            DOTNET_BASE64.encode(hash)
        )
    }

    #[test]
    fn verifies_empty_and_plain_passwords() {
        assert!(verify_password(Some(String::new()), Some(String::new())).unwrap());
        assert!(verify_password(None, Some(String::new())).unwrap());
        assert!(verify_password(Some(String::new()), None).unwrap());
        assert!(verify_password(None, None).unwrap());
        assert!(!verify_password(Some("a".into()), Some(String::new())).unwrap());
        assert!(verify_password(Some("plain".into()), Some("plain".into())).unwrap());
        assert!(!verify_password(Some("plain".into()), Some("other".into())).unwrap());
    }

    #[test]
    fn verifies_pbkdf2_hashes_and_errors() {
        let salt = [0u8, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        let stored = make_pbkdf2("s3cr3t!", &salt);
        assert!(verify_password(Some("s3cr3t!".into()), Some(stored.clone())).unwrap());
        assert!(!verify_password(Some("wrong!".into()), Some(stored.clone())).unwrap());
        assert!(!verify_password(Some("pw".into()), Some("PBKDF2:onlytwo".into())).unwrap());

        let err_null = verify_password(None, Some(stored)).unwrap_err();
        assert!(err_null.starts_with("System.ArgumentNullException:"));

        let err_b64 =
            verify_password(Some("pw".into()), Some("PBKDF2:!!!:AAAA".into())).unwrap_err();
        assert!(err_b64.starts_with("System.FormatException:"));
        assert!(!verify_password(Some("pw".into()), Some("PBKDF2:AB==:AAAA".into())).unwrap());
    }
}
