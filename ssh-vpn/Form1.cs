using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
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
        public Form1()
        {
            InitializeComponent();
            SystemEvents.SessionEnding += new SessionEndingEventHandler(SystemEvents_SessionEnding);
        }

        SshClient sshClient = new SshClient("0.0.0.0", 22, "0000", "0000");
        ForwardedPortDynamic portForwarded = new ForwardedPortDynamic(9000);


        private void ResetToIdle()
        {
            btnToggle.Text = "Connect";
            btnToggle.Enabled = true;
        }

        void Connect()
        {
            btnToggle.Text = "Connecting...";

            string mode = registery_get_data("authmode");
            string keyPath = registery_get_data("keyfile");
            string password = Secrets.Unprotect(registery_get_data("password"));
            string username = registery_get_data("username");
            string ip = registery_get_data("ip");
            int port;

            if (!int.TryParse(registery_get_data("port"), out port)) port = 22;

            // Settings saved by older versions have no "authmode".
            if (mode == "") mode = keyPath != "" ? "key" : "password";

            bool useKey = (mode == "key");

            if (ip == "" || username == "" || (useKey && keyPath == "") || (!useKey && password == ""))
            {
                MessageBox.Show("Error : You should set SSH server settings (server, username and password or private key)...", "Error!", MessageBoxButtons.OK, MessageBoxIcon.Error);
                ResetToIdle();
                btnOpenSettings_Click(null, null);
                return;
            }

            AuthenticationMethod[] methods;

            if (useKey)
            {
                if (!File.Exists(keyPath))
                {
                    MessageBox.Show("Error : private key file not found:\n" + keyPath, "Error!", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    ResetToIdle();
                    btnOpenSettings_Click(null, null);
                    return;
                }

                PrivateKeyFile keyFile;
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

                methods = new AuthenticationMethod[] { new PrivateKeyAuthenticationMethod(username, keyFile) };
            }
            else
            {
                // Same behaviour as before: plain password, plus keyboard-interactive
                // because many servers ask for the password that way.
                KeyboardInteractiveAuthenticationMethod keyboard = new KeyboardInteractiveAuthenticationMethod(username);
                keyboard.AuthenticationPrompt += delegate(object sender, AuthenticationPromptEventArgs e)
                {
                    foreach (AuthenticationPrompt prompt in e.Prompts)
                    {
                        if (prompt.Request.IndexOf("password", StringComparison.OrdinalIgnoreCase) != -1)
                            prompt.Response = password;
                    }
                };

                methods = new AuthenticationMethod[] { new PasswordAuthenticationMethod(username, password), keyboard };
            }

            ThreadPool.QueueUserWorkItem(new WaitCallback((state) =>
            {
                ConnectionInfo connectionInfo = new ConnectionInfo(ip, port, username, methods);
                sshClient = new SshClient(connectionInfo);
                sshClient.HostKeyReceived += SshClient_HostKeyReceived;

                try
                {
                    sshClient.Connect();
                    sshClient.AddForwardedPort(portForwarded);
                    portForwarded.Start();

                    set_windows_proxy();

                    Invoke((MethodInvoker)delegate
                    {
                        lblStatus.BackColor = Color.Green;
                        lblStatus.Text = "Connected      00:00:00";
                        btnToggle.Text = "Disconnect";

                        timer_check_status.Enabled = true;
                        timer_check_status.Start();
                    });
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Error : " + ex.Message, "Connection Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    Invoke((MethodInvoker)delegate { btnToggle.Text = "Connect"; });
                }
                finally
                {
                    Invoke((MethodInvoker)delegate { btnToggle.Enabled = true; });
                }
            }));
        }

        // Loads the private key. If it is encrypted, asks for the passphrase (max 3 tries).
        // The passphrase is only kept in memory. Returns null if the user cancels.
        private PrivateKeyFile LoadPrivateKey(string path)
        {
            const string keyHint =
                "\n\nThis build supports ed25519 keys without a passphrase. Create one with:\n" +
                "ssh-keygen -t ed25519\n\n" +
                "(For passphrase-protected or RSA keys, update the SSH.NET NuGet package, see README.)";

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

            string host = registery_get_data("ip") + ":" + registery_get_data("port");
            string saved = hostkey_get(host);

            if (saved == fingerprint)
            {
                e.CanTrust = true;
                return;
            }

            if (saved != null)
            {
                Invoke((MethodInvoker)delegate
                {
                    MessageBox.Show(
                        "WARNING: the server's host key has CHANGED!\n\n" +
                        "Someone may be intercepting your connection, or the server was reinstalled.\n\n" +
                        "Saved:  " + saved + "\nNow:     " + fingerprint + "\n\n" +
                        "Connection blocked. If you trust the change, remove the saved key from the registry:\n" +
                        "HKEY_CURRENT_USER\\ssh_vpn_hostkeys",
                        "Host key changed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                });
                e.CanTrust = false;
                return;
            }

            bool accept = false;
            Invoke((MethodInvoker)delegate
            {
                accept = MessageBox.Show(
                    "First connection to this server.\n\n" +
                    "Key type: " + e.HostKeyName + "\nFingerprint: " + fingerprint + "\n\n" +
                    "Compare it with the server (ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub).\n" +
                    "Trust this server and continue?",
                    "Verify server", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
            });

            if (accept) hostkey_save(host, fingerprint);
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
            btnToggle.Text = "Disconnecting...";

            portForwarded.Stop();
            sshClient.Disconnect();
            unset_windows_proxy();

            btnToggle.Text = "Connect";
            lblStatus.BackColor = Color.Red;
            lblStatus.Text = "Not Connected";

            timer_check_status.Enabled = false;
            timer_check_status.Stop();
            seconds = 0;

            btnToggle.Enabled = true;
        }


        private void btnToggle_Click(object sender, EventArgs e)
        {
            btnToggle.Enabled = false;
            Cursor.Current = Cursors.WaitCursor;

            if (sshClient.IsConnected)
                Disconnect();

            else Connect();

            Cursor.Current = Cursors.Default;
        }


        private void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (!sshClient.IsConnected) return;

            DialogResult result = MessageBox.Show("Do you really wish to exit? the connection will be stopped.", "Exit Program?", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (result == DialogResult.No)
                e.Cancel = true;
            else
                Disconnect();

        }
        private void SystemEvents_SessionEnding(object sender, SessionEndingEventArgs e)
        {
            if (sshClient.IsConnected)
                btnToggle_Click(null, null);

            Application.Exit();
        }

        private void btnOpenSettings_Click(object sender, EventArgs e)
        {
            SettingsForm settingsForm = new SettingsForm();
            settingsForm.ShowDialog();
        }

        bool back_status = false;
        int seconds = 0;
        private void timer_check_status_Tick(object sender, EventArgs e)
        {
            if (!sshClient.IsConnected && sshClient.IsConnected != back_status)
            {
                Disconnect();

                notifyIcon1.Icon = SystemIcons.Warning;
                notifyIcon1.ShowBalloonTip(10);
            }
            else if (sshClient.IsConnected && sshClient.IsConnected != back_status)
            {
                seconds = 0;
                lblStatus.Text = "Connected      00:00:00";
            }
            else if (sshClient.IsConnected)
            { 
                seconds++;

                int hours = seconds / 3600;
                int minutes = (seconds % 3600) / 60;
                int remainingSeconds = seconds % 60;
                lblStatus.Text = "Connected      " + hours.ToString("D2") + ":" + minutes.ToString("D2") + ":" + remainingSeconds.ToString("D2");
            }

            back_status = sshClient.IsConnected;
        }

        private void set_windows_proxy()
        {
            RegistryKey registry = Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings", true);
            registry.SetValue("ProxyEnable", 1);
            registry.SetValue("ProxyServer", "socks5://127.0.0.1:9000");

            WinINetInterop.InternetSetOption(IntPtr.Zero, WinINetInterop.INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            WinINetInterop.InternetSetOption(IntPtr.Zero, WinINetInterop.INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        }

        private void unset_windows_proxy()
        {
            RegistryKey registry = Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings", true);
            registry.SetValue("ProxyEnable", 0);
            registry.SetValue("ProxyServer", "");
        }

        private string registery_get_data(string name)
        {
            string keyName = "ssh_vpn";
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyName))
            {
                if (key == null)
                    return "";
                else
                    return (key.GetValue(name) as string) ?? "";
            }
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
