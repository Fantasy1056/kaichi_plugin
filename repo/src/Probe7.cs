using System;
using System.Runtime.InteropServices;
using System.Text;

// Probe 7: locate the factory vtable and dump createInstance machine code for analysis.
internal static class Probe7
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr GetModuleHandleW(string name);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr GetFactoryFn();

    static byte[] file = System.IO.File.ReadAllBytes(@"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3");

    static int RvaToFile(int rva)
    {
        // sections known from PE dump
        if (rva >= 0x1000 && rva < 0x1000 + 5661184) return 0x400 + (rva - 0x1000);
        if (rva >= 0x568000 && rva < 0x568000 + 26058240) return 0x566000 + (rva - 0x568000);
        if (rva >= 0x1E42000 && rva < 0x1E42000 + 169472) return 0x1E3D000 + (rva - 0x1E42000);
        return -1;
    }

    static void Main(string[] args)
    {
        string path = args.Length > 0 ? args[0] : @"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3";
        IntPtr mod = LoadLibraryW(path);
        var getf = (GetFactoryFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(mod, "GetPluginFactory"), typeof(GetFactoryFn));
        IntPtr factory = getf();
        IntPtr vt = Marshal.ReadIntPtr(factory);
        Console.WriteLine("module base = 0x" + mod.ToInt64().ToString("X"));
        Console.WriteLine("factory     = 0x" + factory.ToInt64().ToString("X"));
        Console.WriteLine("vtable      = 0x" + vt.ToInt64().ToString("X"));

        for (int i = 0; i < 10; i++)
        {
            IntPtr fn = Marshal.ReadIntPtr(vt, i * IntPtr.Size);
            long rva = fn.ToInt64() - mod.ToInt64();
            Console.WriteLine(string.Format("  slot {0}: 0x{1:X}  rva=0x{2:X}  fileOff=0x{3:X}", i, fn.ToInt64(), rva, RvaToFile((int)rva)));
        }

        // dump createInstance (slot 6)
        IntPtr cif = Marshal.ReadIntPtr(vt, 6 * IntPtr.Size);
        int cifRva = (int)(cif.ToInt64() - mod.ToInt64());
        int cifOff = RvaToFile(cifRva);
        Console.WriteLine("\n=== createInstance at file offset 0x" + cifOff.ToString("X") + " ===");
        Dump(cifOff, 320);
    }

    static void Dump(int off, int len)
    {
        for (int row = off; row < off + len; row += 16)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("+{0:X4}: ", row - off);
            for (int i = 0; i < 16; i++) sb.AppendFormat("{0:X2} ", file[row + i]);
            sb.Append(" |");
            for (int i = 0; i < 16; i++)
            {
                byte b = file[row + i];
                sb.Append(b >= 32 && b < 127 ? (char)b : '.');
            }
            sb.Append('|');
            Console.WriteLine(sb.ToString());
        }
    }
}
