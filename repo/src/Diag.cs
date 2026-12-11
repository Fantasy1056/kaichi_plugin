using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SnapHost
{
    /// <summary>
    /// Step-by-step loader diagnostic. Run each mode as its own process so a native crash
    /// pinpoints the failing call; faults are reported with the faulting module offset.
    /// </summary>
    internal static class Diag
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct EXCEPTION_RECORD
        {
            public uint ExceptionCode;
            public uint ExceptionFlags;
            public IntPtr ExceptionRecord;
            public IntPtr ExceptionAddress;
            public uint NumberParameters;
            public uint Pad;
            public IntPtr P0, P1, P2, P3, P4, P5, P6, P7, P8, P9, P10, P11, P12, P13, P14;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UnhandledFilter(IntPtr info);

        [DllImport("kernel32")]
        private static extern IntPtr SetUnhandledExceptionFilter(IntPtr filter);

        private static StreamWriter log;
        private static IntPtr moduleBase;

        private static void L(string s)
        {
            Console.WriteLine(s);
            if (log != null) { log.WriteLine(s); log.Flush(); }
        }

        private static int CrashFilter(IntPtr info)
        {
            try
            {
                IntPtr rec = Marshal.ReadIntPtr(info);
                EXCEPTION_RECORD er = (EXCEPTION_RECORD)Marshal.PtrToStructure(rec, typeof(EXCEPTION_RECORD));
                long addr = er.ExceptionAddress.ToInt64();
                long rel = addr - moduleBase.ToInt64();
                string where = (rel >= 0 && rel < 0x2000000) ? ("plugin rva=0x" + rel.ToString("X")) : "outside plugin";
                L("!!! EXCEPTION code=0x" + er.ExceptionCode.ToString("X") + " addr=0x" + addr.ToString("X") + " (" + where + ")");
                if (er.NumberParameters > 0)
                    L("    param0=0x" + er.P0.ToInt64().ToString("X") + " param1=0x" + er.P1.ToInt64().ToString("X"));
            }
            catch { }
            return 0;
        }

        private const int C_Init = 3;
        private const int C_GetControllerClassId = 5;
        private const int C_GetBusCount = 7;
        private const int E_Init = 3;

        private static int Main(string[] args)
        {
            string mode = args.Length > 0 ? args[0] : "create";
            string plugin = args.Length > 1 ? args[1] : @"C:\Users\10998\Downloads\SNAP_Standalone\test\SNAP.vst3\Contents\x86_64-win\SNAP.vst3";
            if (!File.Exists(plugin)) plugin = @"C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3";

            log = new StreamWriter(@"C:\Users\10998\Downloads\SNAP_Standalone\bin\diag.log", false, Encoding.UTF8);
            log.AutoFlush = true;
            L("mode=" + mode);

            UnhandledFilter filter = new UnhandledFilter(CrashFilter);
            SetUnhandledExceptionFilter(Marshal.GetFunctionPointerForDelegate(filter));

            ComFacet.DebugLog = delegate(string s) { try { File.AppendAllText(@"C:\Users\10998\Downloads\SNAP_Standalone\bin\cb.log", s + "\r\n"); } catch { } };
            ComFacet.Trace = delegate(string s) { L("    [cb] " + s); };
            Vst3Host.Trace = delegate(string s) { L("  [host] " + s); };

            moduleBase = NativeMethods.LoadLibraryW(plugin);
            L("module=0x" + moduleBase.ToInt64().ToString("X"));
            IntPtr initDll = NativeMethods.GetProcAddress(moduleBase, "InitDll");
            if (initDll != IntPtr.Zero)
            {
                Fn_InitDll d = (Fn_InitDll)Marshal.GetDelegateForFunctionPointer(initDll, typeof(Fn_InitDll));
                L("InitDll=" + d());
            }

            Fn_GetPluginFactory gf = (Fn_GetPluginFactory)Marshal.GetDelegateForFunctionPointer(
                NativeMethods.GetProcAddress(moduleBase, "GetPluginFactory"), typeof(Fn_GetPluginFactory));
            IntPtr factory = gf();
            L("factory=0x" + factory.ToInt64().ToString("X"));

            IntPtr ci = Marshal.AllocHGlobal(512);
            for (int i = 0; i < 512; i++) Marshal.WriteByte(ci, i, 0);
            Vst3.Get<Fn_GetClassInfo>(factory, 5)(factory, 0, ci);
            byte[] cid = new byte[16];
            Marshal.Copy(ci, cid, 0, 16);
            L("cid0=" + Vst3.Hex(cid) + " cat='" + Vst3.ReadFixedString(IntPtr.Add(ci, 20), 32) + "'");

            IntPtr cidP = Vst3.Alloc(cid);
            IntPtr iidP = Vst3.Alloc(Iids.IComponent);
            IntPtr objP = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(objP, IntPtr.Zero);
            int r = Vst3.Get<Fn_CreateInstanceFactory>(factory, 6)(factory, cidP, iidP, objP);
            IntPtr component = Marshal.ReadIntPtr(objP);
            L("createInstance r=" + r + " component=0x" + component.ToInt64().ToString("X"));
            if (component == IntPtr.Zero) return 3;
            if (mode == "create") { L("DONE"); return 0; }

            ComGroup ctx = new ComGroup();
            HostApplicationFacet hostApp = new HostApplicationFacet(ctx, "SNAP Standalone");
            PlugInterfaceSupportFacet pis = new PlugInterfaceSupportFacet(ctx);
            L("hostApp=0x" + hostApp.Ptr.ToInt64().ToString("X"));

            if (mode == "selftest")
            {
                // exercise our own object through its vtable exactly like the plug-in would
                IntPtr qi = Vst3.Vtbl(hostApp.Ptr, 0); L("selftest qi=0x" + qi.ToInt64().ToString("X") + " block=0x" + hostApp.Ptr.ToInt64().ToString("X") + " vtbl=0x" + Marshal.ReadIntPtr(hostApp.Ptr).ToInt64().ToString("X"));
                Fn_Query q = (Fn_Query)Marshal.GetDelegateForFunctionPointer(qi, typeof(Fn_Query));
                IntPtr outObj = Marshal.AllocHGlobal(IntPtr.Size);
                IntPtr iidHost = Vst3.Alloc(Iids.IHostApplication);
                int qr = q(hostApp.Ptr, iidHost, outObj);
                L("selftest qI(IHostApplication) r=" + qr + " obj=0x" + Marshal.ReadIntPtr(outObj).ToInt64().ToString("X"));
                Fn_GetName gn = Vst3.Get<Fn_GetName>(hostApp.Ptr, 3);
                IntPtr nameBuf = Marshal.AllocHGlobal(128);
                int nr = gn(hostApp.Ptr, nameBuf);
                L("selftest getName r=" + nr + " name='" + Vst3.ReadFixedString(nameBuf, 128) + "'");
                L("selftest DONE");
                return 0;
            }

            IntPtr contextPtr = mode == "initnull" ? IntPtr.Zero : hostApp.Ptr;
            L("calling initialize(context=0x" + contextPtr.ToInt64().ToString("X") + ")");
            int ir = Vst3.Get<Fn_Init>(component, C_Init)(component, contextPtr);
            L("initialize -> " + ir);
            if (mode == "initnull" || mode == "inithost") { L("DONE"); return 0; }            if (mode == "params")
            {
                IntPtr iidE2 = Vst3.Alloc(Iids.IEditController);
                IntPtr objE2 = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(objE2, IntPtr.Zero);
                IntPtr cidBuf2 = Marshal.AllocHGlobal(16);
                for (int i = 0; i < 16; i++) Marshal.WriteByte(cidBuf2, i, 0);
                Vst3.Get<Fn_TuidOut>(component, C_GetControllerClassId)(component, cidBuf2);
                Vst3.Get<Fn_CreateInstanceFactory>(factory, 6)(factory, cidBuf2, iidE2, objE2);
                IntPtr ctrl = Marshal.ReadIntPtr(objE2);
                L("controller=0x" + ctrl.ToInt64().ToString("X"));
                Vst3.Get<Fn_Init>(ctrl, E_Init)(ctrl, hostApp.Ptr);
                int pc = Vst3.Get<Fn_GetParameterCount>(ctrl, 8)(ctrl);
                L("params=" + pc);
                Fn_GetParameterInfo gi = Vst3.Get<Fn_GetParameterInfo>(ctrl, 9);
                Fn_ParamValue gn = Vst3.Get<Fn_ParamValue>(ctrl, 14);
                Fn_SetParamNormalized sn = Vst3.Get<Fn_SetParamNormalized>(ctrl, 15);
                IntPtr ib = Marshal.AllocHGlobal(792);
                for (int i = 0; i < Math.Min(pc, 6); i++)
                {
                    for (int b = 0; b < 792; b++) Marshal.WriteByte(ib, b, 0);
                    gi(ctrl, i, ib);
                    uint id = (uint)Marshal.ReadInt32(ib, 0);
                    string title = Vst3.ReadFixedString16(IntPtr.Add(ib, 4), 128);
                    double v0 = gn(ctrl, id);
                    sn(ctrl, id, 0.25);
                    double v1 = gn(ctrl, id);
                    L(string.Format("  id={0} '{1}' read={2:0.0000} afterSet(0.25)={3:0.0000}", id, title, v0, v1));
                }
                L("DONE params");
                return 0;
            }


            IntPtr cidBuf = Marshal.AllocHGlobal(16);
            for (int i = 0; i < 16; i++) Marshal.WriteByte(cidBuf, i, 0);
            int cr = Vst3.Get<Fn_TuidOut>(component, C_GetControllerClassId)(component, cidBuf);
            L("getControllerClassId r=" + cr);

            IntPtr iidE = Vst3.Alloc(Iids.IEditController);
            IntPtr objE = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(objE, IntPtr.Zero);
            int r2 = Vst3.Get<Fn_CreateInstanceFactory>(factory, 6)(factory, cidBuf, iidE, objE);
            IntPtr controller = Marshal.ReadIntPtr(objE);
            L("create controller r=" + r2 + " ptr=0x" + controller.ToInt64().ToString("X"));

            if (controller != IntPtr.Zero)
            {
                L("controller initialize...");
                int ir2 = Vst3.Get<Fn_Init>(controller, E_Init)(controller, hostApp.Ptr);
                L("controller initialize -> " + ir2);
                int pc = Vst3.Get<Fn_GetParameterCount>(controller, 8)(controller);
                L("parameter count = " + pc);
            }
            L("DONE " + mode);
            return 0;
        }
    }
}

