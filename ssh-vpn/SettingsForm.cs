using System;
using System.Drawing;
using System.IO;
using System.Net;
using System.Windows.Forms;
using Microsoft.Win32;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace ssh_vpn
{
    public partial class SettingsForm : Form
    {
        private const int MaxKeyFileBytes = 256 * 1024;

        // Controls added in code (1.1+) so the designer file stays unchanged.
        private RadioButton rb_both;
        private Label label_pw;
        private CheckBox chk_kill;
        private CheckBox chk_strict;
        private CheckBox chk_geo;
        private Button btn_forget;
        private ToolTip tip;

        public SettingsForm()
        {
            InitializeComponent();
            BuildExtraControls();
            UpdateAuthUi();
        }

        private void BuildExtraControls()
        {
            rb_password.Text = "Password";
            rb_password.Location = new Point(85, 96);
            rb_key.Text = "Key";
            rb_key.Location = new Point(162, 96);

            rb_both = new RadioButton();
            rb_both.AutoSize = true;
            rb_both.Text = "Key + Password";
            rb_both.Location = new Point(212, 96);
            rb_both.UseVisualStyleBackColor = true;
            rb_both.CheckedChanged += new EventHandler(auth_mode_changed);

            label_pw = new Label();
            label_pw.AutoSize = true;
            label_pw.Text = "Password : ";
            label_pw.Location = new Point(12, 152);

            chk_kill = new CheckBox();
            chk_kill.AutoSize = true;
            chk_kill.Text = "Kill switch: block traffic if the tunnel drops";
            chk_kill.Checked = true;

            chk_strict = new CheckBox();
            chk_strict.AutoSize = true;
            chk_strict.Text = "Strict crypto (disable weak SSH algorithms)";
            chk_strict.Checked = true;

            chk_geo = new CheckBox();
            chk_geo.AutoSize = true;
            chk_geo.Text = "Show IP + flag when connected (online lookup)";
            chk_geo.Checked = false; // opt-in

            btn_forget = new Button();
            btn_forget.Text = "Forget saved server fingerprint";
            btn_forget.Size = new Size(296, 24);
            btn_forget.UseVisualStyleBackColor = true;
            btn_forget.Click += new EventHandler(btn_forget_Click);

            Controls.Add(rb_both);
            Controls.Add(label_pw);
            Controls.Add(chk_kill);
            Controls.Add(chk_strict);
            Controls.Add(chk_geo);
            Controls.Add(btn_forget);

            // The key path can now be typed, pasted or dropped (it used to be read-only,
            // so the only way to change it was the "..." button).
            txt_keyfile.ReadOnly = false;
            txt_keyfile.AllowDrop = true;
            txt_keyfile.DragEnter += new DragEventHandler(txt_keyfile_DragEnter);
            txt_keyfile.DragDrop += new DragEventHandler(txt_keyfile_DragDrop);
            txt_keyfile.TextChanged += new EventHandler(txt_keyfile_TextChanged);

            tip = new ToolTip();

            // "Key + Password" does not fit next to "Login with :" on the old width.
            btn_save.Width = 296;
        }

        private void txt_keyfile_DragEnter(object sender, DragEventArgs e)
        {
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private void txt_keyfile_DragDrop(object sender, DragEventArgs e)
        {
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Length > 0) txt_keyfile.Text = files[0];
        }

        private void txt_keyfile_TextChanged(object sender, EventArgs e)
        {
            tip.SetToolTip(txt_keyfile, txt_keyfile.Text);
        }

        // Show the password box and/or the key-file picker depending on the chosen login method.
        private void auth_mode_changed(object sender, EventArgs e)
        {
            UpdateAuthUi();
        }

        private void UpdateAuthUi()
        {
            bool both = rb_both.Checked;
            bool key = rb_key.Checked || both;

            int y = 123;
            if (key)
            {
                label3.Text = "Private key : ";
                label3.Top = y + 3;
                txt_keyfile.Visible = true; txt_keyfile.Top = y;
                btn_browse.Visible = true; btn_browse.Top = y - 1;
                y += 26;

                if (both)
                {
                    label_pw.Visible = true; label_pw.Top = y + 3;
                    txt_password.Visible = true; txt_password.Top = y;
                    y += 26;
                }
                else
                {
                    label_pw.Visible = false;
                    txt_password.Visible = false;
                }
            }
            else
            {
                label3.Text = "Password : ";
                label3.Top = y + 3;
                txt_password.Visible = true; txt_password.Top = y;
                txt_keyfile.Visible = false;
                btn_browse.Visible = false;
                label_pw.Visible = false;
                y += 26;
            }

            chk_kill.Location = new Point(12, y + 4);
            chk_strict.Location = new Point(12, y + 26);
            chk_geo.Location = new Point(12, y + 48);
            btn_forget.Location = new Point(12, y + 74);
            btn_save.Top = y + 106;
            ClientSize = new Size(320, btn_save.Bottom + 12);
        }

        private void btn_browse_Click(object sender, EventArgs e)
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "Select your SSH private key";
                dialog.Filter = "Private key (*.pem;*.key;id_*)|*.pem;*.key;id_*|All files (*.*)|*.*";
                dialog.CheckFileExists = true;

                // Start where the current key is; otherwise in ~/.ssh.
                string start = null;
                try
                {
                    string current = CleanPath(txt_keyfile.Text);
                    if (current.Length > 0) start = Path.GetDirectoryName(current);
                }
                catch (ArgumentException) { }

                if (string.IsNullOrEmpty(start) || !Directory.Exists(start))
                    start = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
                if (Directory.Exists(start))
                    dialog.InitialDirectory = start;

                if (dialog.ShowDialog(this) == DialogResult.OK)
                    txt_keyfile.Text = dialog.FileName;
            }
        }

        // Pasted paths often come with surrounding quotes ("C:\Users\me\id_ed25519").
        private static string CleanPath(string raw)
        {
            if (raw == null) return "";
            return raw.Trim().Trim(new char[] { '"' }).Trim();
        }

        // Reads a yes/no flag from the registry; tolerant of missing or corrupted values.
        private static bool FlagOn(object value, bool defaultValue)
        {
            if (value == null) return defaultValue;
            int n;
            return int.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), out n)
                ? n != 0
                : defaultValue;
        }

        private static bool IsValidHost(string host)
        {
            if (host.Length == 0 || host.Length > 253) return false;
            foreach (char c in host)
                if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;

            IPAddress address;
            if (IPAddress.TryParse(host, out address)) return true;
            return Uri.CheckHostName(host) == UriHostNameType.Dns;
        }

        private static bool IsValidUsername(string user)
        {
            if (user.Length == 0 || user.Length > 255) return false;
            foreach (char c in user)
                if (char.IsControl(c)) return false;
            return true;
        }

        // Returns null if the key file looks usable (an encrypted key is fine: the passphrase is
        // asked at connect time), otherwise a short reason.
        private static string CheckKeyFile(string path)
        {
            try
            {
                FileInfo info = new FileInfo(path);
                if (!info.Exists) return "The file does not exist.";
                if (info.Length == 0) return "The file is empty.";
                if (info.Length > MaxKeyFileBytes) return "The file is too large to be a private key.";

                using (new PrivateKeyFile(path)) { }
                return null;
            }
            catch (SshPassPhraseNullOrEmptyException)
            {
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        private void btn_forget_Click(object sender, EventArgs e)
        {
            string host = txt_ip.Text.Trim();
            if (host.Length == 0)
            {
                MessageBox.Show("Enter the server IP first.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            string id = host + ":" + Decimal.ToInt32(txt_port.Value);
            DialogResult r = MessageBox.Show(
                "Forget the saved fingerprint of " + id + "?\n\n" +
                "Only do this if you reinstalled the server. The next connection will ask you to verify the new fingerprint.",
                "Forget server fingerprint", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r != DialogResult.Yes) return;

            using (RegistryKey key = Registry.CurrentUser.OpenSubKey("ssh_vpn_hostkeys", true))
            {
                if (key == null || key.GetValue(id) == null)
                {
                    MessageBox.Show("No saved fingerprint for " + id + ".", "Info", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                key.DeleteValue(id, false);
            }
            MessageBox.Show("Fingerprint forgotten.", "Done", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void btn_save_Click(object sender, EventArgs e)
        {
            string ip = txt_ip.Text.Trim();
            string user = txt_username.Text.Trim();

            if (ip == "" || user == "")
            {
                MessageBox.Show("Please enter the server IP and the username.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (!IsValidHost(ip))
            {
                MessageBox.Show("The server address is not a valid IP address or host name.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (!IsValidUsername(user))
            {
                MessageBox.Show("The username contains invalid characters.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            bool both = rb_both.Checked;
            bool useKey = rb_key.Checked || both;
            bool usePassword = rb_password.Checked || both;

            string keyPath = "";
            if (useKey)
            {
                keyPath = CleanPath(txt_keyfile.Text);
                try { if (keyPath.Length > 0) keyPath = Path.GetFullPath(keyPath); }
                catch (Exception) { keyPath = ""; }

                if (keyPath.Length == 0 || !File.Exists(keyPath))
                {
                    MessageBox.Show("Please select a valid private key file.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                string problem = CheckKeyFile(keyPath);
                if (problem != null)
                {
                    DialogResult r = MessageBox.Show(
                        "This key file could not be read:\n" + problem + "\n\nSave it anyway?",
                        "Key problem", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                    if (r != DialogResult.Yes) return;
                }

                txt_keyfile.Text = keyPath; // show exactly what is saved
            }

            if (usePassword && txt_password.Text == "")
            {
                MessageBox.Show("Please enter the password.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            const string keyName = "ssh_vpn";
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(keyName))
            {
                key.SetValue("ip", ip);
                key.SetValue("port", Decimal.ToInt32(txt_port.Value), RegistryValueKind.DWord);
                key.SetValue("username", user);
                key.SetValue("authmode", both ? "both" : (useKey ? "key" : "password"));
                key.SetValue("killswitch", chk_kill.Checked ? 1 : 0, RegistryValueKind.DWord);
                key.SetValue("strict", chk_strict.Checked ? 1 : 0, RegistryValueKind.DWord);
                key.SetValue("showip", chk_geo.Checked ? 1 : 0, RegistryValueKind.DWord);

                // Only the credentials of the selected method(s) are kept.
                if (useKey) key.SetValue("keyfile", keyPath, RegistryValueKind.String);
                else key.DeleteValue("keyfile", false);

                if (usePassword) key.SetValue("password", Secrets.Protect(txt_password.Text), RegistryValueKind.String);
                else key.DeleteValue("password", false);
            }

            // Read it back so the message shows what Connect will really use.
            string saved = "";
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyName))
            {
                if (key != null) saved = key.GetValue("keyfile") as string ?? "";
            }

            if (useKey && !string.Equals(saved, keyPath, StringComparison.Ordinal))
            {
                MessageBox.Show("The key path could not be saved to the registry. Please try again.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            string text = "Successfully saved.";
            if (useKey)
            {
                FileInfo fi = new FileInfo(saved);
                if (fi.Exists)
                    text += "\n\nKey file:\n" + saved + "\n" + (fi.Length / 1024.0).ToString("0.0") + " KB, modified " + fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm");
                else
                    text += "\n\nKey file:\n" + saved;
            }
            MessageBox.Show(text, "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void SettingsForm_Load(object sender, EventArgs e)
        {
            string keyName = "ssh_vpn";
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyName))
            {
                if (key == null) return;
                int port = 22;

                txt_ip.Text = key.GetValue("ip") as string ?? string.Empty;

                object storedPort = key.GetValue("port");
                if (storedPort != null && int.TryParse(Convert.ToString(storedPort), out port)
                    && port >= txt_port.Minimum && port <= txt_port.Maximum)
                    txt_port.Value = port;

                txt_username.Text = key.GetValue("username") as string ?? string.Empty;
                txt_keyfile.Text = key.GetValue("keyfile") as string ?? string.Empty;
                txt_password.Text = Secrets.Unprotect(key.GetValue("password") as string);

                chk_kill.Checked = FlagOn(key.GetValue("killswitch"), true);
                chk_strict.Checked = FlagOn(key.GetValue("strict"), true);
                chk_geo.Checked = FlagOn(key.GetValue("showip"), false);

                string mode = key.GetValue("authmode") as string;
                if (string.IsNullOrEmpty(mode))
                    mode = string.IsNullOrEmpty(txt_keyfile.Text) ? "password" : "key";

                rb_both.Checked = (mode == "both");
                rb_key.Checked = (mode == "key");
                rb_password.Checked = (mode != "key" && mode != "both");
                UpdateAuthUi();
            }
        }
    }
}
