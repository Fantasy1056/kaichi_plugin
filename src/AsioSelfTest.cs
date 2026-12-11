// ============================================================================
// AsioSelfTest.cs -- verification harness for Asio.cs
//
//   csc /platform:x64 /nologo /optimize+ /out:bin\asio_test.exe src\Asio.cs src\AsioSelfTest.cs
//
// Parent mode (no arguments):
//   * prints every ASIO driver found in HKLM\SOFTWARE\ASIO
//   * runs each driver in its own child process (--only="<name>") so a crashing
//     or hanging driver cannot take the whole report down
//   * prints a "RESULT <driver> PASS|FAIL|BUSY <reason>" line per driver
//
// Child mode (--only="<name>"):
//   * starts the driver for ~2 s at 48000 Hz / 256 frames, passthrough
//   * prints instantiation strategy, channels, buffer size, rate, latencies,
//     callback count, callbacks/second, peak in/out, CPU load, LastError
//
// Exit codes: 0 = harness completed (results are on stdout)
//             2 = harness exception, 9 = watchdog fired
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;
using SnapHost;

internal static class AsioSelfTest
{
    private static readonly StringBuilder ChildOutput = new StringBuilder();
    private static readonly object ChildLock = new object();

    private static int Main(string[] args)
    {
        try
        {
            string only = null;
            string probe = null;
            int slot = -1;
            string mode = "name";
            bool sta = false;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i].StartsWith("--only=", StringComparison.Ordinal))
                    {
                        only = args[i].Substring(7).Trim('"');
                    }
                    else if (args[i].StartsWith("--probe=", StringComparison.Ordinal))
                    {
                        probe = args[i].Substring(8).Trim('"');
                    }
                    else if (args[i].StartsWith("--slot=", StringComparison.Ordinal))
                    {
                        slot = int.Parse(args[i].Substring(7));
                    }
                    else if (args[i].StartsWith("--mode=", StringComparison.Ordinal))
                    {
                        mode = args[i].Substring(7);
                    }
                    else if (args[i] == "--sta")
                    {
                        sta = true;
                    }
                    else if (args[i] == "--riid=clsid")
                    {
                        Probe.IidClsid = true;
                    }
                }
            }
            if (probe != null && probe.Length > 0)
            {
                return Probe.Run(probe, slot, mode, sta);
            }
            if (only != null && only.Length > 0)
            {
                int rc = RunOne(only);
                HardExit(rc);
                return rc;
            }
            return RunAll();
        }
        catch (Exception ex)
        {
            Console.WriteLine("HARNESS-EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
            Console.WriteLine(ex.StackTrace);
            return 2;
        }
    }

    // ======================================================================
    // raw probe: find out what the object we get from COM really is
    // ======================================================================
    private static class Probe
    {
        [System.Runtime.InteropServices.DllImport("ole32.dll", ExactSpelling = true)]
        public static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [System.Runtime.InteropServices.DllImport("ole32.dll", ExactSpelling = true)]
        public static extern int CoGetClassObject([System.Runtime.InteropServices.In] ref Guid rclsid,
            uint dwClsContext, IntPtr pvReserved, [System.Runtime.InteropServices.In] ref Guid riid,
            out IntPtr ppv);

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.StdCall)]
        public delegate int CreateInstanceFn(IntPtr self, IntPtr pUnkOuter, ref Guid riid, out IntPtr ppv);

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.StdCall)]
        public delegate int FnSelf(IntPtr self);

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.StdCall)]
        public delegate int FnSelfBuf(IntPtr self, IntPtr buffer);

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.StdCall)]
        public delegate int FnSelfDblOut(IntPtr self, out double value);

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.StdCall)]
        public delegate int FnQI(IntPtr self, ref Guid riid, out IntPtr ppv);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        public static extern IntPtr LoadLibraryW(string path);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        public static extern bool GetModuleHandleExW(uint flags, IntPtr address, out IntPtr module);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        public static extern int GetModuleFileNameW(IntPtr module, System.Text.StringBuilder name, int size);

        public static string ModuleOf(IntPtr address)
        {
            IntPtr h;
            if (!GetModuleHandleExW(4u, address, out h))
            {
                return "<none>";
            }
            System.Text.StringBuilder sb = new System.Text.StringBuilder(300);
            int n = GetModuleFileNameW(h, sb, 300);
            return h.ToInt64().ToString("X") + " " + sb.ToString();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern IntPtr GetDesktopWindow();

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.StdCall)]
        public delegate int FnTwoOut(IntPtr self, out int a, out int b);

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.StdCall)]
        public delegate int FnFourOut(IntPtr self, out int a, out int b, out int c, out int d);

        public static IntPtr Vt(IntPtr obj, int slot)
        {
            IntPtr vt = System.Runtime.InteropServices.Marshal.ReadIntPtr(obj);
            return System.Runtime.InteropServices.Marshal.ReadIntPtr(vt, slot * IntPtr.Size);
        }

        public static bool IidClsid = false;

        public static int Run(string driverName, int slot, string mode, bool sta)
        {
            if (!sta)
            {
                return RunBody(driverName, slot, mode, false);
            }
            int result = 2;
            Thread t = new Thread(delegate()
            {
                result = RunBody(driverName, slot, mode, true);
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            t.Join(20000);
            return result;
        }

        public static int RunBody(string driverName, int slot, string mode, bool sta)
        {
            AsioDriverInfo[] all = AsioEngine.GetDrivers();
            AsioDriverInfo d = null;
            for (int i = 0; i < all.Length; i++)
            {
                if (string.Equals(all[i].Name, driverName, StringComparison.OrdinalIgnoreCase))
                {
                    d = all[i];
                }
            }
            if (d == null)
            {
                Console.WriteLine("probe: driver '" + driverName + "' not found");
                return 2;
            }

            Console.WriteLine("PROBE driver='" + d.Name + "' clsid=" + d.Clsid + " slot=" + slot + " mode=" + mode + " sta=" + sta);
            Console.Out.Flush();

            int hr = CoInitializeEx(IntPtr.Zero, sta ? 2u : 0u);
            Console.WriteLine("  CoInitializeEx -> 0x" + hr.ToString("X8"));
            Console.Out.Flush();

            Guid clsid = new Guid(d.Clsid);
            Guid iidCf = new Guid("00000001-0000-0000-C000-000000000046");
            IntPtr cf;
            hr = CoGetClassObject(ref clsid, 1, IntPtr.Zero, ref iidCf, out cf);
            Console.WriteLine("  CoGetClassObject -> 0x" + hr.ToString("X8") + " cf=0x" + cf.ToInt64().ToString("X"));
            Console.Out.Flush();
            if (hr != 0 || cf == IntPtr.Zero)
            {
                return 2;
            }

            CreateInstanceFn create = (CreateInstanceFn)System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer(
                Vt(cf, 3), typeof(CreateInstanceFn));

            Guid iidUnknown = new Guid("00000000-0000-0000-C000-000000000046");
            Guid riidCreate = IidClsid ? clsid : iidUnknown;
            IntPtr obj = IntPtr.Zero;
            hr = create(cf, IntPtr.Zero, ref riidCreate, out obj);
            Console.WriteLine("  CreateInstance(" + (IidClsid ? "CLSID" : "IID_IUnknown") + ") -> 0x" +
                              hr.ToString("X8") + " obj=0x" + obj.ToInt64().ToString("X"));
            Console.Out.Flush();
            if (obj == IntPtr.Zero)
            {
                return 2;
            }

            Console.WriteLine("  vtable[0..23]:");
            for (int k = 0; k < 24; k++)
            {
                IntPtr e = Vt(obj, k);
                Console.WriteLine("    [" + k + "] 0x" + e.ToInt64().ToString("X") + "  " + ModuleOf(e));
            }
            Console.Out.Flush();

            if (slot < 0)
            {
                return 0;
            }

            IntPtr fn = Vt(obj, slot);
            Console.WriteLine("  CALL slot " + slot + " at 0x" + fn.ToInt64().ToString("X") + " mode=" + mode);
            Console.Out.Flush();

            if (mode == "twoout")
            {
                FnTwoOut f2 = (FnTwoOut)System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer(fn, typeof(FnTwoOut));
                int a;
                int b;
                int r = f2(obj, out a, out b);
                Console.WriteLine("  -> ret=" + r + " a=" + a + " b=" + b);
            }
            else if (mode == "fourout")
            {
                FnFourOut f2 = (FnFourOut)System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer(fn, typeof(FnFourOut));
                int a;
                int b;
                int c;
                int gran;
                int r = f2(obj, out a, out b, out c, out gran);
                Console.WriteLine("  -> ret=" + r + " a=" + a + " b=" + b + " c=" + c + " gran=" + gran);
            }
            else if (mode == "oneout")
            {
                FnSelfDblOut f2 = (FnSelfDblOut)System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer(fn, typeof(FnSelfDblOut));
                double v;
                int r = f2(obj, out v);
                Console.WriteLine("  -> ret=" + r + " double=" + v.ToString("F3", CultureInfo.InvariantCulture));
            }
            else if (mode == "init")
            {
                FnSelfBuf f2 = (FnSelfBuf)System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer(fn, typeof(FnSelfBuf));
                IntPtr desk = GetDesktopWindow();
                int r = f2(obj, desk);
                Console.WriteLine("  -> init(desktop 0x" + desk.ToInt64().ToString("X") + ") ret=" + r + " (1 == ASIOTrue)");
            }
            else if (mode == "init0")
            {
                FnSelfBuf f2 = (FnSelfBuf)System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer(fn, typeof(FnSelfBuf));
                int r = f2(obj, IntPtr.Zero);
                Console.WriteLine("  -> init(0) ret=" + r + " (1 == ASIOTrue)");
            }
            else if (mode == "qi")
            {
                // slot 0 with QueryInterface argument shape: decides once and for
                // all whether vtable[0] is QI (returns 0 + a pointer) or init()
                // (returns ASIOTrue == 1).
                FnQI f = (FnQI)System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer(fn, typeof(FnQI));
                Guid riid = new Guid("00000000-0000-0000-C000-000000000046");
                IntPtr ppv;
                int r = f(obj, ref riid, out ppv);
                Console.WriteLine("  -> QI(IID_IUnknown) hr=0x" + r.ToString("X8") + " ppv=0x" + ppv.ToInt64().ToString("X") +
                                  " sameAsObj=" + (ppv == obj));
                riid = new Guid(d.Clsid);
                ppv = IntPtr.Zero;
                r = f(obj, ref riid, out ppv);
                Console.WriteLine("  -> QI(CLSID) hr=0x" + r.ToString("X8") + " ppv=0x" + ppv.ToInt64().ToString("X"));
            }
            else if (mode == "name")
            {
                IntPtr buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(64);
                byte[] zero = new byte[64];
                System.Runtime.InteropServices.Marshal.Copy(zero, 0, buf, 64);
                FnSelfBuf f = (FnSelfBuf)System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer(fn, typeof(FnSelfBuf));
                int r = f(obj, buf);
                Console.WriteLine("  -> ret=" + r);
                string s = System.Runtime.InteropServices.Marshal.PtrToStringAnsi(buf);
                Console.WriteLine("  -> buf='" + (s == null ? "" : s) + "'");
                System.Runtime.InteropServices.Marshal.FreeHGlobal(buf);
            }
            else if (mode == "double")
            {
                FnSelfDblOut f = (FnSelfDblOut)System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer(fn, typeof(FnSelfDblOut));
                double v;
                int r = f(obj, out v);
                Console.WriteLine("  -> ret=" + r + " double=" + v.ToString("F3", CultureInfo.InvariantCulture));
            }
            else
            {
                FnSelf f = (FnSelf)System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer(fn, typeof(FnSelf));
                int r = f(obj);
                Console.WriteLine("  -> ret=" + r);
            }
            Console.Out.Flush();
            Console.WriteLine("  PROBE-OK");
            return 0;
        }
    }

    // ======================================================================
    // parent: enumerate + run every driver in a child process
    // ======================================================================
    private static int RunAll()
    {
        StartWatchdog("parent", 29, 9);

        Console.WriteLine("ASIO self-test -- " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        Console.WriteLine("host process: " + Environment.Is64BitProcess + " x64 / OS " + Environment.OSVersion.VersionString);
        Console.WriteLine();

        AsioDriverInfo[] found = AsioEngine.GetDrivers();
        Console.WriteLine("DRIVERS REGISTERED IN HKLM\\SOFTWARE\\ASIO : " + found.Length);
        if (found.Length == 0)
        {
            Console.WriteLine("RESULT <none> FAIL no ASIO driver registered");
            Console.WriteLine("EXIT 0 (nothing to do)");
            return 0;
        }
        for (int i = 0; i < found.Length; i++)
        {
            Console.WriteLine("  [" + i + "] " + found[i].Name + "   " + found[i].Clsid + "   (" + found[i].Description + ")");
        }
        Console.WriteLine();

        // Focusrite USB ASIO first, everything else in registry order.
        List<AsioDriverInfo> order = new List<AsioDriverInfo>();
        int k;
        for (k = 0; k < found.Length; k++)
        {
            if (string.Equals(found[k].Name, "Focusrite USB ASIO", StringComparison.OrdinalIgnoreCase))
            {
                order.Add(found[k]);
            }
        }
        for (k = 0; k < found.Length; k++)
        {
            if (!string.Equals(found[k].Name, "Focusrite USB ASIO", StringComparison.OrdinalIgnoreCase))
            {
                order.Add(found[k]);
            }
        }

        string exe = Assembly.GetEntryAssembly().Location;
        int passes = 0;
        int busy = 0;
        int fails = 0;
        int r;

        for (r = 0; r < order.Count; r++)
        {
            AsioDriverInfo d = order[r];
            Console.WriteLine("---- " + d.Name + " ------------------------------------------");
            Console.WriteLine("child: " + exe + " --only=\"" + d.Name + "\"");

            int childExit = RunChild(exe, d.Name, 9000);
            string result = null;
            string[] lines = ChildOutput.ToString().Split('\n');
            for (k = 0; k < lines.Length; k++)
            {
                string line = lines[k].TrimEnd('\r');
                if (line.StartsWith("RESULT ", StringComparison.Ordinal))
                {
                    result = line;
                }
            }
            if (result == null)
            {
                result = "RESULT " + d.Name + " FAIL child produced no RESULT (exit " + childExit + ")";
                Console.WriteLine(result);
            }
            if (result.StartsWith("RESULT " + d.Name + " PASS", StringComparison.OrdinalIgnoreCase))
            {
                passes++;
            }
            else if (result.StartsWith("RESULT " + d.Name + " BUSY", StringComparison.OrdinalIgnoreCase))
            {
                busy++;
            }
            else
            {
                fails++;
            }
            Console.WriteLine();
        }

        Console.WriteLine("SUMMARY PASS=" + passes + " BUSY=" + busy + " FAIL=" + fails + " of " + order.Count);
        Console.WriteLine("EXIT 0 (harness completed)");
        return 0;
    }

    private static int RunChild(string exe, string driverName, int timeoutMs)
    {
        lock (ChildLock)
        {
            ChildOutput.Length = 0;
        }
        ProcessStartInfo psi = new ProcessStartInfo();
        psi.FileName = exe;
        psi.Arguments = "--only=\"" + driverName + "\"";
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;

        Process p = new Process();
        p.StartInfo = psi;
        p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
        {
            if (e.Data != null)
            {
                lock (ChildLock)
                {
                    ChildOutput.AppendLine(e.Data);
                }
                Console.WriteLine("  | " + e.Data);
            }
        };
        p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
        {
            if (e.Data != null)
            {
                Console.WriteLine("  ! " + e.Data);
            }
        };

        int exitCode = -1;
        try
        {
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(timeoutMs))
            {
                Console.WriteLine("  ! child exceeded " + timeoutMs + " ms, killing it");
                try
                {
                    p.Kill();
                }
                catch (Exception)
                {
                }
                p.WaitForExit(2000);
                exitCode = -2;
            }
            else
            {
                exitCode = p.ExitCode;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("  ! child launch failed: " + ex.GetType().Name + " " + ex.Message);
            exitCode = -3;
        }
        finally
        {
            try
            {
                p.Dispose();
            }
            catch (Exception)
            {
            }
        }
        return exitCode;
    }

    // ======================================================================
    // child: run exactly one driver for ~2 s
    // ======================================================================
    private static int RunOne(string driverName)
    {
        StartWatchdog("child", 8, 9);

        int rate = 48000;
        int block = 256;
        double seconds = 2.0;

        Console.WriteLine("driver request : " + driverName + "  rate=" + rate + " block=" + block);

        AsioEngine engine = new AsioEngine();
        Counter counter = new Counter();
        bool started = false;
        string lastError = "";

        try
        {
            started = engine.Start(driverName, rate, block, counter.OnProcess);
            lastError = engine.LastError;

            if (!started)
            {
                Console.WriteLine("start          : FAILED");
                Console.WriteLine("LastError      : " + OneLine(lastError));
                string reason = Classify(lastError);
                Console.WriteLine("RESULT " + driverName + " " + reason + " " + OneLine(lastError));
                return 0;
            }

            Console.WriteLine("strategy       : " + Strategy(lastError));
            Console.WriteLine("channels       : in=" + engine.InputChannels + " out=" + engine.OutputChannels);
            Console.WriteLine("buffer frames  : " + engine.BlockFrames);
            Console.WriteLine("sample rate    : " + engine.SampleRate);
            Console.WriteLine("latency        : in=" + engine.InputLatencySamples + " out=" + engine.OutputLatencySamples + " samples");

            long blocksAtStart = counter.Blocks;
            counter.StartClock();
            Thread.Sleep((int)(seconds * 1000.0));
            counter.StopClock();
            double elapsed = counter.ElapsedSeconds();
            long blocks = counter.Blocks - blocksAtStart;

            double callbacksPerSecond = elapsed > 0.0 ? blocks / elapsed : 0.0;
            double expected = engine.SampleRate > 0 ? (double)engine.SampleRate / engine.BlockFrames : 0.0;

            Console.WriteLine("callbacks      : " + blocks + " in " + elapsed.ToString("F3", CultureInfo.InvariantCulture) + " s");
            Console.WriteLine("callbacks/sec  : " + callbacksPerSecond.ToString("F1", CultureInfo.InvariantCulture) +
                              "  (expected " + expected.ToString("F1", CultureInfo.InvariantCulture) + ")");
            Console.WriteLine("peak in/out    : " + counter.PeakIn.ToString("F6", CultureInfo.InvariantCulture) + " / " +
                              counter.PeakOut.ToString("F6", CultureInfo.InvariantCulture));
            Console.WriteLine("cpu load       : " + engine.CpuLoadPercent.ToString("F2", CultureInfo.InvariantCulture) + " %");
            Console.WriteLine("callback errors: " + counter.Errors);
            Console.WriteLine("LastError      : " + OneLine(engine.LastError));

            bool ran = blocks > 0;
            string verdict;
            string why;
            if (!ran)
            {
                verdict = "FAIL";
                why = "no bufferSwitch callbacks in 2 s";
            }
            else if (callbacksPerSecond < expected * 0.5)
            {
                verdict = "FAIL";
                why = "callback rate far below real time";
            }
            else
            {
                verdict = "PASS";
                why = "callbacks=" + blocks + " rate=" + callbacksPerSecond.ToString("F1", CultureInfo.InvariantCulture) + "/s";
            }
            Console.WriteLine("RESULT " + driverName + " " + verdict + " " + why);
        }
        catch (Exception ex)
        {
            Console.WriteLine("EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
            Console.WriteLine("RESULT " + driverName + " FAIL harness exception " + ex.GetType().Name);
            return 2;
        }
        finally
        {
            try
            {
                engine.Stop();
            }
            catch (Exception ex)
            {
                Console.WriteLine("stop threw: " + ex.GetType().Name);
            }
            try
            {
                engine.Dispose();
            }
            catch (Exception)
            {
            }
            Console.WriteLine("stopped        : IsRunning=" + engine.IsRunning);
            Console.WriteLine("EXIT 0");
        }
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    // Some ASIO drivers wedge inside their DllMain on process detach; the child
    // has already printed its RESULT line, so leave without letting it hang.
    private static void HardExit(int code)
    {
        try
        {
            Console.Out.Flush();
        }
        catch (Exception)
        {
        }
        TerminateProcess(GetCurrentProcess(), (uint)code);
    }

    private static string SafeDriverName(AsioEngine engine)
    {
        return "";
    }

    private static string Strategy(string lastError)
    {
        if (lastError == null)
        {
            return "(unknown)";
        }
        int idx = lastError.IndexOf("ok:", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return OneLine(lastError);
        }
        return OneLine(lastError.Substring(idx + 3).Trim());
    }

    private static string Classify(string lastError)
    {
        string s = lastError == null ? "" : lastError.ToLowerInvariant();
        if (s.IndexOf("instanti", StringComparison.Ordinal) >= 0 ||
            s.IndexOf("cogetclassobject", StringComparison.Ordinal) >= 0 ||
            s.IndexOf("createinstance", StringComparison.Ordinal) >= 0 ||
            s.IndexOf("loadlibrary", StringComparison.Ordinal) >= 0)
        {
            return "FAIL";
        }
        if (s.IndexOf("ase_hwmalfunction", StringComparison.Ordinal) >= 0 ||
            s.IndexOf("ase_notpresent", StringComparison.Ordinal) >= 0 ||
            s.IndexOf("ase_invalidmode", StringComparison.Ordinal) >= 0 ||
            s.IndexOf("start()", StringComparison.Ordinal) >= 0 ||
            s.IndexOf("init failed", StringComparison.Ordinal) >= 0 ||
            s.IndexOf("no output channels", StringComparison.Ordinal) >= 0)
        {
            return "BUSY";
        }
        return "FAIL";
    }

    private static string OneLine(string s)
    {
        if (s == null)
        {
            return "";
        }
        return s.Replace("\r", " ").Replace("\n", " ").Trim();
    }

    // ======================================================================
    // watchdog: always terminate, even if a driver wedges us
    // ======================================================================
    private static void StartWatchdog(string tag, int seconds, int exitCode)
    {
        Thread t = new Thread(delegate()
        {
            try
            {
                Thread.Sleep(seconds * 1000);
            }
            catch (Exception)
            {
            }
            Console.WriteLine("WATCHDOG " + tag + ": driver hang, force exit after " + seconds + " s");
            HardExit(exitCode);
        });
        t.IsBackground = true;
        t.Name = "watchdog-" + tag;
        t.Start();
    }

    // ======================================================================
    // process callback: passthrough + statistics
    // ======================================================================
    private sealed class Counter
    {
        public long Blocks;
        public long Errors;
        public float PeakIn;
        public float PeakOut;
        private long _t0;
        private long _t1;
        private int _clocks;

        public void StartClock()
        {
            _t0 = Stopwatch.GetTimestamp();
            _clocks = 1;
        }

        public void StopClock()
        {
            _t1 = Stopwatch.GetTimestamp();
        }

        public double ElapsedSeconds()
        {
            if (_clocks == 0)
            {
                return 0.0;
            }
            return (_t1 - _t0) / (double)Stopwatch.Frequency;
        }

        public void OnProcess(float[][] input, float[][] output, int frames)
        {
            try
            {
                int inCh = input != null ? input.Length : 0;
                int outCh = output != null ? output.Length : 0;
                int c;
                int i;
                for (c = 0; c < inCh; c++)
                {
                    float[] src = input[c];
                    float[] dst = (c < outCh) ? output[c] : null;
                    for (i = 0; i < frames; i++)
                    {
                        float v = src[i];
                        if (dst != null)
                        {
                            dst[i] = v;
                            float b = v < 0.0f ? -v : v;
                            if (b > PeakOut)
                            {
                                PeakOut = b;
                            }
                        }
                        float a = v < 0.0f ? -v : v;
                        if (a > PeakIn)
                        {
                            PeakIn = a;
                        }
                    }
                }
                Interlocked.Increment(ref Blocks);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref Errors);
            }
        }
    }
}








