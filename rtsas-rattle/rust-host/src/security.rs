use base64::{engine::general_purpose::STANDARD, Engine as _};
use pbkdf2::pbkdf2_hmac;
use rand::RngCore;
use sha2::Sha256;
use std::ffi::c_void;
use std::ptr;
use windows_sys::Win32::Security::Cryptography::{
    CryptProtectData, CryptUnprotectData, CRYPT_INTEGER_BLOB,
};
use windows_sys::Win32::Foundation::LocalFree;

const ENTROPY: &[u8] = b"IcecastStreamMonitor-Secure-Entropy-v1";

pub fn encrypt_secret(plain: &str) -> Result<String, String> {
    if plain.is_empty() {
        return Ok(String::new());
    }
    let cipher = dpapi_protect(plain.as_bytes())?;
    Ok(format!("ENC:{}", STANDARD.encode(cipher)))
}

pub fn decrypt_secret(encrypted: &str) -> Result<String, String> {
    if encrypted.is_empty() {
        return Ok(String::new());
    }
    if !encrypted.starts_with("ENC:") {
        return Ok(encrypted.to_string());
    }
    let base64 = &encrypted[4..];
    let cipher = STANDARD
        .decode(base64)
        .map_err(|e| format!("The saved secret is not valid base64: {e}"))?;
    match dpapi_unprotect(&cipher) {
        Ok(plain) => String::from_utf8(plain)
            .map_err(|e| format!("The decrypted secret is not valid UTF-8: {e}")),
        Err(dpapi_error) => {
            // Compatibility with the legacy fallback format, which was base64(UTF-8).
            let legacy = STANDARD
                .decode(base64)
                .map_err(|_| format!("The saved secret could not be decrypted: {dpapi_error}"))?;
            String::from_utf8(legacy).map_err(|_| {
                "The saved secret could not be decrypted for the current Windows user. Re-enter the password in Settings.".into()
            })
        }
    }
}

fn dpapi_protect(data: &[u8]) -> Result<Vec<u8>, String> {
    let mut input = CRYPT_INTEGER_BLOB {
        cbData: data.len() as u32,
        pbData: data.as_ptr() as *mut u8,
    };
    let mut entropy = CRYPT_INTEGER_BLOB {
        cbData: ENTROPY.len() as u32,
        pbData: ENTROPY.as_ptr() as *mut u8,
    };
    let mut output = CRYPT_INTEGER_BLOB::default();
    let ok = unsafe {
        CryptProtectData(
            &mut input,
            ptr::null(),
            &mut entropy,
            ptr::null(),
            ptr::null(),
            0,
            &mut output,
        )
    };
    if ok == 0 {
        return Err(format!(
            "Windows DPAPI could not encrypt a secret: {}",
            std::io::Error::last_os_error()
        ));
    }
    let result = unsafe {
        std::slice::from_raw_parts(output.pbData, output.cbData as usize).to_vec()
    };
    unsafe {
        LocalFree(output.pbData as *mut c_void);
    }
    Ok(result)
}

fn dpapi_unprotect(data: &[u8]) -> Result<Vec<u8>, String> {
    let mut input = CRYPT_INTEGER_BLOB {
        cbData: data.len() as u32,
        pbData: data.as_ptr() as *mut u8,
    };
    let mut entropy = CRYPT_INTEGER_BLOB {
        cbData: ENTROPY.len() as u32,
        pbData: ENTROPY.as_ptr() as *mut u8,
    };
    let mut output = CRYPT_INTEGER_BLOB::default();
    let ok = unsafe {
        CryptUnprotectData(
            &mut input,
            ptr::null_mut(),
            &mut entropy,
            ptr::null(),
            ptr::null(),
            0,
            &mut output,
        )
    };
    if ok == 0 {
        return Err(format!(
            "Windows DPAPI could not decrypt a secret: {}",
            std::io::Error::last_os_error()
        ));
    }
    let result = unsafe {
        std::slice::from_raw_parts(output.pbData, output.cbData as usize).to_vec()
    };
    unsafe {
        LocalFree(output.pbData as *mut c_void);
    }
    Ok(result)
}

pub fn hash_password(password: &str) -> String {
    if password.is_empty() {
        return String::new();
    }
    let mut salt = [0u8; 16];
    rand::thread_rng().fill_bytes(&mut salt);
    let mut hash = [0u8; 32];
    pbkdf2_hmac::<Sha256>(password.as_bytes(), &salt, 100_000, &mut hash);
    format!(
        "PBKDF2:{}:{}",
        STANDARD.encode(salt),
        STANDARD.encode(hash)
    )
}

pub fn verify_password(entered: &str, stored: &str) -> bool {
    if stored.is_empty() {
        return entered.is_empty();
    }
    if let Some(rest) = stored.strip_prefix("PBKDF2:") {
        let parts: Vec<&str> = rest.split(':').collect();
        if parts.len() != 2 {
            return false;
        }
        let Ok(salt) = STANDARD.decode(parts[0]) else {
            return false;
        };
        let Ok(expected) = STANDARD.decode(parts[1]) else {
            return false;
        };
        let mut actual = vec![0u8; expected.len()];
        pbkdf2_hmac::<Sha256>(entered.as_bytes(), &salt, 100_000, &mut actual);
        return constant_time_eq(&actual, &expected);
    }
    fixed_time_eq(entered, stored)
}

pub fn fixed_time_eq(left: &str, right: &str) -> bool {
    constant_time_eq(left.as_bytes(), right.as_bytes())
}

pub fn constant_time_eq(left: &[u8], right: &[u8]) -> bool {
    let mut diff = (left.len() ^ right.len()) as u8;
    let max_len = left.len().max(right.len());
    for i in 0..max_len {
        let a = *left.get(i).unwrap_or(&0);
        let b = *right.get(i).unwrap_or(&0);
        diff |= a ^ b;
    }
    diff == 0
}
