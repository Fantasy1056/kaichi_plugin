using System;
using System.Diagnostics;
using System.Threading;

namespace SnapHost
{
    /// <summary>Standalone probe for WASAPI exclusive mode: start, measure, report.</summary>
    internal static class ExclusiveSelfTest
    {
        private static volatile bool running;
        private static long blocks;
        private static float peakIn;
        private static float peakOut;

        private static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine("=== WASAPI exclusive mode probe ===");

            AudioDeviceInfo[] renders = WasapiEngine.GetDevices(false);
            AudioDeviceInfo[] captures = WasapiEngine.GetDevices(true);
            Console.WriteLine("render devices: " + renders.Length);
            foreach (AudioDeviceInfo d in renders) Console.WriteLine("   [R] " + d.Name + "  " + d.Id);
            Console.WriteLine("capture devices: " + captures.Length);
            foreach (AudioDeviceInfo d in captures) Console.WriteLine("   [C] " + d.Name + "  " + d.Id);

            string render = WasapiEngine.GetDefaultDeviceId(false);
            string capture = WasapiEngine.GetDefaultDeviceId(true);
            Console.WriteLine("default render  = " + render);
            Console.WriteLine("default capture = " + capture);

            int[] blocksToTry = { 128, 256, 512 };
            int failures = 0;
            foreach (int block in blocksToTry)
            {
                failures += RunOne("exclusive 48000/" + block, capture, render, 48000, block, true);
            }
            RunOne("shared    48000/256", capture, render, 48000, 256, false);

            Console.WriteLine(failures == 0 ? "RESULT: exclusive mode works at every tested block size"
                                             : "RESULT: " + failures + " configuration(s) failed");
            return 0;
        }

        private static int RunOne(string label, string capture, string render, int rate, int block, bool exclusive)
        {
            Console.WriteLine();
            Console.WriteLine("--- " + label + " (exclusive=" + exclusive + ") ---");
            running = false; blocks = 0; peakIn = 0; peakOut = 0;

            WasapiEngine engine = new WasapiEngine();
            bool ok;
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                ok = engine.Start(capture, render, rate, block, OnProcess, exclusive);
            }
            catch (Exception ex)
            {
                Console.WriteLine("  Start threw: " + ex.Message);
                engine.Dispose();
                return 1;
            }
            sw.Stop();
            Console.WriteLine("  Start() -> " + ok + " in " + sw.ElapsedMilliseconds + " ms");
            Console.WriteLine("  SampleRate=" + engine.SampleRate + " BlockFrames=" + engine.BlockFrames);
            if (!ok || engine.SampleRate <= 0)
            {
                Console.WriteLine("  LastError: " + engine.LastError);
                Console.WriteLine("  RESULT " + label + " FAIL");
                engine.Dispose();
                return 1;
            }

            running = true;
            long startBlocks = blocks;
            Stopwatch run = Stopwatch.StartNew();
            Thread.Sleep(2500);
            running = false;
            run.Stop();
            double expected = 2.5 * (engine.SampleRate / (double)engine.BlockFrames);
            long got = blocks - startBlocks;
            engine.Stop();
            engine.Dispose();

            Console.WriteLine("  blocks=" + got + " expected~" + (long)expected
                              + " ratio=" + (got / expected).ToString("0.000"));
            Console.WriteLine("  peak in=" + peakIn.ToString("0.0000") + " out=" + peakOut.ToString("0.0000"));
            bool pass = got > expected * 0.9 && got < expected * 1.1;
            Console.WriteLine("  RESULT " + label + " " + (pass ? "PASS" : "FAIL"));
            return pass ? 0 : 1;
        }

        private static void OnProcess(float[][] input, float[][] output, int frames)
        {
            if (!running) { return; }
            float pi = 0, po = 0;
            for (int c = 0; c < output.Length; c++)
            {
                for (int i = 0; i < frames; i++)
                {
                    float v = input.Length > 0 ? input[Math.Min(c, input.Length - 1)][i] : 0f;
                    output[c][i] = v;
                    float a = Math.Abs(v);
                    if (a > pi) pi = a;
                    if (a > po) po = a;
                }
            }
            peakIn = pi; peakOut = po;
            Interlocked.Increment(ref blocks);
        }
    }
}
