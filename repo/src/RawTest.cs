using System;
using System.Runtime.InteropServices;

internal static class RawTest
{
    private static int Main()
    {
        Console.WriteLine("64bit process: " + Environment.Is64BitProcess);

        IntPtr vtbl = Marshal.AllocHGlobal(IntPtr.Size * 5);
        Console.WriteLine("vtbl = 0x" + vtbl.ToInt64().ToString("X"));
        for (int i = 0; i < 5; i++) Marshal.WriteIntPtr(vtbl, i * IntPtr.Size, (IntPtr)(0x1000 + i));
        for (int i = 0; i < 5; i++)
            Console.WriteLine("  raw slot " + i + " = 0x" + Marshal.ReadIntPtr(vtbl, i * IntPtr.Size).ToInt64().ToString("X"));

        IntPtr block = Marshal.AllocHGlobal(IntPtr.Size * 2);
        Marshal.WriteIntPtr(block, 0, vtbl);
        GCHandle h = GCHandle.Alloc(typeof(RawTest));
        Marshal.WriteIntPtr(block, 1, GCHandle.ToIntPtr(h));
        Console.WriteLine("block = 0x" + block.ToInt64().ToString("X") + " readback vtbl = 0x" + Marshal.ReadIntPtr(block).ToInt64().ToString("X"));

        // now delegate thunk
        ThunkDel del = Thunk;
        IntPtr fp = Marshal.GetFunctionPointerForDelegate(del);
        Console.WriteLine("thunk fp = 0x" + fp.ToInt64().ToString("X"));
        Marshal.WriteIntPtr(vtbl, 0, fp);
        IntPtr reread = Marshal.ReadIntPtr(vtbl);
        ThunkDel d2 = (ThunkDel)Marshal.GetDelegateForFunctionPointer(reread, typeof(ThunkDel));
        Console.WriteLine("calling thunk...");
        int r = d2(block, IntPtr.Zero, IntPtr.Zero);
        Console.WriteLine("thunk returned " + r);
        GC.KeepAlive(del);
        Console.WriteLine("RawTest done");
        return 0;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ThunkDel(IntPtr a, IntPtr b, IntPtr c);

    private static int Thunk(IntPtr a, IntPtr b, IntPtr c)
    {
        Console.WriteLine("  inside thunk a=0x" + a.ToInt64().ToString("X"));
        return 42;
    }
}
