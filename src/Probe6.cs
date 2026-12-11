using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

// Probe 6: createInstance takes FIDString (const char*) pairs. Enumerate text formats for both IDs.
internal static class Probe6
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);

    static IntPtr Vtbl(IntPtr p, int slot)
    {
        return Marshal.ReadIntPtr(Marshal.ReadIntPtr(p), slot * IntPtr.Size);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr GetFactoryFn();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CountClassesFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetClassInfoFn(IntPtr self, int index, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateStrFn(IntPtr self, IntPtr cid, IntPtr iid, out IntPtr obj);

    static string Hex(byte[] b, bool upper)
    {
        StringBuilder s = new StringBuilder();
        foreach (byte x in b) s.Append(upper ? x.ToString("X2") : x.ToString("x2"));
        return s.ToString();
    }
    static byte[] Le(byte[] b) { byte[] r = new byte[16]; for (int g = 0; g < 16; g += 4) for (int i = 0; i < 4; i++) r[g + i] = b[g + 3 - i]; return r; }

    static List<string> Formats(byte[] b)
    {
        List<string> l = new List<string>();
        byte[] be = (byte[])b.Clone();
        byte[] le = Le(b);
        foreach (byte[] v in new byte[][] { be, le })
        {
            string h = Hex(v, true);
            l.Add(h);
            l.Add(Hex(v, false));
            l.Add(string.Format("{0}-{1}-{2}-{3}-{4}", h.Substring(0, 8), h.Substring(8, 4), h.Substring(12, 4), h.Substring(16, 4), h.Substring(20, 12)));
            l.Add(string.Format("{{{0}-{1}-{2}-{3}-{4}}}", h.Substring(0, 8), h.Substring(8, 4), h.Substring(12, 4), h.Substring(16, 4), h.Substring(20, 12)));
            l.Add(string.Format("{0}-{1}-{2}-{3}", h.Substring(0, 8), h.Substring(8, 8), h.Substring(16, 8), h.Substring(24, 8)));
        }
        // dedupe preserving order
        List<string> outL = new List<string>();
        foreach (string s in l) if (!outL.Contains(s)) outL.Add(s);
        return outL;
    }

    static void Main(string[] args)
    {
        string path = args.Length > 0 ? args[0] : @"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3";
        IntPtr mod = LoadLibraryW(path);
        var getf = (GetFactoryFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(mod, "GetPluginFactory"), typeof(GetFactoryFn));
        IntPtr factory = getf();
        var cc = (CountClassesFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 4), typeof(CountClassesFn));
        int n = cc(factory);
        var gci = (GetClassInfoFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 5), typeof(GetClassInfoFn));
        var createStr = (CreateStrFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 6), typeof(CreateStrFn));

        List<string> cids = new List<string>();
        for (int i = 0; i < n; i++)
        {
            IntPtr info = Marshal.AllocHGlobal(256);
            for (int k = 0; k < 256; k++) Marshal.WriteByte(info, k, 0xCC);
            gci(factory, i, info);
            byte[] cid = new byte[16];
            Marshal.Copy(info, cid, 0, 16);
            Console.WriteLine("class " + i + " cid bytes = " + Hex(cid, true));
            cids.AddRange(Formats(cid));
            Marshal.FreeHGlobal(info);
        }
        cids.Add("594D92DCABEEABABE349C650F31FA89C");

        byte[] iCompBe = { 0xE8,0x31,0xFF,0x31,0xF2,0xD5,0x43,0x01,0x92,0x8E,0xBB,0xEE,0x25,0x69,0x78,0x02 };
        byte[] iProcBe = { 0x42,0x04,0x3F,0x99,0xB7,0xDA,0x45,0x3C,0xA5,0x69,0xE7,0x9D,0x9A,0xAE,0xC3,0x3D };
        List<string> iids = Formats(iCompBe);
        iids.AddRange(Formats(iProcBe));

        int calls = 0, hits = 0;
        IntPtr obj;
        foreach (string cid in cids)
        {
            foreach (string iid in iids)
            {
                IntPtr cp = Marshal.StringToHGlobalAnsi(cid);
                IntPtr ip = Marshal.StringToHGlobalAnsi(iid);
                calls++;
                int r = createStr(factory, cp, ip, out obj);
                if (r == 0 && obj != IntPtr.Zero)
                {
                    Console.WriteLine("HIT cid='" + cid + "' iid='" + iid + "' obj=0x" + obj.ToInt64().ToString("X"));
                    hits++;
                }
                Marshal.FreeHGlobal(cp); Marshal.FreeHGlobal(ip);
            }
        }
        Console.WriteLine(string.Format("calls={0} hits={1}", calls, hits));
    }
}
