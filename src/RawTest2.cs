using System;
using System.Runtime.InteropServices;

internal static class RawTest2
{
    private static void Show(string label, IntPtr block)
    {
        Console.WriteLine(label + " block[0]=0x" + Marshal.ReadIntPtr(block, 0).ToInt64().ToString("X") +
                          " block[1]=0x" + Marshal.ReadIntPtr(block, IntPtr.Size).ToInt64().ToString("X"));
    }

    private static int Main()
    {
        Console.WriteLine("64bit: " + Environment.Is64BitProcess);
        IntPtr vtbl = Marshal.AllocHGlobal(IntPtr.Size * 5);
        for (int i = 0; i < 5; i++) Marshal.WriteIntPtr(vtbl, i * IntPtr.Size, (IntPtr)(0x1000 + i));
        Console.WriteLine("vtbl=0x" + vtbl.ToInt64().ToString("X"));

        IntPtr block = Marshal.AllocHGlobal(IntPtr.Size * 2);
        Console.WriteLine("block=0x" + block.ToInt64().ToString("X"));
        Show("initial ", block);

        Marshal.WriteIntPtr(block, 0, vtbl);
        Show("after w0", block);

        GCHandle h = GCHandle.Alloc(typeof(RawTest2));
        IntPtr hp = GCHandle.ToIntPtr(h);
        Console.WriteLine("handle=0x" + hp.ToInt64().ToString("X"));
        Show("after gh", block);

        Marshal.WriteIntPtr(block, IntPtr.Size, hp);
        Show("after w1", block);

        int n = 50;
        IntPtr[] spray = new IntPtr[n];
        for (int i = 0; i < n; i++) spray[i] = Marshal.AllocHGlobal(32);
        GC.KeepAlive(spray);
        Show("after spray", block);

        Console.WriteLine("done");
        return 0;
    }
}
