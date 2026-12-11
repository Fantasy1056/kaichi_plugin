// ============================================================================
// Asio.cs -- ASIO 2.x audio backend for the SNAP standalone host.
//
// The driver is instantiated with, in this order:
//
//   1. COM class factory : CoGetClassObject(CLSID, CLSCTX_INPROC_SERVER,
//      IID_IClassFactory) -> IClassFactory::CreateInstance(riid) with
//      riid = IID_IUnknown first, then riid = CLSID (many ASIO drivers ignore
//      the requested iid and simply hand back their IASIO pointer).
//   2. Direct DLL: load the InprocServer32 image and call its exported
//      DllGetClassObject (all registered ASIO drivers are in-proc COM servers)
//      and then run the same IClassFactory::CreateInstance dance.
//   3. Direct DLL exports: GetAsioObject() -> IASIO*  and
//      ASIOInit(IASIO**).
//
// Every strategy is tried in turn until one yields an object whose IASIO::init()
// returns ASIOTrue; the winning strategy is reported in LastError as
// "ok: ..." so callers can see how the engine came up.
//
// NOTE: C# 5 only (the legacy .NET Framework csc.exe). No interpolation,
//       no ?., no expression bodied members, no nameof, no out-var, no tuples,
//       no unsafe code.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace SnapHost
{
    // ------------------------------------------------------------------
    // Registry entry: HKLM\SOFTWARE\ASIO\<Name> { CLSID, Description }
    // ------------------------------------------------------------------
    public sealed class AsioDriverInfo
    {
        public string Name;
        public string Description;
        public string Clsid;

        public override string ToString()
        {
            return Name;
        }
    }

    // ------------------------------------------------------------------
    // ASIO engine
    // ------------------------------------------------------------------
    public sealed class AsioEngine : IDisposable
    {
        // ---- ASIO sample types (asiosys.h, verified against the drivers) ----
        private const int ASIOSTInt16LSB = 0;
        private const int ASIOSTInt24LSB = 1;
        private const int ASIOSTInt32LSB = 2;
        private const int ASIOSTFloat32LSB = 3;
        private const int ASIOSTFloat64LSB = 4;
        private const int ASIOSTInt32LSB16 = 5;
        private const int ASIOSTInt32LSB18 = 6;
        private const int ASIOSTInt32LSB20 = 7;
        private const int ASIOSTInt32LSB24 = 8;
        private const int ASIOSTInt16MSB = 16;
        private const int ASIOSTInt24MSB = 17;
        private const int ASIOSTInt32MSB = 18;
        private const int ASIOSTFloat32MSB = 19;
        private const int ASIOSTFloat64MSB = 20;
        private const int ASIOSTInt32MSB16 = 21;
        private const int ASIOSTInt32MSB18 = 22;
        private const int ASIOSTInt32MSB20 = 23;
        private const int ASIOSTInt32MSB24 = 24;

        // ---- ASIOError ----------------------------------------------------
        private const int ASE_OK = 0;
        private const int ASE_NotPresent = -1000;
        private const int ASE_HWMalfunction = -1001;
        private const int ASE_InvalidParameter = -1002;
        private const int ASE_InvalidMode = -1003;
        private const int ASE_SPNotAdvancing = -1004;
        private const int ASE_NoClock = -1005;
        private const int ASE_NoMemory = -1006;

        // ---- asioMessage selectors ---------------------------------------
        private const int kAsioSelectorSupported = 1;
        private const int kAsioEngineVersion = 2;
        private const int kAsioResetRequest = 3;
        private const int kAsioBufferSizeChange = 4;
        private const int kAsioResyncRequest = 5;
        private const int kAsioLatenciesChanged = 6;
        private const int kAsioSupportsTimeInfo = 14;
        private const int kAsioSupportsTimeCode = 15;

        // ---- COM ----------------------------------------------------------
        private const uint CLSCTX_INPROC_SERVER = 0x1;
        private const uint COINIT_APARTMENTTHREADED = 0x2;
        private const uint COINIT_MULTITHREADED = 0x0;
        private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

        private static readonly Guid IID_IClassFactory = new Guid("00000001-0000-0000-C000-000000000046");
        private static readonly Guid IID_IUnknown = new Guid("00000000-0000-0000-C000-000000000046");

        // ==================================================================
        // native interop
        // ==================================================================
        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern void CoUninitialize();

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoGetClassObject([In] ref Guid rclsid, uint dwClsContext,
            IntPtr pvReserved, [In] ref Guid riid, out IntPtr ppv);

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoCreateInstance([In] ref Guid rclsid, IntPtr pUnkOuter,
            uint dwClsContext, [In] ref Guid riid, out IntPtr ppv);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string lpFileName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress,
            byte[] lpBuffer, IntPtr nSize, out IntPtr lpNumberOfBytesRead);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();

        // ---- IClassFactory vtable entries (slot 3 = CreateInstance) -------
        // 0 QueryInterface / 1 AddRef / 2 Release / 3 CreateInstance / 4 LockServer
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateInstanceFn(IntPtr self, IntPtr pUnkOuter, ref Guid riid, out IntPtr ppv);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReleaseFn(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DllGetClassObjectFn([In] ref Guid rclsid, [In] ref Guid riid, out IntPtr ppv);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate IntPtr GetAsioObjectFn();

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int AsioInitFn(IntPtr pDriverInfo);

        // ---- IASIO vtable entries (slot 0 = init, no IUnknown prefix) -----
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnInit(IntPtr self, IntPtr sysHandle);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void FnFillName(IntPtr self, IntPtr buffer);          // getDriverName / getErrorMessage

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnNoArgInt(IntPtr self);                          // start/stop/... getDriverVersion

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnGetChannels(IntPtr self, out int numIn, out int numOut);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnGetLatencies(IntPtr self, out int inLat, out int outLat);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnGetBufferSize(IntPtr self, out int minSize, out int maxSize,
            out int preferred, out int granularity);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnCanSampleRate(IntPtr self, double rate);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnGetSampleRate(IntPtr self, out double rate);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnSetSampleRate(IntPtr self, double rate);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnGetChannelInfo(IntPtr self, IntPtr info);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnCreateBuffers(IntPtr self, IntPtr infos, int numChannels,
            int bufferSize, IntPtr callbacks);

        // ---- ASIOCallbacks (plain C function pointers, no this) -----------
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void BufferSwitchCb(int doubleBufferIndex, int directProcess);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void SampleRateDidChangeCb(double sRate);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int AsioMessageCb(int selector, int value, IntPtr message, IntPtr opt);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate IntPtr BufferSwitchTimeInfoCb(IntPtr paramsPtr, int doubleBufferIndex, int directProcess);

        // ==================================================================
        // engine state
        // ==================================================================
        private readonly object _cs = new object();
        private readonly StringBuilder _log = new StringBuilder();

        private IntPtr _asio;                       // IASIO*
        private IntPtr _infos;                      // ASIOBufferInfo[numChannels]
        private IntPtr _callbacksMem;               // ASIOCallbacks
        private IntPtr _chanInfoMem;                // ASIOChannelInfo scratch
        private int _numBufferInfos;
        private int _vtableBase;                    // 0 = IASIO at slot 0, 3 = IUnknown prefix
        private bool _abandoned;                    // a stop worker never returned

        private int _running;                       // 1 while bufferSwitch may touch us
        private int _callbackCount;
        private int _callbackErrors;
        private double _cpu;                        // smoothed percent, <0 = unseeded
        private string _lastError = "";

        private int _block;
        private int _rate;
        private int _inCh;
        private int _outCh;
        private int _inLatency;
        private int _outLatency;
        private double _blockDurationMs;
        private int _driverVersion;

        private int[] _inType;
        private int[] _outType;
        private float[][] _inF;
        private float[][] _outF;

        private IntPtr[] _inPtr0;
        private IntPtr[] _inPtr1;
        private IntPtr[] _outPtr0;
        private IntPtr[] _outPtr1;

        // per-callback scratch (allocated once in Start)
        private short[] _sI16;
        private int[] _sI32;
        private double[] _sF64;
        private float[] _sF32;
        private byte[] _sB;
        private byte[] _sB4;
        private IntPtr _scratch;                    // _block * 8 bytes of scratch memory

        private Action<float[][], float[][], int> _cb;

        // cached IASIO delegates
        private FnInit _fInit;
        private FnFillName _fDriverName;
        private FnFillName _fErrorMessage;
        private FnNoArgInt _fDriverVersion;
        private FnNoArgInt _fStart;
        private FnNoArgInt _fStop;
        private FnNoArgInt _fDisposeBuffers;
        private FnNoArgInt _fControlPanel;
        private FnNoArgInt _fOutputReady;
        private FnGetChannels _fGetChannels;
        private FnGetLatencies _fGetLatencies;
        private FnGetBufferSize _fGetBufferSize;
        private FnCanSampleRate _fCanSampleRate;
        private FnGetSampleRate _fGetSampleRate;
        private FnSetSampleRate _fSetSampleRate;
        private FnGetChannelInfo _fGetChannelInfo;
        private FnCreateBuffers _fCreateBuffers;

        // cached callbacks (GC roots for as long as the driver may call them)
        private BufferSwitchCb _cbBufferSwitch;
        private SampleRateDidChangeCb _cbSampleRate;
        private AsioMessageCb _cbAsioMessage;
        private BufferSwitchTimeInfoCb _cbBufferSwitchTimeInfo;

        private string _strategy = "";
        private IntPtr _stopTarget;

        // ==================================================================
        // construction
        // ==================================================================
        [Conditional("ASIO_TRACE")]
        private static void Trace(string msg)
        {
            Console.Error.WriteLine("[asio] " + msg);
        }

        public AsioEngine()
        {
            _cpu = -1.0;
            _block = 0;
            _rate = 0;
            _driverVersion = 1;
            _inType = new int[0];
            _outType = new int[0];
            _inF = new float[0][];
            _outF = new float[0][];
            _inPtr0 = new IntPtr[0];
            _inPtr1 = new IntPtr[0];
            _outPtr0 = new IntPtr[0];
            _outPtr1 = new IntPtr[0];
        }

        // ==================================================================
        // driver enumeration (HKLM\SOFTWARE\ASIO, 64- and 32-bit views)
        // ==================================================================
        public static AsioDriverInfo[] GetDrivers()
        {
            List<AsioDriverInfo> list = new List<AsioDriverInfo>();
            List<string> seen = new List<string>();
            try
            {
                ReadAsioKey(RegistryView.Registry64, list, seen);
            }
            catch (Exception)
            {
            }
            try
            {
                ReadAsioKey(RegistryView.Registry32, list, seen);
            }
            catch (Exception)
            {
            }
            return list.ToArray();
        }

        private static void ReadAsioKey(RegistryView view, List<AsioDriverInfo> list, List<string> seen)
        {
            RegistryKey baseKey = null;
            RegistryKey asio = null;
            try
            {
                baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                asio = baseKey.OpenSubKey("SOFTWARE\\ASIO");
                if (asio == null)
                {
                    return;
                }
                string[] names = asio.GetSubKeyNames();
                for (int i = 0; i < names.Length; i++)
                {
                    string name = names[i];
                    string clsid = "";
                    string desc = "";
                    RegistryKey sub = null;
                    try
                    {
                        sub = asio.OpenSubKey(name);
                        if (sub != null)
                        {
                            object o = sub.GetValue("CLSID");
                            if (o != null)
                            {
                                clsid = o.ToString().Trim();
                            }
                            object d = sub.GetValue("Description");
                            if (d != null)
                            {
                                desc = d.ToString().Trim();
                            }
                        }
                    }
                    catch (Exception)
                    {
                    }
                    finally
                    {
                        if (sub != null)
                        {
                            sub.Close();
                        }
                    }

                    AsioDriverInfo info = new AsioDriverInfo();
                    info.Name = name;
                    info.Clsid = clsid;
                    info.Description = (desc.Length == 0) ? name : desc;

                    string dedupe = name.ToLowerInvariant() + "|" + clsid.ToLowerInvariant();
                    if (seen.Contains(dedupe))
                    {
                        continue;
                    }
                    seen.Add(dedupe);
                    list.Add(info);
                }
            }
            finally
            {
                if (asio != null)
                {
                    asio.Close();
                }
                if (baseKey != null)
                {
                    baseKey.Close();
                }
            }
        }

        private static AsioDriverInfo FindDriver(string driverName)
        {
            AsioDriverInfo[] all = GetDrivers();
            int i;
            for (i = 0; i < all.Length; i++)
            {
                if (string.Equals(all[i].Name, driverName, StringComparison.OrdinalIgnoreCase))
                {
                    return all[i];
                }
            }
            for (i = 0; i < all.Length; i++)
            {
                if (string.Equals(all[i].Description, driverName, StringComparison.OrdinalIgnoreCase))
                {
                    return all[i];
                }
            }
            for (i = 0; i < all.Length; i++)
            {
                if (all[i].Name.IndexOf(driverName, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return all[i];
                }
            }
            return null;
        }

        private static string NormalizeClsid(string clsid)
        {
            if (clsid == null)
            {
                return null;
            }
            string s = clsid.Trim();
            if (s.Length == 0)
            {
                return null;
            }
            if (s[0] != '{')
            {
                s = "{" + s + "}";
            }
            return s;
        }

        private static bool ParseClsid(string clsid, out Guid guid)
        {
            guid = Guid.Empty;
            string s = NormalizeClsid(clsid);
            if (s == null)
            {
                return false;
            }
            try
            {
                guid = new Guid(s);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string HrMeaning(int hr)
        {
            switch (unchecked((uint)hr))
            {
                case 0x80040154: return "REGDB_E_CLASSNOTREG";
                case 0x80040111: return "CLASS_E_CLASSNOTAVAILABLE";
                case 0x80004005: return "E_FAIL";
                case 0x8007007E: return "ERROR_MOD_NOT_FOUND";
                case 0x8007007F: return "ERROR_PROC_NOT_FOUND";
                case 0x80070005: return "ERROR_ACCESS_DENIED";
                case 0x80004002: return "E_NOINTERFACE";
                case 0x8007000E: return "E_OUTOFMEMORY";
                case 0x80010106: return "RPC_E_CHANGED_MODE";
                default: return "";
            }
        }

        private static string AsioErrorText(int err)
        {
            switch (err)
            {
                case ASE_OK: return "ASE_OK";
                case ASE_NotPresent: return "ASE_NotPresent";
                case ASE_HWMalfunction: return "ASE_HWMalfunction";
                case ASE_InvalidParameter: return "ASE_InvalidParameter";
                case ASE_InvalidMode: return "ASE_InvalidMode";
                case ASE_SPNotAdvancing: return "ASE_SPNotAdvancing";
                case ASE_NoClock: return "ASE_NoClock";
                case ASE_NoMemory: return "ASE_NoMemory";
                default: return "0x" + err.ToString("X8");
            }
        }

        // ==================================================================
        // public surface
        // ==================================================================
        public int SampleRate
        {
            get { return _rate; }
        }

        public int BlockFrames
        {
            get { return _block; }
        }

        public int InputChannels
        {
            get { return _inCh; }
        }

        public int OutputChannels
        {
            get { return _outCh; }
        }

        public int InputLatencySamples
        {
            get { return _inLatency; }
        }

        public int OutputLatencySamples
        {
            get { return _outLatency; }
        }

        public string LastError
        {
            get { return _lastError; }
        }

        public double CpuLoadPercent
        {
            get
            {
                if (_cpu < 0.0)
                {
                    return 0.0;
                }
                return _cpu;
            }
        }

        public bool IsRunning
        {
            get
            {
                return Interlocked.CompareExchange(ref _running, 0, 0) == 1 && _asio != IntPtr.Zero;
            }
        }

        public bool OpenControlPanel()
        {
            IntPtr asio = _asio;
            FnNoArgInt fn = _fControlPanel;
            if (asio == IntPtr.Zero || fn == null)
            {
                return false;
            }
            // controlPanel() is modal, so it is posted to the driver's STA thread
            // instead of blocking the caller. Best effort by definition.
            return PostToSta(delegate()
            {
                try
                {
                    fn(asio);
                }
                catch (Exception)
                {
                }
            });
        }

        // ==================================================================
        // the driver's COM apartment
        //
        // ASIO drivers register ThreadingModel=Apartment in-proc servers and
        // hand out their IASIO pointer only to an STA caller: from an MTA
        // thread COM returns a combase proxy instead (QI/AddRef/Release only)
        // whose slot 0 is QueryInterface, not init().  Every COM/ASIO call is
        // therefore funnelled through one dedicated STA thread.
        // ==================================================================
        private sealed class StaOp
        {
            public Action Work;
            public ManualResetEvent Done;
        }

        private Thread _staThread;
        private readonly object _staLock = new object();
        private readonly object _opLock = new object();
        private readonly Queue<StaOp> _staQueue = new Queue<StaOp>();
        private AutoResetEvent _staWake;
        private ManualResetEvent _staReady;
        private volatile int _staComHr = -1;
        private volatile bool _staExit;

        private bool EnsureStaThread()
        {
            lock (_staLock)
            {
                if (_staThread != null)
                {
                    return true;
                }
                _staWake = new AutoResetEvent(false);
                _staReady = new ManualResetEvent(false);
                _staComHr = -1;
                Thread t = new Thread(StaLoop);
                t.IsBackground = true;
                t.Name = "asio-sta";
                try
                {
                    t.SetApartmentState(ApartmentState.STA);
                    t.Start();
                }
                catch (Exception)
                {
                    return false;
                }
                _staThread = t;
                _staReady.WaitOne(2000);
                return _staComHr == 0 || _staComHr == 1;
            }
        }

        private void StaLoop()
        {
            int hr = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED);
            _staComHr = hr;
            try
            {
                if (_staReady != null)
                {
                    _staReady.Set();
                }
            }
            catch (Exception)
            {
            }
            if (hr != 0 && hr != 1)
            {
                // Not an STA: driving an Apartment-threaded ASIO driver from here
                // would give us a marshalled proxy, never an IASIO pointer.
                return;
            }
            try
            {
                while (true)
                {
                    StaOp op = null;
                    lock (_staLock)
                    {
                        if (_staQueue.Count > 0)
                        {
                            op = _staQueue.Dequeue();
                        }
                    }
                    if (op != null)
                    {
                        try
                        {
                            if (op.Work != null)
                            {
                                op.Work();
                            }
                        }
                        catch (Exception)
                        {
                        }
                        if (op.Done != null)
                        {
                            try
                            {
                                op.Done.Set();
                            }
                            catch (Exception)
                            {
                            }
                        }
                        continue;
                    }
                    if (_staExit)
                    {
                        break;
                    }
                    _staWake.WaitOne(50);
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                if (hr == 0 || hr == 1)
                {
                    try
                    {
                        CoUninitialize();
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        private bool RunOnSta(Action work, int timeoutMs)
        {
            if (work == null)
            {
                return false;
            }
            if (_staThread == null)
            {
                return false;
            }
            if (Thread.CurrentThread == _staThread)
            {
                work();
                return true;
            }
            lock (_opLock)
            {
                StaOp op = new StaOp();
                op.Work = work;
                op.Done = new ManualResetEvent(false);
                bool posted;
                lock (_staLock)
                {
                    posted = _staThread != null && !_staExit;
                    if (posted)
                    {
                        _staQueue.Enqueue(op);
                        _staWake.Set();
                    }
                }
                if (!posted)
                {
                    return false;
                }
                bool ok = op.Done.WaitOne(timeoutMs);
                try
                {
                    op.Done.Close();
                }
                catch (Exception)
                {
                }
                return ok;
            }
        }

        private bool PostToSta(Action work)
        {
            if (work == null || _staThread == null)
            {
                return false;
            }
            lock (_staLock)
            {
                if (_staThread == null || _staExit)
                {
                    return false;
                }
                StaOp op = new StaOp();
                op.Work = work;
                op.Done = null;
                _staQueue.Enqueue(op);
                _staWake.Set();
                return true;
            }
        }

        private void ShutdownSta()
        {
            Thread t = _staThread;
            _staThread = null;
            _staExit = true;
            if (_staWake != null)
            {
                try
                {
                    _staWake.Set();
                }
                catch (Exception)
                {
                }
            }
            if (t != null)
            {
                try
                {
                    t.Join(1000);
                }
                catch (Exception)
                {
                }
            }
        }

        // ==================================================================
        // Start
        // ==================================================================
        public bool Start(string driverName, int sampleRate, int blockFrames,
                          Action<float[][], float[][], int> processCallback)
        {
            Stop();
            _log.Length = 0;
            _lastError = "";
            _strategy = "";
            _callbackErrors = 0;
            _callbackCount = 0;
            _cpu = -1.0;

            if (processCallback == null)
            {
                _lastError = "error: processCallback is null";
                return false;
            }
            _cb = processCallback;

            if (string.IsNullOrEmpty(driverName))
            {
                _lastError = "error: driverName is empty";
                return false;
            }

            AsioDriverInfo info = FindDriver(driverName);
            if (info == null)
            {
                _lastError = "error: ASIO driver '" + driverName + "' not found in HKLM\\SOFTWARE\\ASIO";
                return false;
            }

            if (!EnsureStaThread())
            {
                _lastError = "error: could not start the STA thread the ASIO driver lives in";
                return false;
            }

            bool ok = false;
            string failure = null;
            Action work = delegate()
            {
                string f;
                ok = DoStart(info, sampleRate, blockFrames, out f);
                failure = f;
            };
            if (!RunOnSta(work, 8000))
            {
                _abandoned = true;
                _lastError = "error: ASIO init()/start() did not return within 8 s";
                return false;
            }
            if (!ok)
            {
                _lastError = (failure == null) ? "error: start failed" : failure;
                return false;
            }
            return true;
        }

        // Runs on the STA thread only.
        private bool DoStart(AsioDriverInfo info, int sampleRate, int blockFrames, out string failure)
        {
            failure = null;
            IntPtr asio = IntPtr.Zero;
            string how = null;
            if (!OpenDriver(info, out asio, out how))
            {
                failure = "error: could not instantiate ASIO driver '" + info.Name + "' (" + info.Clsid + "): " +
                          _log.ToString();
                CleanupAfterFailedStart();
                return false;
            }

            _asio = asio;
            if (!BindDelegates())
            {
                failure = "error: could not read IASIO vtable of '" + info.Name + "'";
                CleanupAfterFailedStart();
                return false;
            }

            if (!Configure(info, sampleRate, blockFrames, how))
            {
                failure = _lastError;
                if (failure == null || failure.Length == 0)
                {
                    failure = "error: configure failed";
                }
                CleanupAfterFailedStart();
                return false;
            }

            _lastError = "ok: " + _strategy;
            return true;
        }

        // ==================================================================
        // driver instantiation
        // ==================================================================
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private bool OpenDriver(AsioDriverInfo info, out IntPtr asio, out string how)
        {
            asio = IntPtr.Zero;
            how = null;

            // --- 1. COM class factory (registry CLSID, apartment COM) ------
            IntPtr cf = IntPtr.Zero;
            Guid clsid;
            if (!ParseClsid(info.Clsid, out clsid))
            {
                _log.Append("COM: invalid CLSID '" + info.Clsid + "'; ");
            }
            else
            {
                Guid iidCf = IID_IClassFactory;
                int hr = CoGetClassObject(ref clsid, CLSCTX_INPROC_SERVER, IntPtr.Zero, ref iidCf, out cf);
                if (hr != 0 || cf == IntPtr.Zero)
                {
                    _log.Append("COM: CoGetClassObject(0x" + hr.ToString("X8") + " " + HrMeaning(hr) + "); ");
                    cf = IntPtr.Zero;
                }
                else
                {
                    IntPtr obj;
                    string sub;
                    if (CreateFromClassFactory(cf, clsid, out obj, out sub))
                    {
                        if (AdoptAndInit(obj))
                        {
                            asio = obj;
                            how = "COM class factory: CoGetClassObject + IClassFactory::CreateInstance(riid=" + sub + ")";
                            _strategy = how;
                            return true;
                        }
                        _log.Append("COM: CreateInstance(" + sub + ") ok but IASIO::init failed; ");
                        // Never adopt the same object twice; do not Release() it either
                        // (IASIO has no IUnknown prefix we can trust).
                        obj = IntPtr.Zero;
                    }
                    else
                    {
                        _log.Append("COM: " + sub + "; ");
                    }
                    ReleaseClassFactory(cf);
                    cf = IntPtr.Zero;
                }

                // --- 1b. CoCreateInstance(clsid, 0, CLSCTX_INPROC_SERVER, clsid) ---
                Guid riidClsid = clsid;
                IntPtr co;
                int hrCo = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref riidClsid, out co);
                if (hrCo == 0 && co != IntPtr.Zero)
                {
                    if (AdoptAndInit(co))
                    {
                        asio = co;
                        how = "COM CoCreateInstance(riid=CLSID)";
                        _strategy = how;
                        return true;
                    }
                    _log.Append("COM: CoCreateInstance(riid=CLSID) ok but IASIO::init failed; ");
                }
                else
                {
                    _log.Append("COM: CoCreateInstance(0x" + hrCo.ToString("X8") + " " + HrMeaning(hrCo) + "); ");
                }
            }

            // --- 2. direct DllGetClassObject export -----------------------
            IntPtr hmod = IntPtr.Zero;
            string dll = GetInprocServerPath(info.Clsid);
            if (dll != null)
            {
                hmod = LoadLibraryW(dll);
                if (hmod == IntPtr.Zero)
                {
                    _log.Append("DLL: LoadLibrary('" + dll + "') err " + Marshal.GetLastWin32Error() + "; ");
                }
            }
            else
            {
                _log.Append("DLL: no InprocServer32 path; ");
            }

            if (hmod != IntPtr.Zero)
            {
                IntPtr pDgc = GetProcAddress(hmod, "DllGetClassObject");
                if (pDgc != IntPtr.Zero && ParseClsid(info.Clsid, out clsid))
                {
                    IntPtr dcf = IntPtr.Zero;
                    try
                    {
                        DllGetClassObjectFn dgc = (DllGetClassObjectFn)Marshal.GetDelegateForFunctionPointer(
                            pDgc, typeof(DllGetClassObjectFn));
                        Guid iidCf = IID_IClassFactory;
                        int hr = dgc(ref clsid, ref iidCf, out dcf);
                        if (hr != 0 || dcf == IntPtr.Zero)
                        {
                            _log.Append("DLL: DllGetClassObject(0x" + hr.ToString("X8") + " " + HrMeaning(hr) + "); ");
                            dcf = IntPtr.Zero;
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Append("DLL: DllGetClassObject threw " + ex.GetType().Name + "; ");
                    }

                    if (dcf != IntPtr.Zero)
                    {
                        IntPtr obj;
                        string sub;
                        if (CreateFromClassFactory(dcf, clsid, out obj, out sub))
                        {
                            if (AdoptAndInit(obj))
                            {
                                asio = obj;
                                how = "DLL DllGetClassObject + IClassFactory::CreateInstance(" + sub + ")";
                                _strategy = how;
                                return true;
                            }
                            _log.Append("DLL: DllGetClassObject path created object but init failed; ");
                        }
                        else
                        {
                            _log.Append("DLL: DllGetClassObject path " + sub + "; ");
                        }
                        ReleaseClassFactory(dcf);
                    }
                }
                else
                {
                    _log.Append("DLL: no DllGetClassObject export in " + dll + "; ");
                }
            }

            // --- 3. file exports: GetAsioObject() / ASIOInit() ------------
            if (hmod != IntPtr.Zero)
            {
                IntPtr pGet = GetProcAddress(hmod, "GetAsioObject");
                if (pGet != IntPtr.Zero)
                {
                    try
                    {
                        GetAsioObjectFn fn = (GetAsioObjectFn)Marshal.GetDelegateForFunctionPointer(
                            pGet, typeof(GetAsioObjectFn));
                        IntPtr obj = fn();
                        if (LooksLikeObject(obj) && AdoptAndInit(obj))
                        {
                            asio = obj;
                            how = "DLL export: GetAsioObject()";
                            _strategy = how;
                            return true;
                        }
                        _log.Append("DLL: GetAsioObject returned an unusable pointer; ");
                    }
                    catch (Exception ex)
                    {
                        _log.Append("DLL: GetAsioObject threw " + ex.GetType().Name + "; ");
                    }
                }

                IntPtr pInit = GetProcAddress(hmod, "ASIOInit");
                if (pInit != IntPtr.Zero)
                {
                    // ASIOInit() may be the host-side ASIODriverInfo flavour; give it a
                    // generous zeroed scratch area so a legacy implementation that writes
                    // an ASIODriverInfo cannot corrupt our stack.
                    IntPtr scratch = Marshal.AllocHGlobal(256);
                    try
                    {
                        byte[] zero = new byte[256];
                        Marshal.Copy(zero, 0, scratch, 256);
                        AsioInitFn fn = (AsioInitFn)Marshal.GetDelegateForFunctionPointer(
                            pInit, typeof(AsioInitFn));
                        int hr = fn(scratch);
                        IntPtr obj = Marshal.ReadIntPtr(scratch);
                        if (LooksLikeObject(obj) && AdoptAndInit(obj))
                        {
                            asio = obj;
                            how = "DLL export: ASIOInit(IASIO**)";
                            _strategy = how;
                            return true;
                        }
                        _log.Append("DLL: ASIOInit hr=" + hr + " did not yield an IASIO; ");
                    }
                    catch (Exception ex)
                    {
                        _log.Append("DLL: ASIOInit threw " + ex.GetType().Name + "; ");
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(scratch);
                    }
                }

                if (!string.IsNullOrEmpty(dll))
                {
                    _log.Append("DLL: no usable export in '" + dll + "'; ");
                }
            }

            return false;
        }

        private bool CreateFromClassFactory(IntPtr cf, Guid clsid,
                                            out IntPtr obj, out string sub)
        {
            obj = IntPtr.Zero;
            sub = "";
            CreateInstanceFn create;
            try
            {
                create = (CreateInstanceFn)GetVtEntry(cf, 3, typeof(CreateInstanceFn));
            }
            catch (Exception ex)
            {
                sub = "IClassFactory vtable unreadable (" + ex.GetType().Name + ")";
                return false;
            }

            // The driver CLSID is the IID: CoCreateInstance(clsid, 0,
            // CLSCTX_INPROC_SERVER, clsid, &obj) and classFactory->CreateInstance(0,
            // clsid, &obj) are what libopenmpt / JUCE do, and it is the only riid
            // that yields IASIO.  riid = IID_IUnknown gives a tiny 4-slot COM
            // wrapper whose slot 0 is QueryInterface -- calling init() on that is
            // what used to AccessViolation, so it is never requested.
            Guid riid = clsid;
            IntPtr candidate = IntPtr.Zero;
            int hr;
            try
            {
                hr = create(cf, IntPtr.Zero, ref riid, out candidate);
            }
            catch (Exception ex)
            {
                sub = "CreateInstance threw " + ex.GetType().Name;
                return false;
            }
            if (hr == 0 && candidate != IntPtr.Zero)
            {
                Trace("CreateInstance(riid=CLSID) -> ptr 0x" + candidate.ToInt64().ToString("X"));
                obj = candidate;
                sub = "CLSID";
                return true;
            }
            Trace("CreateInstance(riid=CLSID) hr=0x" + hr.ToString("X8"));
            sub = "CreateInstance(riid=CLSID) hr=0x" + hr.ToString("X8") + " " + HrMeaning(hr);
            return false;
        }

        private static void ReleaseClassFactory(IntPtr cf)
        {
            if (cf == IntPtr.Zero)
            {
                return;
            }
            try
            {
                ReleaseFn rel = (ReleaseFn)GetVtEntry(cf, 2, typeof(ReleaseFn));
                rel(cf);
            }
            catch (Exception)
            {
            }
        }

        // Probe an unknown pointer before we let it into the vtable: both the
        // object and its vtable pointer must be committed, readable memory.
        private static bool LooksLikeObject(IntPtr p)
        {
            if (p == IntPtr.Zero)
            {
                return false;
            }
            if (!IsReadable(p, IntPtr.Size))
            {
                return false;
            }
            IntPtr vt = Marshal.ReadIntPtr(p);
            if (vt == IntPtr.Zero)
            {
                return false;
            }
            return IsReadable(vt, IntPtr.Size * 4);
        }

        private static bool IsReadable(IntPtr address, int bytes)
        {
            IntPtr read;
            byte[] buf = new byte[bytes];
            if (!ReadProcessMemory(GetCurrentProcess(), address, buf, (IntPtr)bytes, out read))
            {
                return false;
            }
            return read == (IntPtr)bytes;
        }

        private static Delegate GetVtEntry(IntPtr obj, int slot, Type delegateType)
        {
            IntPtr vt = Marshal.ReadIntPtr(obj);
            IntPtr fn = Marshal.ReadIntPtr(vt, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fn, delegateType);
        }

        private static string GetInprocServerPath(string clsid)
        {
            string s = NormalizeClsid(clsid);
            if (s == null)
            {
                return null;
            }
            string[] roots = new string[]
            {
                "SOFTWARE\\Classes\\CLSID\\" + s + "\\InprocServer32",
                "SOFTWARE\\Classes\\WOW6432Node\\CLSID\\" + s + "\\InprocServer32"
            };
            int i;
            for (i = 0; i < roots.Length; i++)
            {
                RegistryKey baseKey = null;
                RegistryKey k = null;
                try
                {
                    baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                    k = baseKey.OpenSubKey(roots[i]);
                    if (k != null)
                    {
                        object v = k.GetValue(null);
                        if (v != null)
                        {
                            string path = v.ToString().Trim();
                            if (path.Length > 0)
                            {
                                return path;
                            }
                        }
                    }
                }
                catch (Exception)
                {
                }
                finally
                {
                    if (k != null)
                    {
                        k.Close();
                    }
                    if (baseKey != null)
                    {
                        baseKey.Close();
                    }
                }
            }
            return null;
        }

        // ==================================================================
        // IASIO delegate cache
        // ==================================================================
        private bool BindDelegates()
        {
            IntPtr asio = _asio;
            if (asio == IntPtr.Zero || !IsReadable(asio, IntPtr.Size))
            {
                return false;
            }
            IntPtr vt = Marshal.ReadIntPtr(asio);
            if (vt == IntPtr.Zero || !IsReadable(vt, IntPtr.Size * (_vtableBase + 21)))
            {
                Trace("BindDelegates: vtable 0x" + vt.ToInt64().ToString("X") + " not readable");
                return false;
            }

            int slot;
            for (slot = 0; slot < _vtableBase + 21; slot++)
            {
                Trace("BindDelegates: vt[" + slot + "] = 0x" +
                      Marshal.ReadIntPtr(vt, slot * IntPtr.Size).ToInt64().ToString("X"));
            }

            int b = _vtableBase;
            _fInit = (FnInit)GetVtEntry(asio, b + 0, typeof(FnInit));
            _fDriverName = (FnFillName)GetVtEntry(asio, b + 1, typeof(FnFillName));
            _fDriverVersion = (FnNoArgInt)GetVtEntry(asio, b + 2, typeof(FnNoArgInt));
            _fErrorMessage = (FnFillName)GetVtEntry(asio, b + 3, typeof(FnFillName));
            _fStart = (FnNoArgInt)GetVtEntry(asio, b + 4, typeof(FnNoArgInt));
            _fStop = (FnNoArgInt)GetVtEntry(asio, b + 5, typeof(FnNoArgInt));
            _fGetChannels = (FnGetChannels)GetVtEntry(asio, b + 6, typeof(FnGetChannels));
            _fGetLatencies = (FnGetLatencies)GetVtEntry(asio, b + 7, typeof(FnGetLatencies));
            _fGetBufferSize = (FnGetBufferSize)GetVtEntry(asio, b + 8, typeof(FnGetBufferSize));
            _fCanSampleRate = (FnCanSampleRate)GetVtEntry(asio, b + 9, typeof(FnCanSampleRate));
            _fGetSampleRate = (FnGetSampleRate)GetVtEntry(asio, b + 10, typeof(FnGetSampleRate));
            _fSetSampleRate = (FnSetSampleRate)GetVtEntry(asio, b + 11, typeof(FnSetSampleRate));
            // 12 getClockSources, 13 setClockSource, 14 getSamplePosition are not used.
            _fGetChannelInfo = (FnGetChannelInfo)GetVtEntry(asio, b + 15, typeof(FnGetChannelInfo));
            _fCreateBuffers = (FnCreateBuffers)GetVtEntry(asio, b + 16, typeof(FnCreateBuffers));
            _fDisposeBuffers = (FnNoArgInt)GetVtEntry(asio, b + 17, typeof(FnNoArgInt));
            _fControlPanel = (FnNoArgInt)GetVtEntry(asio, b + 18, typeof(FnNoArgInt));
            // 19 future, 20 outputReady
            _fOutputReady = (FnNoArgInt)GetVtEntry(asio, b + 20, typeof(FnNoArgInt));
            return true;
        }

        // Put the candidate in place, prove it really is IASIO, bind its vtable and
        // call init().  Returns false without calling into the object when the
        // pointer does not look like an ASIO driver.
        //
        // HandleProcessCorruptedStateExceptions: on this box Focusrite USB ASIO and
        // Realtek ASIO fault *inside* init() (first-chance AV in the driver).  The
        // attribute turns that into a normal catch here so the host gets a clean
        // failure instead of dying; we never continue after it, we drop the object.
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private bool AdoptAndInit(IntPtr candidate)
        {
            Trace("AdoptAndInit p=0x" + candidate.ToInt64().ToString("X"));
            if (candidate == IntPtr.Zero || !IsReadable(candidate, IntPtr.Size))
            {
                Trace("AdoptAndInit: pointer not readable");
                return false;
            }
            Trace("AdoptAndInit: readable, vtable=0x" + Marshal.ReadIntPtr(candidate).ToInt64().ToString("X"));
            if (!LooksLikeObject(candidate))
            {
                Trace("AdoptAndInit: vtable unreadable");
                return false;
            }
            IntPtr previous = _asio;
            _asio = candidate;
            _fInit = null;
            if (!DetectVtableBase())
            {
                Trace("AdoptAndInit: vtable is not IASIO (no driver name at slot 1 or 4)");
                _asio = previous;
                return false;
            }
            bool ok = BindDelegates();
            Trace("AdoptAndInit: base=" + _vtableBase + " BindDelegates -> " + ok);
            if (ok)
            {
                // A real window handle first: some drivers dereference sysHandle.
                try
                {
                    Trace("AdoptAndInit: calling init(desktop)");
                    ok = _fInit(candidate, GetDesktopWindow()) == 1;
                    Trace("AdoptAndInit: init(desktop) -> " + ok);
                }
                catch (Exception)
                {
                    ok = false;
                }
                if (!ok)
                {
                    try
                    {
                        Trace("AdoptAndInit: calling init(0)");
                        ok = _fInit(candidate, IntPtr.Zero) == 1;
                    }
                    catch (Exception)
                    {
                        ok = false;
                    }
                }
            }
            if (!ok)
            {
                _asio = previous;
            }
            // A rejected candidate is deliberately not Release()d: for the classic
            // layout slot 2 is getErrorMessage, not Release.
            return ok;
        }

        // ASIO drivers that register a COM class put IUnknown in front of the
        // IASIO methods, i.e. the vtable is
        //   0 QueryInterface, 1 AddRef, 2 Release, 3 init, 4 getDriverName, ...
        // while a plain IASIO object starts at init (slot 0).  getDriverName is a
        // harmless, side-effect free way to tell the two apart:  for the COM
        // flavour it is at slot 4, for plain IASIO at slot 1.
        private bool DetectVtableBase()
        {
            IntPtr asio = _asio;
            IntPtr vt = Marshal.ReadIntPtr(asio);
            if (vt == IntPtr.Zero)
            {
                return false;
            }
            IntPtr buf = Marshal.AllocHGlobal(256);
            try
            {
                byte[] zero = new byte[256];
                _vtableBase = 0;
                if (!IsReadable(vt, IntPtr.Size * 2))
                {
                    return false;
                }
                Marshal.Copy(zero, 0, buf, 256);
                try
                {
                    FnFillName n1 = (FnFillName)GetVtEntry(asio, 1, typeof(FnFillName));
                    n1(asio, buf);
                }
                catch (Exception)
                {
                }
                if (IsPrintableName(buf, 128))
                {
                    _vtableBase = 0;
                    return true;
                }

                _vtableBase = 3;
                if (!IsReadable(vt, IntPtr.Size * 5))
                {
                    _vtableBase = 0;
                    return false;
                }
                Marshal.Copy(zero, 0, buf, 256);
                try
                {
                    FnFillName n4 = (FnFillName)GetVtEntry(asio, 4, typeof(FnFillName));
                    n4(asio, buf);
                }
                catch (Exception)
                {
                }
                if (IsPrintableName(buf, 128))
                {
                    return true;
                }
                _vtableBase = 0;
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        private static bool IsPrintableName(IntPtr buf, int max)
        {
            int i = 0;
            for (i = 0; i < max; i++)
            {
                byte b = Marshal.ReadByte(buf, i);
                if (b == 0)
                {
                    break;
                }
                if (b < 0x20 || b > 0x7E)
                {
                    return false;
                }
            }
            return i >= 2;
        }

        // ==================================================================
        // configuration (channels, buffer size, sample rate, buffers)
        // ==================================================================
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private bool Configure(AsioDriverInfo info, int requestedRate, int requestedBlock, string how)
        {
            IntPtr asio = _asio;
            int i;

            // ---- driver name / version -----------------------------------
            String driverName = "";
            String driverErr = "";
            IntPtr nameBuf = Marshal.AllocHGlobal(160);
            try
            {
                byte[] zero = new byte[160];
                Marshal.Copy(zero, 0, nameBuf, 160);
                _fDriverName(asio, nameBuf);
                driverName = Marshal.PtrToStringAnsi(nameBuf);
                if (driverName == null)
                {
                    driverName = "";
                }
                _driverVersion = _fDriverVersion(asio);
                if (_driverVersion < 1 || _driverVersion > 100)
                {
                    _driverVersion = 2;             // unreadable version: assume ASIO 2.x
                }
                Marshal.Copy(zero, 0, nameBuf, 160);
                try
                {
                    _fErrorMessage(asio, nameBuf);
                    driverErr = Marshal.PtrToStringAnsi(nameBuf);
                    if (driverErr == null)
                    {
                        driverErr = "";
                    }
                }
                catch (Exception)
                {
                }
            }
            catch (Exception ex)
            {
                _log.Append("init: getDriverName threw " + ex.GetType().Name + "; ");
            }
            finally
            {
                Marshal.FreeHGlobal(nameBuf);
            }

            // ---- channels -------------------------------------------------
            int numIn;
            int numOut;
            int err = _fGetChannels(asio, out numIn, out numOut);
            Trace("getChannels ret=" + err + " in=" + numIn + " out=" + numOut);
            if (err != ASE_OK)
            {
                _lastError = "error: getChannels -> " + AsioErrorText(err) + " (" + info.Name + ")";
                return false;
            }
            if (numOut < 1)
            {
                _lastError = "error: driver reports no output channels (" + numOut + " out, " + numIn + " in)";
                return false;
            }

            int wantedIn = numIn < 2 ? numIn : 2;
            int wantedOut = numOut < 2 ? numOut : 2;
            if (wantedIn < 0)
            {
                wantedIn = 0;
            }

            // ---- buffer size ---------------------------------------------
            int minSize;
            int maxSize;
            int preferred;
            int granularity;
            err = _fGetBufferSize(asio, out minSize, out maxSize, out preferred, out granularity);
            Trace("getBufferSize ret=" + err + " min=" + minSize + " max=" + maxSize + " pref=" + preferred + " gran=" + granularity);
            if (err != ASE_OK)
            {
                _lastError = "error: getBufferSize -> " + AsioErrorText(err);
                return false;
            }
            if (minSize <= 0)
            {
                minSize = 1;
            }
            if (maxSize < minSize)
            {
                maxSize = minSize;
            }
            int block = requestedBlock;
            if (block <= 0 || block < minSize || block > maxSize)
            {
                block = preferred;
            }
            else if (granularity > 0 && ((block - minSize) % granularity) != 0)
            {
                block = preferred;
            }
            if (block <= 0 || block < minSize || block > maxSize)
            {
                block = preferred > 0 ? preferred : minSize;
            }
            if (block <= 0)
            {
                block = 512;
            }
            _block = block;

            // ---- sample rate ---------------------------------------------
            double currentRate;
            int gotRate = _fGetSampleRate(asio, out currentRate);
            Trace("getSampleRate ret=" + gotRate + " rate=" + currentRate + " driverVersion=" + _driverVersion + " name=" + driverName);
            if (gotRate != ASE_OK || currentRate <= 0.0)
            {
                currentRate = 0.0;
            }
            double rate = currentRate;
            string rateNote = "";
            if (requestedRate > 0)
            {
                if (Math.Abs(requestedRate - currentRate) > 0.5)
                {
                    int can = _fCanSampleRate(asio, requestedRate);
                    if (can == ASE_OK)
                    {
                        int set = _fSetSampleRate(asio, requestedRate);
                        if (set == ASE_OK)
                        {
                            double verify;
                            if (_fGetSampleRate(asio, out verify) == ASE_OK && verify > 0.0)
                            {
                                rate = verify;
                            }
                            else
                            {
                                rate = requestedRate;
                            }
                            rateNote = " set";
                        }
                        else
                        {
                            rateNote = " setSampleRate->" + AsioErrorText(set);
                        }
                    }
                    else
                    {
                        rateNote = " canSampleRate(" + requestedRate + ")->" + AsioErrorText(can);
                    }
                }
                else
                {
                    rate = currentRate;
                }
            }
            if (rate <= 0.0)
            {
                _lastError = "error: driver reports no valid sample rate (" + currentRate + ")";
                return false;
            }
            _rate = (int)Math.Round(rate);
            if (_rate <= 0)
            {
                _rate = 48000;
            }
            _blockDurationMs = (_block * 1000.0) / (double)_rate;

            // ---- channel types -------------------------------------------
            _chanInfoMem = Marshal.AllocHGlobal(64);
            _inType = new int[wantedIn];
            _outType = new int[wantedOut];
            for (i = 0; i < wantedIn; i++)
            {
                int chType;
                string chName;
                bool active;
                if (!ReadChannelInfo(asio, i, true, out chType, out chName, out active) || !IsSupportedSampleType(chType))
                {
                    _log.Append("channels: input " + i + " unsupported type " + chType + "; ");
                    FreeChanInfo();
                    _lastError = "error: unsupported input sample type " + chType + " on channel " + i;
                    return false;
                }
                _inType[i] = chType;
                ChannelInfoText += "in" + i + "[" + chName + " type=" + chType + " active=" + (active ? 1 : 0) + "] ";
                {
                    // diagnostic override: force the input sample type (2 = Int32, 8 = Int32/24)
                    string force = Environment.GetEnvironmentVariable("SNAP_ASIO_INTYPE");
                    if (force != null)
                    {
                        int ft;
                        if (int.TryParse(force, out ft)) { _inType[i] = ft; _log.Append("forcedInType=" + ft + "; "); }
                    }
                }
                if (!active)
                {
                    _log.Append("channels: input " + i + " inactive; ");
                }
            }
            for (i = 0; i < wantedOut; i++)
            {
                int chType;
                string chName;
                bool active;
                if (!ReadChannelInfo(asio, i, false, out chType, out chName, out active) || !IsSupportedSampleType(chType))
                {
                    _log.Append("channels: output " + i + " unsupported type " + chType + "; ");
                    FreeChanInfo();
                    _lastError = "error: unsupported output sample type " + chType + " on channel " + i;
                    return false;
                }
                _outType[i] = chType;
                ChannelInfoText += "out" + i + "[" + chName + " type=" + chType + " active=" + (active ? 1 : 0) + "] ";
                if (!active)
                {
                    _log.Append("channels: output " + i + " inactive; ");
                }
            }
            FreeChanInfo();

            // ---- allocate callback scratch -------------------------------
            _inCh = wantedIn;
            _outCh = wantedOut;
            _inF = new float[_inCh][];
            _outF = new float[_outCh][];
            for (i = 0; i < _inCh; i++)
            {
                _inF[i] = new float[_block];
            }
            for (i = 0; i < _outCh; i++)
            {
                _outF[i] = new float[_block];
            }
            _sI16 = new short[_block];
            _sI32 = new int[_block];
            _sF64 = new double[_block];
            _sF32 = new float[_block];
            _sB = new byte[_block * 8];
            _sB4 = new byte[4];
            _scratch = Marshal.AllocHGlobal(_block * 8);

            // ---- ASIOCallbacks -------------------------------------------
            _cbBufferSwitch = new BufferSwitchCb(CallbackBufferSwitch);
            _cbSampleRate = new SampleRateDidChangeCb(CallbackSampleRateDidChange);
            _cbAsioMessage = new AsioMessageCb(CallbackAsioMessage);
            _cbBufferSwitchTimeInfo = new BufferSwitchTimeInfoCb(CallbackBufferSwitchTimeInfo);

            _callbacksMem = Marshal.AllocHGlobal(IntPtr.Size * 4);
            Marshal.WriteIntPtr(_callbacksMem, 0, Marshal.GetFunctionPointerForDelegate(_cbBufferSwitch));
            Marshal.WriteIntPtr(_callbacksMem, IntPtr.Size * 1, Marshal.GetFunctionPointerForDelegate(_cbSampleRate));
            Marshal.WriteIntPtr(_callbacksMem, IntPtr.Size * 2, Marshal.GetFunctionPointerForDelegate(_cbAsioMessage));
            Marshal.WriteIntPtr(_callbacksMem, IntPtr.Size * 3, Marshal.GetFunctionPointerForDelegate(_cbBufferSwitchTimeInfo));

            // ---- ASIOBufferInfo[in + out], inputs first ------------------
            _numBufferInfos = _inCh + _outCh;
            _infos = Marshal.AllocHGlobal(_numBufferInfos * 24);
            byte[] zeroInfos = new byte[_numBufferInfos * 24];
            Marshal.Copy(zeroInfos, 0, _infos, zeroInfos.Length);
            for (i = 0; i < _inCh; i++)
            {
                IntPtr p = (IntPtr)((long)_infos + i * 24);
                Marshal.WriteInt32(p, 0, 1);            // isInput
                Marshal.WriteInt32(p, 4, i);            // channelNum
            }
            for (i = 0; i < _outCh; i++)
            {
                IntPtr p = (IntPtr)((long)_infos + (_inCh + i) * 24);
                Marshal.WriteInt32(p, 0, 0);            // isInput
                Marshal.WriteInt32(p, 4, i);            // channelNum
            }

            err = _fCreateBuffers(asio, _infos, _numBufferInfos, _block, _callbacksMem);
            if (err != ASE_OK)
            {
                _lastError = "error: createBuffers(" + _numBufferInfos + " ch, " + _block + " frames) -> " + AsioErrorText(err);
                return false;
            }

            // The driver fills buffers[0]/buffers[1] during createBuffers.
            _inPtr0 = new IntPtr[_inCh];
            _inPtr1 = new IntPtr[_inCh];
            _outPtr0 = new IntPtr[_outCh];
            _outPtr1 = new IntPtr[_outCh];
            for (i = 0; i < _inCh; i++)
            {
                IntPtr p = (IntPtr)((long)_infos + i * 24);
                _inPtr0[i] = Marshal.ReadIntPtr(p, 8);
                _inPtr1[i] = Marshal.ReadIntPtr(p, 16);
            }
            for (i = 0; i < _outCh; i++)
            {
                IntPtr p = (IntPtr)((long)_infos + (_inCh + i) * 24);
                _outPtr0[i] = Marshal.ReadIntPtr(p, 8);
                _outPtr1[i] = Marshal.ReadIntPtr(p, 16);
            }

            // ---- latencies ------------------------------------------------
            int inLat;
            int outLat;
            if (_fGetLatencies(asio, out inLat, out outLat) == ASE_OK)
            {
                _inLatency = inLat;
                _outLatency = outLat;
            }

            // ---- go --------------------------------------------------------
            err = _fStart(asio);
            if (err != ASE_OK)
            {
                _lastError = "error: start() -> " + AsioErrorText(err) + " (driver may be in use by another process)";
                return false;
            }

            _cbSampleRateName = driverName;
            _cbErrorMessageText = driverErr;
            _cbDriverVersion = _driverVersion;
            Interlocked.Exchange(ref _callbackCount, 0);
            Interlocked.Exchange(ref _callbackErrors, 0);
            _cpu = -1.0;
            Interlocked.Exchange(ref _running, 1);
            _lastError = "ok: " + how;
            return true;
        }

        private string _cbSampleRateName = "";
        private string _cbErrorMessageText = "";
        private int _cbDriverVersion = 1;

        private bool ReadChannelInfo(IntPtr asio, int channel, bool isInput, out int type,
                                     out string name, out bool active)
        {
            type = -1;
            name = "";
            active = false;
            byte[] zero = new byte[64];
            Marshal.Copy(zero, 0, _chanInfoMem, 64);
            Marshal.WriteInt32(_chanInfoMem, 0, channel);
            Marshal.WriteInt32(_chanInfoMem, 4, isInput ? 1 : 0);
            int err = _fGetChannelInfo(asio, _chanInfoMem);
            if (err != ASE_OK)
            {
                return false;
            }
            active = Marshal.ReadInt32(_chanInfoMem, 8) != 0;
            type = Marshal.ReadInt32(_chanInfoMem, 16);
            Trace("chanInfo ch=" + Marshal.ReadInt32(_chanInfoMem, 0) + " in=" + Marshal.ReadInt32(_chanInfoMem, 4) +
                  " act=" + Marshal.ReadInt32(_chanInfoMem, 8) + " grp=" + Marshal.ReadInt32(_chanInfoMem, 12) +
                  " type=" + Marshal.ReadInt32(_chanInfoMem, 16) + " name=" + Marshal.PtrToStringAnsi((IntPtr)((long)_chanInfoMem + 20)));
            name = Marshal.PtrToStringAnsi((IntPtr)((long)_chanInfoMem + 20));
            if (name == null)
            {
                name = "";
            }
            return true;
        }

        private void FreeChanInfo()
        {
            if (_chanInfoMem != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_chanInfoMem);
                _chanInfoMem = IntPtr.Zero;
            }
        }

        private static bool IsSupportedSampleType(int type)
        {
            switch (type)
            {
                case ASIOSTInt16MSB:
                case ASIOSTInt16LSB:
                case ASIOSTInt24MSB:
                case ASIOSTInt24LSB:
                case ASIOSTInt32MSB:
                case ASIOSTInt32LSB:
                case ASIOSTFloat32LSB:
                case ASIOSTFloat64LSB:
                case ASIOSTFloat32MSB:
                case ASIOSTFloat64MSB:
                case ASIOSTInt32LSB16:
                case ASIOSTInt32LSB18:
                case ASIOSTInt32LSB20:
                case ASIOSTInt32LSB24:
                case ASIOSTInt32MSB16:
                case ASIOSTInt32MSB18:
                case ASIOSTInt32MSB20:
                case ASIOSTInt32MSB24:
                    return true;
                default:
                    return false;
            }
        }

        // ==================================================================
        // Stop / Dispose
        // ==================================================================
        public void Stop()
        {
            IntPtr asio = _asio;
            _asio = IntPtr.Zero;
            Interlocked.Exchange(ref _running, 0);

            if (asio == IntPtr.Zero)
            {
                FreeNative();
                return;
            }

            // Give an in-flight bufferSwitch a chance to notice _running == 0.
            int wait = 20;
            if (_blockDurationMs > 1.0)
            {
                wait = (int)Math.Min(80.0, _blockDurationMs * 2.0 + 10.0);
            }
            try
            {
                Thread.Sleep(wait);
            }
            catch (Exception)
            {
            }

            _stopTarget = asio;
            bool finished = true;
            try
            {
                if (_staThread != null)
                {
                    Action worker = delegate()
                    {
                        StopWorker();
                    };
                    if (!RunOnSta(worker, 3000))
                    {
                        finished = false;
                        _abandoned = true;
                        _log.Append("stop: driver did not answer within 3s, abandoned; ");
                    }
                }
                else
                {
                    StopWorker();
                }
            }
            catch (Exception ex)
            {
                finished = false;
                _abandoned = true;
                _log.Append("stop: " + ex.GetType().Name + "; ");
            }
            _stopTarget = IntPtr.Zero;

            if (finished)
            {
                FreeNative();
                // Drop the cached vtable pointers only when the driver really stopped.
                _fInit = null;
                _fStart = null;
                _fStop = null;
                _fDisposeBuffers = null;
                _fOutputReady = null;
            }
            else
            {
                // Deliberately keep every unmanaged block and delegate alive: an
                // abandoned driver thread may still touch them.
            }
        }

        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private void StopWorker()
        {
            IntPtr asio = _stopTarget;
            if (asio == IntPtr.Zero)
            {
                return;
            }
            try
            {
                FnNoArgInt stop = _fStop;
                if (stop != null)
                {
                    stop(asio);
                }
            }
            catch (Exception)
            {
            }
            try
            {
                lock (_cs)
                {
                    // barrier: a bufferSwitch that is already inside our lock completes
                }
            }
            catch (Exception)
            {
            }
            try
            {
                FnNoArgInt dispose = _fDisposeBuffers;
                if (dispose != null)
                {
                    dispose(asio);
                }
            }
            catch (Exception)
            {
            }
        }

        private void FreeNative()
        {
            if (_abandoned)
            {
                return;
            }
            FreeChanInfo();
            if (_infos != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_infos);
                _infos = IntPtr.Zero;
            }
            if (_callbacksMem != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_callbacksMem);
                _callbacksMem = IntPtr.Zero;
            }
            if (_scratch != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_scratch);
                _scratch = IntPtr.Zero;
            }
            _inPtr0 = new IntPtr[0];
            _inPtr1 = new IntPtr[0];
            _outPtr0 = new IntPtr[0];
            _outPtr1 = new IntPtr[0];
            _numBufferInfos = 0;
        }

        private void CleanupAfterFailedStart()
        {
            IntPtr asio = _asio;
            if (asio != IntPtr.Zero)
            {
                try
                {
                    if (_fStop != null)
                    {
                        _fStop(asio);
                    }
                }
                catch (Exception)
                {
                }
                try
                {
                    if (_fDisposeBuffers != null)
                    {
                        _fDisposeBuffers(asio);
                    }
                }
                catch (Exception)
                {
                }
                _asio = IntPtr.Zero;
            }
            FreeNative();
            if (_lastError.Length == 0)
            {
                _lastError = "error: start failed: " + _log.ToString();
            }
            else if (_log.Length > 0)
            {
                _lastError = _lastError + " [" + _log.ToString() + "]";
            }
        }

        public void Dispose()
        {
            Stop();
            ShutdownSta();
            GC.SuppressFinalize(this);
        }

        // ==================================================================
        // callbacks (driver threads -- no exception may escape)
        // ==================================================================
        private void CallbackBufferSwitch(int doubleBufferIndex, int directProcess)
        {
            try
            {
                ProcessBlock(doubleBufferIndex);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _callbackErrors);
            }
        }

        private IntPtr CallbackBufferSwitchTimeInfo(IntPtr paramsPtr, int doubleBufferIndex, int directProcess)
        {
            try
            {
                ProcessBlock(doubleBufferIndex);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _callbackErrors);
            }
            return paramsPtr;
        }

        private void CallbackSampleRateDidChange(double sRate)
        {
            try
            {
                // Best effort: remember it, the host can restart the engine.
                if (sRate > 0.0)
                {
                    _callbackReportedRate = (int)Math.Round(sRate);
                }
            }
            catch (Exception)
            {
            }
        }

        private int _callbackReportedRate;

        private int CallbackAsioMessage(int selector, int value, IntPtr message, IntPtr opt)
        {
            try
            {
                switch (selector)
                {
                    case kAsioSelectorSupported:
                        return (value == kAsioEngineVersion ||
                                value == kAsioResetRequest ||
                                value == kAsioResyncRequest ||
                                value == kAsioLatenciesChanged) ? 1 : 0;
                    case kAsioEngineVersion:
                        return 2;
                    case kAsioResetRequest:
                        return 1;
                    case kAsioBufferSizeChange:
                        return 0;                       // we cannot re-negotiate mid-flight
                    case kAsioResyncRequest:
                        return 1;
                    case kAsioLatenciesChanged:
                        return 1;
                    case kAsioSupportsTimeInfo:
                        return 0;                       // keep using plain bufferSwitch
                    case kAsioSupportsTimeCode:
                        return 0;
                    default:
                        return 0;
                }
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _callbackErrors);
                return 0;
            }
        }

        // ==================================================================
        // per-block processing
        // ==================================================================
        /// <summary>Last sample-format probe result (for the host diagnostics log).</summary>
        public static string DetectInfo = "";
        /// <summary>Input/output channel names, sample types and activation flags as the driver reports them.</summary>
        public static string ChannelInfoText = "";

        private bool _typeChecked;
        private int _lastHalf;

        /// <summary>
        /// Some drivers (Focusrite USB ASIO among them) report Float32 in getChannelInfo but
        /// deliver 32 bit integer samples. Reading those as float gives a broadband "noise"
        /// floor that an amp sim turns into a wall of noise. Detect it from the raw bytes:
        /// real float audio reinterprets as huge int32 values (exponent bits), integer audio
        /// reinterprets as tiny floats.
        /// </summary>
        private void DetectSampleFormat(IntPtr src, int frames)
        {
            if (_typeChecked || src == IntPtr.Zero || frames < 32) return;

            // always evaluate, whatever the driver claims

            int n = Math.Min(frames, 256);
            for (int i = 0; i < _inCh; i++)
            {
                IntPtr ptr = src;
                if (ptr == IntPtr.Zero) continue;

                double floatSq = 0, intSq = 0;
                int count = 0;
                for (int k = 0; k < n; k++)
                {
                    int raw = Marshal.ReadInt32(ptr, k * 4);
                    double f = BitConverter.ToSingle(BitConverter.GetBytes(raw), 0);
                    if (!double.IsNaN(f) && !double.IsInfinity(f)) floatSq += f * f;
                    intSq += (double)raw * raw;
                    count++;
                }
                if (count == 0) return;
                double floatRms = Math.Sqrt(floatSq / count);
                double intRms = Math.Sqrt(intSq / count);
                if (intRms < 1000.0 && floatRms < 1e-7) return;   // still warming up, judge later
                _typeChecked = true;
                DetectInfo = "ch" + i + " reportedType=" + _inType[i] + " floatRms=" + floatRms.ToString("0.000000") + " intRms=" + intRms.ToString("0");
                _log.Append("detect: " + DetectInfo + "; ");

                if (intRms > 5000.0 && floatRms < 0.1)
                {
                    for (int k = 0; k < _inCh; k++) _inType[k] = ASIOSTInt32LSB;
                    for (int k = 0; k < _outCh; k++) _outType[k] = ASIOSTInt32LSB;
                    _log.Append("driver lies about Float32; switched to int32; ");
                    DetectInfo += " -> switched to int32";
                    _lastError = "ok: " + _strategy + " (int32 samples, driver reports float32)";
                }
            }
        }
        private void ProcessBlock(int half)
        {
            if (Interlocked.CompareExchange(ref _running, 0, 0) != 1)
            {
                return;
            }
            IntPtr asio = _asio;
            if (asio == IntPtr.Zero)
            {
                return;
            }

            long t0 = Stopwatch.GetTimestamp();
            if (half != 0)
            {
                half = 1;
            }

            int n = _block;
            int c;

            _lastHalf = half;
            IntPtr[] inPtrs = (half == 0) ? _inPtr0 : _inPtr1;
            if (!_typeChecked && _inCh > 0 && inPtrs.Length > 0) DetectSampleFormat(inPtrs[0], _block);
            for (c = 0; c < _inCh; c++)
            {
                ReadChannel(inPtrs[c], _inF[c], n, _inType[c]);
            }
            for (c = 0; c < _outCh; c++)
            {
                Array.Clear(_outF[c], 0, n);
            }

            Action<float[][], float[][], int> cb = _cb;
            if (cb != null)
            {
                cb(_inF, _outF, n);
            }

            if (_outCh > 0)
            {
                IntPtr[] outPtrs = (half == 0) ? _outPtr0 : _outPtr1;
                for (c = 0; c < _outCh; c++)
                {
                    WriteChannel(outPtrs[c], _outF[c], n, _outType[c]);
                }
            }

            Interlocked.Increment(ref _callbackCount);

            FnNoArgInt ready = _fOutputReady;
            if (ready != null && _driverVersion >= 2)
            {
                try
                {
                    int err = ready(asio);
                    if (err == ASE_NotPresent)
                    {
                        _fOutputReady = null;
                    }
                }
                catch (Exception)
                {
                }
            }

            long t1 = Stopwatch.GetTimestamp();
            double ms = (t1 - t0) * 1000.0 / (double)Stopwatch.Frequency;
            double dur = _blockDurationMs;
            if (dur > 0.0)
            {
                double pct = ms * 100.0 / dur;
                if (pct < 0.0)
                {
                    pct = 0.0;
                }
                if (_cpu < 0.0)
                {
                    _cpu = pct;
                }
                else
                {
                    _cpu = _cpu * 0.9 + pct * 0.1;
                }
            }
        }

        // ==================================================================
        // sample conversion
        // ==================================================================
        private void ReadChannel(IntPtr src, float[] dst, int n, int type)
        {
            int i;
            if (src == IntPtr.Zero || n <= 0)
            {
                Array.Clear(dst, 0, n > 0 ? n : 0);
                return;
            }
            switch (type)
            {
                case ASIOSTFloat32LSB:
                    Marshal.Copy(src, dst, 0, n);
                    break;

                case ASIOSTFloat64LSB:
                    Marshal.Copy(src, _sF64, 0, n);
                    for (i = 0; i < n; i++)
                    {
                        dst[i] = (float)_sF64[i];
                    }
                    break;

                case ASIOSTInt16LSB:
                    Marshal.Copy(src, _sI16, 0, n);
                    for (i = 0; i < n; i++)
                    {
                        dst[i] = _sI16[i] * (1.0f / 32768.0f);
                    }
                    break;

                case ASIOSTInt16MSB:
                    Marshal.Copy(src, _sB, 0, n * 2);
                    for (i = 0; i < n; i++)
                    {
                        int v = (_sB[i * 2] << 8) | _sB[i * 2 + 1];
                        if (v >= 32768)
                        {
                            v -= 65536;
                        }
                        dst[i] = v * (1.0f / 32768.0f);
                    }
                    break;

                case ASIOSTInt24MSB:
                    Marshal.Copy(src, _sB, 0, n * 3);
                    for (i = 0; i < n; i++)
                    {
                        int v = (_sB[i * 3] << 16) | (_sB[i * 3 + 1] << 8) | _sB[i * 3 + 2];
                        if ((v & 0x800000) != 0)
                        {
                            v |= unchecked((int)0xFF000000);
                        }
                        dst[i] = (float)(v * (1.0 / 8388608.0));
                    }
                    break;

                case ASIOSTInt32MSB:
                    Marshal.Copy(src, _sB, 0, n * 4);
                    for (i = 0; i < n; i++)
                    {
                        int v = (_sB[i * 4] << 24) | (_sB[i * 4 + 1] << 16) |
                                (_sB[i * 4 + 2] << 8) | _sB[i * 4 + 3];
                        dst[i] = (float)(v * (1.0 / 2147483648.0));
                    }
                    break;

                case ASIOSTInt32MSB16:
                case ASIOSTInt32MSB18:
                case ASIOSTInt32MSB20:
                case ASIOSTInt32MSB24:
                    Marshal.Copy(src, _sB, 0, n * 4);
                    for (i = 0; i < n; i++)
                    {
                        int v = (_sB[i * 4] << 24) | (_sB[i * 4 + 1] << 16) |
                                (_sB[i * 4 + 2] << 8) | _sB[i * 4 + 3];
                        int shift = (type == ASIOSTInt32MSB16) ? 16 :
                                    (type == ASIOSTInt32MSB18) ? 14 :
                                    (type == ASIOSTInt32MSB20) ? 12 : 8;
                        double scale = (shift == 16) ? (1.0 / 32768.0) :
                                       (shift == 14) ? (1.0 / 131072.0) :
                                       (shift == 12) ? (1.0 / 524288.0) : (1.0 / 8388608.0);
                        dst[i] = (float)((v >> shift) * scale);
                    }
                    break;

                case ASIOSTInt32LSB:
                    Marshal.Copy(src, _sI32, 0, n);
                    for (i = 0; i < n; i++)
                    {
                        dst[i] = (float)(_sI32[i] * (1.0 / 2147483648.0));
                    }
                    break;

                case ASIOSTInt32LSB16:
                    Marshal.Copy(src, _sI32, 0, n);
                    for (i = 0; i < n; i++)
                    {
                        dst[i] = (_sI32[i] >> 16) * (1.0f / 32768.0f);
                    }
                    break;

                case ASIOSTInt32LSB18:
                    Marshal.Copy(src, _sI32, 0, n);
                    for (i = 0; i < n; i++)
                    {
                        dst[i] = (_sI32[i] >> 14) * (1.0f / 131072.0f);
                    }
                    break;

                case ASIOSTInt32LSB20:
                    Marshal.Copy(src, _sI32, 0, n);
                    for (i = 0; i < n; i++)
                    {
                        dst[i] = (_sI32[i] >> 12) * (1.0f / 524288.0f);
                    }
                    break;

                case ASIOSTInt32LSB24:
                    Marshal.Copy(src, _sI32, 0, n);
                    for (i = 0; i < n; i++)
                    {
                        dst[i] = (_sI32[i] >> 8) * (1.0f / 8388608.0f);
                    }
                    break;

                case ASIOSTInt24LSB:
                    Marshal.Copy(src, _sB, 0, n * 3);
                    for (i = 0; i < n; i++)
                    {
                        int v = _sB[i * 3] | (_sB[i * 3 + 1] << 8) | (_sB[i * 3 + 2] << 16);
                        if ((v & 0x800000) != 0)
                        {
                            v |= unchecked((int)0xFF000000);
                        }
                        dst[i] = (float)(v * (1.0 / 8388608.0));
                    }
                    break;

                case ASIOSTFloat32MSB:
                    Marshal.Copy(src, _sB, 0, n * 4);
                    for (i = 0; i < n; i++)
                    {
                        _sB4[0] = _sB[i * 4 + 3];
                        _sB4[1] = _sB[i * 4 + 2];
                        _sB4[2] = _sB[i * 4 + 1];
                        _sB4[3] = _sB[i * 4];
                        dst[i] = BitConverter.ToSingle(_sB4, 0);
                    }
                    break;

                case ASIOSTFloat64MSB:
                    Marshal.Copy(src, _sB, 0, n * 8);
                    for (i = 0; i < n; i++)
                    {
                        int o = i * 8;
                        byte t0 = _sB[o];
                        byte t1 = _sB[o + 1];
                        byte t2 = _sB[o + 2];
                        byte t3 = _sB[o + 3];
                        _sB[o] = _sB[o + 7];
                        _sB[o + 1] = _sB[o + 6];
                        _sB[o + 2] = _sB[o + 5];
                        _sB[o + 3] = _sB[o + 4];
                        _sB[o + 4] = t3;
                        _sB[o + 5] = t2;
                        _sB[o + 6] = t1;
                        _sB[o + 7] = t0;
                        dst[i] = (float)BitConverter.ToDouble(_sB, o);
                    }
                    break;

                default:
                    Array.Clear(dst, 0, n);
                    break;
            }
        }

        private void WriteChannel(IntPtr dst, float[] src, int n, int type)
        {
            int i;
            if (dst == IntPtr.Zero || n <= 0)
            {
                return;
            }
            switch (type)
            {
                case ASIOSTFloat32LSB:
                    Marshal.Copy(src, 0, dst, n);
                    break;

                case ASIOSTFloat64LSB:
                    for (i = 0; i < n; i++)
                    {
                        _sF64[i] = src[i];
                    }
                    Marshal.Copy(_sF64, 0, dst, n);
                    break;

                case ASIOSTInt16LSB:
                    for (i = 0; i < n; i++)
                    {
                        float f = src[i];
                        if (f > 1.0f)
                        {
                            f = 1.0f;
                        }
                        else if (f < -1.0f)
                        {
                            f = -1.0f;
                        }
                        _sI16[i] = (short)(f * 32767.0f);
                    }
                    Marshal.Copy(_sI16, 0, dst, n);
                    break;

                case ASIOSTInt16MSB:
                    for (i = 0; i < n; i++)
                    {
                        float f = src[i];
                        if (f > 1.0f)
                        {
                            f = 1.0f;
                        }
                        else if (f < -1.0f)
                        {
                            f = -1.0f;
                        }
                        int v = (int)(f * 32767.0f);
                        if (v < 0)
                        {
                            v += 65536;
                        }
                        _sB[i * 2] = (byte)((v >> 8) & 0xFF);
                        _sB[i * 2 + 1] = (byte)(v & 0xFF);
                    }
                    Marshal.Copy(_sB, 0, dst, n * 2);
                    break;

                case ASIOSTInt32LSB:
                    for (i = 0; i < n; i++)
                    {
                        float f = src[i];
                        if (f > 1.0f)
                        {
                            f = 1.0f;
                        }
                        else if (f < -1.0f)
                        {
                            f = -1.0f;
                        }
                        _sI32[i] = (int)((double)f * 2147483647.0);
                    }
                    Marshal.Copy(_sI32, 0, dst, n);
                    break;

                case ASIOSTInt32LSB16:
                    for (i = 0; i < n; i++)
                    {
                        _sI32[i] = PackShift(Clamp1(src[i]), 16, 32767);
                    }
                    Marshal.Copy(_sI32, 0, dst, n);
                    break;

                case ASIOSTInt32LSB18:
                    for (i = 0; i < n; i++)
                    {
                        _sI32[i] = PackShift(Clamp1(src[i]), 14, 131071);
                    }
                    Marshal.Copy(_sI32, 0, dst, n);
                    break;

                case ASIOSTInt32LSB20:
                    for (i = 0; i < n; i++)
                    {
                        _sI32[i] = PackShift(Clamp1(src[i]), 12, 524287);
                    }
                    Marshal.Copy(_sI32, 0, dst, n);
                    break;

                case ASIOSTInt32LSB24:
                    for (i = 0; i < n; i++)
                    {
                        _sI32[i] = PackShift(Clamp1(src[i]), 8, 8388607);
                    }
                    Marshal.Copy(_sI32, 0, dst, n);
                    break;

                case ASIOSTInt24LSB:
                    for (i = 0; i < n; i++)
                    {
                        int v = (int)(Clamp1(src[i]) * 8388607.0f);
                        _sB[i * 3] = (byte)(v & 0xFF);
                        _sB[i * 3 + 1] = (byte)((v >> 8) & 0xFF);
                        _sB[i * 3 + 2] = (byte)((v >> 16) & 0xFF);
                    }
                    Marshal.Copy(_sB, 0, dst, n * 3);
                    break;

                case ASIOSTFloat32MSB:
                    for (i = 0; i < n; i++)
                    {
                        _sF32[i] = src[i];
                    }
                    Marshal.Copy(_sF32, 0, _scratch, n);
                    Marshal.Copy(_scratch, _sB, 0, n * 4);
                    for (i = 0; i < n; i++)
                    {
                        byte b0 = _sB[i * 4];
                        byte b1 = _sB[i * 4 + 1];
                        byte b2 = _sB[i * 4 + 2];
                        byte b3 = _sB[i * 4 + 3];
                        _sB[i * 4] = b3;
                        _sB[i * 4 + 1] = b2;
                        _sB[i * 4 + 2] = b1;
                        _sB[i * 4 + 3] = b0;
                    }
                    Marshal.Copy(_sB, 0, dst, n * 4);
                    break;

                case ASIOSTFloat64MSB:
                    for (i = 0; i < n; i++)
                    {
                        _sF64[i] = src[i];
                    }
                    Marshal.Copy(_sF64, 0, _scratch, n);
                    Marshal.Copy(_scratch, _sB, 0, n * 8);
                    for (i = 0; i < n; i++)
                    {
                        int o = i * 8;
                        byte t0 = _sB[o];
                        byte t1 = _sB[o + 1];
                        byte t2 = _sB[o + 2];
                        byte t3 = _sB[o + 3];
                        _sB[o] = _sB[o + 7];
                        _sB[o + 1] = _sB[o + 6];
                        _sB[o + 2] = _sB[o + 5];
                        _sB[o + 3] = _sB[o + 4];
                        _sB[o + 4] = t3;
                        _sB[o + 5] = t2;
                        _sB[o + 6] = t1;
                        _sB[o + 7] = t0;
                    }
                    Marshal.Copy(_sB, 0, dst, n * 8);
                    break;

                case ASIOSTInt24MSB:
                    for (i = 0; i < n; i++)
                    {
                        int v = (int)(Clamp1(src[i]) * 8388607.0f);
                        _sB[i * 3] = (byte)((v >> 16) & 0xFF);
                        _sB[i * 3 + 1] = (byte)((v >> 8) & 0xFF);
                        _sB[i * 3 + 2] = (byte)(v & 0xFF);
                    }
                    Marshal.Copy(_sB, 0, dst, n * 3);
                    break;

                case ASIOSTInt32MSB:
                    for (i = 0; i < n; i++)
                    {
                        int v = (int)((double)Clamp1(src[i]) * 2147483647.0);
                        _sB[i * 4] = (byte)((v >> 24) & 0xFF);
                        _sB[i * 4 + 1] = (byte)((v >> 16) & 0xFF);
                        _sB[i * 4 + 2] = (byte)((v >> 8) & 0xFF);
                        _sB[i * 4 + 3] = (byte)(v & 0xFF);
                    }
                    Marshal.Copy(_sB, 0, dst, n * 4);
                    break;

                case ASIOSTInt32MSB16:
                case ASIOSTInt32MSB18:
                case ASIOSTInt32MSB20:
                case ASIOSTInt32MSB24:
                    for (i = 0; i < n; i++)
                    {
                        int shift = (type == ASIOSTInt32MSB16) ? 16 :
                                    (type == ASIOSTInt32MSB18) ? 14 :
                                    (type == ASIOSTInt32MSB20) ? 12 : 8;
                        int max = (shift == 16) ? 32767 : (shift == 14) ? 131071 :
                                  (shift == 12) ? 524287 : 8388607;
                        int v = PackShift(Clamp1(src[i]), shift, max);
                        _sB[i * 4] = (byte)((v >> 24) & 0xFF);
                        _sB[i * 4 + 1] = (byte)((v >> 16) & 0xFF);
                        _sB[i * 4 + 2] = (byte)((v >> 8) & 0xFF);
                        _sB[i * 4 + 3] = (byte)(v & 0xFF);
                    }
                    Marshal.Copy(_sB, 0, dst, n * 4);
                    break;

                default:
                    break;
            }
        }

        private static float Clamp1(float f)
        {
            if (f > 1.0f)
            {
                return 1.0f;
            }
            if (f < -1.0f)
            {
                return -1.0f;
            }
            return f;
        }

        private static int PackShift(float f, int shift, int max)
        {
            int v = (int)((double)f * max);
            return v << shift;
        }
    }
}



