using System;
using System.Drawing;
using System.Windows.Forms;

namespace ssh_vpn
{
    /// <summary>
    /// Small modal dialog that asks for the private-key passphrase.
    /// The passphrase is never written to disk or to the registry.
    /// </summary>
    internal static class PassphraseForm
    {
        // Returns null if the user cancelled.
        public static string Ask(string message)
        {
            using (Form form = new Form())
            using (Label label = new Label())
            using (TextBox box = new TextBox())
            using (Button ok = new Button())
            using (Button cancel = new Button())
            {
                form.Text = "Private key passphrase";
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.StartPosition = FormStartPosition.CenterScreen;
                form.MaximizeBox = false;
                form.MinimizeBox = false;
                form.ShowInTaskbar = false;
                form.TopMost = true;
                form.ClientSize = new Size(320, 105);

                label.Text = message;
                label.AutoSize = false;
                label.SetBounds(12, 10, 296, 30);

                box.UseSystemPasswordChar = true;
                box.SetBounds(12, 44, 296, 20);

                ok.Text = "OK";
                ok.DialogResult = DialogResult.OK;
                ok.SetBounds(152, 72, 75, 25);

                cancel.Text = "Cancel";
                cancel.DialogResult = DialogResult.Cancel;
                cancel.SetBounds(233, 72, 75, 25);

                form.Controls.AddRange(new Control[] { label, box, ok, cancel });
                form.AcceptButton = ok;
                form.CancelButton = cancel;

                string result = form.ShowDialog() == DialogResult.OK ? box.Text : null;
                box.Text = ""; // do not leave the passphrase in the control
                return result;
            }
        }
    }
}
