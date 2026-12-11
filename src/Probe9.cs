using System;
using System.Runtime.InteropServices;

// Probe 9: create the component, then enumerate which interfaces its queryInterface accepts.
internal static class Probe9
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

        string[,] table = {
            {"FUnknown","0000000000000000C000000000000046"},
            {"IPluginBase","22888DDB156E45AE8358B34808190625"},
            {"IComponent","E831FF31F2D54301928EBBEE25697802"},
            {"IAudioProcessor","42043F99B7DA453CA569E79D9AAEC33D"},
            {"IEditController","DCD7BBE37742448DA874AACC979C759E"},
            {"IEditController2","7F4EFE59F3204967AC27A3AEAFB63038"},
            {"IConnectionPoint","70A4156F6E6E4026989148BFAA60D8D1"},
            {"IPlugView","5BC32507D06049EAA6151B522B755B29"},
            {"IPlugFrame","367FAF01AFA946938D4DA2A0ED0882A3"},
            {"IMessage","936F033BC6C047DBBB0882F813C1E613"},
            {"IAttributeList","1E5F0AEB2C9F4BA3ABE7D2E1F8A1D0D4"},
            {"IParameterChanges","A47796630BB64A56B44384A8466FEB9D"},
            {"IEventList","3A2C4214346349FEB2C4F397B9695A44"},
            {"IUnitInfo","3D4BD6B5913A4FD2A886E768A5EB92C1"},
            {"IMidiMapping","DF0FF9F749B74669B63AB7327ADBF5E5"},
            {"IProcessContextRequirements","2A654303EF764E3D95B5FE83730EF6D0"},
            {"IAudioPresentationLatency","309ECE78EB7D4FAE8B2225D909FD08B6"},
            {"IPlugInterfaceSupport","0E4B9C7F10034F4D8B8D8F0E5C0F0B19"},
            {"IHostApplication","58E595CCDB2D49698B6AAF8C36A664E5"},
            {"IComponentHandler","93A0BEA30BD045DB8E890B0CC1E46AC6"},
            {"IComponentHandler2","F040B4B3A36045ECABCDC045B4D5A2CC"},
            {"IEditControllerHostEditing","C127120870594098B9DD34B36BB0195E"},
            {"IMidiLearn","8C0E1B0D1D1D4C3F9F3A6A6F4B1C2D3E"},
        };

        for (int i = 0; i < n; i++)
        {
            IntPtr info = Marshal.AllocHGlobal(256);
            for (int k = 0; k < 256; k++) Marshal.WriteByte(info, k, 0xCC);
            gci(factory, i, info);
            byte[] cid = new byte[16];
            Marshal.Copy(info, cid, 0, 16);
            Marshal.FreeHGlobal(info);

            IntPtr cp = Marshal.AllocHGlobal(16); Marshal.Copy(cid, 0, cp, 16);
            IntPtr fuid = Marshal.AllocHGlobal(16); Marshal.Copy(Be(0, 0, 0xC0000000, 0x46), 0, fuid, 16);
            IntPtr obj;
            int r = create(factory, cp, fuid, out obj);
            Console.WriteLine(string.Format("class {0} create -> r={1} obj=0x{2:X}", i, r, obj.ToInt64()));
            if (r == 0 && obj != IntPtr.Zero)
            {
                var qi = (QIFn)Marshal.GetDelegateForFunctionPointer(Vtbl(obj, 0), typeof(QIFn));
                for (int t = 0; t < table.GetLength(0); t++)
                {
                    byte[] iid = new byte[16];
                    string hex = table[t, 1];
                    for (int b = 0; b < 16; b++) iid[b] = Convert.ToByte(hex.Substring(b * 2, 2), 16);
                    IntPtr ip = Marshal.AllocHGlobal(16); Marshal.Copy(iid, 0, ip, 16);
                    IntPtr q;
                    int qr = qi(obj, ip, out q);
                    if (qr == 0 && q != IntPtr.Zero) Console.WriteLine("   supports " + table[t, 0]);
                    Marshal.FreeHGlobal(ip);
                }
            }
            Marshal.FreeHGlobal(cp); Marshal.FreeHGlobal(fuid);
        }
    }
}
