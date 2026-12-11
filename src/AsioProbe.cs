using System;
using System.Runtime.InteropServices;
using System.Text;

namespace SnapHost
{
    /// <summary>
    /// Minimal ASIO instantiation probe: shows what the class factory really returns for a
    /// driver (ASIO object vs IUnknown) and which module the first vtable slot lives in.
    /// Run it as its own process because a wrong call crashes hard.
    /// </summary>
    internal static class AsioProbe
    {
        [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr pv, uint coInit);
        [DllImport("ole32.dll")] private static extern int CoGetClassObject(ref Guid clsid, int ctx, IntPtr server, ref Guid riid, out IntPtr ppv);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetModuleFileNameW(IntPtr h, StringBuilder sb, uint n);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibraryW(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetProcAddress(IntPtr m, string n);
        [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr p);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint FnAddRef(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnCreateInstance(IntPtr self, IntPtr outer, ref Guid riid, out IntPtr obj);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnQueryIid(IntPtr self, ref Guid riid, out IntPtr obj);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnInit(IntPtr self, IntPtr sysHandle);

        private static readonly Guid CLSID_CF = new Guid("00000001-0000-0000-C000-000000000046");
        private static readonly Guid IID_IUnknown = new Guid("00000000-0000-0000-C000-000000000046");

        [StructLayout(LayoutKind.Sequential)]
        private struct EXCEPTION_RECORD
        {
            public uint ExceptionCode;
            public uint ExceptionFlags;
            public IntPtr ExceptionRecordPtr;
            public IntPtr ExceptionAddress;
            public uint NumberParameters;
            public uint Pad;
            public IntPtr P0, P1, P2, P3, P4, P5, P6, P7, P8, P9, P10, P11, P12, P13, P14;
        }

        private delegate int UnhandledFilter(IntPtr info);

        [DllImport("kernel32.dll")]
        private static extern IntPtr SetUnhandledExceptionFilter(IntPtr filter);

        private static int CrashFilter(IntPtr info)
        {
            try
            {
                IntPtr rec = Marshal.ReadIntPtr(info);
                EXCEPTION_RECORD er = (EXCEPTION_RECORD)Marshal.PtrToStructure(rec, typeof(EXCEPTION_RECORD));
                Console.WriteLine("!!! EXCEPTION code=0x" + er.ExceptionCode.ToString("X") +
                                  " at 0x" + er.ExceptionAddress.ToInt64().ToString("X") +
                                  " write=" + er.P0.ToInt64() + " addr=0x" + er.P1.ToInt64().ToString("X"));
            }
            catch { }
            return 0;
        }
        [STAThread]
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            UnhandledFilter uf = new UnhandledFilter(CrashFilter);
            SetUnhandledExceptionFilter(Marshal.GetFunctionPointerForDelegate(uf));
            string name = args.Length > 0 ? args[0] : "Focusrite USB ASIO";
            Guid clsid;
            if (!ReadClsid(name, out clsid))
            {
                Console.WriteLine("driver not found: " + name);
                return 2;
            }
            Console.WriteLine("driver  = " + name);
            Console.WriteLine("clsid   = " + clsid);

            int hr = CoInitializeEx(IntPtr.Zero, 2 /*STA*/);
            Console.WriteLine("CoInitializeEx = 0x" + hr.ToString("X8"));

            IntPtr cf;
            Guid iidCf = CLSID_CF;
            hr = CoGetClassObject(ref clsid, 23, IntPtr.Zero, ref iidCf, out cf);
            Console.WriteLine("CoGetClassObject = 0x" + hr.ToString("X8") + " cf=0x" + cf.ToString("X"));
            if (cf == IntPtr.Zero) return 3;

            IntPtr vtCf = Marshal.ReadIntPtr(cf);
            FnCreateInstance create = (FnCreateInstance)Marshal.GetDelegateForFunctionPointer(
                Marshal.ReadIntPtr(vtCf, 3 * IntPtr.Size), typeof(FnCreateInstance));

            Guid iid = IID_IUnknown;
            IntPtr obj;
            hr = create(cf, IntPtr.Zero, ref iid, out obj);
            Console.WriteLine("CreateInstance(IUnknown) = 0x" + hr.ToString("X8") + " obj=0x" + obj.ToString("X"));
            if (obj == IntPtr.Zero) return 4;
            Inspect("obj", obj);

            // is slot 0 a QueryInterface (COM object) or init (ASIO object)?
            IntPtr vt = Marshal.ReadIntPtr(obj);
            IntPtr slot0 = Marshal.ReadIntPtr(vt, 0);
            Console.WriteLine("slot0 = 0x" + slot0.ToInt64().ToString("X") + "  in module: " + ModuleOf(slot0));

            Guid bogus = new Guid("11111111-2222-3333-4444-555555555555");
            IntPtr outObj;
            try
            {
                FnQueryIid q = (FnQueryIid)Marshal.GetDelegateForFunctionPointer(slot0, typeof(FnQueryIid));
                int qr = q(obj, ref bogus, out outObj);
                Console.WriteLine("slot0(obj, bogusGuid) = 0x" + qr.ToString("X8") + " -> looks like QueryInterface");
            }
            catch (Exception ex)
            {
                Console.WriteLine("slot0 as QueryInterface threw " + ex.GetType().Name);
            }

            // NOTE: deliberately do NOT call slot0 as init() on this pointer - it is a
            // QueryInterface-style COM object and calling it that way crashes the process.
            ReleaseUnknown(obj);
            // --- phase 2: the documented ASIO way: CLSID used as the IID ---
            Console.WriteLine();
            Console.WriteLine("--- CreateInstance(riid = CLSID) ---");
            Guid rid = clsid;
            IntPtr asio2;
            hr = create(cf, IntPtr.Zero, ref rid, out asio2);
            Console.WriteLine("CreateInstance(CLSID as IID) = 0x" + hr.ToString("X8") + " obj=0x" + asio2.ToString("X"));
            if (asio2 != IntPtr.Zero)
            {
                IntPtr vt2 = Marshal.ReadIntPtr(asio2);
                Console.WriteLine("vtable=0x" + vt2.ToInt64().ToString("X"));
                Console.WriteLine("slot0=0x" + Marshal.ReadIntPtr(vt2, 0).ToInt64().ToString("X"));
                try
                {
                    FnInit init2 = (FnInit)Marshal.GetDelegateForFunctionPointer(
                        Marshal.ReadIntPtr(vt2, 0), typeof(FnInit));
                    IntPtr hwnd = CreateWindowExW(0, "STATIC", "asio-host", 0, 0, 0, 32, 32, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (hwnd == IntPtr.Zero) hwnd = GetDesktopWindow();
                    int r = init2(asio2, hwnd);
                    Console.WriteLine("init(hwnd=0x" + hwnd.ToInt64().ToString("X") + ") -> " + r + (r == 1 ? "  ASIOTrue" : ""));
                    if (r == 1)
                    {
                        FnGetName gn = (FnGetName)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(vt2, 1 * IntPtr.Size), typeof(FnGetName));
                        IntPtr buf = Marshal.AllocHGlobal(64);
                        for (int i = 0; i < 64; i++) Marshal.WriteByte(buf, i, 0);
                        gn(asio2, buf);
                        Console.WriteLine("getDriverName -> '" + Marshal.PtrToStringAnsi(buf) + "'");
                        Marshal.FreeHGlobal(buf);

                        int chIn, chOut;
                        FnGetChannels gc = (FnGetChannels)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(vt2, 6 * IntPtr.Size), typeof(FnGetChannels));
                        int cr = gc(asio2, out chIn, out chOut);
                        Console.WriteLine("getChannels -> err=" + cr + " in=" + chIn + " out=" + chOut);
                        Console.WriteLine("ASIO_WORKS");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("calling into ASIO object threw " + ex.GetType().Name);
                }
            }
            return 0;
        }

        private static void ReleaseUnknown(IntPtr p)
        {
            try
            {
                var vt = Marshal.ReadIntPtr(p);
                FnAddRef rel = (FnAddRef)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vt, 2 * IntPtr.Size), typeof(FnAddRef));
                rel(p);
            }
            catch { }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void FnGetName(IntPtr self, IntPtr name);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnGetChannels(IntPtr self, out int numIn, out int numOut);

