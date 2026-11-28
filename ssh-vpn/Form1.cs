using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Renci.SshNet;
using Renci.SshNet.Common;


namespace ssh_vpn
{
    public partial class Form1 : Form
    {
        private const int HttpPort = 9000;   // Windows system proxy points here (HTTP / CONNECT)
        private const int SocksPort = 9001;  // SSH.NET dynamic SOCKS5 listener (loopback only)
        private const string InternetSettingsPath = "Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings";
        private const string ProxyBackupKey = "ssh_vpn_proxybackup";

        public Form1()
        {
            InitializeComponent();
            notifyIcon1.Icon = this.Icon;
            SystemEvents.SessionEnding += new SessionEndingEventHandler(SystemEvents_SessionEnding);
            lblStatus.Click += new EventHandler(lblStatus_Click);
            BuildGeoControls();

            // If a previous run crashed while the proxy was set, put the user's old settings back.
            RecoverStaleProxyState();
        }

        private SshClient sshClient;
        private ForwardedPortDynamic portForwarded;
        private HttpToSocksProxy httpProxy;
        private bool proxyStateCaptured;
        private int previousProxyEnable;
        private string previousProxyServer;
        private string previousProxyOverride;
        private string previousAutoConfig;
        private bool connectionInProgress;
        private bool killSwitchEnabled = true;
        private bool blocked;
        private DateTime connectedAt;
        private Label lblIp;
        private PictureBox picFlag;
        private ToolTip geoTip;
        private int geoGeneration;


        private void ResetToIdle()
        {
            connectionInProgress = false;
            btnToggle.Text = "Connect";
            btnToggle.Enabled = true;
            Cursor.Current = Cursors.Default;
        }

        private static bool PortIsFree(int port)
        {
            try
            {
                TcpListener probe = new TcpListener(IPAddress.Loopback, port);
                probe.ExclusiveAddressUse = true;
                probe.Start();
                probe.Stop();
                return true;
            }
            catch (SocketException) { return false; }
        }

