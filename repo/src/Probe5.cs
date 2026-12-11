using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

// Probe 5: brute-force the createInstance contract (cid window x cid form x iid byte order).
internal static class Probe5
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
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateBinFn(IntPtr self, IntPtr cid, IntPtr iid, out IntPtr obj);

    static string RawHex(byte[] b) { StringBuilder s = new StringBuilder(); foreach (byte x in b) s.Append(x.ToString("X2")); return s.ToString(); }
    static string DwordBeHex(byte[] b)
    {
        StringBuilder s = new StringBuilder();
        for (int g = 0; g < 16; g += 4) for (int i = 3; i >= 0; i--) s.Append(b[g + i].ToString("X2"));
        return s.ToString();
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
        IntPtr info = Marshal.AllocHGlobal(256);
        for (int i = 0; i < 256; i++) Marshal.WriteByte(info, i, 0xCC);
        gci(factory, 0, info);
        byte[] raw = new byte[64];
        Marshal.Copy(info, raw, 0, 64);

        var createStr = (CreateStrFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 6), typeof(CreateStrFn));
        var createBin = (CreateBinFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 6), typeof(CreateBinFn));

        // iid candidates (IComponent and IAudioProcessor), both byte orders
        Dictionary<string, byte[]> iids = new Dictionary<string, byte[]>();
        iids["IComponent/BE"] = new byte[] { 0xE8,0x31,0xFF,0x31,0xF2,0xD5,0x43,0x01,0x92,0x8E,0xBB,0xEE,0x25,0x69,0x78,0x02 };
        iids["IComponent/LE"] = new byte[] { 0x31,0xFF,0x31,0xE8,0x01,0x43,0xD5,0xF2,0xEE,0xBB,0x8E,0x92,0x02,0x78,0x69,0x25 };
        iids["IAudioProc/BE"] = new byte[] { 0x42,0x04,0x3F,0x99,0xB7,0xDA,0x45,0x3C,0xA5,0x69,0xE7,0x9D,0x9A,0xAE,0xC3,0x3D };
        iids["IAudioProc/LE"] = new byte[] { 0x99,0x3F,0x04,0x42,0x3C,0x45,0xDA,0xB7,0x9D,0xE7,0x69,0xA5,0x3D,0xC3,0xAE,0x9A };

        int[] windows = { 0, 2, 4, 6, 8, 10, 12, 16, 20 };
        int hits = 0, calls = 0;

        foreach (int w in windows)
        {
            byte[] cid = new byte[16];
            Array.Copy(raw, w, cid, 0, 16);
            IntPtr cidBin = Marshal.AllocHGlobal(16); Marshal.Copy(cid, 0, cidBin, 16);
            string sRaw = RawHex(cid), sBe = DwordBeHex(cid);
            IntPtr cidStrRaw = Marshal.StringToHGlobalAnsi(sRaw);
            IntPtr cidStrBe = Marshal.StringToHGlobalAnsi(sBe);

            foreach (KeyValuePair<string, byte[]> kv in iids)
            {
                IntPtr iidBin = Marshal.AllocHGlobal(16); Marshal.Copy(kv.Value, 0, iidBin, 16);
                IntPtr iidStr = Marshal.StringToHGlobalAnsi(RawHex(kv.Value));
                IntPtr obj;

                calls++; int r1 = createBin(factory, cidBin, iidBin, out obj);
                if (r1 == 0 && obj != IntPtr.Zero) { Console.WriteLine("HIT bin  win=" + w + " iid=" + kv.Key + " obj=0x" + obj.ToInt64().ToString("X") + " cid=" + sRaw); hits++; }

                calls++; int r2 = createStr(factory, cidStrRaw, iidStr, out obj);
                if (r2 == 0 && obj != IntPtr.Zero) { Console.WriteLine("HIT strRaw win=" + w + " iid=" + kv.Key + " cid=" + sRaw); hits++; }

                calls++; int r3 = createStr(factory, cidStrBe, iidStr, out obj);
                if (r3 == 0 && obj != IntPtr.Zero) { Console.WriteLine("HIT strBE win=" + w + " iid=" + kv.Key + " cid=" + sBe); hits++; }

                Marshal.FreeHGlobal(iidBin); Marshal.FreeHGlobal(iidStr);
            }
            Marshal.FreeHGlobal(cidBin); Marshal.FreeHGlobal(cidStrRaw); Marshal.FreeHGlobal(cidStrBe);
        }
        Console.WriteLine(string.Format("calls={0} hits={1}", calls, hits));

        // Also dump the 64 raw bytes so we can see the true offsets
        Console.WriteLine("raw[0..63]: " + BitConverter.ToString(raw).Replace("-", ""));
    }
}
