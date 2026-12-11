using System;
using System.Runtime.InteropServices;
using System.Text;

// Fourth probe: find the exact createInstance contract (string vs binary ID) for this plugin.
internal static class Probe4
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);

    static IntPtr Vtbl(IntPtr p, int slot)
    {
        IntPtr vt = Marshal.ReadIntPtr(p);
        return Marshal.ReadIntPtr(vt, slot * IntPtr.Size);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr GetFactoryFn();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CountClassesFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateStrFn(IntPtr self, IntPtr cidStr, IntPtr iidStr, out IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateBinFn(IntPtr self, IntPtr cid, IntPtr iid, out IntPtr obj);

    static IntPtr AllocStr(string s)
    {
        IntPtr p = Marshal.StringToHGlobalAnsi(s);
        return p;
    }

    static IntPtr AllocBytes(byte[] b)
    {
        IntPtr p = Marshal.AllocHGlobal(b.Length);
        Marshal.Copy(b, 0, p, b.Length);
        return p;
    }

    static void Main(string[] args)
    {
        string path = args.Length > 0 ? args[0] : @"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3";
        IntPtr mod = LoadLibraryW(path);
        var getf = (GetFactoryFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(mod, "GetPluginFactory"), typeof(GetFactoryFn));
        IntPtr factory = getf();

        // getClassInfo dump gave: [0..15] bytes A, [4..19] bytes B
        byte[] classBytes = { 0x01,0xEF,0xCD,0xAB,0x82,0x91,0xEB,0xFA,0x4B,0x63,0x68,0x61,0x53,0x6E,0x4E,0x6D };
        byte[] cidFrom0 = new byte[16];
        Array.Copy(classBytes, 0, cidFrom0, 0, 16);
        byte[] cidFrom4 = { 0x82,0x91,0xEB,0xFA,0x4B,0x63,0x68,0x61,0x53,0x6E,0x4E,0x6D,0xFF,0xFF,0xFF,0x7F };

        byte[] iidComponent = { 0xE8,0x31,0xFF,0x31, 0xF2,0xD5,0x43,0x01, 0x92,0x8E,0xBB,0xEE, 0x25,0x69,0x78,0x02 };

        // string forms: dword-grouped (as FUID::toString prints uint32s) and raw byte order
        string[] cidStrings = {
            "ABCDEF018291EBFA4B636861536E4E6D",   // offset 0, dword-grouped
            "01EFCDAB8291EBFA4B636861536E4E6D",   // offset 0, raw bytes
            "8291EBFA4B636861536E4E6DFFFFFF7F",   // offset 4, dword-grouped
            "594D92DCABEEABABE349C650F31FA89C",   // embedded 32-hex literal
        };
        string[] iidStrings = {
            "E831FF31F2D54301928EBBEE25697802",
            "31FF31E80143D5F2EEBB8E9202786925",
        };

        var createStr = (CreateStrFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 6), typeof(CreateStrFn));
        var createBin = (CreateBinFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 6), typeof(CreateBinFn));

        Console.WriteLine("=== STRING-signature createInstance attempts (slot 6) ===");
        foreach (string cid in cidStrings)
        {
            foreach (string iid in iidStrings)
            {
                IntPtr cidP = AllocStr(cid);
                IntPtr iidP = AllocStr(iid);
                IntPtr obj;
                int r = createStr(factory, cidP, iidP, out obj);
                Console.WriteLine(string.Format("  cid={0} iid={1} -> r={2} obj=0x{3:X}", cid, iid.Substring(0, 8), r, obj.ToInt64()));
                Marshal.FreeHGlobal(cidP); Marshal.FreeHGlobal(iidP);
            }
        }

        Console.WriteLine("=== BINARY-signature createInstance attempts (slot 6) ===");
        byte[][] cidCands = { cidFrom0, cidFrom4 };
        foreach (byte[] cid in cidCands)
        {
            IntPtr cidP = AllocBytes(cid);
            IntPtr iidP = AllocBytes(iidComponent);
            IntPtr obj;
            int r = createBin(factory, cidP, iidP, out obj);
            Console.WriteLine(string.Format("  cid={0} -> r={1} obj=0x{2:X}",
                BitConverter.ToString(cid).Replace("-", ""), r, obj.ToInt64()));
            Marshal.FreeHGlobal(cidP); Marshal.FreeHGlobal(iidP);
        }
        Console.WriteLine("DONE");
    }
}
