using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace SnapHost
{
    internal static class Program
    {
        [DllImport("user32")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try { SetProcessDPIAware(); } catch { }

            TaskbarShim();
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { LogCrash(e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { LogCrash(e.ExceptionObject as Exception); };

            try
            {
                Application.Run(new MainForm(args.Length > 0 ? args[0] : null));
                return 0;
            }
            catch (Exception ex)
            {
                LogCrash(ex);
                return 1;
            }
        }

        private static void TaskbarShim() { }

        public static void LogCrash(Exception ex)
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash.log");
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("---- " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine(ex == null ? "(null exception)" : ex.ToString());
                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }
}
