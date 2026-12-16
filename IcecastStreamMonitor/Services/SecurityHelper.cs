using System.Security.Cryptography;
using System.Text;

namespace IcecastStreamMonitor.Services;

public static class SecurityHelper
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("IcecastStreamMonitor-Secure-Entropy-v1");
    private static readonly byte[] AesMasterSalt = Encoding.UTF8.GetBytes("RTSAS-AES-GCM-StorageKey-Salt-v1");
    private static readonly object LocalKeyLock = new();
    private static byte[]? _cachedLocalKey;

    private static byte[] GetAesKey()
    {
        var envKey = Environment.GetEnvironmentVariable("RTSAS_SECRET_KEY");
        if (!string.IsNullOrWhiteSpace(envKey))
        {
            return Rfc2898DeriveBytes.Pbkdf2(
                envKey,
                AesMasterSalt,
                iterations: 50_000,
                hashAlgorithm: HashAlgorithmName.SHA256,
                outputLength: 32);
        }

        lock (LocalKeyLock)
        {
            if (_cachedLocalKey != null)
                return _cachedLocalKey;

            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(baseDir))
                baseDir = Path.GetTempPath();

            var appFolder = Path.Combine(baseDir, "IcecastStreamMonitor");
            Directory.CreateDirectory(appFolder);
            var keyPath = Path.Combine(appFolder, ".secret.key");

            if (File.Exists(keyPath))
            {
                var existing = File.ReadAllBytes(keyPath);
                if (existing.Length == 32)
                {
                    _cachedLocalKey = existing;
                    return _cachedLocalKey;
                }
            }

            var generated = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(keyPath, generated);
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch { }
            }

            _cachedLocalKey = generated;
            return _cachedLocalKey;
        }
    }

    private static byte[] GetLegacyMachineKey()
    {
        var seed = Environment.MachineName + ":RTSAS-RadioTEDU-SecretKey";
        return Rfc2898DeriveBytes.Pbkdf2(
            seed,
            AesMasterSalt,
            iterations: 50_000,
            hashAlgorithm: HashAlgorithmName.SHA256,
            outputLength: 32);
    }

    /// <summary>
    /// Encrypts a plaintext string using authenticated AES-256-GCM (cross-platform)
    /// with fallback to Windows DPAPI when available.
    /// </summary>
    public static string EncryptSecret(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return string.Empty;

        // Try Windows DPAPI first if on Windows
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var plainBytes = Encoding.UTF8.GetBytes(plainText);
                var cipherBytes = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
                return "ENC:" + Convert.ToBase64String(cipherBytes);
            }
            catch
            {
                // Fall through to AES-GCM
            }
        }

        // Cross-platform Authenticated AES-256-GCM
        try
        {
            var key = GetAesKey();
            using var aes = new AesGcm(key, 16);
            var plainBytes = Encoding.UTF8.GetBytes(plainText);
            var nonce = new byte[AesGcm.NonceByteSizes.MaxSize]; // 12 bytes
            RandomNumberGenerator.Fill(nonce);
            var cipherBytes = new byte[plainBytes.Length];
            var tag = new byte[AesGcm.TagByteSizes.MaxSize]; // 16 bytes

            aes.Encrypt(nonce, plainBytes, cipherBytes, tag);

            return $"ENC:GCM:{Convert.ToBase64String(nonce)}:{Convert.ToBase64String(tag)}:{Convert.ToBase64String(cipherBytes)}";
        }
        catch (Exception ex)
        {
            throw new CryptographicException("Failed to encrypt secret value.", ex);
        }
    }

    /// <summary>
    /// Decrypts an encrypted ciphertext string (supports AES-256-GCM, DPAPI, and legacy formats).
    /// </summary>
    public static string DecryptSecret(string encryptedText)
    {
        if (string.IsNullOrEmpty(encryptedText))
            return string.Empty;

        if (!encryptedText.StartsWith("ENC:"))
        {
            // Unencrypted legacy plain text
            return encryptedText;
        }

        // 1. Authenticated AES-GCM format: ENC:GCM:<nonce>:<tag>:<ciphertext>
        if (encryptedText.StartsWith("ENC:GCM:"))
        {
            try
            {
                var parts = encryptedText.Split(':');
                if (parts.Length == 5)
                {
                    var nonce = Convert.FromBase64String(parts[2]);
                    var tag = Convert.FromBase64String(parts[3]);
                    var ciphertext = Convert.FromBase64String(parts[4]);
                    var plainBytes = new byte[ciphertext.Length];

                    var key = GetAesKey();
                    try
                    {
                        using var aes = new AesGcm(key, 16);
                        aes.Decrypt(nonce, ciphertext, tag, plainBytes);
                        return Encoding.UTF8.GetString(plainBytes);
                    }
                    catch (CryptographicException) when (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RTSAS_SECRET_KEY")))
                    {
                        using var legacyAes = new AesGcm(GetLegacyMachineKey(), 16);
                        legacyAes.Decrypt(nonce, ciphertext, tag, plainBytes);
                        return Encoding.UTF8.GetString(plainBytes);
                    }
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        // 2. Windows DPAPI decryption
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var base64 = encryptedText.Substring(4);
                var cipherBytes = Convert.FromBase64String(base64);
                var plainBytes = ProtectedData.Unprotect(cipherBytes, Entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch
            {
                // Fall through to legacy fallback
            }
        }

        // 3. Fallback for legacy plain base64 (only if not a DPAPI binary blob and contains valid printable text)
        try
        {
            var base64 = encryptedText.Substring(4);
            var rawBytes = Convert.FromBase64String(base64);
            if (rawBytes.Length >= 4 && rawBytes[0] == 0x01 && rawBytes[1] == 0x00 && rawBytes[2] == 0x00 && rawBytes[3] == 0x00)
            {
                return string.Empty;
            }

            var text = Encoding.UTF8.GetString(rawBytes);
            if (text.All(c => !char.IsControl(c) || c == '\r' || c == '\n' || c == '\t'))
            {
                return text;
            }
            return string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Computes salted PBKDF2 hash of a password for verification.
    /// </summary>
    public static string HashPassword(string password)
    {
        if (string.IsNullOrEmpty(password))
            return string.Empty;

        byte[] salt = new byte[16];
        RandomNumberGenerator.Fill(salt);

        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            iterations: 100_000,
            hashAlgorithm: HashAlgorithmName.SHA256,
            outputLength: 32);

        return $"PBKDF2:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    /// <summary>
    /// Verifies if a password matches a salted PBKDF2 hash or fallback plain string.
    /// Delegates to the gated Rust port (`securityhelper-rs`).
    /// </summary>
    public static bool VerifyPassword(string enteredPassword, string storedHashOrPlain) =>
        IcecastStreamMonitor.Services.Rust.SecurityHelper.VerifyPassword(enteredPassword, storedHashOrPlain);
}
