using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace SnapHost
{
    internal static class NativeMethods
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32", SetLastError = true)]
        public static extern bool FreeLibrary(IntPtr module);
        [DllImport("kernel32", SetLastError = true)]
        public static extern IntPtr GetProcAddress(IntPtr module, string name);
    }

    internal sealed class ParamDesc
    {
        public uint Id;
        public string Title;
        public string Units;
        public int StepCount;
        public double DefaultValue;
        public int Flags;
        public bool IsReadOnly { get { return (Flags & 2) != 0; } }
    }

    /// <summary>
    /// Hosts exactly one VST3 plug-in: loads the module, wires the host callbacks,
    /// configures buses, drives process() and embeds the plug-in editor view.
    /// </summary>
    internal sealed class Vst3Host : IDisposable
    {
        // ---- vtable slot constants (VST 3.8.0) ----
        private const int C_Init = 3, C_Terminate = 4, C_GetControllerClassId = 5;
        private const int C_GetBusCount = 7, C_GetBusInfo = 8, C_ActivateBus = 10;
        private const int C_SetActive = 11, C_SetState = 12, C_GetState = 13;

        private const int P_SetBusArrangements = 3, P_GetBusArrangement = 4;
        private const int P_GetLatency = 6, P_SetupProcessing = 7, P_SetProcessing = 8, P_Process = 9;

        private const int E_Init = 3, E_Terminate = 4, E_SetComponentState = 5, E_SetState = 6, E_GetState = 7;
        private const int E_GetParameterCount = 8, E_GetParameterInfo = 9;
        private const int E_GetParamNormalized = 14, E_SetParamNormalized = 15;
        private const int E_SetComponentHandler = 16, E_CreateView = 17;

        private const int V_IsPlatformSupported = 3, V_Attached = 4, V_Removed = 5;
        private const int V_GetSize = 9, V_OnSize = 10, V_SetFrame = 12, V_CanResize = 13;

        private const int CP_Connect = 3, CP_Disconnect = 4;

        private const int F_CountClasses = 4, F_GetClassInfo = 5, F_CreateInstance = 6, F_GetClassInfo2 = 7;

        // ---- module / plug-in ----
        private IntPtr module;
        private IntPtr factory;
        private IntPtr component;
        private IntPtr processor;
        private IntPtr controller;
        private IntPtr componentCp;
        private IntPtr controllerCp;
        private IntPtr view;
        private IntPtr viewName;
        private IntPtr hwndType;

        // ---- host objects ----
        private HostApplicationFacet hostApp;
        private PlugInterfaceSupportFacet plugInterfaceSupport;
        private ComponentHandlerFacet componentHandler;
        private ComponentHandler2Facet componentHandler2;
        private PlugFrameFacet plugFrame;
        private ParamChangesFacet paramChanges;
        private EventListFacet eventList;
        private HandlerCallbacks handlerCallbacks;

        // ---- native scratch memory ----
        private IntPtr inBusArray, outBusArray, processDataPtr, contextPtr;
        private IntPtr inChanArray, outChanArray;
        private IntPtr[] inBuffers = new IntPtr[0];
        private IntPtr[] outBuffers = new IntPtr[0];
        private IntPtr classInfoBuffer;
        private IntPtr busInfoBuffer;

        // ---- cached delegates (hot path) ----
        private Fn_Process processFn;
        private Fn_SetProcessing setProcessingFn;
        private Fn_SetActive setActiveFn;
        private Fn_OnSize onSizeFn;
        private Fn_GetSize getSizeFn;

        // ---- configuration / state ----
        public double SampleRate { get; private set; }
        public int MaxBlockSize { get; private set; }
        public int InputChannels { get; private set; }
        public int OutputChannels { get; private set; }
        public string PluginName { get; private set; }
        public string Vendor { get; private set; }
        public string Version { get; private set; }
        public string SdkVersion { get; private set; }
        public uint LatencySamples { get; private set; }
        public bool Processing { get; private set; }
        public bool IsActive { get; private set; }
        public string LastError { get; private set; }
        public bool HasView { get { return view != IntPtr.Zero; } }
        public bool ViewCanResize { get; private set; }
        public int ViewWidth { get; private set; }
        public int ViewHeight { get; private set; }
        public List<ParamDesc> Parameters { get; private set; }

        /// <summary>Raised when the plug-in itself asks for a new editor size.</summary>
        public event Action<int, int> ViewResized;
        /// <summary>Raised for parameter edits coming from the plug-in GUI.</summary>
        public event Action<uint, double> ParameterChanged;
        /// <summary>Raised when the plug-in reports a restart (latency/bus/param changes).</summary>
        public event Action<int> RestartRequested;

        private readonly object changeLock = new object();
        private readonly List<KeyValuePair<uint, double>> pendingChanges = new List<KeyValuePair<uint, double>>();

        public static Action<string> Trace;
        private static void T(string s) { if (Trace != null) Trace(s); }

        /// <summary>Diagnostic: feed silence to the plug-in regardless of the capture data.</summary>
        public static readonly bool DebugMuteInput = Environment.GetEnvironmentVariable("SNAP_MUTE_INPUT") == "1";

        private readonly float[] dcPrevIn = new float[2];
        private readonly float[] dcPrevOut = new float[2];

        public Vst3Host()
        {
            Parameters = new List<ParamDesc>();
        }

        // =====================================================================
        // Loading
        // =====================================================================
        public bool Load(string path, int maxBlockSize, double sampleRate)
        {
            LastError = null;
            MaxBlockSize = maxBlockSize;
            SampleRate = sampleRate;

            T("LoadLibrary"); module = NativeMethods.LoadLibraryW(path);
            if (module == IntPtr.Zero)
            {
                LastError = "LoadLibrary failed, win32 error " + Marshal.GetLastWin32Error();
                return false;
            }

            IntPtr initProc = NativeMethods.GetProcAddress(module, "InitDll");
            if (initProc != IntPtr.Zero)
            {
                try
                {
                    Fn_InitDll d = (Fn_InitDll)Marshal.GetDelegateForFunctionPointer(initProc, typeof(Fn_InitDll));
                    d();
                }
                catch { }
            }

            IntPtr factoryProc = NativeMethods.GetProcAddress(module, "GetPluginFactory");
            if (factoryProc == IntPtr.Zero)
            {
                LastError = "module does not export GetPluginFactory";
                return false;
            }

            Fn_GetPluginFactory getFactory = (Fn_GetPluginFactory)Marshal.GetDelegateForFunctionPointer(factoryProc, typeof(Fn_GetPluginFactory));
            factory = getFactory();
            if (factory == IntPtr.Zero)
            {
                LastError = "GetPluginFactory returned null";
                return false;
            }

            T("CreateComponent"); if (!CreateComponent()) return false;
            T("CreateController"); if (!CreateController()) return false;
            T("ConfigureBuses"); ConfigureBuses();
            T("SetupProcessing"); if (!SetupProcessing()) return false;
            T("ReadParameters"); ReadParameters();
            return true;
        }

        private bool CreateComponent()
        {
            classInfoBuffer = Marshal.AllocHGlobal(512);
            busInfoBuffer = Marshal.AllocHGlobal(512);

            Fn_GetClassInfo getClassInfo = Vst3.Get<Fn_GetClassInfo>(factory, F_GetClassInfo);
            Fn_GetClassInfo2 getClassInfo2 = Vst3.Get<Fn_GetClassInfo2>(factory, F_GetClassInfo2);
            int count = Vst3.Get<Fn_CountClasses>(factory, F_CountClasses)(factory);

            byte[] componentCid = null;
            for (int i = 0; i < count; i++)
            {
                for (int b = 0; b < 512; b++) Marshal.WriteByte(classInfoBuffer, b, 0);
                if (getClassInfo(factory, i, classInfoBuffer) != Vst3.kResultOk) continue;
                string category = Vst3.ReadFixedString(IntPtr.Add(classInfoBuffer, 20), 32);
                string name = Vst3.ReadFixedString(IntPtr.Add(classInfoBuffer, 52), 64);
                if (componentCid == null && (category == "Audio Module Class" || category.Contains("Module")))
                {
                    componentCid = new byte[16];
                    Marshal.Copy(classInfoBuffer, componentCid, 0, 16);
                    PluginName = name;
                }
                if (i == 0 && PluginName == null) PluginName = name;
            }
            if (componentCid == null)
            {
                LastError = "no audio module class found in factory";
                return false;
            }

            // Vendor / version / sdk version come from PClassInfo2.
            try
            {
                for (int b = 0; b < 512; b++) Marshal.WriteByte(classInfoBuffer, b, 0);
                if (getClassInfo2(factory, 0, classInfoBuffer) == Vst3.kResultOk)
                {
                    Vendor = Vst3.ReadFixedString(IntPtr.Add(classInfoBuffer, 248), 64);
                    Version = Vst3.ReadFixedString(IntPtr.Add(classInfoBuffer, 312), 64);
                    SdkVersion = Vst3.ReadFixedString(IntPtr.Add(classInfoBuffer, 376), 64);
                }
            }
            catch { }

            IntPtr cidPtr = Vst3.Alloc(componentCid);
            IntPtr iidPtr = Vst3.Alloc(Iids.IComponent);
            IntPtr objPtr = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(objPtr, IntPtr.Zero);
            try
            {
                Fn_CreateInstanceFactory create = Vst3.Get<Fn_CreateInstanceFactory>(factory, F_CreateInstance);
                int r = create(factory, cidPtr, iidPtr, objPtr);
                component = Marshal.ReadIntPtr(objPtr); T("component=0x" + component.ToInt64().ToString("X"));
                if (r != Vst3.kResultOk || component == IntPtr.Zero)
                {
                    LastError = "createInstance(IComponent) failed, r=" + r;
                    return false;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(cidPtr); Marshal.FreeHGlobal(iidPtr); Marshal.FreeHGlobal(objPtr);
            }

            // host context
            T("host context");
            ComGroup ctxGroup = new ComGroup();
            hostApp = new HostApplicationFacet(ctxGroup, "SNAP Standalone");
            plugInterfaceSupport = new PlugInterfaceSupportFacet(ctxGroup);

            Fn_Init init = Vst3.Get<Fn_Init>(component, C_Init);
            int ir = init(component, hostApp.Ptr);
            if (ir != Vst3.kResultOk)
            {
                LastError = "IComponent::initialize failed, r=" + ir;
                return false;
            }

            IntPtr procPtr = Marshal.AllocHGlobal(IntPtr.Size);
            IntPtr procIid = Vst3.Alloc(Iids.IAudioProcessor);
            try
            {
                Marshal.WriteIntPtr(procPtr, IntPtr.Zero);
                Fn_Query query = Vst3.Get<Fn_Query>(component, 0);
                int qr = query(component, procIid, procPtr);
                processor = Marshal.ReadIntPtr(procPtr); T("processor=0x" + processor.ToInt64().ToString("X"));
                if (qr != Vst3.kResultOk || processor == IntPtr.Zero)
                {
                    LastError = "component does not expose IAudioProcessor";
                    return false;
                }
            }
            finally { Marshal.FreeHGlobal(procPtr); Marshal.FreeHGlobal(procIid); }

            processFn = Vst3.Get<Fn_Process>(processor, P_Process);
            setProcessingFn = Vst3.Get<Fn_SetProcessing>(processor, P_SetProcessing);
            setActiveFn = Vst3.Get<Fn_SetActive>(component, C_SetActive);
            return true;
        }

        private bool CreateController()
        {
            Fn_CreateInstanceFactory create = Vst3.Get<Fn_CreateInstanceFactory>(factory, F_CreateInstance);
            IntPtr cidPtr = Marshal.AllocHGlobal(16);
            try
            {
                for (int i = 0; i < 16; i++) Marshal.WriteByte(cidPtr, i, 0);
                Fn_TuidOut getCid = Vst3.Get<Fn_TuidOut>(component, C_GetControllerClassId);
                int r = getCid(component, cidPtr);

                IntPtr iidPtr = Vst3.Alloc(Iids.IEditController);
                IntPtr objPtr = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(objPtr, IntPtr.Zero);
                try
                {
                    if (r == Vst3.kResultOk)
                        create(factory, cidPtr, iidPtr, objPtr);
                    controller = Marshal.ReadIntPtr(objPtr); T("controller=0x" + controller.ToInt64().ToString("X"));
                }
                finally { Marshal.FreeHGlobal(iidPtr); Marshal.FreeHGlobal(objPtr); }

                if (controller == IntPtr.Zero)
                {
                    // single component plug-ins expose the controller on the component itself
                    IntPtr qp = Marshal.AllocHGlobal(IntPtr.Size);
                    try
                    {
                        IntPtr ii = Vst3.Alloc(Iids.IEditController);
                        Fn_Query query = Vst3.Get<Fn_Query>(component, 0);
                        query(component, ii, qp);
                        controller = Marshal.ReadIntPtr(qp);
                        Marshal.FreeHGlobal(ii);
                    }
                    finally { Marshal.FreeHGlobal(qp); }
                }
            }
            finally { Marshal.FreeHGlobal(cidPtr); }

            if (controller == IntPtr.Zero)
            {
                LastError = "could not create IEditController";
                return false;
            }

            Fn_Init initC = Vst3.Get<Fn_Init>(controller, E_Init);
            int ir = initC(controller, hostApp.Ptr);
            if (ir != Vst3.kResultOk)
            {
                LastError = "IEditController::initialize failed, r=" + ir;
                return false;
            }

            // connect component <-> controller
            IntPtr cpQuery = Marshal.AllocHGlobal(IntPtr.Size);
            try
            {
                IntPtr ii = Vst3.Alloc(Iids.IConnectionPoint);
                Marshal.WriteIntPtr(cpQuery, IntPtr.Zero);
                Vst3.Get<Fn_Query>(component, 0)(component, ii, cpQuery);
                componentCp = Marshal.ReadIntPtr(cpQuery);
                Marshal.WriteIntPtr(cpQuery, IntPtr.Zero);
                Vst3.Get<Fn_Query>(controller, 0)(controller, ii, cpQuery);
                controllerCp = Marshal.ReadIntPtr(cpQuery);
                Marshal.FreeHGlobal(ii);
            }
            finally { Marshal.FreeHGlobal(cpQuery); }

            if (componentCp != IntPtr.Zero && controllerCp != IntPtr.Zero)
            {
                try
                {
                    Fn_Connect c1 = Vst3.Get<Fn_Connect>(componentCp, CP_Connect);
                    c1(componentCp, controllerCp);
                    Fn_Connect c2 = Vst3.Get<Fn_Connect>(controllerCp, CP_Connect);
                    c2(controllerCp, componentCp);
                }
                catch (Exception ex) { LastError = "connect failed: " + ex.Message; }
            }

            // component handler
            handlerCallbacks = new HandlerCallbacks();
            handlerCallbacks.PerformEdit = delegate(uint id, double v) { OnGuiParameterEdit(id, v); };
            handlerCallbacks.BeginEdit = delegate(uint id) { };
            handlerCallbacks.EndEdit = delegate(uint id) { };
            handlerCallbacks.RestartComponent = delegate(int flags) { if (RestartRequested != null) RestartRequested(flags); };
            handlerCallbacks.SetDirty = delegate(bool d) { };
            handlerCallbacks.RequestOpenEditor = delegate(string n) { };

            ComGroup handlerGroup = new ComGroup();
            componentHandler = new ComponentHandlerFacet(handlerGroup, handlerCallbacks);
            componentHandler2 = new ComponentHandler2Facet(handlerGroup, handlerCallbacks);

            Fn_SetComponentHandler setHandler = Vst3.Get<Fn_SetComponentHandler>(controller, E_SetComponentHandler);
            setHandler(controller, componentHandler.Ptr);

            // push the component state into the controller so both sides agree
            T("sync controller state"); SynchroniseControllerFromComponent();
            return true;
        }

        private void SynchroniseControllerFromComponent()
        {
            try
            {
                MemoryStreamFacet stream = new MemoryStreamFacet(null);
                Fn_GetState getState = Vst3.Get<Fn_GetState>(component, C_GetState);
                if (getState(component, stream.Ptr) != Vst3.kResultOk) return;
                stream.Rewind();
                Fn_SetState setComponentState = Vst3.Get<Fn_SetState>(controller, E_SetComponentState);
                setComponentState(controller, stream.Ptr);
            }
            catch { }
        }

        private void ConfigureBuses()
        {
            Fn_GetBusCount getBusCount = Vst3.Get<Fn_GetBusCount>(component, C_GetBusCount);
            int numIn = getBusCount(component, Vst3.kAudio, Vst3.kInput);
            int numOut = getBusCount(component, Vst3.kAudio, Vst3.kOutput);
            if (numIn < 0) numIn = 0;
            if (numOut < 0) numOut = 0;

            int inCh = 2, outCh = 2;
            Fn_GetBusInfo getBusInfo = Vst3.Get<Fn_GetBusInfo>(component, C_GetBusInfo);
            if (numIn > 0 && getBusInfo(component, Vst3.kAudio, Vst3.kInput, 0, busInfoBuffer) == Vst3.kResultOk)
                inCh = Marshal.ReadInt32(busInfoBuffer, BusInfoLayout.ChannelCount);
            if (numOut > 0 && getBusInfo(component, Vst3.kAudio, Vst3.kOutput, 0, busInfoBuffer) == Vst3.kResultOk)
                outCh = Marshal.ReadInt32(busInfoBuffer, BusInfoLayout.ChannelCount);

            if (inCh < 1) inCh = 1;
            if (outCh < 1) outCh = 1;
            if (inCh > 2) inCh = 2;
            if (outCh > 2) outCh = 2;

            long wantIn = inCh >= 2 ? Vst3.kStereo : Vst3.kMono;
            long wantOut = outCh >= 2 ? Vst3.kStereo : Vst3.kMono;

            IntPtr inArr = Marshal.AllocHGlobal(8 * Math.Max(1, numIn));
            IntPtr outArr = Marshal.AllocHGlobal(8 * Math.Max(1, numOut));
            try
            {
                for (int i = 0; i < numIn; i++) Marshal.WriteInt64(inArr, i * 8, i == 0 ? wantIn : Vst3.kEmpty);
                for (int i = 0; i < numOut; i++) Marshal.WriteInt64(outArr, i * 8, i == 0 ? wantOut : Vst3.kEmpty);
                Fn_SetBusArrangements setArr = Vst3.Get<Fn_SetBusArrangements>(processor, P_SetBusArrangements);
                setArr(processor, inArr, numIn, outArr, numOut);
            }
            finally { Marshal.FreeHGlobal(inArr); Marshal.FreeHGlobal(outArr); }

            IntPtr arrOut = Marshal.AllocHGlobal(8);
            try
            {
                Fn_GetBusArrangement getArr = Vst3.Get<Fn_GetBusArrangement>(processor, P_GetBusArrangement);
                long a = 0;
                if (numIn > 0 && getArr(processor, Vst3.kInput, 0, arrOut) == Vst3.kResultOk)
                {
                    a = Marshal.ReadInt64(arrOut);
                    inCh = ChannelCountOf(a);
                }
                if (numOut > 0 && getArr(processor, Vst3.kOutput, 0, arrOut) == Vst3.kResultOk)
                {
                    a = Marshal.ReadInt64(arrOut);
                    outCh = ChannelCountOf(a);
                }
            }
            finally { Marshal.FreeHGlobal(arrOut); }

            InputChannels = inCh;
            OutputChannels = outCh;

            Fn_ActivateBus activate = Vst3.Get<Fn_ActivateBus>(component, C_ActivateBus);
            if (numIn > 0) activate(component, Vst3.kAudio, Vst3.kInput, 0, 1);
            if (numOut > 0) activate(component, Vst3.kAudio, Vst3.kOutput, 0, 1);

            try { LatencySamples = Vst3.Get<Fn_GetUInt32>(processor, P_GetLatency)(processor); } catch { LatencySamples = 0; }

            AllocateProcessBuffers(numIn, numOut);
        }

        private static int ChannelCountOf(long arrangement)
        {
            int n = 0;
            for (int i = 0; i < 64; i++) if ((arrangement & (1L << i)) != 0) n++;
            return n < 1 ? 1 : n;
        }

        private void AllocateProcessBuffers(int numIn, int numOut)
        {
            inBuffers = new IntPtr[InputChannels];
            outBuffers = new IntPtr[OutputChannels];
            for (int c = 0; c < inBuffers.Length; c++) inBuffers[c] = Marshal.AllocHGlobal(4 * MaxBlockSize);
            for (int c = 0; c < outBuffers.Length; c++) outBuffers[c] = Marshal.AllocHGlobal(4 * MaxBlockSize);

            inChanArray = Marshal.AllocHGlobal(IntPtr.Size * Math.Max(1, InputChannels));
            outChanArray = Marshal.AllocHGlobal(IntPtr.Size * Math.Max(1, OutputChannels));
            for (int c = 0; c < InputChannels; c++) Marshal.WriteIntPtr(inChanArray, c * IntPtr.Size, inBuffers[c]);
            for (int c = 0; c < OutputChannels; c++) Marshal.WriteIntPtr(outChanArray, c * IntPtr.Size, outBuffers[c]);

            inBusArray = Marshal.AllocHGlobal(24 * Math.Max(1, numIn));
            outBusArray = Marshal.AllocHGlobal(24 * Math.Max(1, numOut));
            for (int b = 0; b < numIn; b++)
            {
                Marshal.WriteInt32(inBusArray, b * 24 + 0, b == 0 ? InputChannels : 0);
                Marshal.WriteInt64(inBusArray, b * 24 + 8, 0);
                Marshal.WriteIntPtr(inBusArray, b * 24 + 16, b == 0 ? inChanArray : IntPtr.Zero);
            }
            for (int b = 0; b < numOut; b++)
            {
                Marshal.WriteInt32(outBusArray, b * 24 + 0, b == 0 ? OutputChannels : 0);
                Marshal.WriteInt64(outBusArray, b * 24 + 8, 0);
                Marshal.WriteIntPtr(outBusArray, b * 24 + 16, b == 0 ? outChanArray : IntPtr.Zero);
            }

            ComGroup changesGroup = new ComGroup();
            paramChanges = new ParamChangesFacet(changesGroup);
            ComGroup eventGroup = new ComGroup();
            eventList = new EventListFacet(eventGroup);

            processDataPtr = Marshal.AllocHGlobal(80);
            contextPtr = Marshal.AllocHGlobal(ProcessContextLayout.Size);
            for (int i = 0; i < ProcessContextLayout.Size; i++) Marshal.WriteByte(contextPtr, i, 0);
            Marshal.WriteInt32(contextPtr, ProcessContextLayout.State, 1 << 1);   // kPlaying
            Marshal.WriteInt64(contextPtr, ProcessContextLayout.SampleRate, BitConverter.DoubleToInt64Bits(SampleRate));
            Marshal.WriteInt64(contextPtr, ProcessContextLayout.Tempo, BitConverter.DoubleToInt64Bits(120.0));
            Marshal.WriteInt32(contextPtr, ProcessContextLayout.TimeSigNumerator, 4);
            Marshal.WriteInt32(contextPtr, ProcessContextLayout.TimeSigDenominator, 4);

            Marshal.WriteInt32(processDataPtr, 0, Vst3.kRealtime);
            Marshal.WriteInt32(processDataPtr, 4, Vst3.kSample32);
            Marshal.WriteInt32(processDataPtr, 8, 0);
            Marshal.WriteInt32(processDataPtr, 12, numIn);
            Marshal.WriteInt32(processDataPtr, 16, numOut);
            Marshal.WriteIntPtr(processDataPtr, 24, inBusArray);
            Marshal.WriteIntPtr(processDataPtr, 32, outBusArray);
            Marshal.WriteIntPtr(processDataPtr, 40, paramChanges.Ptr);
            Marshal.WriteIntPtr(processDataPtr, 48, IntPtr.Zero);
            Marshal.WriteIntPtr(processDataPtr, 56, eventList.Ptr);
            Marshal.WriteIntPtr(processDataPtr, 64, IntPtr.Zero);
            Marshal.WriteIntPtr(processDataPtr, 72, contextPtr);
        }

        private bool SetupProcessing()
        {
            ProcessSetup setup = new ProcessSetup();
            setup.processMode = Vst3.kRealtime;
            setup.symbolicSampleSize = Vst3.kSample32;
            setup.maxSamplesPerBlock = MaxBlockSize;
            setup.sampleRate = SampleRate;

            IntPtr setupPtr = Marshal.AllocHGlobal(24);
            try
            {
                Marshal.StructureToPtr(setup, setupPtr, false);
                Fn_SetupProcessing sp = Vst3.Get<Fn_SetupProcessing>(processor, P_SetupProcessing);
                int r = sp(processor, setupPtr);
                if (r != Vst3.kResultOk)
                {
                    LastError = "setupProcessing failed, r=" + r;
                    return false;
                }
            }
            finally { Marshal.FreeHGlobal(setupPtr); }

            setActiveFn(component, 1);
            IsActive = true;
            setProcessingFn(processor, 1);
            Processing = true;
            return true;
        }

        private void ReadParameters()
        {
            Parameters.Clear();
            try
            {
                Fn_GetParameterCount getCount = Vst3.Get<Fn_GetParameterCount>(controller, E_GetParameterCount);
                int n = getCount(controller); T("paramCount=" + n);
                Fn_GetParameterInfo getInfo = Vst3.Get<Fn_GetParameterInfo>(controller, E_GetParameterInfo);
                IntPtr buf = Marshal.AllocHGlobal(ParameterInfoLayout.Size);
                try
                {
                    for (int i = 0; i < n; i++)
                    {
                        for (int b = 0; b < ParameterInfoLayout.Size; b++) Marshal.WriteByte(buf, b, 0);
                        int gir = getInfo(controller, i, buf); T("getParameterInfo(" + i + ") r=" + gir); if (gir != Vst3.kResultOk) continue;
                        ParamDesc p = new ParamDesc();
                        p.Id = (uint)Marshal.ReadInt32(buf, ParameterInfoLayout.Id);
                        p.Title = Vst3.ReadFixedString16(IntPtr.Add(buf, ParameterInfoLayout.Title), 128);
                        p.Units = Vst3.ReadFixedString16(IntPtr.Add(buf, ParameterInfoLayout.Units), 128);
                        p.StepCount = Marshal.ReadInt32(buf, ParameterInfoLayout.StepCount);
                        p.DefaultValue = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(buf, ParameterInfoLayout.DefaultValue));
                        p.Flags = Marshal.ReadInt32(buf, ParameterInfoLayout.Flags);
                        Parameters.Add(p); T("  param " + i + " id=" + p.Id + " title=" + p.Title);
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch (Exception ex) { LastError = "parameter enumeration failed: " + ex.Message; }
            T("ReadParameters done, count=" + Parameters.Count);
        }

        // =====================================================================
        // Parameter access
        // =====================================================================
        public double GetParamNormalized(uint id)
        {
            try { return Vst3.Get<Fn_ParamValue>(controller, E_GetParamNormalized)(controller, id); }
            catch { return 0; }
        }

        public void SetParamNormalized(uint id, double value)
        {
            try { Vst3.Get<Fn_SetParamNormalized>(controller, E_SetParamNormalized)(controller, id, value); }
            catch { }
        }

        private void OnGuiParameterEdit(uint id, double value)
        {
            lock (changeLock)
            {
                if (pendingChanges.Count < 256) pendingChanges.Add(new KeyValuePair<uint, double>(id, value));
            }
            if (ParameterChanged != null) ParameterChanged(id, value);
        }

        /// <summary>Feeds parameter changes to the processor for the next process() call.</summary>
        private void DrainParameterChanges()
        {
            paramChanges.Clear();
            lock (changeLock)
            {
                if (pendingChanges.Count == 0) return;
                Dictionary<uint, ParamQueueFacet> byId = new Dictionary<uint, ParamQueueFacet>();
                for (int i = 0; i < pendingChanges.Count; i++)
                {
                    KeyValuePair<uint, double> kv = pendingChanges[i];
                    ParamQueueFacet q;
                    if (!byId.TryGetValue(kv.Key, out q))
                    {
                        q = paramChanges.AddQueue(kv.Key);
                        if (q == null) break;
                        byId[kv.Key] = q;
                    }
                    q.Add(0, kv.Value);
                }
                pendingChanges.Clear();
            }
        }

        // =====================================================================
        // Audio processing
        // =====================================================================
        public void Process(float[][] input, float[][] output, int frames)
        {
            if (!Processing || processFn == null) return;
            if (frames > MaxBlockSize) frames = MaxBlockSize;
            if (frames <= 0) return;

            for (int c = 0; c < InputChannels; c++)
            {
                float[] src = (input != null && input.Length > 0 && !DebugMuteInput) ? input[Math.Min(c, input.Length - 1)] : null;
                CopyToNativeDcBlocked(c, src, inBuffers[c], frames);
            }
            for (int c = 0; c < OutputChannels; c++)
                ZeroNative(outBuffers[c], frames);

            DrainParameterChanges();

            Marshal.WriteInt32(processDataPtr, 8, frames);

            int r = processFn(processor, processDataPtr);

            if (r == Vst3.kResultOk)
            {
                for (int c = 0; c < OutputChannels && output != null && c < output.Length; c++)
                    CopyFromNative(outBuffers[c], output[c], frames);
            }
            else
            {
                for (int c = 0; c < output.Length; c++)
                    if (output[c] != null) Array.Clear(output[c], 0, Math.Min(frames, output[c].Length));
            }
        }

        // One-pole high-pass (~30 Hz) applied to the plug-in input. A floating/unconnected
        // input sits on a slowly drifting DC offset; a high-gain amp model turns that into a
        // constant hiss. 30 Hz is below a guitar's low E (82 Hz) so no audible signal is lost.
        private unsafe void CopyToNativeDcBlocked(int channel, float[] src, IntPtr dst, int frames)
        {
            float* p = (float*)dst;
            int ch = channel < 2 ? channel : 0;
            float x1 = dcPrevIn[ch];
            float y1 = dcPrevOut[ch];
            const float a = 0.99607f;   // exp(-2*pi*30/48000)
            for (int i = 0; i < frames; i++)
            {
                float x = (src != null && i < src.Length) ? src[i] : 0f;
                float y = x - x1 + a * y1;
                x1 = x;
                y1 = y;
                p[i] = y;
            }
            dcPrevIn[ch] = x1;
            dcPrevOut[ch] = y1;
        }

        private static unsafe void CopyToNative(float[] src, IntPtr dst, int frames)
        {
            float* p = (float*)dst;
            if (src == null) { for (int i = 0; i < frames; i++) p[i] = 0f; return; }
            int n = Math.Min(frames, src.Length);
            for (int i = 0; i < n; i++) p[i] = src[i];
            for (int i = n; i < frames; i++) p[i] = 0f;
        }

        private static unsafe void CopyFromNative(IntPtr src, float[] dst, int frames)
        {
            if (dst == null) return;
            float* p = (float*)src;
            int n = Math.Min(frames, dst.Length);
            for (int i = 0; i < n; i++) dst[i] = p[i];
        }

        private static unsafe void ZeroNative(IntPtr dst, int frames)
        {
            float* p = (float*)dst;
            for (int i = 0; i < frames; i++) p[i] = 0f;
        }

        // =====================================================================
        // Editor view
        // =====================================================================
        public bool CreateView(IntPtr parentHwnd)
        {
            if (controller == IntPtr.Zero) { LastError = "no controller"; return false; }

            viewName = Marshal.StringToHGlobalAnsi("editor");
            hwndType = Marshal.StringToHGlobalAnsi("HWND");

            try
            {
                Fn_CreateView createView = Vst3.Get<Fn_CreateView>(controller, E_CreateView);
                view = createView(controller, viewName);
            }
            catch (Exception ex)
            {
                LastError = "createView threw: " + ex.Message;
                view = IntPtr.Zero;
            }
            if (view == IntPtr.Zero)
            {
                LastError = "plugin returned no editor view";
                return false;
            }

            try
            {
                int supported = Vst3.Get<Fn_IsPlatformTypeSupported>(view, V_IsPlatformSupported)(view, hwndType);
                if (supported != Vst3.kResultTrue)
                {
                    LastError = "editor does not support HWND, r=" + supported;
                    return false;
                }

                ComGroup frameGroup = new ComGroup();
                plugFrame = new PlugFrameFacet(frameGroup);
                plugFrame.ResizeRequested = delegate(IntPtr v, ViewRect rect)
                {
                    ViewWidth = rect.Width;
                    ViewHeight = rect.Height;
                    if (onSizeFn != null)
                    {
                        IntPtr p = Marshal.AllocHGlobal(16);
                        try
                        {
                            Marshal.WriteInt32(p, 0, rect.left);
                            Marshal.WriteInt32(p, 4, rect.top);
                            Marshal.WriteInt32(p, 8, rect.right);
                            Marshal.WriteInt32(p, 12, rect.bottom);
                            onSizeFn(view, p);
                        }
                        finally { Marshal.FreeHGlobal(p); }
                    }
                    if (ViewResized != null && rect.Width > 0 && rect.Height > 0) ViewResized(rect.Width, rect.Height);
                };
                Vst3.Get<Fn_SetFrame>(view, V_SetFrame)(view, plugFrame.Ptr);

                IntPtr rectPtr = Marshal.AllocHGlobal(16);
                try
                {
                    for (int i = 0; i < 16; i++) Marshal.WriteByte(rectPtr, i, 0);
                    getSizeFn = Vst3.Get<Fn_GetSize>(view, V_GetSize);
                    int gr = getSizeFn(view, rectPtr);
                    ViewRect rc = (ViewRect)Marshal.PtrToStructure(rectPtr, typeof(ViewRect));
                    if (gr != Vst3.kResultOk || rc.right <= 0 || rc.bottom <= 0)
                    {
                        rc.left = 0; rc.top = 0; rc.right = 800; rc.bottom = 600;
                    }
                    ViewWidth = rc.right - rc.left;
                    ViewHeight = rc.bottom - rc.top;

                    onSizeFn = Vst3.Get<Fn_OnSize>(view, V_OnSize);

                    int att = Vst3.Get<Fn_Attached>(view, V_Attached)(view, parentHwnd, hwndType);
                    if (att != Vst3.kResultOk)
                    {
                        LastError = "IPlugView::attached failed, r=" + att;
                        return false;
                    }

                    try
                    {
                        int cr = Vst3.Get<Fn_CanResize>(view, V_CanResize)(view);
                        ViewCanResize = cr == Vst3.kResultTrue;
                    }
                    catch { ViewCanResize = false; }
                }
                finally { Marshal.FreeHGlobal(rectPtr); }
            }
            catch (Exception ex)
            {
                LastError = "view setup threw: " + ex.Message;
                return false;
            }
            return true;
        }

        public void ResizeView(int width, int height)
        {
            if (view == IntPtr.Zero || onSizeFn == null) return;
            if (width <= 0 || height <= 0) return;
            IntPtr p = Marshal.AllocHGlobal(16);
            try
            {
                Marshal.WriteInt32(p, 0, 0);
                Marshal.WriteInt32(p, 4, 0);
                Marshal.WriteInt32(p, 8, width);
                Marshal.WriteInt32(p, 12, height);
                onSizeFn(view, p);
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        public void FocusView(bool focused)
        {
            if (view == IntPtr.Zero) return;
            try { Vst3.Get<Fn_OnFocus>(view, 11)(view, (byte)(focused ? 1 : 0)); } catch { }
        }

        // =====================================================================
        // State handling
        // =====================================================================
        public byte[] SaveState()
        {
            byte[] comp = ReadComponentState();
            byte[] ctrl = ReadControllerState();
            int total = 8 + 4 + comp.Length + 4 + ctrl.Length;
            byte[] result = new byte[total];
            Encoding.ASCII.GetBytes("SNPSTATE").CopyTo(result, 0);
            BitConverter.GetBytes(comp.Length).CopyTo(result, 8);
            comp.CopyTo(result, 12);
            BitConverter.GetBytes(ctrl.Length).CopyTo(result, 12 + comp.Length);
            ctrl.CopyTo(result, 16 + comp.Length);
            return result;
        }

        private byte[] ReadComponentState()
        {
            try
            {
                MemoryStreamFacet s = new MemoryStreamFacet(null);
                int r = Vst3.Get<Fn_GetState>(component, C_GetState)(component, s.Ptr);
                if (r != Vst3.kResultOk) return new byte[0];
                int n = Math.Max(0, Math.Min(s.Data.Length, ReadLength(s)));
                byte[] outData = new byte[0];
                if (n > 0) { outData = new byte[n]; Array.Copy(s.Data, outData, n); }
                return outData;
            }
            catch { return new byte[0]; }
        }

        private static int ReadLength(MemoryStreamFacet s)
        {
            // the stream reports its position through tell(); the written length equals position
            IntPtr p = Marshal.AllocHGlobal(8);
            try
            {
                Vst3.Get<Fn_StreamTell>(s.Ptr, 6)(s.Ptr, p);
                long pos = Marshal.ReadInt64(p);
                if (pos < 0) return 0;
                if (pos > int.MaxValue) return int.MaxValue;
                return (int)pos;
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        private byte[] ReadControllerState()
        {
            try
            {
                MemoryStreamFacet s = new MemoryStreamFacet(null);
                int r = Vst3.Get<Fn_GetState>(controller, E_GetState)(controller, s.Ptr);
                if (r != Vst3.kResultOk) return new byte[0];
                int n = Math.Max(0, Math.Min(s.Data.Length, ReadLength(s)));
                byte[] outData = new byte[0];
                if (n > 0) { outData = new byte[n]; Array.Copy(s.Data, outData, n); }
                return outData;
            }
            catch { return new byte[0]; }
        }

        public bool RestoreState(byte[] state)
        {
            if (state == null || state.Length < 12) { LastError = "state too short"; return false; }
            string magic = Encoding.ASCII.GetString(state, 0, 8);
            if (magic != "SNPSTATE") { LastError = "bad state header"; return false; }

            int compLen = BitConverter.ToInt32(state, 8);
            if (compLen < 0 || 12 + compLen + 4 > state.Length) { LastError = "corrupt state"; return false; }
            byte[] comp = new byte[compLen];
            Array.Copy(state, 12, comp, 0, compLen);
            int ctrlLen = BitConverter.ToInt32(state, 12 + compLen);
            if (ctrlLen < 0 || 16 + compLen + ctrlLen > state.Length) { LastError = "corrupt state"; return false; }
            byte[] ctrl = new byte[ctrlLen];
            Array.Copy(state, 16 + compLen, ctrl, 0, ctrlLen);

            bool wasProcessing = Processing;
            if (wasProcessing) SetProcessing(false);

            try
            {
                if (comp.Length > 0)
                {
                    MemoryStreamFacet cs = new MemoryStreamFacet(comp);
                    Vst3.Get<Fn_SetState>(component, C_SetState)(component, cs.Ptr);
                    cs.Rewind();
                    Vst3.Get<Fn_SetState>(controller, E_SetComponentState)(controller, cs.Ptr);
                }
                if (ctrl.Length > 0)
                {
                    MemoryStreamFacet cts = new MemoryStreamFacet(ctrl);
                    Vst3.Get<Fn_SetState>(controller, E_SetState)(controller, cts.Ptr);
                }
                if (ParameterChanged != null)
                    for (int i = 0; i < Parameters.Count; i++)
                        ParameterChanged(Parameters[i].Id, GetParamNormalized(Parameters[i].Id));
            }
            catch (Exception ex) { LastError = "restore failed: " + ex.Message; return false; }
            finally { if (wasProcessing) SetProcessing(true); }

            return true;
        }

        public void SetProcessing(bool on)
        {
            if (setProcessingFn == null) return;
            try
            {
                setProcessingFn(processor, (byte)(on ? 1 : 0));
                Processing = on;
            }
            catch { }
        }

        // =====================================================================
        // Teardown
        // =====================================================================
        public void Dispose()
        {
            try { if (view != IntPtr.Zero) { Vst3.Get<Fn_Simple>(view, V_Removed)(view); view = IntPtr.Zero; } } catch { }
            try { if (Processing) setProcessingFn(processor, 0); } catch { }
            try { if (IsActive) setActiveFn(component, 0); } catch { }
            try { if (controllerCp != IntPtr.Zero && componentCp != IntPtr.Zero) Vst3.Get<Fn_Disconnect>(controllerCp, CP_Disconnect)(controllerCp, componentCp); } catch { }
            try { if (controller != IntPtr.Zero) Vst3.Get<Fn_Term>(controller, E_Terminate)(controller); } catch { }
            try { if (component != IntPtr.Zero) Vst3.Get<Fn_Term>(component, C_Terminate)(component); } catch { }
            try
            {
                IntPtr exitProc = NativeMethods.GetProcAddress(module, "ExitDll");
                if (exitProc != IntPtr.Zero)
                {
                    Fn_InitDll d = (Fn_InitDll)Marshal.GetDelegateForFunctionPointer(exitProc, typeof(Fn_InitDll));
                    d();
                }
            }
            catch { }
            if (viewName != IntPtr.Zero) { Marshal.FreeHGlobal(viewName); viewName = IntPtr.Zero; }
            if (hwndType != IntPtr.Zero) { Marshal.FreeHGlobal(hwndType); hwndType = IntPtr.Zero; }
        }
    }
}
