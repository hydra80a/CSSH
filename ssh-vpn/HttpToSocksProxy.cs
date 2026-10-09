using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ssh_vpn
{
    /// <summary>
    /// Small loopback-only HTTP proxy for Windows/WinINet. It accepts HTTP proxy requests
    /// (including CONNECT for HTTPS) and opens destinations through a local SOCKS5 endpoint.
    /// </summary>
    internal sealed class HttpToSocksProxy : IDisposable
    {
        private readonly IPAddress listenAddress;
        private readonly int listenPort;
        private readonly string socksHost;
        private readonly int socksPort;
        private TcpListener listener;
        private CancellationTokenSource cancellation;

        public HttpToSocksProxy(string listenHost, int listenPort, string socksHost, int socksPort)
        {
            IPAddress address;
            if (!IPAddress.TryParse(listenHost, out address) || !IPAddress.IsLoopback(address))
                throw new ArgumentException("HTTP proxy must bind to a loopback address.", "listenHost");
            if (listenPort < 1 || listenPort > 65535 || socksPort < 1 || socksPort > 65535)
                throw new ArgumentOutOfRangeException("port");
            this.listenAddress = address;
            this.listenPort = listenPort;
            this.socksHost = socksHost;
            this.socksPort = socksPort;
        }

        public void Start()
        {
            if (listener != null) return;
            cancellation = new CancellationTokenSource();
            listener = new TcpListener(listenAddress, listenPort);
            listener.Start();
            AcceptLoop(cancellation.Token);
        }

        public void Stop()
        {
            CancellationTokenSource c = cancellation;
            cancellation = null;
            if (c != null) { c.Cancel(); c.Dispose(); }
            TcpListener l = listener;
            listener = null;
            if (l != null) { try { l.Stop(); } catch { } }
        }

        public void Dispose() { Stop(); }

        private async void AcceptLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client = null;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    Task ignored = HandleClient(client, token);
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { if (token.IsCancellationRequested) break; }
                catch { if (client != null) client.Close(); }
            }
        }

        private async Task HandleClient(TcpClient client, CancellationToken token)
        {
            using (client)
            {
                client.NoDelay = true;
                NetworkStream clientStream = client.GetStream();
                TcpClient upstream = null;
                try
                {
                    byte[] headerBytes = await ReadHeader(clientStream, 32768, token).ConfigureAwait(false);
                    string headerText = Encoding.ASCII.GetString(headerBytes);
                    string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0) return;
                    string[] request = lines[0].Split(new char[] { ' ' }, 3);
                    if (request.Length != 3) { await WriteError(clientStream, 400, "Bad Request").ConfigureAwait(false); return; }

                    bool connect = string.Equals(request[0], "CONNECT", StringComparison.OrdinalIgnoreCase);
                    string host;
                    int port;
                    string forwardedHeader = headerText;
                    if (connect)
                    {
                        if (!ParseAuthority(request[1], 443, out host, out port)) { await WriteError(clientStream, 400, "Bad Request").ConfigureAwait(false); return; }
                    }
                    else
                    {
                        Uri uri;
                        if (!Uri.TryCreate(request[1], UriKind.Absolute, out uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                        { await WriteError(clientStream, 400, "Absolute HTTP URL required").ConfigureAwait(false); return; }
                        host = uri.Host;
                        port = uri.Port;
                        string path = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
                        StringBuilder rewritten = new StringBuilder();
                        rewritten.Append(request[0]).Append(' ').Append(path).Append(' ').Append(request[2]).Append("\r\n");
                        for (int i = 1; i < lines.Length; i++)
                        {
                            string line = lines[i];
                            if (line.Length == 0) continue;
                            if (line.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase)) continue;
                            rewritten.Append(line).Append("\r\n");
                        }
                        rewritten.Append("Connection: close\r\n\r\n");
                        forwardedHeader = rewritten.ToString();
                    }

                    upstream = new TcpClient();
                    await upstream.ConnectAsync(socksHost, socksPort).ConfigureAwait(false);
                    NetworkStream upstreamStream = upstream.GetStream();
                    await Socks5Connect(upstreamStream, host, port, token).ConfigureAwait(false);

                    if (connect)
                    {
                        byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                        await clientStream.WriteAsync(ok, 0, ok.Length, token).ConfigureAwait(false);
                    }
                    else
                    {
                        byte[] h = Encoding.ASCII.GetBytes(forwardedHeader);
                        await upstreamStream.WriteAsync(h, 0, h.Length, token).ConfigureAwait(false);
                    }
                    await RelayBothWays(clientStream, upstreamStream, token).ConfigureAwait(false);
                }
                catch
                {
                    try { await WriteError(clientStream, 502, "Bad Gateway").ConfigureAwait(false); } catch { }
                }
                finally { if (upstream != null) upstream.Close(); }
            }
        }

        private static async Task<byte[]> ReadHeader(Stream stream, int maxBytes, CancellationToken token)
        {
            MemoryStream ms = new MemoryStream();
            byte[] one = new byte[1];
            while (ms.Length < maxBytes)
            {
                int n = await stream.ReadAsync(one, 0, 1, token).ConfigureAwait(false);
                if (n == 0) throw new IOException("Client closed before HTTP headers were complete.");
                ms.WriteByte(one[0]);
                byte[] b = ms.GetBuffer();
                long len = ms.Length;
                if (len >= 4 && b[len - 4] == 13 && b[len - 3] == 10 && b[len - 2] == 13 && b[len - 1] == 10)
                    return ms.ToArray();
            }
            throw new IOException("HTTP headers exceed limit.");
        }

        private static bool ParseAuthority(string authority, int defaultPort, out string host, out int port)
        {
            host = null; port = defaultPort;
            if (string.IsNullOrWhiteSpace(authority)) return false;
            Uri uri;
            if (Uri.TryCreate("http://" + authority + "/", UriKind.Absolute, out uri))
            {
                host = uri.Host;
                port = uri.IsDefaultPort ? defaultPort : uri.Port;
                return !string.IsNullOrWhiteSpace(host) && port > 0 && port <= 65535;
            }
            return false;
        }

        private static async Task Socks5Connect(Stream stream, string host, int port, CancellationToken token)
        {
            byte[] greeting = new byte[] { 5, 1, 0 };
            await stream.WriteAsync(greeting, 0, greeting.Length, token).ConfigureAwait(false);
            byte[] choice = new byte[2];
            await ReadExact(stream, choice, token).ConfigureAwait(false);
            if (choice[0] != 5 || choice[1] != 0) throw new IOException("SOCKS5 proxy rejected no-authentication method.");

            IPAddress address;
            byte[] hostBytes = null;
            byte atyp;
            if (IPAddress.TryParse(host, out address))
            {
                hostBytes = address.GetAddressBytes();
                atyp = address.AddressFamily == AddressFamily.InterNetwork ? (byte)1 : (byte)4;
            }
            else
            {
                hostBytes = Encoding.ASCII.GetBytes(host);
                if (hostBytes.Length > 255) throw new IOException("Destination hostname is too long.");
                atyp = 3;
            }
            MemoryStream request = new MemoryStream();
            request.WriteByte(5); request.WriteByte(1); request.WriteByte(0); request.WriteByte(atyp);
            if (atyp == 3) request.WriteByte((byte)hostBytes.Length);
            request.Write(hostBytes, 0, hostBytes.Length);
            request.WriteByte((byte)(port >> 8)); request.WriteByte((byte)(port & 255));
            byte[] req = request.ToArray();
            await stream.WriteAsync(req, 0, req.Length, token).ConfigureAwait(false);

            byte[] response = new byte[4];
            await ReadExact(stream, response, token).ConfigureAwait(false);
            if (response[0] != 5 || response[1] != 0) throw new IOException("SOCKS5 connection failed, code " + response[1].ToString(CultureInfo.InvariantCulture) + ".");
            int addressLength = response[3] == 1 ? 4 : response[3] == 4 ? 16 : response[3] == 3 ? -1 : 0;
            if (addressLength == -1)
            {
                byte[] length = new byte[1]; await ReadExact(stream, length, token).ConfigureAwait(false); addressLength = length[0];
            }
            if (addressLength == 0) throw new IOException("Invalid SOCKS5 response.");
            byte[] remainder = new byte[addressLength + 2];
            await ReadExact(stream, remainder, token).ConfigureAwait(false);
        }

        private static async Task ReadExact(Stream stream, byte[] buffer, CancellationToken token)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer, offset, buffer.Length - offset, token).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException();
                offset += n;
            }
        }

        private static async Task RelayBothWays(Stream a, Stream b, CancellationToken token)
        {
            Task one = CopyUntilClosed(a, b, token);
            Task two = CopyUntilClosed(b, a, token);
            await Task.WhenAny(one, two).ConfigureAwait(false);
        }

        private static async Task CopyUntilClosed(Stream source, Stream destination, CancellationToken token)
        {
            byte[] buffer = new byte[8192];
            while (!token.IsCancellationRequested)
            {
                int n = await source.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false);
                if (n <= 0) break;
                await destination.WriteAsync(buffer, 0, n, token).ConfigureAwait(false);
            }
        }

        private static async Task WriteError(Stream stream, int code, string reason)
        {
            byte[] data = Encoding.ASCII.GetBytes("HTTP/1.1 " + code.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
            await stream.WriteAsync(data, 0, data.Length).ConfigureAwait(false);
        }
    }
}
