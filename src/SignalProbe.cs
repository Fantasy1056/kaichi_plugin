using System;

namespace SnapHost
{
    /// <summary>
    /// Feeds the plug-in known signals (silence, DC offset, sine) and reports the output level.
    /// Explains where the "wall of noise" comes from: it is the input we hand the plug-in.
    /// </summary>
    internal static class SignalProbe
    {
        private static int Main(string[] args)
        {
            string plugin = args.Length > 0 ? args[0]
                : @"C:\Users\10998\Downloads\SNAP_Standalone\test\SNAP.vst3\Contents\x86_64-win\SNAP.vst3";
            if (!System.IO.File.Exists(plugin))
                plugin = @"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3";

            Vst3Host host = new Vst3Host();
            if (!host.Load(plugin, 512, 48000.0))
            {
                Console.WriteLine("load failed: " + host.LastError);
                return 2;
            }
            Console.WriteLine("plugin: " + host.PluginName + " " + host.Version);

            const int block = 256;
            float[][] input = new float[2][];
            float[][] output = new float[2][];
            for (int c = 0; c < 2; c++) { input[c] = new float[block]; output[c] = new float[block]; }

            Run(host, input, output, "silence (0.0)", block, 0);
            Run(host, input, output, "DC +0.015", block, 1);
            Run(host, input, output, "DC -0.0018", block, 2);
            Run(host, input, output, "sine 220Hz 0.25", block, 3);
            host.Dispose();
            return 0;
        }

        private static void Run(Vst3Host host, float[][] input, float[][] output, string label, int block, int mode)
        {
            // prime: two blocks so any internal smoothing settles
            int blocks = (int)(48000 / block);
            double phase = 0;
            double sumSq = 0, peak = 0;
            int counted = 0;
            for (int b = 0; b < blocks; b++)
            {
                for (int i = 0; i < block; i++)
                {
                    float v;
                    if (mode == 1) v = 0.015f;
                    else if (mode == 2) v = -0.0018f;
                    else if (mode == 3) { v = (float)(0.25 * Math.Sin(phase * 2 * Math.PI)); phase += 220.0 / 48000.0; }
                    else v = 0f;
                    input[0][i] = v;
                    input[1][i] = v;
                }
                host.Process(input, output, block);
                if (b > blocks / 2)
                {
                    for (int i = 0; i < block; i++)
                    {
                        double o = output[0][i];
                        sumSq += o * o;
                        if (Math.Abs(o) > peak) peak = Math.Abs(o);
                        counted++;
                    }
                }
            }
            double rms = counted > 0 ? Math.Sqrt(sumSq / counted) : 0;
            Console.WriteLine(string.Format("{0,-18} -> out rms={1:0.000000} ({2:0.0} dB)  peak={3:0.000000}",
                label, rms, 20 * Math.Log10(Math.Max(rms, 1e-9)), peak));
        }
    }
}