        void Connect()
        {
            if (connectionInProgress) return;
            connectionInProgress = true;
            btnToggle.Text = "Connecting...";

            string mode = registery_get_data("authmode");
            string keyPath = registery_get_data("keyfile").Trim().Trim(new char[] { '"' }).Trim();
            string rawPassword = registery_get_data("password");
            string password = Secrets.Unprotect(rawPassword);
            string username = registery_get_data("username").Trim();
            string ip = registery_get_data("ip").Trim();
            bool strict = registery_get_data("strict") != "0";
            bool showIp = registery_get_data("showip") == "1"; // opt-in: contacts third-party sites
            killSwitchEnabled = registery_get_data("killswitch") != "0";
            int port;

            if (!int.TryParse(registery_get_data("port"), out port) || port < 1 || port > 65535) port = 22;

            // Settings saved by older versions have no "authmode".
            if (mode == "") mode = keyPath != "" ? "key" : "password";

            bool useKey = (mode == "key" || mode == "both");
            bool usePassword = (mode == "password" || mode == "both");

            if (ip == "" || username == "" || (useKey && keyPath == "") || (usePassword && password == ""))
            {
                MessageBox.Show("Error : You should set SSH server settings (server, username and password and/or private key)...", "Error!", MessageBoxButtons.OK, MessageBoxIcon.Error);
                ResetToIdle();
                btnOpenSettings_Click(null, null);
                return;
            }

            // Re-save legacy plain-text passwords in protected form.
            if (rawPassword != "" && !Secrets.IsCurrent(rawPassword) && password != "")
                registry_set_data("password", Secrets.Protect(password));

            if (!PortIsFree(HttpPort) || !PortIsFree(SocksPort))
            {
                MessageBox.Show("Error : local port " + HttpPort + " or " + SocksPort + " is already in use by another program.\nClose it and try again.", "Port in use", MessageBoxButtons.OK, MessageBoxIcon.Error);
                ResetToIdle();
                return;
            }

            PrivateKeyFile keyFile = null;

            if (useKey)
            {
                if (!File.Exists(keyPath))
                {
                    MessageBox.Show("Error : private key file not found:\n" + keyPath, "Error!", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    ResetToIdle();
                    btnOpenSettings_Click(null, null);
                    return;
                }

                try
                {
                    keyFile = LoadPrivateKey(keyPath);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Error : could not load private key.\n" + ex.Message, "Key Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    ResetToIdle();
                    return;
                }

                if (keyFile == null) // user cancelled the passphrase prompt
                {
                    ResetToIdle();
                    return;
                }
            }

            // Order matters: the key is tried first, then the password.
            // With "Key + Password" this also works for servers that REQUIRE both
            // (sshd AuthenticationMethods publickey,password).
            List<AuthenticationMethod> methodList = new List<AuthenticationMethod>();

            if (useKey)
                methodList.Add(new PrivateKeyAuthenticationMethod(username, keyFile));

            if (usePassword)
            {
                methodList.Add(new PasswordAuthenticationMethod(username, password));

                // Many servers ask for the password through keyboard-interactive.
                KeyboardInteractiveAuthenticationMethod keyboard = new KeyboardInteractiveAuthenticationMethod(username);
                keyboard.AuthenticationPrompt += delegate(object sender, AuthenticationPromptEventArgs e)
                {
                    foreach (AuthenticationPrompt prompt in e.Prompts)
                    {
                        string req = prompt.Request ?? "";
                        if (req.IndexOf("password", StringComparison.OrdinalIgnoreCase) == -1) continue;
                        // Never answer "new password" / "retype" prompts with the saved password.
                        if (req.IndexOf("new", StringComparison.OrdinalIgnoreCase) != -1) continue;
                        if (req.IndexOf("retype", StringComparison.OrdinalIgnoreCase) != -1) continue;
                        if (req.IndexOf("confirm", StringComparison.OrdinalIgnoreCase) != -1) continue;
                        prompt.Response = password;
                    }
                };
                methodList.Add(keyboard);
            }

            AuthenticationMethod[] methods = methodList.ToArray();

            ThreadPool.QueueUserWorkItem(delegate
            {
                SshClient client = null;
                ForwardedPortDynamic forward = null;
                HttpToSocksProxy proxy = null;
                try
                {
                    ConnectionInfo connectionInfo = new ConnectionInfo(ip, port, username, methods);
                    connectionInfo.Timeout = TimeSpan.FromSeconds(20);
                    if (strict) ApplyStrictCrypto(connectionInfo);

                    client = new SshClient(connectionInfo);
                    client.KeepAliveInterval = TimeSpan.FromSeconds(30);
                    client.HostKeyReceived += SshClient_HostKeyReceived;
                    client.Connect();

                    forward = new ForwardedPortDynamic("127.0.0.1", (uint)SocksPort);
                    client.AddForwardedPort(forward);
                    forward.Start();
                    proxy = new HttpToSocksProxy("127.0.0.1", HttpPort, "127.0.0.1", SocksPort);
                    proxy.Start();

                    Invoke((MethodInvoker)delegate
                    {
                        sshClient = client;
                        portForwarded = forward;
                        httpProxy = proxy;
                        set_windows_proxy();
                        blocked = false;
                        lblStatus.Cursor = Cursors.Default;
                        connectedAt = DateTime.Now;
                        lblStatus.BackColor = Color.Green;
                        lblStatus.TextAlign = ContentAlignment.TopCenter;
                        lblStatus.Padding = new Padding(0, 10, 0, 0);
                        lblStatus.Text = "Connected      00:00:00";
                        btnToggle.Text = "Disconnect";
                        connectionInProgress = false;
                        notifyIcon1.Icon = this.Icon;
                        timer_check_status.Start();
                        if (showIp) StartGeoLookup();
                    });
                }
                catch (Exception ex)
                {
                    try { if (proxy != null) proxy.Stop(); } catch { }
                    try { if (httpProxy != null) { httpProxy.Stop(); httpProxy = null; } } catch { }
                    try { if (forward != null) { forward.Stop(); } } catch { }
                    try { if (client != null) { client.Disconnect(); client.Dispose(); } } catch { }

                    string message = "Connection failed. " + ex.Message;
                    if (strict && (ex.Message.IndexOf("algorithm", StringComparison.OrdinalIgnoreCase) >= 0
                                || ex.Message.IndexOf("key exchange", StringComparison.OrdinalIgnoreCase) >= 0))
                        message += "\n\nThe server may only offer old algorithms. You can turn off \"Strict crypto\" in Settings, but updating the server is safer.";

                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke((MethodInvoker)delegate
                            {
                                // Keep the proxy untouched if we are in a kill-switch "blocked" state.
                                if (!blocked) RestoreWindowsProxy();
                                sshClient = null;
                                portForwarded = null;
                                httpProxy = null;
                                ResetToIdle();
                                MessageBox.Show(message, "Connection Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            });
                    }
                    catch { }
                }
                finally
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke((MethodInvoker)delegate { btnToggle.Enabled = true; Cursor.Current = Cursors.Default; });
                    }
                    catch { }
                }
            });
        }

        // Removes legacy / weak algorithms so the connection can't be negotiated down.
        // Unknown names are ignored, so this is safe across SSH.NET versions.
        private static void ApplyStrictCrypto(ConnectionInfo info)
        {
            try
            {
                string[] kex = { "diffie-hellman-group1-sha1", "diffie-hellman-group14-sha1", "diffie-hellman-group-exchange-sha1" };
                foreach (string a in kex) info.KeyExchangeAlgorithms.Remove(a);

                string[] enc = { "3des-cbc", "blowfish-cbc", "cast128-cbc", "arcfour", "arcfour128", "arcfour256",
                                 "aes128-cbc", "aes192-cbc", "aes256-cbc",
                                 "twofish-cbc", "twofish128-cbc", "twofish192-cbc", "twofish256-cbc",
                                 "serpent128-cbc", "serpent192-cbc", "serpent256-cbc" };
                foreach (string a in enc) info.Encryptions.Remove(a);

                string[] mac = { "hmac-md5", "hmac-md5-96", "hmac-sha1-96", "hmac-ripemd160" };
                foreach (string a in mac) info.HmacAlgorithms.Remove(a);

                info.HostKeyAlgorithms.Remove("ssh-dss");

                // "ssh-rsa" signs with SHA-1. Drop it only when the SHA-2 variants are available,
                // so servers with an RSA host key keep working.
                if (info.HostKeyAlgorithms.ContainsKey("rsa-sha2-512") || info.HostKeyAlgorithms.ContainsKey("rsa-sha2-256"))
                    info.HostKeyAlgorithms.Remove("ssh-rsa");
            }
            catch { /* never block a connection because hardening failed */ }
        }

        // Loads the private key. If it is encrypted, asks for the passphrase (max 3 tries).
        // The passphrase is only kept in memory. Returns null if the user cancels.
        private PrivateKeyFile LoadPrivateKey(string path)
        {
            const string keyHint =
                "\n\nCheck that your private key uses a format supported by the bundled SSH.NET version.\n" +
                "For a new key, Ed25519 is generally a good choice: ssh-keygen -t ed25519";

            string passphrase = null;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    return passphrase == null ? new PrivateKeyFile(path) : new PrivateKeyFile(path, passphrase);
                }
                catch (SshPassPhraseNullOrEmptyException)
                {
                    // key is encrypted -> ask below
                }
                catch (Exception ex)
                {
                    bool unsupported = ex is NotImplementedException
                                    || ex.Message.IndexOf("not supported", StringComparison.OrdinalIgnoreCase) >= 0;

                    // Not a passphrase problem (unsupported key type/format, corrupt file...)
                    if (passphrase == null || unsupported)
                        throw new Exception(ex.Message + keyHint);

                    // otherwise: wrong passphrase -> ask again
                }

                passphrase = PassphraseForm.Ask(attempt == 0
                    ? "This private key is protected. Enter its passphrase:"
                    : "Wrong passphrase. Try again:");

                if (passphrase == null) return null;
            }

