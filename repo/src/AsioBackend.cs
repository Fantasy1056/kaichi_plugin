#if HAVE_ASIO
using System;

namespace SnapHost
{
    /// <summary>ASIO backend: lowest latency path, bypasses the Windows audio engine.</summary>
    internal sealed class AsioBackend : IAudioEngine
    {
        private readonly string driverName;
        private AsioEngine engine;

        public AsioBackend(string driverName)
        {
            this.driverName = driverName ?? "";
        }

        public bool DriverAvailable
        {
            get
            {
                if (driverName.Length == 0) return false;
                try
                {
                    AsioDriverInfo[] drivers = AsioEngine.GetDrivers();
                    for (int i = 0; i < drivers.Length; i++)
                        if (string.Equals(drivers[i].Name, driverName, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch { }
                return false;
            }
        }

        public bool Start(int sampleRate, int blockFrames, Action<float[][], float[][], int> process)
        {
            engine = new AsioEngine();
            return engine.Start(driverName, sampleRate, blockFrames, process);
        }

        public void Stop()
        {
            if (engine == null) return;
            try { engine.Stop(); } catch { }
        }

        public void Dispose()
        {
            if (engine == null) return;
            try { engine.Dispose(); } catch { }
            engine = null;
        }

        public int SampleRate { get { return engine == null ? 0 : engine.SampleRate; } }
        public int BlockFrames { get { return engine == null ? 0 : engine.BlockFrames; } }
        public string LastError { get { return engine == null ? null : engine.LastError; } }
        public double CpuLoadPercent { get { return engine == null ? 0 : engine.CpuLoadPercent; } }
        public bool IsRunning { get { return engine != null && engine.IsRunning; } }

        public int LatencySamples
        {
            get
            {
                if (engine == null) return 0;
                return engine.InputLatencySamples + engine.OutputLatencySamples + engine.BlockFrames;
            }
        }

        public string Describe
        {
            get
            {
                string extra = "";
                if (engine != null && engine.SampleRate > 0)
                    extra = "  in " + engine.InputLatencySamples + " / out " + engine.OutputLatencySamples + " smp";
                return "ASIO " + driverName + extra;
            }
        }

        public bool HasSettingsPanel { get { return true; } }

        public bool OpenSettingsPanel()
        {
            if (engine != null && engine.IsRunning) return engine.OpenControlPanel();
            string error;
            return OpenControlPanel(driverName, out error);
        }

        /// <summary>Opens a driver's control panel without permanently starting streaming.</summary>
        public static bool OpenControlPanel(string driverName, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(driverName))
            {
                error = "未选择 ASIO 驱动";
                return false;
            }

            AsioEngine probe = null;
            try
            {
                probe = new AsioEngine();
                bool started = probe.Start(driverName, 48000, 0, delegate(float[][] i, float[][] o, int n) { });
                if (!started)
                {
                    error = probe.LastError ?? "ASIO 驱动无法初始化（可能被其他程序占用）";
                    return false;
                }
                bool ok = probe.OpenControlPanel();
                if (!ok) error = "驱动未提供控制面板";
                return ok;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (probe != null)
                {
                    try { probe.Stop(); } catch { }
                    try { probe.Dispose(); } catch { }
                }
            }
        }
    }
}
#endif
