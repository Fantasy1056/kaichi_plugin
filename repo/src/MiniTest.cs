using System;
using System.Runtime.InteropServices;

namespace SnapHost
{
    /// <summary>Isolated test of the ComFacet vtable/thunk mechanism, with no plug-in involved.</summary>
    internal static class MiniTest
    {
        private static int Main()
        {
            Console.WriteLine("MiniTest start");
            ComFacet.DebugLog = delegate(string s) { Console.WriteLine("    [D] " + s); };

            ComGroup g = new ComGroup();
            HostApplicationFacet app = new HostApplicationFacet(g, "SNAP Standalone");
            Console.WriteLine("app block = 0x" + app.Ptr.ToInt64().ToString("X"));
            IntPtr vtbl = Marshal.ReadIntPtr(app.Ptr);
            Console.WriteLine("app vtbl  = 0x" + vtbl.ToInt64().ToString("X"));
            for (int i = 0; i < 5; i++)
                Console.WriteLine("  slot " + i + " = 0x" + Marshal.ReadIntPtr(vtbl, i * IntPtr.Size).ToInt64().ToString("X"));

            IntPtr fnPtr = Marshal.ReadIntPtr(vtbl, 0);
            Console.WriteLine("calling qI thunk...");
            Fn_Query q = (Fn_Query)Marshal.GetDelegateForFunctionPointer(fnPtr, typeof(Fn_Query));
            IntPtr outObj = Marshal.AllocHGlobal(IntPtr.Size);
            IntPtr iid = Vst3.Alloc(Iids.IHostApplication);
            int r = q(app.Ptr, iid, outObj);
            Console.WriteLine("qI(IHostApplication) -> r=" + r + " obj=0x" + Marshal.ReadIntPtr(outObj).ToInt64().ToString("X"));

            IntPtr bogus = Vst3.Alloc(new byte[16]);
            r = q(app.Ptr, bogus, outObj);
            Console.WriteLine("qI(bogus) -> r=" + r + " obj=0x" + Marshal.ReadIntPtr(outObj).ToInt64().ToString("X"));

            Console.WriteLine("calling getName...");
            Fn_GetName gn = (Fn_GetName)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtbl, 3 * IntPtr.Size), typeof(Fn_GetName));
            IntPtr nameBuf = Marshal.AllocHGlobal(128);
            int nr = gn(app.Ptr, nameBuf);
            Console.WriteLine("getName -> r=" + nr + " '" + Vst3.ReadFixedString(nameBuf, 128) + "'");

            Console.WriteLine("MiniTest done");
            return 0;
        }
    }
}
