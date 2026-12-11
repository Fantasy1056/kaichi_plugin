using System;
using System.Runtime.InteropServices;

// Probe 11: call InitDll BEFORE GetPluginFactory (as the SDK module loader does), then test interfaces.
internal static class Probe11
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);

    static IntPtr Vtbl(IntPtr p, int slot) { return Marshal.ReadIntPtr(Marshal.ReadIntPtr(p), slot * IntPtr.Size); }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int InitDllFn();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr GetFactoryFn();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CountClassesFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetClassInfoFn(IntPtr self, int index, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateBinFn(IntPtr self, IntPtr cid, IntPtr iid, out IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int QIFn(IntPtr self, IntPtr iid, out IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int InitPluginFn(IntPtr self, IntPtr context);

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

    static IntPtr Alloc(byte[] b) { IntPtr p = Marshal.AllocHGlobal(b.Length); Marshal.Copy(b, 0, p, b.Length); return p; }

    static void Main()
    {
        IntPtr mod = LoadLibraryW(@"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3");
        IntPtr initP = GetProcAddress(mod, "InitDll");
        if (initP != IntPtr.Zero)
        {
            var init = (InitDllFn)Marshal.GetDelegateForFunctionPointer(initP, typeof(InitDllFn));
            int ir = init();
            Console.WriteLine("InitDll() -> " + ir);
        }
        var getf = (GetFactoryFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(mod, "GetPluginFactory"), typeof(GetFactoryFn));
        IntPtr factory = getf();
        var cc = (CountClassesFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 4), typeof(CountClassesFn));
        int n = cc(factory);
        var gci = (GetClassInfoFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 5), typeof(GetClassInfoFn));
        var create = (CreateBinFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 6), typeof(CreateBinFn));

        byte[] iidComp = Be(0xE831FF31, 0xF2D54301, 0x928EBBEE, 0x25697802);
        byte[] iidProc = Be(0x42043F99, 0xB7DA453C, 0xA569E79D, 0x9AAEC33D);
        byte[] iidCtrl = Be(0xDCD7BBE3, 0x7742448D, 0xA874AACC, 0x979C759E);
        byte[] iidBase = Be(0x22888DDB, 0x156E45AE, 0x8358B348, 0x08190625);
        byte[] iidConn = Be(0x70A4156F, 0x6E6E4026, 0x989148BF, 0x60D8D1);

        for (int i = 0; i < n; i++)
        {
            IntPtr info = Marshal.AllocHGlobal(256);
            for (int k = 0; k < 256; k++) Marshal.WriteByte(info, k, 0xCC);
            gci(factory, i, info);
            byte[] cid = new byte[16]; Marshal.Copy(info, cid, 0, 16);
            Marshal.FreeHGlobal(info);

            IntPtr cp = Alloc(cid);
            foreach (var pair in new[] {
                new { Name = "IComponent", Iid = iidComp },
                new { Name = "IAudioProcessor", Iid = iidProc },
                new { Name = "IEditController", Iid = iidCtrl },
                new { Name = "IPluginBase", Iid = iidBase } })
            {
                IntPtr ip = Alloc(pair.Iid);
                IntPtr obj; int r = create(factory, cp, ip, out obj);
                Console.WriteLine(string.Format("class {0} create(iid={1}) -> r={2} obj=0x{3:X}", i, pair.Name, r, obj.ToInt64()));
                Marshal.FreeHGlobal(ip);
            }
            Marshal.FreeHGlobal(cp);
        }
    }
}
