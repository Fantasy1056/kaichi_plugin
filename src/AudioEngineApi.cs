using System;
using System.Collections.Generic;

namespace SnapHost
{
    /// <summary>How the host talks to the audio hardware.</summary>
    internal enum AudioMode
    {
        Shared = 0,     // WASAPI shared: mixes with every other application, highest latency
        Exclusive = 1,  // WASAPI exclusive: direct device access, low latency
        Asio = 2        // ASIO: lowest latency, bypasses the Windows mixer entirely
    }

    /// <summary>Common surface used by the UI for every audio backend.</summary>
    internal interface IAudioEngine : IDisposable
    {
        bool Start(int sampleRate, int blockFrames, Action<float[][], float[][], int> process);
        void Stop();
        int SampleRate { get; }
        int BlockFrames { get; }
        string LastError { get; }
        double CpuLoadPercent { get; }
        bool IsRunning { get; }
        /// <summary>Estimated round-trip latency in samples (0 when unknown).</summary>
        int LatencySamples { get; }
        /// <summary>Short human readable description for the status bar.</summary>
        string Describe { get; }
        /// <summary>True when the backend has its own settings dialog (ASIO control panel).</summary>
        bool HasSettingsPanel { get; }
        bool OpenSettingsPanel();
    }

    /// <summary>WASAPI backend (shared or exclusive mode).</summary>
    internal sealed class WasapiBackend : IAudioEngine
    {
        private readonly string captureId;
        private readonly string renderId;
        private readonly bool exclusive;
        private WasapiEngine engine;

        public WasapiBackend(string captureDeviceId, string renderDeviceId, bool exclusiveMode)
        {
            captureId = captureDeviceId ?? "";
            renderId = renderDeviceId ?? "";
            exclusive = exclusiveMode;
        }

        public bool Start(int sampleRate, int blockFrames, Action<float[][], float[][], int> process)
        {
            engine = new WasapiEngine();
            bool ok = engine.Start(captureId, renderId, sampleRate, blockFrames, process, exclusive);
            return ok;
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
        public bool IsRunning { get { return engine != null && engine.SampleRate > 0 && engine.BlockFrames > 0; } }

        public int LatencySamples
        {
            get
            {
                if (engine == null || engine.SampleRate <= 0 || engine.BlockFrames <= 0) return 0;
                // Shared mode also waits for the system mixer period (10 ms);
                // the engine buffers ~4 processing blocks. Exclusive runs one block deep.
                double samples = exclusive
                    ? engine.BlockFrames
                    : engine.BlockFrames * 4.0 + engine.SampleRate * 0.010;
                return (int)Math.Round(samples);
            }
        }

        public string Describe
        {
            get { return exclusive ? "WASAPI exclusive" : "WASAPI shared"; }
        }

        public bool HasSettingsPanel { get { return false; } }
        public bool OpenSettingsPanel() { return false; }
    }
}
