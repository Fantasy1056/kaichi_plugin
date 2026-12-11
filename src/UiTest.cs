using System;
using System.Windows.Forms;

namespace SnapHost
{
    /// <summary>Shows the audio settings dialog standalone (layout / language check).
    /// usage: UiTest.exe [mode 0|1|2] [lang auto|zh|en]</summary>
    internal static class UiTest
    {
        [System.Runtime.InteropServices.DllImport("user32")] private static extern bool SetProcessDPIAware();

        [STAThread]
        private static int Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            AppSettings s = new AppSettings();
            s.Mode = args.Length > 0 ? int.Parse(args[0]) : 0;
            if (args.Length > 1) s.Language = args[1];
            L.Init(s.Language);
            s.BlockFrames = 256;
            s.SampleRate = 48000;

            using (AudioSettingsForm f = new AudioSettingsForm(s))
            {
                f.StartPosition = FormStartPosition.CenterScreen;
                f.ShowDialog();
                Console.WriteLine("mode=" + f.Mode + " block=" + f.BlockFrames + " rate=" + f.SampleRate
                                  + " asio='" + f.AsioDriver + "' lang=" + (L.Chinese ? "zh" : "en"));
            }
            return 0;
        }
    }
}
