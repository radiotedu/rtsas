using System.Security.Cryptography;
using System.Text;

namespace RtsasRattle.Services;

public sealed class SecretDecryptionException : Exception
{
    public SecretDecryptionException(string message, Exception? inner = null) : base(message, inner) { }
}

public static class SecurityHelper
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("IcecastStreamMonitor-Secure-Entropy-v1");
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string EncryptSecret(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return string.Empty;
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var cipherBytes = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
        return "ENC:" + Convert.ToBase64String(cipherBytes);
    }

    public static string DecryptSecret(string encryptedText)
    {
        if (string.IsNullOrEmpty(encryptedText))
            return string.Empty;
        if (!encryptedText.StartsWith("ENC:", StringComparison.Ordinal))
            return encryptedText;

        var base64 = encryptedText[4..];
        try
        {
            var cipherBytes = Convert.FromBase64String(base64);
            var plainBytes = ProtectedData.Unprotect(cipherBytes, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (Exception dpapiError)
        {
            try
            {
                // Compatibility with the legacy fallback format, which was base64(UTF-8).
                var legacyBytes = Convert.FromBase64String(base64);
                return StrictUtf8.GetString(legacyBytes);
            }
            catch
            {
                throw new SecretDecryptionException(
                    "The saved secret could not be decrypted for the current Windows user. Re-enter the password in Settings.",
                    dpapiError);
            }
        }
    }

    public static string HashPassword(string password)
    {
        if (string.IsNullOrEmpty(password))
            return string.Empty;
        var salt = new byte[16];
        RandomNumberGenerator.Fill(salt);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return $"PBKDF2:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string enteredPassword, string storedHashOrPlain)
    {
        if (string.IsNullOrEmpty(storedHashOrPlain))
            return string.IsNullOrEmpty(enteredPassword);

        if (storedHashOrPlain.StartsWith("PBKDF2:", StringComparison.Ordinal))
        {
            try
            {
                var parts = storedHashOrPlain.Split(':');
                if (parts.Length != 3)
                    return false;
                var salt = Convert.FromBase64String(parts[1]);
                var expected = Convert.FromBase64String(parts[2]);
                var actual = Rfc2898DeriveBytes.Pbkdf2(enteredPassword, salt, 100_000, HashAlgorithmName.SHA256, 32);
                return CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            catch
            {
                return false;
            }
        }

        return FixedTimeEquals(enteredPassword, storedHashOrPlain);
    }

    public static bool FixedTimeEquals(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        if (a.Length != b.Length)
        {
            // Still compare one byte so the failure path is not trivially shorter.
            CryptographicOperations.FixedTimeEquals(a.AsSpan(0, Math.Min(a.Length, 1)), b.AsSpan(0, Math.Min(b.Length, 1)));
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
