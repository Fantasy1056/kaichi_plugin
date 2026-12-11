using System;
using System.Runtime.InteropServices;
using System.Text;

// Third probe: determine exact PClassInfo / PFactoryInfo layout and size empirically.
internal static class Probe3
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
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int IntPtrCall(IntPtr self, int index, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CountClassesFn(IntPtr self);

    static void Dump(IntPtr p, int len, string title)
    {
        byte[] buf = new byte[len];
        Marshal.Copy(p, buf, 0, len);
        Console.WriteLine(title);
        for (int row = 0; row < len; row += 16)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("  +{0:X4}: ", row);
            for (int i = 0; i < 16 && row + i < len; i++) sb.AppendFormat("{0:X2} ", buf[row + i]);
            sb.Append(" |");
            for (int i = 0; i < 16 && row + i < len; i++)
            {
                byte b = buf[row + i];
                sb.Append(b >= 32 && b < 127 ? (char)b : '.');
            }
            sb.Append('|');
            Console.WriteLine(sb.ToString());
        }
    }

    static IntPtr Call(IntPtr factory, int slot, int index, int bufSize, string title)
    {
        IntPtr buf = Marshal.AllocHGlobal(bufSize);
        for (int i = 0; i < bufSize; i++) Marshal.WriteByte(buf, i, 0xCC);
        var fn = (IntPtrCall)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, slot), typeof(IntPtrCall));
        int r = fn(factory, index, buf);
        Console.WriteLine(string.Format("{0} slot={1} index={2} -> {3}", title, slot, index, r));
        Dump(buf, Math.Min(bufSize, 320), "   bytes:");
        // detect how many bytes were written (non-0xCC region), from the start
        byte[] b = new byte[bufSize];
        Marshal.Copy(buf, b, 0, bufSize);
        int last = -1;
        for (int i = 0; i < bufSize; i++) if (b[i] != 0xCC) last = i;
        Console.WriteLine("   last written byte offset = " + last + " (struct size >= " + (last + 1) + ")");
        return buf;
    }

    static void Main(string[] args)
    {
        string path = args.Length > 0 ? args[0] : @"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3";
        IntPtr mod = LoadLibraryW(path);
        IntPtr gf = GetProcAddress(mod, "GetPluginFactory");
        var getf = (GetFactoryFn)Marshal.GetDelegateForFunctionPointer(gf, typeof(GetFactoryFn));
        IntPtr factory = getf();
        var cc = (CountClassesFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 4), typeof(CountClassesFn));
        int count = cc(factory);
        Console.WriteLine("countClasses = " + count);

        Console.WriteLine("\n########## getClassInfo (slot 5) ##########");
        for (int i = 0; i < count; i++) Call(factory, 5, i, 512, "getClassInfo[" + i + "]");

        Console.WriteLine("\n########## getClassInfo2 (slot 7) ##########");
        for (int i = 0; i < count; i++) Call(factory, 7, i, 512, "getClassInfo2[" + i + "]");

        Console.WriteLine("\n########## getClassInfoUnicode (slot 8) ##########");
        for (int i = 0; i < count; i++) Call(factory, 8, i, 1024, "getClassInfoW[" + i + "]");

        Console.WriteLine("\n########## getFactoryInfo (slot 3) ##########");
        Call(factory, 3, 0, 768, "getFactoryInfo");
        Console.WriteLine("\nDONE");
    }
}
