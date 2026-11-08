using System;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace ssh_vpn
{
    internal sealed class GeoInfo
    {
        public string Ip;
        public string CountryCode; // two letters, upper-case, validated
        public string Country;
        public string City;
        public Bitmap Flag;        // may be null if the flag could not be downloaded
    }

    /// <summary>
    /// Finds the public (exit) IP address and country seen THROUGH the tunnel. The requests are sent
    /// via the local HTTP bridge, so the answer is the address of the SSH server, not of this PC.
    /// Only HTTPS is used, responses are size-limited and every value is validated before use.
    /// </summary>
    internal static class GeoLookup
    {
        private const int TimeoutMs = 10000;
        private const int MaxJsonBytes = 64 * 1024;
        private const int MaxFlagBytes = 64 * 1024;

        public static GeoInfo Query(int httpProxyPort)
        {
            GeoInfo info = TryProvider("https://ipwho.is/", httpProxyPort, "country", "country_code")
                        ?? TryProvider("https://ipapi.co/json/", httpProxyPort, "country_name", "country_code");
            if (info == null) return null;

            try
            {
                byte[] png = Download("https://flagcdn.com/w40/" + info.CountryCode.ToLowerInvariant() + ".png", httpProxyPort, MaxFlagBytes);
                using (MemoryStream ms = new MemoryStream(png))
                using (Image img = Image.FromStream(ms))
                {
                    if (img.Width > 0 && img.Height > 0 && img.Width <= 512 && img.Height <= 512)
                        info.Flag = new Bitmap(img); // copy: the stream can be released
                }
            }
            catch (Exception) { /* the country code is shown instead */ }

            return info;
        }

        private static GeoInfo TryProvider(string url, int proxyPort, string countryKey, string codeKey)
        {
            try
            {
                string json = System.Text.Encoding.UTF8.GetString(Download(url, proxyPort, MaxJsonBytes));
                if (Regex.IsMatch(json, "\"success\"\\s*:\\s*false")) return null;

                string ip = Field(json, "ip");
                string code = Field(json, codeKey);
                IPAddress parsed;
                if (ip == null || !IPAddress.TryParse(ip, out parsed)) return null;
                if (code == null || !Regex.IsMatch(code, "^[A-Za-z]{2}$")) return null;

                GeoInfo info = new GeoInfo();
                info.Ip = parsed.ToString();
                info.CountryCode = code.ToUpperInvariant();
                info.Country = Clean(Field(json, countryKey));
                info.City = Clean(Field(json, "city"));
                return info;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Reads a top-level-looking string value: "key": "value"
        private static string Field(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.){0,200})\"");
            if (!m.Success) return null;
            try { return Regex.Unescape(m.Groups[1].Value); }
            catch (ArgumentException) { return m.Groups[1].Value; }
        }

        private static string Clean(string s)
        {
            if (s == null) return "";
            System.Text.StringBuilder b = new System.Text.StringBuilder();
            foreach (char c in s)
                if (!char.IsControl(c)) b.Append(c);
            return b.ToString().Trim();
        }

        private static byte[] Download(string url, int proxyPort, int maxBytes)
        {
            System.Net.ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.Proxy = new WebProxy("127.0.0.1", proxyPort);
            request.Timeout = TimeoutMs;
            request.ReadWriteTimeout = TimeoutMs;
            request.AllowAutoRedirect = false;
            request.UserAgent = "CSSH/1.2";

            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            {
                if (response.StatusCode != HttpStatusCode.OK) throw new IOException("HTTP " + (int)response.StatusCode);
                if (response.ContentLength > maxBytes) throw new IOException("Response too large.");

                using (Stream stream = response.GetResponseStream())
                using (MemoryStream result = new MemoryStream())
                {
                    byte[] buffer = new byte[4096];
                    int n;
                    while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (result.Length + n > maxBytes) throw new IOException("Response too large.");
                        result.Write(buffer, 0, n);
                    }
                    return result.ToArray();
                }
            }
        }
    }
}
