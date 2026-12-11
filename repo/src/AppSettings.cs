using System;
using System.IO;
using System.Text;

namespace SnapHost
{
    /// <summary>Persisted host settings (plain key=value file in %APPDATA%).</summary>
    internal sealed class AppSettings
    {
        public string CaptureDeviceId = "";
        public string RenderDeviceId = "";
        public string AsioDriver = "";
        public int BlockFrames = 256;
        public int SampleRate = 48000;
        public int Mode = (int)AudioMode.Shared;
        public string PluginPath = "";
        /// <summary>UI language: "auto" (follow Windows), "zh" or "en".</summary>
        public string Language = "auto";
        /// <summary>Set while an audio engine is being started; if a run dies here the next
        /// launch falls back to the safe shared mode.</summary>
        public bool CrashGuard = false;

        private static string FilePath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SNAP Standalone");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "settings.ini");
            }
        }

        public static AppSettings Load()
        {
            AppSettings s = new AppSettings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    if (k == "capture") s.CaptureDeviceId = v;
                    else if (k == "render") s.RenderDeviceId = v;
                    else if (k == "asio") s.AsioDriver = v;
                    else if (k == "mode") { int n; if (int.TryParse(v, out n)) s.Mode = n; }
                    else if (k == "block") { int n; if (int.TryParse(v, out n)) s.BlockFrames = n; }
                    else if (k == "rate") { int n; if (int.TryParse(v, out n)) s.SampleRate = n; }
                    else if (k == "plugin") s.PluginPath = v;
                    else if (k == "lang") s.Language = v;
                    else if (k == "guard") s.CrashGuard = (v == "1");
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("capture=" + CaptureDeviceId);
                sb.AppendLine("render=" + RenderDeviceId);
                sb.AppendLine("asio=" + AsioDriver);
                sb.AppendLine("mode=" + Mode);
                sb.AppendLine("block=" + BlockFrames);
                sb.AppendLine("rate=" + SampleRate);
                sb.AppendLine("plugin=" + PluginPath);
                sb.AppendLine("lang=" + Language);
                sb.AppendLine("guard=" + (CrashGuard ? "1" : "0"));
                File.WriteAllText(FilePath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        public AppSettings Clone()
        {
            AppSettings s = new AppSettings();
            s.CaptureDeviceId = CaptureDeviceId;
            s.RenderDeviceId = RenderDeviceId;
            s.AsioDriver = AsioDriver;
            s.BlockFrames = BlockFrames;
            s.SampleRate = SampleRate;
            s.Mode = Mode;
            s.PluginPath = PluginPath;
            s.Language = Language;
            s.CrashGuard = CrashGuard;
            return s;
        }
    }

    internal static class AudioEngineFactory
    {
        public static IAudioEngine Create(AppSettings settings, out string error)
        {
            error = null;
            AudioMode mode = (AudioMode)settings.Mode;
            if (mode == AudioMode.Asio)
            {
#if HAVE_ASIO
                AsioBackend asio = new AsioBackend(settings.AsioDriver);
                if (!asio.DriverAvailable)
                {
                    error = "鎵句笉鍒?ASIO 椹卞姩: " + (settings.AsioDriver ?? "(鏈€夋嫨)");
                    return null;
                }
                return asio;
#else
                error = "姝ょ増鏈湭缂栬瘧 ASIO 鏀寔";
                return null;
#endif
            }
            return new WasapiBackend(settings.CaptureDeviceId, settings.RenderDeviceId, mode == AudioMode.Exclusive);
        }
    }
}
