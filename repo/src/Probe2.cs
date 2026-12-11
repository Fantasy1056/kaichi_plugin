using System;
using System.Runtime.InteropServices;
using System.Text;

// Second probe: dump raw memory written by getFactoryInfo / getClassInfo to learn exact layouts.
internal static class Probe2
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct TUID { public uint a, b, c, d; }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);

    static IntPtr Vtbl(IntPtr p, int slot)
    {
        IntPtr vt = Marshal.ReadIntPtr(p);
        return Marshal.ReadIntPtr(vt, slot * IntPtr.Size);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetFactoryInfoFn(IntPtr self, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CountClassesFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetClassInfoFn(IntPtr self, int index, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr GetFactoryFn();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint AddRefFn(IntPtr self);

    static string HexDump(IntPtr p, int len)
    {
        byte[] buf = new byte[len];
        Marshal.Copy(p, buf, 0, len);
        StringBuilder sb = new StringBuilder();
        for (int row = 0; row < len; row += 16)
        {
            sb.AppendFormat("    +{0:X2}: ", row);
            for (int i = 0; i < 16 && row + i < len; i++) sb.AppendFormat("{0:X2} ", buf[row + i]);
            sb.Append("  |");
            for (int i = 0; i < 16 && row + i < len; i++)
            {
                byte b = buf[row + i];
                sb.Append(b >= 32 && b < 127 ? (char)b : '.');
            }
            sb.AppendLine("|");
        }
        return sb.ToString();
    }

    static void Main(string[] args)
    {
        string path = args.Length > 0 ? args[0] : @"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3";
        IntPtr mod = LoadLibraryW(path);
        IntPtr gf = GetProcAddress(mod, "GetPluginFactory");
        var getf = (GetFactoryFn)Marshal.GetDelegateForFunctionPointer(gf, typeof(GetFactoryFn));
        IntPtr factory = getf();
        Console.WriteLine("factory = 0x" + factory.ToInt64().ToString("X"));
        Console.WriteLine("vtable  = 0x" + Marshal.ReadIntPtr(factory).ToInt64().ToString("X"));

        IntPtr fi = Marshal.AllocHGlobal(64);
        for (int i = 0; i < 64; i++) Marshal.WriteByte(fi, i, 0xCC);
        var gfi = (GetFactoryInfoFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 3), typeof(GetFactoryInfoFn));
        int r = gfi(factory, fi);
        Console.WriteLine("\ngetFactoryInfo -> " + r + "  raw bytes:");
        Console.Write(HexDump(fi, 64));

        var cc = (CountClassesFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 4), typeof(CountClassesFn));
        int count = cc(factory);
        Console.WriteLine("\ncountClasses -> " + count);

        var gci = (GetClassInfoFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 5), typeof(GetClassInfoFn));
        IntPtr ci = Marshal.AllocHGlobal(128);
        for (int i = 0; i < count; i++)
        {
            for (int k = 0; k < 128; k++) Marshal.WriteByte(ci, k, 0xCC);
            int rr = gci(factory, i, ci);
            Console.WriteLine(string.Format("\ngetClassInfo({0}) -> {1}  raw bytes:", i, rr));
            Console.Write(HexDump(ci, 96));
            // Interpret assuming: int32 card | TUID(16) | int32 catSize | char* cat | int32 nameSize | char* name | uint32 flags
            Console.WriteLine(string.Format("  card={0}  ptr@24=0x{1:X}  catSize={2}  ptr@40=0x{3:X}  nameSize={4}  flags={5}",
                Marshal.ReadInt32(ci, 0),
                Marshal.ReadIntPtr(ci, 24).ToInt64(),
                Marshal.ReadInt32(ci, 20),
                Marshal.ReadIntPtr(ci, 40).ToInt64(),
                Marshal.ReadInt32(ci, 32),
                Marshal.ReadInt32(ci, 48)));
            IntPtr s1 = Marshal.ReadIntPtr(ci, 24);
            IntPtr s2 = Marshal.ReadIntPtr(ci, 40);
            if (s1 != IntPtr.Zero) Console.WriteLine("   str@24 = '" + Marshal.PtrToStringAnsi(s1) + "'");
            if (s2 != IntPtr.Zero) Console.WriteLine("   str@40 = '" + Marshal.PtrToStringAnsi(s2) + "'");
        }
        Console.WriteLine("\nDONE");
    }
}