            throw new Exception("Wrong passphrase.");
        }

        // Trust-on-first-use host key check. The first time we see a server we ask the user to
        // confirm its fingerprint; afterwards a changed key is rejected (protects against MITM).
        private void SshClient_HostKeyReceived(object sender, HostKeyEventArgs e)
        {
            string fingerprint;
            using (SHA256 sha = SHA256.Create())
                fingerprint = "SHA256:" + Convert.ToBase64String(sha.ComputeHash(e.HostKey)).TrimEnd(new char[] { '=' });

            int hostPort;
            if (!int.TryParse(registery_get_data("port"), out hostPort) || hostPort < 1 || hostPort > 65535) hostPort = 22;
            string host = registery_get_data("ip") + ":" + hostPort;
            string saved = hostkey_get(host);

            // 1.2 pins "<key type> <fingerprint>". Entries from 1.1 hold only the fingerprint:
            // accept them when it matches and upgrade them.
            string pinned = e.HostKeyName + " " + fingerprint;

            if (saved == pinned)
            {
                e.CanTrust = true;
                return;
            }

            if (saved == fingerprint)
            {
                hostkey_save(host, pinned);
                e.CanTrust = true;
                return;
            }

            if (saved != null)
            {
                try
                {
                    Invoke((MethodInvoker)delegate
                    {
                        MessageBox.Show(
                        "WARNING: the server's host key has CHANGED!\n\n" +
                        "Someone may be intercepting your connection, or the server was reinstalled.\n\n" +
                        "Saved:  " + saved + "\nNow:     " + pinned + "\n\n" +
                        "Connection blocked. If you trust the change, use \"Forget saved server fingerprint\" in Settings.",
                        "Host key changed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    });
                }
                catch (Exception) { /* window is closing: the connection stays blocked anyway */ }
                e.CanTrust = false;
                return;
            }

            bool accept = false;
            try
            {
                Invoke((MethodInvoker)delegate
                {
                    accept = MessageBox.Show(
                    "First connection to this server.\n\n" +
                    "Key type: " + e.HostKeyName + "\nFingerprint: " + fingerprint + "\n\n" +
                    "Compare it with the server (ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub).\n" +
                    "Trust this server and continue?",
                    "Verify server", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
                });
            }
            catch (Exception) { accept = false; }

            if (accept) hostkey_save(host, pinned);
            e.CanTrust = accept;
        }

        private string hostkey_get(string host)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey("ssh_vpn_hostkeys"))
            {
                if (key == null) return null;
                return key.GetValue(host) as string;
            }
        }

        private void hostkey_save(string host, string fingerprint)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey("ssh_vpn_hostkeys"))
                key.SetValue(host, fingerprint);
        }

