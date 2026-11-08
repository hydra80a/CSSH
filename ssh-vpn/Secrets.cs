using System;
using System.Security.Cryptography;
using System.Text;

namespace ssh_vpn
{
    /// <summary>
    /// Protects the saved SSH password with Windows DPAPI (current user) plus an application-specific
    /// entropy value, so other programs of the same user cannot decrypt it with a plain
    /// ProtectedData.Unprotect call. Only the same Windows user on the same PC can decrypt it.
    /// </summary>
    internal static class Secrets
    {
        private const string Prefix = "dpapi2:";        // current format (with entropy)
        private const string LegacyPrefix = "dpapi:";   // 1.1 format (no entropy) - still readable
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CSSH/1.2/saved-password");

        // True only for the current format. Anything else (plain text or 1.1 format) should be re-saved.
        public static bool IsCurrent(string stored)
        {
            return !string.IsNullOrEmpty(stored) && stored.StartsWith(Prefix, StringComparison.Ordinal);
        }

        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            byte[] data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);
            return Prefix + Convert.ToBase64String(data);
        }

        public static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return "";

            try
            {
                if (stored.StartsWith(Prefix, StringComparison.Ordinal))
                    return Decrypt(stored.Substring(Prefix.Length), Entropy);

                if (stored.StartsWith(LegacyPrefix, StringComparison.Ordinal))
                    return Decrypt(stored.Substring(LegacyPrefix.Length), null);
            }
            catch (Exception)
            {
                return ""; // different Windows user / corrupted value
            }

            // Passwords saved by very old versions are plain text: accept them. Form1.Connect()
            // re-saves them protected as soon as they are used (see IsCurrent).
            return stored;
        }

        private static string Decrypt(string base64, byte[] entropy)
        {
            byte[] data = ProtectedData.Unprotect(Convert.FromBase64String(base64), entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
    }
}
