using System;
using System.Runtime.InteropServices;

// Probe 12: correct COM_COMPATIBLE GUID byte layout for IIDs.
internal static class Probe12
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);

    static IntPtr Vtbl(IntPtr p, int slot) { return Marshal.ReadIntPtr(Marshal.ReadIntPtr(p), slot * IntPtr.Size); }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr GetFactoryFn();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CountClassesFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetClassInfoFn(IntPtr self, int index, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateBinFn(IntPtr self, IntPtr cid, IntPtr iid, out IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int QIFn(IntPtr self, IntPtr iid, out IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint AddRefFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint ReleaseFn(IntPtr self);

    // COM_COMPATIBLE layout: l1 little-endian, l2 split as TimeMid(LE)+TimeHi(LE), l3/l4 big-endian.
    public static byte[] Guid(uint l1, uint l2, uint l3, uint l4)
    {
        return new byte[] {
            (byte)(l1 & 0xFF), (byte)((l1 >> 8) & 0xFF), (byte)((l1 >> 16) & 0xFF), (byte)((l1 >> 24) & 0xFF),
            (byte)((l2 >> 16) & 0xFF), (byte)((l2 >> 24) & 0xFF),
            (byte)(l2 & 0xFF), (byte)((l2 >> 8) & 0xFF),
            (byte)((l3 >> 24) & 0xFF), (byte)((l3 >> 16) & 0xFF), (byte)((l3 >> 8) & 0xFF), (byte)(l3 & 0xFF),
            (byte)((l4 >> 24) & 0xFF), (byte)((l4 >> 16) & 0xFF), (byte)((l4 >> 8) & 0xFF), (byte)(l4 & 0xFF)
        };
    }
    static IntPtr Alloc(byte[] b) { IntPtr p = Marshal.AllocHGlobal(b.Length); Marshal.Copy(b, 0, p, b.Length); return p; }

    static void Main()
    {
        // sanity check against the constant found in .rdata for IPluginBase
        byte[] ipb = Guid(0x22888DDB, 0x156E45AE, 0x8358B348, 0x08190625);
        string s = ""; foreach (byte b in ipb) s += b.ToString("X2");
        Console.WriteLine("IPluginBase GUID bytes = " + s + "  (expected DB8D88226E15AE458358B34808190625)");

        IntPtr mod = LoadLibraryW(@"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3");
        var getf = (GetFactoryFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(mod, "GetPluginFactory"), typeof(GetFactoryFn));
        IntPtr factory = getf();
        var cc = (CountClassesFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 4), typeof(CountClassesFn));
        int n = cc(factory);
        var gci = (GetClassInfoFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 5), typeof(GetClassInfoFn));
        var create = (CreateBinFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 6), typeof(CreateBinFn));

        var t = new string[,] {
            {"FUnknown",           "0000000000000000C000000000000046"},
            {"IPluginBase",        ""},
            {"IComponent",         ""},
            {"IAudioProcessor",    ""},
            {"IEditController",    ""},
            {"IPlugView",          ""},
            {"IPlugFrame",         ""},
            {"IComponentHandler",  ""},
            {"IHostApplication",   ""},
        };
        byte[][] iids = new byte[][] {
            Guid(0,0,0xC0000000,0x46),
            Guid(0x22888DDB,0x156E45AE,0x8358B348,0x08190625),
            Guid(0xE831FF31,0xF2D54301,0x928EBBEE,0x25697802),
            Guid(0x42043F99,0xB7DA453C,0xA569E79D,0x9AAEC33D),
            Guid(0xDCD7BBE3,0x7742448D,0xA874AACC,0x979C759E),
            Guid(0x5BC32507,0xD06049EA,0xA6151B52,0x2B755B29),
            Guid(0x367FAF01,0xAFA94693,0x8D4DA2A0,0xED0882A3),
            Guid(0x93A0BEA3,0x0BD045DB,0x8E890B0C,0xC1E46AC6),
            Guid(0x58E595CC,0xDB2D4969,0x8B6AAF8C,0x36A664E5),
        };

        for (int i = 0; i < n; i++)
        {
            IntPtr info = Marshal.AllocHGlobal(256);
            for (int k = 0; k < 256; k++) Marshal.WriteByte(info, k, 0xCC);
            gci(factory, i, info);
            byte[] cid = new byte[16]; Marshal.Copy(info, cid, 0, 16);
            Marshal.FreeHGlobal(info);

            IntPtr cp = Alloc(cid);
            Console.WriteLine("--- class " + i + " ---");
            for (int q = 0; q < iids.Length; q++)
            {
                IntPtr ip = Alloc(iids[q]);
                IntPtr obj;
                int r = create(factory, cp, ip, out obj);
                Console.WriteLine(string.Format("  create(iid={0,-20}) r={1,3} obj=0x{2:X}", t[q, 0], r, obj.ToInt64()));
                Marshal.FreeHGlobal(ip);
            }
            Marshal.FreeHGlobal(cp);
        }
    }
}