        void Disconnect()
        {
            Disconnect(true);
        }

        // restoreProxy = false is used by the kill switch: the tunnel is gone, but the Windows
        // proxy keeps pointing at a closed local port so proxy-aware apps cannot go out directly.
        void Disconnect(bool restoreProxy)
        {
            btnToggle.Text = "Disconnecting...";
            btnToggle.Enabled = false;
            timer_check_status.Stop();
            timer_check_status.Enabled = false;

            try { if (httpProxy != null) httpProxy.Stop(); } catch { }
            try { if (portForwarded != null && portForwarded.IsStarted) portForwarded.Stop(); } catch { }
            try { if (sshClient != null && sshClient.IsConnected) sshClient.Disconnect(); } catch { }
            try { if (sshClient != null) sshClient.Dispose(); } catch { }
            try { if (httpProxy != null) httpProxy.Dispose(); } catch { }
            try { if (portForwarded != null) portForwarded.Dispose(); } catch { }

            sshClient = null;
            portForwarded = null;
            httpProxy = null;
            seconds = 0;
            ClearGeo();

            if (restoreProxy)
            {
                RestoreWindowsProxy();
                blocked = false;
                lblStatus.Cursor = Cursors.Default;
                lblStatus.BackColor = Color.Red;
                lblStatus.Text = "Not Connected";
                notifyIcon1.Icon = this.Icon;
            }
            else
            {
                blocked = true;
                lblStatus.Cursor = Cursors.Hand;
                lblStatus.BackColor = Color.DarkOrange;
                lblStatus.Text = "Tunnel lost - BLOCKED";
            }
            ResetToIdle();
        }

        // Click on the orange status = give up the kill switch and restore normal internet.
        private void lblStatus_Click(object sender, EventArgs e)
        {
            if (!blocked || connectionInProgress) return;

            DialogResult r = MessageBox.Show(
                "Traffic from proxy-aware apps is currently blocked because the tunnel dropped.\n\n" +
                "Restore your normal (direct) internet settings now?\n" +
                "Your traffic will NOT be protected by the tunnel.",
                "Kill switch", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r != DialogResult.Yes) return;

            RestoreWindowsProxy();
            blocked = false;
            lblStatus.Cursor = Cursors.Default;
            lblStatus.BackColor = Color.Red;
            lblStatus.Text = "Not Connected";
            notifyIcon1.Icon = this.Icon;
        }

