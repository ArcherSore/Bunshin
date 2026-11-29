using System.Security.Cryptography;
using System.Text;

namespace ProjectModel;

// Encrypts per-user secrets with Windows DPAPI so files on disk hold no plaintext and foreign data reads as empty.
public static class CurrentUserDataProtection
{
    public static string Protect(string value) => value.Length == 0 ? value : Convert.ToBase64String(
        ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));

    public static string? Unprotect(string value)
    {
        try {
            return value.Length == 0 ? value : Encoding.UTF8.GetString(
                ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser));
        } catch (Exception exception) when (exception is FormatException or CryptographicException) {
            return null;
        }
    }
}
