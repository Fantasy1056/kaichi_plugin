using System;
using System.Runtime.InteropServices;
using System.Text;

namespace SnapHost
{
    /// <summary>
    /// Tries to find the IASIO vtable inside the object a driver's class factory returns.
    /// Each candidate slot is exercised in a separate process because a wrong slot crashes.
    ///   usage: AsioSlotProbe.exe "driver name" slotIndex
    /// slot 0 means "IASIO starts at vtable[0]" (ASIO native), slot 3 means
    /// "IUnknown followed by IASIO".
    /// </summary>
    internal static class AsioSlotProbe
    {
        [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr pv, uint coInit);
        [DllImport("ole32.dll")] private static extern int CoGetClassObject(ref Guid clsid, int ctx, IntPtr server, ref Guid riid, out IntPtr ppv);
        [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnCreateInstance(IntPtr self, IntPtr outer, ref Guid riid, out IntPtr obj);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnInit(IntPtr self, IntPtr sysHandle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void FnGetName(IntPtr self, IntPtr name);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnGetChannels(IntPtr self, out int numIn, out int numOut);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnGetBufferSize(IntPtr self, out int min, out int max, out int pref, out int gran);

        private static readonly Guid CLSID_CF = new Guid("00000001-0000-0000-C000-000000000046");

        [STAThread]
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            if (args.Length < 2) { Console.WriteLine("usage: driver slot"); return 2; }
            string name = args[0];
            int slot = int.Parse(args[1]);

            Guid clsid;
            if (!ReadClsid(name, out clsid)) { Console.WriteLine("no driver " + name); return 2; }

            int hr = CoInitializeEx(IntPtr.Zero, 2);
            Console.WriteLine("CoInitializeEx=0x" + hr.ToString("X8"));

            IntPtr cf;
            Guid iidCf = CLSID_CF;
            hr = CoGetClassObject(ref clsid, 23, IntPtr.Zero, ref iidCf, out cf);
            if (hr != 0 || cf == IntPtr.Zero) { Console.WriteLine("CoGetClassObject failed 0x" + hr.ToString("X8")); return 3; }

            IntPtr vtCf = Marshal.ReadIntPtr(cf);
            FnCreateInstance create = (FnCreateInstance)Marshal.GetDelegateForFunctionPointer(
                Marshal.ReadIntPtr(vtCf, 3 * IntPtr.Size), typeof(FnCreateInstance));

            Guid rid = clsid;
            IntPtr obj;
            hr = create(cf, IntPtr.Zero, ref rid, out obj);
            Console.WriteLine("CreateInstance(CLSID) hr=0x" + hr.ToString("X8") + " obj=0x" + obj.ToString("X"));
            if (obj == IntPtr.Zero) return 4;

            IntPtr vt = Marshal.ReadIntPtr(obj);
            Console.WriteLine("vtable=0x" + vt.ToInt64().ToString("X") + "  trying IASIO at slot " + slot);
            for (int i = 0; i < slot + 4; i++)
                Console.WriteLine("  vt[" + i + "]=0x" + Marshal.ReadIntPtr(vt, i * IntPtr.Size).ToInt64().ToString("X"));

            IntPtr initAddr = Marshal.ReadIntPtr(vt, slot * IntPtr.Size);
            FnInit init = (FnInit)Marshal.GetDelegateForFunctionPointer(initAddr, typeof(FnInit));
            int r = init(obj, GetDesktopWindow());
            Console.WriteLine("slot" + slot + " as init(desktop) -> " + r + (r == 1 ? "  ASIOTrue  <<< WORKS" : ""));
            if (r == 1)
            {
                try
                {
                    FnGetName gn = (FnGetName)Marshal.GetDelegateForFunctionPointer(
                        Marshal.ReadIntPtr(vt, (slot + 1) * IntPtr.Size), typeof(FnGetName));
                    IntPtr b = Marshal.AllocHGlobal(64);
                    for (int i = 0; i < 64; i++) Marshal.WriteByte(b, i, 0);
                    gn(obj, b);
                    Console.WriteLine("driverName='" + Marshal.PtrToStringAnsi(b) + "'");
                    Marshal.FreeHGlobal(b);

                    int chIn, chOut;
                    FnGetChannels gc = (FnGetChannels)Marshal.GetDelegateForFunctionPointer(
                        Marshal.ReadIntPtr(vt, (slot + 6) * IntPtr.Size), typeof(FnGetChannels));
                    int cr = gc(obj, out chIn, out chOut);
                    Console.WriteLine("getChannels err=" + cr + " in=" + chIn + " out=" + chOut);

                    int mn, mx, pf, gr;
                    FnGetBufferSize gbs = (FnGetBufferSize)Marshal.GetDelegateForFunctionPointer(
                        Marshal.ReadIntPtr(vt, (slot + 8) * IntPtr.Size), typeof(FnGetBufferSize));
                    int br = gbs(obj, out mn, out mx, out pf, out gr);
                    Console.WriteLine("getBufferSize err=" + br + " min=" + mn + " max=" + mx + " pref=" + pf + " gran=" + gr);
                }
                catch (Exception ex) { Console.WriteLine("post-init probe threw " + ex.GetType().Name); }
            }
            return 0;
        }

        private static bool ReadClsid(string name, out Guid clsid)
        {
            clsid = Guid.Empty;
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ASIO\" + name))
                {
                    if (k == null) return false;
                    string s = k.GetValue("CLSID") as string;
                    return s != null && Guid.TryParse(s.Trim(), out clsid);
                }
            }
            catch { return false; }
        }
        private static bool GuidTryParse(string s, out Guid g) { g = Guid.Empty; try { g = new Guid(s); return true; } catch { return false; } }
    }
}