        private void btnToggle_Click(object sender, EventArgs e)
        {
            btnToggle.Enabled = false;
            Cursor.Current = Cursors.WaitCursor;

            if (sshClient != null && sshClient.IsConnected)
                Disconnect(true);
            else
                Connect();

            Cursor.Current = Cursors.Default;
        }


        private void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (connectionInProgress)
            {
                DialogResult connectingResult = MessageBox.Show("A connection attempt is in progress. Exit anyway?", "Exit Program?", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (connectingResult == DialogResult.No) { e.Cancel = true; return; }
                SystemEvents.SessionEnding -= SystemEvents_SessionEnding;
                return;
            }
            if (sshClient == null || !sshClient.IsConnected)
            {
                RestoreWindowsProxy();
                SystemEvents.SessionEnding -= SystemEvents_SessionEnding;
                return;
            }

            DialogResult result = MessageBox.Show("Do you really wish to exit? the connection will be stopped.", "Exit Program?", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (result == DialogResult.No)
                e.Cancel = true;
            else
                Disconnect(true);

            if (!e.Cancel) SystemEvents.SessionEnding -= SystemEvents_SessionEnding;
        }
        private void SystemEvents_SessionEnding(object sender, SessionEndingEventArgs e)
        {
            try { Disconnect(true); } catch { }
            Application.Exit();
        }

        private void btnOpenSettings_Click(object sender, EventArgs e)
        {
            SettingsForm settingsForm = new SettingsForm();
            settingsForm.ShowDialog();
        }

        int seconds = 0;
        private void timer_check_status_Tick(object sender, EventArgs e)
        {
            if (sshClient != null && !sshClient.IsConnected)
            {
                bool block = killSwitchEnabled;
                Disconnect(!block);

                notifyIcon1.BalloonTipTitle = "CSSH 1.2";
                notifyIcon1.BalloonTipText = block
                    ? "CSSH 1.2: tunnel lost. Proxy-aware apps are BLOCKED. Click Connect, or click the orange status to restore direct internet."
                    : "CSSH 1.2 disconnected";
                notifyIcon1.BalloonTipIcon = ToolTipIcon.Warning;
                notifyIcon1.Icon = SystemIcons.Warning;
                notifyIcon1.ShowBalloonTip(10);
            }
            else if (sshClient != null && sshClient.IsConnected)
            {
                seconds = Math.Max(0, (int)(DateTime.Now - connectedAt).TotalSeconds);
                int hours = seconds / 3600;
                int minutes = (seconds % 3600) / 60;
                int remainingSeconds = seconds % 60;
                lblStatus.Text = "Connected      " + hours.ToString("D2") + ":" + minutes.ToString("D2") + ":" + remainingSeconds.ToString("D2");

                if (killSwitchEnabled) EnforceProxy();
            }
        }

        // ---- IP + flag shown inside the green status box --------------------------------

        private void BuildGeoControls()
        {
            geoTip = new ToolTip();

            picFlag = new PictureBox();
            picFlag.Size = new Size(27, 18);
            picFlag.SizeMode = PictureBoxSizeMode.Zoom;
            picFlag.BackColor = Color.Transparent;
            picFlag.Visible = false;

            lblIp = new Label();
            lblIp.AutoSize = true;
            lblIp.BackColor = Color.Transparent;
            lblIp.ForeColor = Color.White;
            lblIp.Font = new Font("Segoe UI", 10F);
            lblIp.Visible = false;

            lblStatus.Controls.Add(picFlag);
            lblStatus.Controls.Add(lblIp);
        }

        private void LayoutGeo()
        {
            int gap = picFlag.Visible ? 6 : 0;
            int total = (picFlag.Visible ? picFlag.Width : 0) + gap + lblIp.Width;
            int x = Math.Max(4, (lblStatus.ClientSize.Width - total) / 2);
            const int y = 46;
            picFlag.Location = new Point(x, y);
            lblIp.Location = new Point(x + (picFlag.Visible ? picFlag.Width : 0) + gap, y + (picFlag.Height - lblIp.Height) / 2);
        }

        private void StartGeoLookup()
        {
            int generation = ++geoGeneration;
            ShowGeoText("Detecting location...", null, null);

            ThreadPool.QueueUserWorkItem(delegate
            {
                GeoInfo info = null;
                try { info = GeoLookup.Query(HttpPort); }
                catch { }

                try
                {
                    if (!IsDisposed && IsHandleCreated)
                        BeginInvoke((MethodInvoker)delegate
                        {
                            // Disconnected (or reconnected) while we were waiting: drop the result.
                            if (generation != geoGeneration)
                            {
                                if (info != null && info.Flag != null) info.Flag.Dispose();
                                return;
                            }

                            if (info == null)
                            {
                                ShowGeoText("IP unavailable", null, null);
                                return;
                            }

                            string place = info.City.Length > 0 && info.Country.Length > 0
                                ? info.City + ", " + info.Country
                                : (info.Country.Length > 0 ? info.Country : info.CountryCode);

                            // Without a flag image, show the country code next to the IP.
                            string text = info.Flag != null ? info.Ip : info.Ip + "  " + info.CountryCode;
                            ShowGeoText(text, info.Flag, place);
                        });
                }
                catch { if (info != null && info.Flag != null) info.Flag.Dispose(); }
            });
        }

        private void ShowGeoText(string text, Bitmap flag, string tooltip)
        {
            Image old = picFlag.Image;
            picFlag.Image = flag;
            if (old != null) old.Dispose();

            picFlag.Visible = flag != null;
            lblIp.Text = text;
            lblIp.Visible = true;
            LayoutGeo();

            geoTip.SetToolTip(lblIp, tooltip);
            geoTip.SetToolTip(picFlag, tooltip);
        }

        private void ClearGeo()
        {
            geoGeneration++; // invalidates any lookup still running
            Image old = picFlag.Image;
            picFlag.Image = null;
            if (old != null) old.Dispose();
            picFlag.Visible = false;
            lblIp.Visible = false;
            lblIp.Text = "";
            lblStatus.Padding = new Padding(0);
            lblStatus.TextAlign = ContentAlignment.MiddleCenter;
        }

        // ---- Windows proxy handling -------------------------------------------------------

        private void set_windows_proxy()
        {
            using (RegistryKey registry = Registry.CurrentUser.OpenSubKey(InternetSettingsPath, true))
            {
                if (registry == null) throw new InvalidOperationException("Windows Internet Settings registry key is unavailable.");
                if (!proxyStateCaptured)
                {
                    object enabled = registry.GetValue("ProxyEnable");
                    previousProxyEnable = enabled == null ? 0 : Convert.ToInt32(enabled);
                    previousProxyServer = registry.GetValue("ProxyServer") as string;
                    previousProxyOverride = registry.GetValue("ProxyOverride") as string;
                    previousAutoConfig = registry.GetValue("AutoConfigURL") as string;
                    // Persist BEFORE changing anything, so a crash can be repaired on the next start.
                    SaveProxyBackup();
                    proxyStateCaptured = true;
                }
                registry.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                registry.SetValue("ProxyServer", "127.0.0.1:" + HttpPort, RegistryValueKind.String);
                // Only local names bypass the proxy; a custom bypass list must not leak traffic.
                registry.SetValue("ProxyOverride", "<local>", RegistryValueKind.String);
                // A PAC script could override the manual proxy.
                registry.DeleteValue("AutoConfigURL", false);
            }
            NotifyProxyChanged();
        }

        // With the kill switch on, put our proxy back if another program (or a PAC script) changes it
        // while connected; otherwise traffic could silently bypass the tunnel.
        private void EnforceProxy()
        {
            try
            {
                bool intact;
                using (RegistryKey registry = Registry.CurrentUser.OpenSubKey(InternetSettingsPath))
                {
                    if (registry == null) return;
                    object enabled = registry.GetValue("ProxyEnable");
                    intact = enabled != null && Convert.ToInt32(enabled) == 1
                          && string.Equals(registry.GetValue("ProxyServer") as string, "127.0.0.1:" + HttpPort, StringComparison.Ordinal)
                          && registry.GetValue("AutoConfigURL") == null;
                }
                if (!intact) set_windows_proxy();
            }
            catch { }
        }

        private void RestoreWindowsProxy()
        {
            if (!proxyStateCaptured) return;
            try
            {
                using (RegistryKey registry = Registry.CurrentUser.OpenSubKey(InternetSettingsPath, true))
                {
                    if (registry == null) return;
                    ApplyProxyValues(registry, previousProxyEnable, previousProxyServer, previousProxyOverride, previousAutoConfig);
                }
                NotifyProxyChanged();
                try { Registry.CurrentUser.DeleteSubKey(ProxyBackupKey, false); } catch { }
                proxyStateCaptured = false;
            }
            catch { /* Never prevent SSH cleanup because Windows proxy restoration failed. The backup key stays for the next start. */ }
        }

        private static void ApplyProxyValues(RegistryKey registry, int enable, string server, string over, string autoConfig)
        {
            registry.SetValue("ProxyEnable", enable, RegistryValueKind.DWord);
            if (server == null) registry.DeleteValue("ProxyServer", false);
            else registry.SetValue("ProxyServer", server, RegistryValueKind.String);
            if (over == null) registry.DeleteValue("ProxyOverride", false);
            else registry.SetValue("ProxyOverride", over, RegistryValueKind.String);
            if (autoConfig == null) registry.DeleteValue("AutoConfigURL", false);
            else registry.SetValue("AutoConfigURL", autoConfig, RegistryValueKind.String);
        }

        private void SaveProxyBackup()
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(ProxyBackupKey))
            {
                k.SetValue("enable", previousProxyEnable, RegistryValueKind.DWord);
                SetOrDelete(k, "server", previousProxyServer);
                SetOrDelete(k, "override", previousProxyOverride);
                SetOrDelete(k, "autoconfig", previousAutoConfig);
            }
        }

        private static void SetOrDelete(RegistryKey k, string name, string value)
        {
            if (value == null) k.DeleteValue(name, false);
            else k.SetValue(name, value, RegistryValueKind.String);
        }

        // Called once at start-up: repairs the proxy settings if CSSH crashed / was killed while connected.
        private void RecoverStaleProxyState()
        {
            try
            {
                int enable;
                string server, over, autoConfig;
                using (RegistryKey b = Registry.CurrentUser.OpenSubKey(ProxyBackupKey))
                {
                    if (b == null) return;
                    object e = b.GetValue("enable");
                    enable = e == null ? 0 : Convert.ToInt32(e);
                    server = b.GetValue("server") as string;
                    over = b.GetValue("override") as string;
                    autoConfig = b.GetValue("autoconfig") as string;
                }

                using (RegistryKey registry = Registry.CurrentUser.OpenSubKey(InternetSettingsPath, true))
                {
                    // Only repair if the proxy is still the one CSSH set; never overwrite newer user changes.
                    string current = registry == null ? null : registry.GetValue("ProxyServer") as string;
                    if (registry != null && current == "127.0.0.1:" + HttpPort)
                    {
                        ApplyProxyValues(registry, enable, server, over, autoConfig);
                        NotifyProxyChanged();
                    }
                }
                Registry.CurrentUser.DeleteSubKey(ProxyBackupKey, false);
            }
            catch { }
        }

        private static void NotifyProxyChanged()
        {
            WinINetInterop.InternetSetOption(IntPtr.Zero, WinINetInterop.INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            WinINetInterop.InternetSetOption(IntPtr.Zero, WinINetInterop.INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        }

        // ---- Settings storage -------------------------------------------------------------

        private string registery_get_data(string name)
        {
            string keyName = "ssh_vpn";
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyName))
            {
                if (key == null)
                    return "";
                else
                {
                    object value = key.GetValue(name);
                    return value == null ? "" : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
                }
            }
        }

        private void registry_set_data(string name, string value)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey("ssh_vpn"))
                    key.SetValue(name, value, RegistryValueKind.String);
            }
            catch { }
        }

        private void btnGh_Click(object sender, EventArgs e)
        {
            Process.Start("https://github.com/hydra80a/CSSH");
        }
    }

    public static class WinINetInterop
    {
        public const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
        public const int INTERNET_OPTION_REFRESH = 37;

        [System.Runtime.InteropServices.DllImport("wininet.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        public static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int lpdwBufferLength);
    }
}
