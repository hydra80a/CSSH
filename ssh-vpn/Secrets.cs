using System;
using System.Security.Cryptography;
using System.Text;

namespace ssh_vpn
{
    /// <summary>
    /// Protects the saved SSH password with Windows DPAPI (current user), so it is not
    /// stored as readable text in the registry. Only the same Windows user on the same
    /// PC can decrypt it.
    /// </summary>
    internal static class Secrets
    {
        private const string Prefix = "dpapi:";

        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            byte[] data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return Prefix + Convert.ToBase64String(data);
        }

        public static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return "";

            // Passwords saved by older versions are plain text: accept them (they are
            // re-saved protected the next time settings are saved).
            if (!stored.StartsWith(Prefix)) return stored;

            try
            {
                byte[] data = ProtectedData.Unprotect(Convert.FromBase64String(stored.Substring(Prefix.Length)), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(data);
            }
            catch (Exception)
            {
                return ""; // different Windows user / corrupted value
            }
        }
    }
}
