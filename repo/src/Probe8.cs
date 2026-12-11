using System;
using System.Runtime.InteropServices;

// Probe 8: binary cid pointer + binary iid pointer, with FUnknown(0) as a diagnostic.
internal static class Probe8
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

    static byte[] Be(uint a, uint b, uint c, uint d)
    {
        byte[] r = new byte[16];
        uint[] v = { a, b, c, d };
        for (int g = 0; g < 4; g++)
        {
            r[g * 4 + 0] = (byte)(v[g] >> 24); r[g * 4 + 1] = (byte)(v[g] >> 16);
            r[g * 4 + 2] = (byte)(v[g] >> 8); r[g * 4 + 3] = (byte)v[g];
        }
        return r;
    }
    static byte[] Com(uint a, uint b, uint c, uint d)
    {
        byte[] r = new byte[16];
        uint[] v = { a, b, c, d };
        for (int g = 0; g < 4; g++)
        {
            r[g * 4 + 0] = (byte)(v[g] & 0xFF); r[g * 4 + 1] = (byte)((v[g] >> 8) & 0xFF);
            r[g * 4 + 2] = (byte)((v[g] >> 16) & 0xFF); r[g * 4 + 3] = (byte)(v[g] >> 24);
        }
        return r;
    }
    static string H(byte[] b) { string s = ""; foreach (byte x in b) s += x.ToString("X2"); return s; }

    static void Main(string[] args)
    {
        string path = args.Length > 0 ? args[0] : @"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3";
        IntPtr mod = LoadLibraryW(path);
        var getf = (GetFactoryFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(mod, "GetPluginFactory"), typeof(GetFactoryFn));
        IntPtr factory = getf();
        var cc = (CountClassesFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 4), typeof(CountClassesFn));
        int n = cc(factory);
        var gci = (GetClassInfoFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 5), typeof(GetClassInfoFn));
        var create = (CreateBinFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 6), typeof(CreateBinFn));

        byte[][] cids = new byte[n + 1][];
        for (int i = 0; i < n; i++)
        {
            IntPtr info = Marshal.AllocHGlobal(256);
            for (int k = 0; k < 256; k++) Marshal.WriteByte(info, k, 0xCC);
            gci(factory, i, info);
            cids[i] = new byte[16];
            Marshal.Copy(info, cids[i], 0, 16);
            Marshal.FreeHGlobal(info);
            Console.WriteLine("cid[" + i + "] = " + H(cids[i]));
        }
        cids[n] = new byte[] { 0x11,0x22,0x33,0x44,0x55,0x66,0x77,0x88,0x99,0xAA,0xBB,0xCC,0xDD,0xEE,0x11,0x22 };
        Console.WriteLine("cid[bogus] = " + H(cids[n]));

        string[] names = { "FUnknown", "IComponent", "IAudioProcessor", "IEditController", "IPlugView", "IPluginBase", "IHostApplication" };
        byte[][][] sets = {
            new byte[][] { Be(0,0,0xC0000000,0x46), Com(0,0,0xC0000000,0x46) },
            new byte[][] { Be(0xE831FF31,0xF2D54301,0x928EBBEE,0x25697802), Com(0xE831FF31,0xF2D54301,0x928EBBEE,0x25697802) },
            new byte[][] { Be(0x42043F99,0xB7DA453C,0xA569E79D,0x9AAEC33D), Com(0x42043F99,0xB7DA453C,0xA569E79D,0x9AAEC33D) },
            new byte[][] { Be(0xDCD7BBE3,0x7742448D,0xA874AACC,0x979C759E), Com(0xDCD7BBE3,0x7742448D,0xA874AACC,0x979C759E) },
            new byte[][] { Be(0x5BC32507,0xD06049EA,0xA6151B52,0x2B755B29), Com(0x5BC32507,0xD06049EA,0xA6151B52,0x2B755B29) },
            new byte[][] { Be(0x22888DDB,0x156E45AE,0x8358B348,0x08190625), Com(0x22888DDB,0x156E45AE,0x8358B348,0x08190625) },
            new byte[][] { Be(0x58E595CC,0xDB2D4969,0x8B6AAF8C,0x36A664E5), Com(0x58E595CC,0xDB2D4969,0x8B6AAF8C,0x36A664E5) },
        };

        for (int ci = 0; ci < cids.Length; ci++)
        {
            IntPtr cp = Marshal.AllocHGlobal(16); Marshal.Copy(cids[ci], 0, cp, 16);
            for (int si = 0; si < names.Length; si++)
            {
                for (int ord = 0; ord < 2; ord++)
                {
                    IntPtr ip = Marshal.AllocHGlobal(16); Marshal.Copy(sets[si][ord], 0, ip, 16);
                    IntPtr obj;
                    int r = create(factory, cp, ip, out obj);
                    if (r == 0 && obj != IntPtr.Zero)
                        Console.WriteLine(string.Format("HIT cid[{0}] iid={1}/{2} obj=0x{3:X}", ci, names[si], ord == 0 ? "BE" : "COM", obj.ToInt64()));
                    Marshal.FreeHGlobal(ip);
                }
            }
            Marshal.FreeHGlobal(cp);
        }
        Console.WriteLine("done");
    }
}
