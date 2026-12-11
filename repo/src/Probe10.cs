using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

// Probe 10: inspect created component object, its vtable, and its queryInterface code.
internal static class Probe10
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

    static byte[] file = System.IO.File.ReadAllBytes(@"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3");
    static IntPtr moduleBase;

    static int RvaToFile(int rva)
    {
        if (rva >= 0x1000 && rva < 0x1000 + 5661184) return 0x400 + (rva - 0x1000);
        if (rva >= 0x568000 && rva < 0x568000 + 26058240) return 0x566000 + (rva - 0x568000);
        if (rva >= 0x1E42000 && rva < 0x1E42000 + 169472) return 0x1E3D000 + (rva - 0x1E42000);
        return -1;
    }

    static void Main()
    {
        IntPtr mod = LoadLibraryW(@"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3");
        moduleBase = mod;
        var getf = (GetFactoryFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(mod, "GetPluginFactory"), typeof(GetFactoryFn));
        IntPtr factory = getf();
        var cc = (CountClassesFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 4), typeof(CountClassesFn));
        int n = cc(factory);
        var gci = (GetClassInfoFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 5), typeof(GetClassInfoFn));
        var create = (CreateBinFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 6), typeof(CreateBinFn));

        IntPtr info = Marshal.AllocHGlobal(256);
        for (int k = 0; k < 256; k++) Marshal.WriteByte(info, k, 0xCC);
        gci(factory, 0, info);
        byte[] cid = new byte[16]; Marshal.Copy(info, cid, 0, 16);

        IntPtr cp = Marshal.AllocHGlobal(16); Marshal.Copy(cid, 0, cp, 16);
        byte[] fu = { 0,0,0,0,0,0,0,0,0xC0,0,0,0,0,0,0,0x46 };
        IntPtr fp = Marshal.AllocHGlobal(16); Marshal.Copy(fu, 0, fp, 16);
        IntPtr obj; int r = create(factory, cp, fp, out obj);
        Console.WriteLine("create r=" + r + " obj=0x" + obj.ToInt64().ToString("X"));

        Console.WriteLine("=== object memory (0x80 bytes) ===");
        byte[] mem = new byte[0x80];
        Marshal.Copy(obj, mem, 0, 0x80);
        for (int row = 0; row < 0x80; row += 16)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("+{0:X2}: ", row);
            for (int i = 0; i < 16; i++) sb.AppendFormat("{0:X2} ", mem[row + i]);
            Console.WriteLine(sb.ToString());
        }

        IntPtr vt = Marshal.ReadIntPtr(obj);
        Console.WriteLine("vtable = 0x" + vt.ToInt64().ToString("X") + "  rva=0x" + (vt.ToInt64() - mod.ToInt64()).ToString("X"));
        Console.WriteLine("=== vtable entries ===");
        for (int slot = 0; slot < 30; slot++)
        {
            IntPtr fn = Marshal.ReadIntPtr(vt, slot * IntPtr.Size);
            long rva = fn.ToInt64() - mod.ToInt64();
            if (rva < 0 || rva > 0x600000) { Console.WriteLine(string.Format("  slot {0}: 0x{1:X} (outside .text)", slot, fn.ToInt64())); continue; }
            Console.WriteLine(string.Format("  slot {0,2}: rva=0x{1:X6} fileOff=0x{2:X}", slot, rva, RvaToFile((int)rva)));
        }

        // qI code
        IntPtr qi = Marshal.ReadIntPtr(vt);
        int qiRva = (int)(qi.ToInt64() - mod.ToInt64());
        int qiOff = RvaToFile(qiRva);
        Console.WriteLine("=== queryInterface code at 0x" + qiOff.ToString("X") + " ===");
        Dump(qiOff, 400);

        // scan for 8-byte immediates (movabs reg, imm64) => candidate IID halves
        Console.WriteLine("=== movabs imm64 candidates in qI ===");
        List<ulong> imms = new List<ulong>();
        for (int i = 0; i < 400 - 10; i++)
        {
            byte b = file[qiOff + i];
            int off = 0;
            if (b == 0x48) off = 0; else if (b == 0x49) off = 0; else continue;
            byte op = file[qiOff + i + 1];
            if (op >= 0xB8 && op <= 0xBF)
            {
                ulong v = BitConverter.ToUInt64(file, qiOff + i + 2);
                imms.Add(v);
            }
        }
        foreach (ulong v in imms) Console.WriteLine("  imm = 0x" + v.ToString("X16"));
        if (imms.Count >= 2)
            for (int i = 0; i + 1 < imms.Count; i += 2)
                Console.WriteLine("  pair => " + imms[i].ToString("X16") + imms[i + 1].ToString("X16"));
    }

    static void Dump(int off, int len)
    {
        for (int row = off; row < off + len; row += 16)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("+{0:X4}: ", row - off);
            for (int i = 0; i < 16; i++) sb.AppendFormat("{0:X2} ", file[row + i]);
            sb.Append(" |");
            for (int i = 0; i < 16; i++) { byte b = file[row + i]; sb.Append(b >= 32 && b < 127 ? (char)b : '.'); }
            sb.Append('|');
            Console.WriteLine(sb.ToString());
        }
    }
}