        private static void Inspect(string label, IntPtr p)
        {
            IntPtr vt = Marshal.ReadIntPtr(p);
            Console.WriteLine(label + ": vtable=0x" + vt.ToInt64().ToString("X") + "  in module: " + ModuleOf(vt));
            for (int i = 0; i < 4; i++)
            {
                IntPtr fn = Marshal.ReadIntPtr(vt, i * IntPtr.Size);
                Console.WriteLine("   slot " + i + " = 0x" + fn.ToInt64().ToString("X") + "  " + ModuleOf(fn));
            }
        }

        private static string ModuleOf(IntPtr address)
        {
            try
            {
                IntPtr h = GetModuleHandleW(null);
                long baseAddr = h.ToInt64();
                // enumerate loaded modules by brute force over the driver dll path
                string dll = @"C:\Program Files\Focusrite\Drivers\FocusriteUsbAsio_x64.dll";
                foreach (string candidate in new string[] { dll })
                {
                    IntPtr m = GetModuleHandleW(candidate);
                    if (m == IntPtr.Zero) m = GetModuleHandleW(System.IO.Path.GetFileName(candidate));
                    if (m != IntPtr.Zero)
                    {
                        long b = m.ToInt64();
                        if (address.ToInt64() >= b && address.ToInt64() < b + 0x2000000)
                            return System.IO.Path.GetFileName(candidate) + "+0x" + (address.ToInt64() - b).ToString("X");
                    }
                }
                return "?";
            }
            catch { return "?"; }
        }

        private static bool ReadClsid(string name, out Guid clsid)
        {
            clsid = Guid.Empty;
            try
            {
                using (Microsoft.Win32.RegistryKey k =
                    Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ASIO\" + name))
                {
                    if (k == null) return false;
                    string s = k.GetValue("CLSID") as string;
                    if (s == null) return false;
                    return Guid.TryParse(s.Trim(), out clsid);
                }
            }
            catch { return false; }
        }
    }
}
