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
    ///
    /// 1.1+ hardening: exclusive port ownership, handshake timeout, connection cap,
    /// buffered header parsing, active connections are really closed on Stop().
    /// </summary>
    internal sealed class HttpToSocksProxy : IDisposable
    {
        private const int MaxHeaderBytes = 32768;
        private const int HandshakeTimeoutMs = 15000;
        private const int MaxActiveConnections = 256;
        private const int RelayBufferSize = 65536;

        private readonly IPAddress listenAddress;
        private readonly int listenPort;
        private readonly string socksHost;
        private readonly int socksPort;
        private TcpListener listener;
        private CancellationTokenSource cancellation;
        private int activeConnections;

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
            TcpListener l = new TcpListener(listenAddress, listenPort);
            // Do not let another process share this port (Windows SO_REUSEADDR behaviour).
            l.ExclusiveAddressUse = true;
            l.Start();
            listener = l;
            AcceptLoop(l, cancellation.Token);
        }

        public void Stop()
        {
            CancellationTokenSource c = cancellation;
            cancellation = null;
            TcpListener l = listener;
            listener = null;
            if (l != null) { try { l.Stop(); } catch { } }
            if (c != null)
            {
                // Cancelling fires the per-connection registrations, which close the sockets.
                try { c.Cancel(); } catch { }
                c.Dispose();
            }
        }

        public void Dispose() { Stop(); }

        private async void AcceptLoop(TcpListener l, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client = null;
                try
                {
                    client = await l.AcceptTcpClientAsync().ConfigureAwait(false);
                    if (Thread.VolatileRead(ref activeConnections) >= MaxActiveConnections)
                    {
                        client.Close();
                        continue;
                    }
                    Task ignored = HandleClient(client, token);
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException)
                {
                    if (token.IsCancellationRequested) break;
                    try { await Task.Delay(50).ConfigureAwait(false); } catch { }
                }
                catch
                {
                    if (client != null) { try { client.Close(); } catch { } }
                }
            }
        }

        private sealed class HeaderRead
        {
            public byte[] Header;
            public byte[] Leftover;
        }

        private async Task HandleClient(TcpClient client, CancellationToken token)
        {
            Interlocked.Increment(ref activeConnections);
            TcpClient upstream = null;
            Action closeAll = delegate
            {
                try { client.Close(); } catch { }
                TcpClient u = upstream;
                if (u != null) { try { u.Close(); } catch { } }
            };

            bool failed = false;
            try
            {
                using (token.Register(closeAll))
                {
                    client.NoDelay = true;
                    NetworkStream clientStream = client.GetStream();
                    NetworkStream upstreamStream;
                    bool connect;
                    string forwardedHeader = null;
                    byte[] leftover;

                    using (CancellationTokenSource handshake = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        handshake.CancelAfter(HandshakeTimeoutMs);
                        using (handshake.Token.Register(closeAll))
                        {
                            HeaderRead read = await ReadHeader(clientStream, MaxHeaderBytes).ConfigureAwait(false);
                            leftover = read.Leftover;
                            string headerText = Encoding.ASCII.GetString(read.Header);
                            string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                            string[] request = lines[0].Split(new char[] { ' ' }, 3);
                            if (request.Length != 3) throw new IOException("Bad request line.");

                            connect = string.Equals(request[0], "CONNECT", StringComparison.OrdinalIgnoreCase);
                            string host;
                            int port;

                            if (connect)
                            {
                                if (!ParseAuthority(request[1], 443, out host, out port)) throw new IOException("Bad CONNECT target.");
                            }
                            else
                            {
                                Uri uri;
                                if (!Uri.TryCreate(request[1], UriKind.Absolute, out uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                                    throw new IOException("Absolute HTTP URL required.");
                                host = CleanHost(uri.IdnHost);
                                port = uri.Port;
                                string path = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
                                StringBuilder rewritten = new StringBuilder();
                                rewritten.Append(request[0]).Append(' ').Append(path).Append(' ').Append(request[2]).Append("\r\n");
                                for (int i = 1; i < lines.Length; i++)
                                {
                                    string line = lines[i];
                                    if (line.Length == 0) continue;
                                    if (line.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase)) continue;
                                    if (line.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase)) continue;
                                    if (line.StartsWith("Keep-Alive:", StringComparison.OrdinalIgnoreCase)) continue;
                                    rewritten.Append(line).Append("\r\n");
                                }
                                rewritten.Append("Connection: close\r\n\r\n");
                                forwardedHeader = rewritten.ToString();
                            }

                            if (string.IsNullOrEmpty(host)) throw new IOException("Empty host.");

                            TcpClient up = new TcpClient();
                            upstream = up;
                            await up.ConnectAsync(socksHost, socksPort).ConfigureAwait(false);
                            up.NoDelay = true;
                            upstreamStream = up.GetStream();
                            await Socks5Connect(upstreamStream, host, port).ConfigureAwait(false);
                        }
                    }

                    if (connect)
                    {
                        byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                        await clientStream.WriteAsync(ok, 0, ok.Length).ConfigureAwait(false);
                    }
                    else
                    {
                        byte[] h = Encoding.ASCII.GetBytes(forwardedHeader);
                        await upstreamStream.WriteAsync(h, 0, h.Length).ConfigureAwait(false);
                    }

                    if (leftover != null && leftover.Length > 0)
                        await upstreamStream.WriteAsync(leftover, 0, leftover.Length).ConfigureAwait(false);

                    await RelayBothWays(clientStream, upstreamStream).ConfigureAwait(false);
                }
            }
            catch
            {
                failed = true;
            }

            if (failed && !token.IsCancellationRequested)
            {
                try { await WriteError(client, 502, "Bad Gateway").ConfigureAwait(false); } catch { }
            }

            closeAll();
            Interlocked.Decrement(ref activeConnections);
        }

        private static int IndexAfterHeaderEnd(byte[] b, int from, int length)
        {
            for (int i = Math.Max(3, from + 3); i < length; i++)
                if (b[i - 3] == 13 && b[i - 2] == 10 && b[i - 1] == 13 && b[i] == 10) return i + 1;
            return -1;
        }

        private static async Task<HeaderRead> ReadHeader(Stream stream, int maxBytes)
        {
            byte[] buf = new byte[maxBytes];
            int len = 0;
            while (len < maxBytes)
            {
                int n = await stream.ReadAsync(buf, len, maxBytes - len).ConfigureAwait(false);
                if (n <= 0) throw new IOException("Client closed before HTTP headers were complete.");
                int scanFrom = Math.Max(0, len - 3);
                len += n;
                int end = IndexAfterHeaderEnd(buf, scanFrom, len);
                if (end >= 0)
                {
                    HeaderRead result = new HeaderRead();
                    result.Header = new byte[end];
                    Buffer.BlockCopy(buf, 0, result.Header, 0, end);
                    result.Leftover = new byte[len - end];
                    Buffer.BlockCopy(buf, end, result.Leftover, 0, len - end);
                    return result;
                }
            }
            throw new IOException("HTTP headers exceed limit.");
        }

        private static string CleanHost(string host)
        {
            if (host == null) return null;
            if (host.Length > 2 && host[0] == '[' && host[host.Length - 1] == ']')
                host = host.Substring(1, host.Length - 2);
            return host;
        }

        private static bool ParseAuthority(string authority, int defaultPort, out string host, out int port)
        {
            host = null; port = defaultPort;
            if (string.IsNullOrWhiteSpace(authority)) return false;
            Uri uri;
            if (Uri.TryCreate("http://" + authority + "/", UriKind.Absolute, out uri))
            {
                host = CleanHost(uri.IdnHost);
                port = uri.IsDefaultPort ? defaultPort : uri.Port;
                return !string.IsNullOrWhiteSpace(host) && port > 0 && port <= 65535;
            }
            return false;
        }

        private static async Task Socks5Connect(Stream stream, string host, int port)
        {
            byte[] greeting = new byte[] { 5, 1, 0 };
            await stream.WriteAsync(greeting, 0, greeting.Length).ConfigureAwait(false);
            byte[] choice = new byte[2];
            await ReadExact(stream, choice).ConfigureAwait(false);
            if (choice[0] != 5 || choice[1] != 0) throw new IOException("SOCKS5 proxy rejected no-authentication method.");

            IPAddress address;
            byte[] hostBytes;
            byte atyp;
            if (IPAddress.TryParse(host, out address))
            {
                hostBytes = address.GetAddressBytes();
                atyp = address.AddressFamily == AddressFamily.InterNetwork ? (byte)1 : (byte)4;
            }
            else
            {
                hostBytes = Encoding.ASCII.GetBytes(host);
                if (hostBytes.Length == 0 || hostBytes.Length > 255) throw new IOException("Invalid destination hostname length.");
                atyp = 3;
            }
            MemoryStream request = new MemoryStream();
            request.WriteByte(5); request.WriteByte(1); request.WriteByte(0); request.WriteByte(atyp);
            if (atyp == 3) request.WriteByte((byte)hostBytes.Length);
            request.Write(hostBytes, 0, hostBytes.Length);
            request.WriteByte((byte)(port >> 8)); request.WriteByte((byte)(port & 255));
            byte[] req = request.ToArray();
            await stream.WriteAsync(req, 0, req.Length).ConfigureAwait(false);

            byte[] response = new byte[4];
            await ReadExact(stream, response).ConfigureAwait(false);
            if (response[0] != 5 || response[1] != 0) throw new IOException("SOCKS5 connection failed, code " + response[1].ToString(CultureInfo.InvariantCulture) + ".");
            int addressLength = response[3] == 1 ? 4 : response[3] == 4 ? 16 : response[3] == 3 ? -1 : 0;
            if (addressLength == -1)
            {
                byte[] length = new byte[1]; await ReadExact(stream, length).ConfigureAwait(false); addressLength = length[0];
            }
            if (addressLength == 0) throw new IOException("Invalid SOCKS5 response.");
            byte[] remainder = new byte[addressLength + 2];
            await ReadExact(stream, remainder).ConfigureAwait(false);
        }

        private static async Task ReadExact(Stream stream, byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer, offset, buffer.Length - offset).ConfigureAwait(false);
                if (n <= 0) throw new EndOfStreamException();
                offset += n;
            }
        }

        private static async Task RelayBothWays(Stream a, Stream b)
        {
            Task one = CopyUntilClosed(a, b);
            Task two = CopyUntilClosed(b, a);
            await Task.WhenAny(one, two).ConfigureAwait(false);
        }

        private static async Task CopyUntilClosed(Stream source, Stream destination)
        {
            byte[] buffer = new byte[RelayBufferSize];
            try
            {
                while (true)
                {
                    int n = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                    if (n <= 0) break;
                    await destination.WriteAsync(buffer, 0, n).ConfigureAwait(false);
                }
            }
            catch { /* the other side closed or the connection was cancelled */ }
        }

        private static async Task WriteError(TcpClient client, int code, string reason)
        {
            byte[] data = Encoding.ASCII.GetBytes("HTTP/1.1 " + code.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
            await client.GetStream().WriteAsync(data, 0, data.Length).ConfigureAwait(false);
        }
    }
}
