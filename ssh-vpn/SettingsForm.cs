using System;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ssh_vpn
{
    public partial class SettingsForm : Form
    {
        public SettingsForm()
        {
            InitializeComponent();
            UpdateAuthUi();
        }

        // Show the password box or the key-file picker depending on the chosen login method.
        private void auth_mode_changed(object sender, EventArgs e)
        {
            UpdateAuthUi();
        }

        private void UpdateAuthUi()
        {
            bool useKey = rb_key.Checked;

            label3.Text = useKey ? "Private key : " : "Password : ";
            txt_password.Visible = !useKey;
            txt_keyfile.Visible = useKey;
            btn_browse.Visible = useKey;
        }

        private void btn_browse_Click(object sender, EventArgs e)
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "Select your SSH private key";
                dialog.Filter = "Private key (*.pem;*.key;id_*)|*.pem;*.key;id_*|All files (*.*)|*.*";
                dialog.CheckFileExists = true;

                string sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
                if (Directory.Exists(sshDir))
                    dialog.InitialDirectory = sshDir;

                if (dialog.ShowDialog(this) == DialogResult.OK)
                    txt_keyfile.Text = dialog.FileName;
            }
        }

        private void btn_save_Click(object sender, EventArgs e)
        {
            if (txt_ip.Text.Trim() == "" || txt_username.Text.Trim() == "")
            {
                MessageBox.Show("Please enter the server IP and the username.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            bool useKey = rb_key.Checked;

            if (useKey && (txt_keyfile.Text.Trim() == "" || !File.Exists(txt_keyfile.Text)))
            {
                MessageBox.Show("Please select a valid private key file.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (!useKey && txt_password.Text == "")
            {
                MessageBox.Show("Please enter the password.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            string keyName = "ssh_vpn";
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(keyName))
            {
                key.SetValue("ip", txt_ip.Text.Trim());
                key.SetValue("port", Decimal.ToInt32(txt_port.Value), RegistryValueKind.DWord);
                key.SetValue("username", txt_username.Text.Trim());
                key.SetValue("authmode", useKey ? "key" : "password");

                // Only the credential of the selected method is kept.
                if (useKey)
                {
                    key.SetValue("keyfile", txt_keyfile.Text);
                    key.DeleteValue("password", false);
                }
                else
                {
                    key.SetValue("password", Secrets.Protect(txt_password.Text));
                    key.DeleteValue("keyfile", false);
                }

                MessageBox.Show("Successfully saved.", "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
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

                txt_username.Text = key.GetValue("username") as string;
                txt_keyfile.Text = key.GetValue("keyfile") as string;
                txt_password.Text = Secrets.Unprotect(key.GetValue("password") as string);

                string mode = key.GetValue("authmode") as string;
                if (string.IsNullOrEmpty(mode))
                    mode = string.IsNullOrEmpty(txt_keyfile.Text) ? "password" : "key";

                rb_key.Checked = (mode == "key");
                rb_password.Checked = (mode != "key");
                UpdateAuthUi();
            }
        }
    }
}
