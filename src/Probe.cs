using System;
using System.Runtime.InteropServices;
using System.Text;

// Minimal probe: load the VST3 DLL and interrogate IPluginFactory.
// Purpose: prove that C# (C# 5 / .NET 4.8) can talk to this plugin's COM-style vtables.
internal static class Probe
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct TUID { public uint a, b, c, d; }

    [StructLayout(LayoutKind.Sequential)]
    public struct FactoryInfo { public IntPtr vendor, url, email; public int flags; }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClassInfo
    {
        public int cardinality;
        public TUID cid;
        public int categorySize;
        public IntPtr category;
        public int nameSize;
        public IntPtr name;
        public uint classFlags;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);

    static IntPtr Vtbl(IntPtr p, int slot)
    {
        IntPtr vt = Marshal.ReadIntPtr(p);
        return Marshal.ReadIntPtr(vt, slot * IntPtr.Size);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint ReleaseFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint AddRefFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetFactoryInfoFn(IntPtr self, out FactoryInfo info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CountClassesFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetClassInfoFn(IntPtr self, int index, out ClassInfo info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetClassInfo2Fn(IntPtr self, int index, int classFlags);

    static string PtrToStr(IntPtr p)
    {
        return p == IntPtr.Zero ? "(null)" : Marshal.PtrToStringAnsi(p);
    }

    static string TuidText(TUID t)
    {
        // VST3 prints FUID as 4 groups of 8 hex chars.
        return string.Format("{0:X8}{1:X8}{2:X8}{3:X8}", t.a, t.b, t.c, t.d);
    }

    static void Main(string[] args)
    {
        string path = args.Length > 0 ? args[0] : @"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3";
        Console.WriteLine("LoadLibrary: " + path);
        IntPtr mod = LoadLibraryW(path);
        if (mod == IntPtr.Zero)
        {
            Console.WriteLine("LoadLibrary FAILED, win32 error " + Marshal.GetLastWin32Error());
            return;
        }
        Console.WriteLine("module base  = 0x" + mod.ToInt64().ToString("X"));

        IntPtr initDll = GetProcAddress(mod, "InitDll");
        IntPtr exitDll = GetProcAddress(mod, "ExitDll");
        IntPtr getFactory = GetProcAddress(mod, "GetPluginFactory");
        IntPtr dllGetClassObject = GetProcAddress(mod, "DllGetClassObject");
        Console.WriteLine("InitDll          = 0x" + initDll.ToInt64().ToString("X"));
        Console.WriteLine("ExitDll          = 0x" + exitDll.ToInt64().ToString("X"));
        Console.WriteLine("GetPluginFactory = 0x" + getFactory.ToInt64().ToString("X"));
        Console.WriteLine("DllGetClassObject= 0x" + dllGetClassObject.ToInt64().ToString("X"));
        if (initDll != IntPtr.Zero)
        {
            var init = (InitFn)Marshal.GetDelegateForFunctionPointer(initDll, typeof(InitFn));
            Console.WriteLine("InitDll() -> " + init());
        }
        if (getFactory == IntPtr.Zero) { Console.WriteLine("no GetPluginFactory, aborting"); return; }

        var gf = (GetFactoryFn)Marshal.GetDelegateForFunctionPointer(getFactory, typeof(GetFactoryFn));
        IntPtr factory = gf();
        Console.WriteLine("factory = 0x" + factory.ToInt64().ToString("X"));
        if (factory == IntPtr.Zero) return;

        Console.WriteLine();
        Console.WriteLine("--- IPluginFactory slots ---");
        for (int i = 0; i < 8; i++)
            Console.WriteLine(string.Format("  slot {0}: 0x{1:X}", i, Vtbl(factory, i).ToInt64()));

        var gfi = (GetFactoryInfoFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 3), typeof(GetFactoryInfoFn));
        FactoryInfo fi;
        int r = gfi(factory, out fi);
        Console.WriteLine();
        Console.WriteLine("getFactoryInfo -> " + r);
        Console.WriteLine("  vendor = " + PtrToStr(fi.vendor));
        Console.WriteLine("  url    = " + PtrToStr(fi.url));
        Console.WriteLine("  email  = " + PtrToStr(fi.email));
        Console.WriteLine("  flags  = 0x" + fi.flags.ToString("X"));

        var cc = (CountClassesFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 4), typeof(CountClassesFn));
        int count = cc(factory);
        Console.WriteLine();
        Console.WriteLine("countClasses -> " + count);

        var gci = (GetClassInfoFn)Marshal.GetDelegateForFunctionPointer(Vtbl(factory, 5), typeof(GetClassInfoFn));
        for (int i = 0; i < count; i++)
        {
            ClassInfo ci;
            int rr = gci(factory, i, out ci);
            Console.WriteLine(string.Format("  [{0}] r={1} card={2} cid={3} category='{4}' name='{5}' flags=0x{6:X}",
                i, rr, ci.cardinality, TuidText(ci.cid), PtrToStr(ci.category), PtrToStr(ci.name), ci.classFlags));
        }
        Console.WriteLine();
        Console.WriteLine("PROBE OK");
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int InitFn();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr GetFactoryFn();
}
