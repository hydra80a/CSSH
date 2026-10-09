using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

namespace ssh_vpn
{
    static class Program
    {
        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            // Renci.SshNet.dll is embedded inside this exe. This handler must be registered
            // before any SSH.NET type is touched, so the real work happens in Run().
            AppDomain.CurrentDomain.AssemblyResolve += LoadEmbeddedAssembly;

            // Show startup/runtime errors instead of silently closing, and keep a log file.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e) { ReportFatal(e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { ReportFatal(e.ExceptionObject as Exception); };

            try
            {
                Run();
            }
            catch (Exception ex)
            {
                ReportFatal(ex);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Run()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new Form1());
        }

        static Assembly LoadEmbeddedAssembly(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            Assembly self = Assembly.GetExecutingAssembly();

            foreach (string resource in self.GetManifestResourceNames())
            {
                if (!resource.EndsWith(name, StringComparison.OrdinalIgnoreCase)) continue;

                using (Stream stream = self.GetManifestResourceStream(resource))
                {
                    if (stream == null) return null;
                    byte[] data = new byte[stream.Length];
                    int read = 0;
                    while (read < data.Length)
                    {
                        int n = stream.Read(data, read, data.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    return Assembly.Load(data);
                }
            }

            return null;
        }

        static void ReportFatal(Exception ex)
        {
            string text = ex == null ? "Unknown error" : ex.ToString();
            string log = Path.Combine(Path.GetTempPath(), "ssh-vpn-error.log");

            try { File.AppendAllText(log, DateTime.Now.ToString("s") + "\r\n" + text + "\r\n\r\n"); } catch { }

            try
            {
                MessageBox.Show("ssh-vpn crashed:\n\n" + text + "\n\n(also saved to " + log + ")",
                    "ssh-vpn error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }
    }
}
