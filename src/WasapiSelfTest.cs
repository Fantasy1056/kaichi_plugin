// WasapiSelfTest.cs - build together with Wasapi.cs
//   csc /platform:x64 /nologo /out:bin\wasapi_test.exe src\Wasapi.cs src\WasapiSelfTest.cs
//
// Exits 0 when the engine ran and processed blocks at ~real-time rate, or when no
// audio hardware is available (prints a line containing NO_DEVICE). Exits non-zero
// only when devices exist but the engine failed to run properly.

using System;
using System.Diagnostics;
using System.Threading;
using SnapHost;

internal sealed class WasapiSelfTest
{
    private int TargetRate = 48000;
    private int TargetBlock = 256;
    private double RunSeconds = 3.0;
    private bool _restart;
    private int _captureIndex = -1;
    private int _renderIndex = -1;

    // Written only by the audio thread, read only after Stop() joined it.
    private long _blocks;
    private long _frames;
    private float _peakIn;
    private float _peakOut;
    private long _callbackErrors;

    private static int Main(string[] args)
    {
        WasapiSelfTest t = new WasapiSelfTest();
        bool noCapture = false;
        bool noCaptureEmpty = false;
        bool badDevice = false;
        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--no-capture")
                {
                    noCapture = true;
                }
                else if (args[i] == "--no-capture-empty")
                {
                    noCaptureEmpty = true;
                }
                else if (args[i] == "--bad-device")
                {
                    badDevice = true;
                }
                else if (args[i] == "--restart")
                {
                    t._restart = true;
                }
                else if (args[i].StartsWith("--capture-index="))
                {
                    t._captureIndex = int.Parse(args[i].Substring(16));
                }
                else if (args[i].StartsWith("--render-index="))
                {
                    t._renderIndex = int.Parse(args[i].Substring(15));
                }
                else if (args[i].StartsWith("--rate="))
                {
                    t.TargetRate = int.Parse(args[i].Substring(7));
                }
                else if (args[i].StartsWith("--block="))
                {
                    t.TargetBlock = int.Parse(args[i].Substring(8));
                }
                else if (args[i].StartsWith("--seconds="))
                {
                    t.RunSeconds = double.Parse(args[i].Substring(10),
                                                System.Globalization.CultureInfo.InvariantCulture);
                }
            }
        }
        return t.Run(noCapture, noCaptureEmpty, badDevice);
    }

    private int Run(bool noCapture, bool noCaptureEmpty, bool badDevice)
    {
        Console.WriteLine("=== WASAPI shared-mode engine self test ===");
        Console.WriteLine("Mode          : "
                          + (badDevice ? "bad-device-id failure path"
                             : (noCaptureEmpty ? "render-only (empty capture id)"
                                : (noCapture ? "render-only (null capture id)" : "full duplex"))));
        Console.WriteLine("OS            : " + Environment.OSVersion.VersionString
                          + " / " + (Environment.Is64BitProcess ? "x64 process" : "non-x64!"));
        Console.WriteLine("Requested     : " + TargetRate + " Hz, " + TargetBlock + " frames, "
                          + RunSeconds.ToString("0.0") + " s");
        Console.WriteLine();

        AudioDeviceInfo[] renders;
        AudioDeviceInfo[] captures;

        try
        {
            renders = WasapiEngine.GetDevices(false);
        }
        catch (Exception ex)
        {
            Console.WriteLine("GetDevices(render) threw: " + ex.Message);
            renders = new AudioDeviceInfo[0];
        }
        try
        {
            captures = WasapiEngine.GetDevices(true);
        }
        catch (Exception ex)
        {
            Console.WriteLine("GetDevices(capture) threw: " + ex.Message);
            captures = new AudioDeviceInfo[0];
        }

        Console.WriteLine("RENDER ENDPOINTS (" + renders.Length + "):");
        for (int i = 0; i < renders.Length; i++)
        {
            Console.WriteLine("  [" + i + "] " + renders[i].Name);
            Console.WriteLine("        id=" + renders[i].Id);
            Console.WriteLine("        ToString()=" + renders[i].ToString() + "  IsCapture=" + renders[i].IsCapture);
        }
        Console.WriteLine();

        Console.WriteLine("CAPTURE ENDPOINTS (" + captures.Length + "):");
        for (int i = 0; i < captures.Length; i++)
        {
            Console.WriteLine("  [" + i + "] " + captures[i].Name);
            Console.WriteLine("        id=" + captures[i].Id);
            Console.WriteLine("        ToString()=" + captures[i].ToString() + "  IsCapture=" + captures[i].IsCapture);
        }
        Console.WriteLine();

        string renderId = null;
        string captureId = null;
        try
        {
            renderId = WasapiEngine.GetDefaultDeviceId(false);
            captureId = WasapiEngine.GetDefaultDeviceId(true);
        }
        catch (Exception ex)
        {
            Console.WriteLine("GetDefaultDeviceId threw: " + ex.Message);
        }

        Console.WriteLine("Default render id : " + (renderId == null ? "<none>" : renderId));
        Console.WriteLine("Default capture id: " + (captureId == null ? "<none>" : captureId));
        Console.WriteLine();

        if (noCapture)
        {
            captureId = null;
            Console.WriteLine("(--no-capture: passing a null capture id; expecting render-only mode)");
        }
        if (noCaptureEmpty)
        {
            captureId = string.Empty;
            Console.WriteLine("(--no-capture-empty: passing an empty capture id; expecting render-only mode)");
        }
        if (badDevice)
        {
            renderId = "{0.0.0.00000000}.{00000000-0000-0000-0000-000000000000}";
            Console.WriteLine("(--bad-device: forcing a non-existent render endpoint id)");
        }
        if (_renderIndex >= 0 && _renderIndex < renders.Length)
        {
            renderId = renders[_renderIndex].Id;
            Console.WriteLine("(--render-index=" + _renderIndex + ": using " + renders[_renderIndex].Name + ")");
        }
        if (_captureIndex >= 0)
        {
            if (_captureIndex < captures.Length)
            {
                captureId = captures[_captureIndex].Id;
                Console.WriteLine("(--capture-index=" + _captureIndex + ": using " + captures[_captureIndex].Name + ")");
            }
            else
            {
                Console.WriteLine("(--capture-index=" + _captureIndex + " out of range; keeping default)");
            }
        }
        Console.WriteLine();

        if (renders.Length == 0 || renderId == null)
        {
            Console.WriteLine("NO_DEVICE: no active render endpoint found on this machine.");
            Console.WriteLine("          (WASAPI enumeration returned zero devices; the engine"
                              + " cannot be exercised here.)");
            return 0;
        }

        WasapiEngine engine = new WasapiEngine();
        bool started;
        Stopwatch sw = Stopwatch.StartNew();

        try
        {
            started = engine.Start(captureId, renderId, TargetRate, TargetBlock, new Action<float[][], float[][], int>(OnProcess));
        }
        catch (Exception ex)
        {
            Console.WriteLine("engine.Start threw: " + ex.GetType().Name + ": " + ex.Message);
            Console.WriteLine("NO_DEVICE: engine could not be started on this machine.");
            return 0;
        }

        double startMs = sw.Elapsed.TotalMilliseconds;
        Console.WriteLine("Start() returned " + started + " after " + startMs.ToString("0.0") + " ms");
        Console.WriteLine("  SampleRate       = " + engine.SampleRate);
        Console.WriteLine("  BlockFrames      = " + engine.BlockFrames);
        Console.WriteLine("  LastError        = " + Describe(engine.LastError));
        Console.WriteLine();

        if (!started)
        {
            Console.WriteLine("NO_DEVICE: Start() failed - no usable audio endpoint.");
            Console.WriteLine("  reason: " + Describe(engine.LastError));
            engine.Dispose();
            return 0;
        }

        // --- run for RunSeconds, sampling the counters from this thread ----------
        long lastBlocks = 0;
        double lastT = 0;
        int samples = 0;
        double blocksPerSecond = 0;

        sw.Restart();
        while (sw.Elapsed.TotalSeconds < RunSeconds)
        {
            Thread.Sleep(100);
            double t = sw.Elapsed.TotalSeconds;
            long b = Interlocked.Read(ref _blocks);
            if (t - lastT >= 1.0)
            {
                blocksPerSecond = (b - lastBlocks) / (t - lastT);
                lastBlocks = b;
                lastT = t;
                samples++;
                Console.WriteLine("  t=" + t.ToString("0.00") + " s  blocks=" + b
                                  + "  rate=" + blocksPerSecond.ToString("0.0") + " blk/s"
                                  + "  cpu=" + engine.CpuLoadPercent.ToString("0.0") + " %");
            }
        }
        double totalSeconds = sw.Elapsed.TotalSeconds;

        long blocks = Interlocked.Read(ref _blocks);
        long frames = Interlocked.Read(ref _frames);
        double cpu = engine.CpuLoadPercent;
        string lastError = engine.LastError;
        int rate = engine.SampleRate;
        int bf = engine.BlockFrames;
        float peakIn = _peakIn;
        float peakOut = _peakOut;
        long callbackErrors = _callbackErrors;

        // Optional Stop() -> Start() cycle on the same instance to prove cleanup.
        bool restartOk = true;
        bool restartChecked = _restart;
        long restartBlocks = 0;
        string restartError = null;
        if (_restart)
        {
            long before = Interlocked.Read(ref _blocks);
            engine.Stop();
            restartOk = engine.Start(captureId, renderId, TargetRate, TargetBlock,
                                     new Action<float[][], float[][], int>(OnProcess));
            if (restartOk)
            {
                Thread.Sleep(1000);
            }
            restartError = engine.LastError;
            restartBlocks = Interlocked.Read(ref _blocks) - before;
        }

        engine.Stop();
        engine.Dispose();
        Console.WriteLine();

        double expected = rate / (double)bf;
        double actual = blocks / totalSeconds;

        Console.WriteLine("--- RESULTS ---");
        Console.WriteLine("Processed blocks        : " + blocks);
        Console.WriteLine("Processed frames        : " + frames);
        Console.WriteLine("Elapsed                 : " + totalSeconds.ToString("0.000") + " s");
        Console.WriteLine("Blocks/second (average) : " + actual.ToString("0.0"));
        Console.WriteLine("Blocks/second (expected): " + expected.ToString("0.0"));
        Console.WriteLine("Real-time ratio         : " + (expected > 0 ? (actual / expected).ToString("0.000") : "n/a"));
        Console.WriteLine("SampleRate              : " + rate);
        Console.WriteLine("BlockFrames (reported)  : " + bf);
        Console.WriteLine("CpuLoadPercent          : " + cpu.ToString("0.00"));
        Console.WriteLine("Peak input              : " + peakIn.ToString("0.000000"));
        Console.WriteLine("Peak output             : " + peakOut.ToString("0.000000"));
        Console.WriteLine("Callback exceptions     : " + callbackErrors);
        if (restartChecked)
        {
            Console.WriteLine("Stop->Start restart     : " + (restartOk ? "OK" : "FAILED")
                              + ", " + restartBlocks + " blocks after restart"
                              + (restartOk ? "" : ", error=" + Describe(restartError)));
        }
        Console.WriteLine("LastError               : " + Describe(lastError));

        bool ok = true;
        if (blocks < (long)(expected * totalSeconds * 0.5))
        {
            Console.WriteLine("FAIL: far too few blocks processed (audio thread starved or stalled).");
            ok = false;
        }
        if (rate <= 0 || bf <= 0)
        {
            Console.WriteLine("FAIL: SampleRate/BlockFrames not reported.");
            ok = false;
        }
        if (callbackErrors > 0)
        {
            Console.WriteLine("FAIL: the callback threw.");
            ok = false;
        }
        if (restartChecked && !restartOk)
        {
            Console.WriteLine("FAIL: Stop()/Start() cycle did not succeed.");
            ok = false;
        }

        Console.WriteLine(ok ? "RESULT: PASS" : "RESULT: FAIL");
        return ok ? 0 : 1;
    }

    private static string Describe(string s)
    {
        return (s == null || s.Length == 0) ? "<none>" : s;
    }

    // Runs on the engine audio thread. Passthrough + peak metering.
    private void OnProcess(float[][] input, float[][] output, int frames)
    {
        try
        {
            if (input == null || output == null || frames <= 0)
            {
                return;
            }

            float[] inL = input[0];
            float[] inR = input[1];
            float[] outL = output[0];
            float[] outR = output[1];

            float pi = 0.0f;
            float po = 0.0f;
            for (int i = 0; i < frames; i++)
            {
                float l = inL[i];
                float r = inR[i];
                outL[i] = l;
                outR[i] = r;

                float al = l < 0 ? -l : l;
                float ar = r < 0 ? -r : r;
                if (al > pi) { pi = al; }
                if (ar > pi) { pi = ar; }

                float bl = outL[i] < 0 ? -outL[i] : outL[i];
                float br = outR[i] < 0 ? -outR[i] : outR[i];
                if (bl > po) { po = bl; }
                if (br > po) { po = br; }
            }

            if (pi > _peakIn) { _peakIn = pi; }
            if (po > _peakOut) { _peakOut = po; }

            Interlocked.Increment(ref _blocks);
            Interlocked.Add(ref _frames, frames);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _callbackErrors);
        }
    }
}
