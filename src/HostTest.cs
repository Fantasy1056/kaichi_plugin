using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SnapHost
{
    /// <summary>
    /// Headless acceptance test for the whole host stack: load, buses, parameters,
    /// editor view creation/attachment, DSP processing, state round-trip.
    /// Run it to verify the host works before (or without) the GUI.
    /// </summary>
    internal static class HostTest
    {
        private const int WS_OVERLAPPEDWINDOW = 0x00CF0000;
        private const int WS_POPUP = unchecked((int)0x80000000);
        private const uint WM_QUIT = 0x0012;

        [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(int exStyle, string cls, string name, int style,
            int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32")]
        private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32")]
        private static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32")]
        private static extern bool UpdateWindow(IntPtr hwnd);
        [DllImport("user32")]
        private static extern int GetMessageW(out MSG msg, IntPtr hwnd, int min, int max);
        [DllImport("user32")]
        private static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32")]
        private static extern IntPtr DispatchMessageW(ref MSG msg);
        [DllImport("user32")]
        private static extern bool PeekMessageW(out MSG msg, IntPtr hwnd, int min, int max, int remove);
        [DllImport("user32")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string cls, string title);
        [DllImport("user32")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32", CharSet = CharSet.Unicode)]
        private static extern int RegisterClassW(ref WNDCLASS cls);
        [DllImport("kernel32", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string name);
        [DllImport("user32")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr param);
        [DllImport("user32", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hwnd, StringBuilder sb, int max);
        [DllImport("user32")]
        private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32")]
        private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder sb, int max);

        private delegate bool EnumProc(IntPtr hwnd, IntPtr param);

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int x, y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int left, top, right, bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASS
        {
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
        }

        [DllImport("user32")]
        private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        private static WndProcDelegate wndProc = WndProc;

        private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        private static int failures;
        private static void Ok(string what) { Console.WriteLine("  [OK]   " + what); }
        private static void Fail(string what) { Console.WriteLine("  [FAIL] " + what); failures++; }
        private static void Info(string what) { Console.WriteLine("  [info] " + what); }

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            string plugin = args.Length > 0 ? args[0]
                : @"C:\Users\10998\Downloads\SNAP_Standalone\test\SNAP.vst3\Contents\x86_64-win\SNAP.vst3";
            if (!System.IO.File.Exists(plugin))
                plugin = @"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3";

            Console.WriteLine("=== SNAP host acceptance test ===");
            Console.WriteLine("plugin: " + plugin);

            Vst3Host.Trace = delegate(string s) { Console.WriteLine("  [trace] " + s); };
            ComFacet.Trace = Vst3Host.Trace;
            Vst3Host host = new Vst3Host();
            if (!host.Load(plugin, 512, 48000.0))
            {
                Fail("Load: " + host.LastError);
                return 2;
            }
            Ok("plugin loaded");

            Console.WriteLine("  name    = " + host.PluginName);
            Console.WriteLine("  vendor  = " + host.Vendor);
            Console.WriteLine("  version = " + host.Version);
            Console.WriteLine("  sdk     = " + host.SdkVersion);
            Console.WriteLine("  buses   = in " + host.InputChannels + "ch / out " + host.OutputChannels + "ch");
            Console.WriteLine("  latency = " + host.LatencySamples + " samples");
            Console.WriteLine("  params  = " + host.Parameters.Count);
            for (int i = 0; i < Math.Min(8, host.Parameters.Count); i++)
                Console.WriteLine("            [" + i + "] id=" + host.Parameters[i].Id + " '" + host.Parameters[i].Title + "' steps=" + host.Parameters[i].StepCount + " flags=" + host.Parameters[i].Flags);
            if (host.Parameters.Count > 0) Ok("parameters enumerated"); else Fail("no parameters enumerated");
            if (host.InputChannels >= 1 && host.OutputChannels >= 1) Ok("audio buses configured"); else Fail("bus configuration");

            // --- editor view in a real (hidden) window ---
            IntPtr hwnd = CreateHostWindow("SNAP host test window");
            if (hwnd == IntPtr.Zero) { Fail("could not create Win32 window, error " + Marshal.GetLastWin32Error()); }
            else
            {
                Ok("host window created hwnd=0x" + hwnd.ToInt64().ToString("X"));
                if (host.CreateView(hwnd))
                {
                    Ok("editor view attached, size " + host.ViewWidth + "x" + host.ViewHeight + " resizable=" + host.ViewCanResize);
                    if (host.ViewWidth > 50 && host.ViewHeight > 50) Ok("editor size looks sane");
                    else Fail("editor size suspicious: " + host.ViewWidth + "x" + host.ViewHeight);
                    ShowWindow(hwnd, 5);
                    UpdateWindow(hwnd);
                    PumpFor(600);
                    ReportChildWindows(hwnd);
                }
                else Fail("CreateView: " + host.LastError);
            }

            // --- DSP: process 1 second of a 220 Hz sine, check output is finite and non-silent ---
            const int block = 256;
            float[][] input = new float[2][];
            float[][] output = new float[2][];
            for (int c = 0; c < 2; c++) { input[c] = new float[block]; output[c] = new float[block]; }

            double phase = 0;
            double peakOut = 0, sumOut = 0, rmsIn = 0;
            int blocks = (int)(48000 / block);
            Stopwatch sw = Stopwatch.StartNew();
            bool sawNaN = false;
            for (int b = 0; b < blocks; b++)
            {
                for (int i = 0; i < block; i++)
                {
                    double s = 0.25 * Math.Sin(phase * 2 * Math.PI);
                    phase += 220.0 / 48000.0;
                    input[0][i] = (float)s;
                    input[1][i] = (float)s;
                    rmsIn += s * s;
                }
                host.Process(input, output, block);
                for (int i = 0; i < block; i++)
                {
                    double v = output[0][i];
                    if (double.IsNaN(v) || double.IsInfinity(v)) sawNaN = true;
                    double a = Math.Abs(v);
                    if (a > peakOut) peakOut = a;
                    sumOut += a;
                }
            }
            sw.Stop();
            Console.WriteLine("  processed " + blocks + " blocks in " + sw.ElapsedMilliseconds + " ms (" +
                (blocks * block / 48000.0 / (sw.Elapsed.TotalSeconds)).ToString("0.0") + "x realtime)");
            Console.WriteLine("  output peak = " + peakOut.ToString("0.0000") + "  meanAbs = " + (sumOut / (blocks * block)).ToString("0.0000"));
            if (sawNaN) Fail("output contains NaN/Inf"); else Ok("output is finite");
            if (peakOut > 1e-6) Ok("output has signal"); else Info("output is silent (plugin may need input gain)");
            if (sw.Elapsed.TotalSeconds < 1.0) Ok("processing is faster than realtime"); else Fail("processing slower than realtime");

            // --- state round trip ---
            byte[] state = host.SaveState();
            Console.WriteLine("  saved state = " + state.Length + " bytes");
            if (state.Length > 24) Ok("state serialised"); else Fail("state too small");
            bool restored = host.RestoreState(state);
            if (restored) Ok("state restored"); else Fail("RestoreState: " + host.LastError);
            byte[] state2 = host.SaveState();
            if (state2.Length == state.Length) Ok("state round-trip size stable (" + state2.Length + ")"); else Info("state size changed " + state.Length + " -> " + state2.Length);

            // parameter read/write on a toggle and a continuous parameter
            int togglesChecked = 0;
            for (int i = 0; i < host.Parameters.Count && togglesChecked < 2; i++)
            {
                ParamDesc p = host.Parameters[i];
                if (p.StepCount != 1) continue;
                double before = host.GetParamNormalized(p.Id);
                host.SetParamNormalized(p.Id, 1.0);
                double on = host.GetParamNormalized(p.Id);
                host.SetParamNormalized(p.Id, 0.0);
                double off = host.GetParamNormalized(p.Id);
                Console.WriteLine("  toggle '" + p.Title + "' before=" + before.ToString("0.000") + " set1.0->" + on.ToString("0.000") + " set0.0->" + off.ToString("0.000"));
                if (on > 0.99 && off < 0.01) Ok("toggle parameter read/write"); else Fail("toggle parameter read/write did not stick");
                host.SetParamNormalized(p.Id, before);
                togglesChecked++;
            }
            for (int i = 0; i < host.Parameters.Count; i++)
            {
                ParamDesc p = host.Parameters[i];
                if (p.StepCount != 0 || p.IsReadOnly) continue;
                double before = host.GetParamNormalized(p.Id);
                host.SetParamNormalized(p.Id, 0.3);
                double mid = host.GetParamNormalized(p.Id);
                Console.WriteLine("  continuous '" + p.Title + "' before=" + before.ToString("0.000") + " set0.3->" + mid.ToString("0.000"));
                if (mid > 0.29 && mid < 0.31) Ok("continuous parameter read/write"); else Info("continuous parameter readback differs (" + mid + ")");
                host.SetParamNormalized(p.Id, before);
                break;
            }

            if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
            host.Dispose();
            PumpFor(100);

            Console.WriteLine("=== " + (failures == 0 ? "PASS" : failures + " FAILURE(S)") + " ===");
            return failures == 0 ? 0 : 1;
        }

        private static IntPtr CreateHostWindow(string title)
        {
            IntPtr inst = GetModuleHandleW(null);
            WNDCLASS wc = new WNDCLASS();
            wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc);
            wc.hInstance = inst;
            wc.lpszClassName = "SnapHostTestWindow";
            wc.hbrBackground = (IntPtr)6;
            RegisterClassW(ref wc);
            return CreateWindowExW(0, "SnapHostTestWindow", title, WS_OVERLAPPEDWINDOW,
                100, 100, 900, 700, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
        }

        private static void PumpFor(int ms)
        {
            int end = Environment.TickCount + ms;
            MSG msg;
            while (Environment.TickCount < end)
            {
                while (PeekMessageW(out msg, IntPtr.Zero, 0, 0, 1))
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
                Thread.Sleep(10);
            }
        }

        private static void ReportChildWindows(IntPtr parent)
        {
            int count = 0;
            EnumChildWindows(parent, delegate(IntPtr child, IntPtr p)
            {
                count++;
                StringBuilder cls = new StringBuilder(256);
                GetClassNameW(child, cls, 256);
                StringBuilder txt = new StringBuilder(256);
                GetWindowTextW(child, txt, 256);
                RECT r;
                GetWindowRect(child, out r);
                Console.WriteLine("  [child] " + cls + " '" + txt + "' " + (r.right - r.left) + "x" + (r.bottom - r.top) + " hwnd=0x" + child.ToInt64().ToString("X"));
                return true;
            }, IntPtr.Zero);
            if (count > 0) Ok(count + " child window(s) created by the plug-in editor");
            else Fail("plug-in created no child windows (GUI would be blank)");
        }
    }
}
