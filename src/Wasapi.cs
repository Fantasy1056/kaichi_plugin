// Wasapi.cs - self-contained WASAPI shared-mode full-duplex engine (C# 5 / .NET Framework 4.x)
// Namespace: SnapHost.  No external dependencies.
//
// Design notes:
//  * All COM objects are created on the dedicated audio thread (MTA) so that no
//    apartment marshalling is needed between the owner thread and the audio thread.
//  * One audio thread waits on {stop, capture-event, render-event} and runs:
//        CapturePump -> ProcessBlocks -> RenderPump
//  * Two single-producer/single-consumer float ring buffers decouple packet sizes
//    from the host block size. No allocation happens in the steady-state loop.
//  * COM objects are managed RCWs; Stop() releases them by dropping references only.
//    Marshal.ReleaseComObject is deliberately NOT used (RCWs are owned by the runtime,
//    double releasing an RCW is a use-after-free bug).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace SnapHost
{
    // ------------------------------------------------------------------
    // Public data types
    // ------------------------------------------------------------------

    public sealed class AudioDeviceInfo
    {
        public string Id;
        public string Name;
        public bool IsCapture;

        public override string ToString()
        {
            return this.Name;
        }
    }

    // ------------------------------------------------------------------
    // Internal helpers
    // ------------------------------------------------------------------

    internal enum SampleKind
    {
        Unsupported = 0,
        Float32 = 1,
        Int16 = 2,
        Int32 = 3
    }

    internal enum EDataFlow
    {
        eRender = 0,
        eCapture = 1,
        eAll = 2
    }

    internal enum ERole
    {
        eConsole = 0,
        eMultimedia = 1,
        eCommunications = 2
    }

    internal enum ChannelKind
    {
        Item = 0
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormatExtensible
    {
        public WaveFormatEx Format;
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    // 24-byte PROPVARIANT; only VT_LPWSTR is ever inspected.
    [StructLayout(LayoutKind.Explicit)]
    internal struct PropVariant
    {
        [FieldOffset(0)]
        public ushort vt;
        [FieldOffset(8)]
        public IntPtr pointerValue;
        [FieldOffset(16)]
        public long padding;
    }

    // ------------------------------------------------------------------
    // COM interop: vtables are declared in the exact documented order,
    // IUnknown members are supplied by the runtime and must not be listed.
    // ------------------------------------------------------------------

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IntPtr pClient);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class MMDeviceEnumeratorComObject
    {
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint pcDevices);

        [PreserveSig]
        int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams,
                     [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

        [PreserveSig]
        int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);

        [PreserveSig]
        int GetId(out IntPtr ppstrId);

        [PreserveSig]
        int GetState(out uint pdwState);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint cProps);

        [PreserveSig]
        int GetAt(uint iProp, out PropertyKey pkey);

        [PreserveSig]
        int GetValue(ref PropertyKey key, out PropVariant pv);

        [PreserveSig]
        int SetValue(ref PropertyKey key, ref PropVariant pv);

        [PreserveSig]
        int Commit();
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity,
                       IntPtr pFormat, IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint pNumBufferFrames);

        [PreserveSig]
        int GetStreamLatency(out long phnsLatency);

        [PreserveSig]
        int GetCurrentPadding(out uint pNumPaddingFrames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr ppDeviceFormat);

        [PreserveSig]
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioRenderClient
    {
        [PreserveSig]
        int GetBuffer(uint numFramesRequested, out IntPtr ppData);

        [PreserveSig]
        int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags,
                      out ulong pu64DevicePosition, out ulong pu64QPCPosition);

        [PreserveSig]
        int ReleaseBuffer(uint numFramesRead);

        [PreserveSig]
        int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    /// <summary>
    /// Single producer / single consumer ring of de-interleaved 32-bit float frames.
    /// Capacity is fixed; Write/Read copy in two memmoves (wrap aware) and never allocate.
    /// </summary>
    internal sealed class FloatRingBuffer
    {
        private readonly float[][] _buf;
        private readonly int _cap;
        private int _writePos;
        private int _readPos;
        private int _count;

        public FloatRingBuffer(int channels, int capacityFrames)
        {
            if (capacityFrames < 1)
            {
                capacityFrames = 1;
            }
            _cap = capacityFrames;
            _buf = new float[channels][];
            for (int c = 0; c < channels; c++)
            {
                _buf[c] = new float[_cap];
            }
        }

        public int Capacity
        {
            get { return _cap; }
        }

        public int Available
        {
            get { return Thread.VolatileRead(ref _count); }
        }

        public int Free
        {
            get { return _cap - Thread.VolatileRead(ref _count); }
        }

        public void Clear()
        {
            _writePos = 0;
            _readPos = 0;
            Thread.VolatileWrite(ref _count, 0);
        }

        /// <summary>Writes at most frames frames; returns how many were stored.</summary>
        public int Write(float[][] src, int srcOffset, int frames)
        {
            int avail = Thread.VolatileRead(ref _count);
            int free = _cap - avail;
            int n = frames < free ? frames : free;
            if (n <= 0)
            {
                return 0;
            }

            int wp = _writePos;
            int first = n;
            if (wp + first > _cap)
            {
                first = _cap - wp;
            }

            for (int c = 0; c < _buf.Length; c++)
            {
                float[] s = (c < src.Length) ? src[c] : null;
                if (s != null)
                {
                    Array.Copy(s, srcOffset, _buf[c], wp, first);
                    if (n > first)
                    {
                        Array.Copy(s, srcOffset + first, _buf[c], 0, n - first);
                    }
                }
                else
                {
                    Array.Clear(_buf[c], wp, first);
                    if (n > first)
                    {
                        Array.Clear(_buf[c], 0, n - first);
                    }
                }
            }

            wp += n;
            if (wp >= _cap)
            {
                wp -= _cap;
            }
            _writePos = wp;
            Thread.VolatileWrite(ref _count, avail + n);
            return n;
        }

        /// <summary>Reads at most frames frames; returns how many were copied.</summary>
        public int Read(float[][] dst, int dstOffset, int frames)
        {
            int avail = Thread.VolatileRead(ref _count);
            int n = frames < avail ? frames : avail;
            if (n <= 0)
            {
                return 0;
            }

            int rp = _readPos;
            int first = n;
            if (rp + first > _cap)
            {
                first = _cap - rp;
            }

            for (int c = 0; c < _buf.Length; c++)
            {
                if (c >= dst.Length || dst[c] == null)
                {
                    continue;
                }
                Array.Copy(_buf[c], rp, dst[c], dstOffset, first);
                if (n > first)
                {
                    Array.Copy(_buf[c], 0, dst[c], dstOffset + first, n - first);
                }
            }

            rp += n;
            if (rp >= _cap)
            {
                rp -= _cap;
            }
            _readPos = rp;
            Thread.VolatileWrite(ref _count, avail - n);
            return n;
        }
    }

    /// <summary>Per direction native client state.</summary>
    internal sealed class DeviceStream
    {
        public IAudioClient Client;
        public IAudioRenderClient RenderIo;
        public IAudioCaptureClient CaptureIo;
        public IntPtr FormatPtr;
        public int Channels = 2;
        public int Rate;
        public int BufferFrames;
        public SampleKind Kind = SampleKind.Unsupported;
        public int ValidBits;
        public bool IsFloat;
        public string Description;
    }

    // ------------------------------------------------------------------
    // Engine
    // ------------------------------------------------------------------

    public sealed class WasapiEngine : IDisposable
    {
        // --- WASAPI constants -------------------------------------------------
        private const int AUDCLNT_SHAREMODE_SHARED = 0;
        private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
        private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
        private const uint DEVICE_STATE_ACTIVE = 0x00000001;
        private const int AUDCLNT_SHAREMODE_EXCLUSIVE = 1;

        private const ushort WAVE_FORMAT_PCM = 1;
        private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
        private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

        private const int CLSCTX_ALL = 23;
        private const int STGM_READ = 0;
        private const ushort VT_LPWSTR = 31;

        private const uint COINIT_MULTITHREADED = 0;
        private const uint COINIT_APARTMENTTHREADED = 2;
        private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

        private const int AUDCLNT_E_NOT_INITIALIZED = unchecked((int)0x88890001);
        private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
        private const int AUDCLNT_E_UNSUPPORTED_FORMAT = unchecked((int)0x88890008);
        private const int AUDCLNT_E_DEVICE_IN_USE = unchecked((int)0x8889000A);
        private const int AUDCLNT_E_ENDPOINT_CREATE_FAILED = unchecked((int)0x8889000B);
        private const int AUDCLNT_E_SERVICE_NOT_RUNNING = unchecked((int)0x88890010);
        private const int AUDCLNT_E_BUFFER_SIZE_ERROR = unchecked((int)0x88890016);
        private const int AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED = unchecked((int)0x88890019);
        private const int AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED = unchecked((int)0x8889000E);
        private const int E_ACCESSDENIED = unchecked((int)0x80070005);

        private const uint WAIT_OBJECT_0 = 0;
        private const uint WAIT_TIMEOUT = 258;
        private const uint WAIT_FAILED = 0xFFFFFFFF;

        private const int PrefillBlocks = 2;
        private const int RingBlocksIn = 8;
        private const int RingBlocksOut = 16;
        private const int WarmupMs = 500;

        private static readonly Guid CLSID_MMDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        private static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
        private static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new Guid("00000001-0000-0010-8000-00AA00389B71");
        private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new Guid("00000003-0000-0010-8000-00AA00389B71");
        private static readonly PropertyKey PKEY_Device_FriendlyName =
            new PropertyKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };

        // --- native -----------------------------------------------------------
        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant pvar);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForMultipleObjects(uint nCount, IntPtr[] lpHandles, bool bWaitAll,
                                                          uint dwMilliseconds);

        [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr AvSetMmThreadCharacteristics(string taskName, out uint taskIndex);

        [DllImport("avrt.dll", SetLastError = true)]
        private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

        // --- configuration (immutable per Start) ------------------------------
        private string _captureDeviceId;
        private string _renderDeviceId;
        private int _requestedRate;
        private Action<float[][], float[][], int> _callback;

        // --- published state ---------------------------------------------------
        private volatile int _sampleRate;
        private volatile int _blockFrames;
        private volatile string _startError;
        private volatile string _glitchError;
        private double _cpuLoad;
        private volatile bool _startOk;

        // --- thread plumbing ---------------------------------------------------
        private object _sync = new object();
        private Thread _thread;
        private ManualResetEvent _stopEvent;
        private ManualResetEvent _startedEvent;
        private ManualResetEvent _renderEvent;
        private ManualResetEvent _captureEvent;
        private int _stopFlag;
        private int _disposed;
        private Thread _orphanedThread;

        // --- native streams ----------------------------------------------------
        private IMMDeviceEnumerator _enumerator;
        private DeviceStream _render;
        private DeviceStream _capture;
        private bool _renderStarted;
        private bool _captureStarted;
        private bool _exclusive;

        // --- buffers -----------------------------------------------------------
        private FloatRingBuffer _ringIn;
        private FloatRingBuffer _ringOut;
        private float[][] _blockIn;
        private float[][] _blockOut;
        private float[][] _silence;
        private float[][] _capDeint;
        private float[][] _renDeint;
        private float[][] _rsDeint;
        private float[] _capL;
        private float[] _capR;
        private float[] _rsL;
        private float[] _rsR;
        private float[] _capMix;
        private float[] _renMix;
        private short[] _capMix16;
        private short[] _renMix16;
        private int[] _capMix32;
        private int[] _renMix32;

        // --- runtime counters ---------------------------------------------------
        private long _underrunFrames;
        private long _warmupUntil;
        private long _virtualLastTicks;
        private double _virtualAccum;
        private double _rsCarry;
        private int _capPacketsSeen;

        private const double HnsPerSecond = 10000000.0;

        // ==================================================================
        // Construction / properties
        // ==================================================================

        public WasapiEngine()
        {
        }

        public int SampleRate
        {
            get { return _sampleRate; }
        }

        public int BlockFrames
        {
            get { return _blockFrames; }
        }

        public string LastError
        {
            get
            {
                string g = _glitchError;
                if (g != null && g.Length > 0)
                {
                    return g;
                }
                return _startError;
            }
        }

        public double CpuLoadPercent
        {
            get { return Thread.VolatileRead(ref _cpuLoad); }
        }

        // ==================================================================
        // Static device enumeration
        // ==================================================================

        public static AudioDeviceInfo[] GetDevices(bool capture)
        {
            AudioDeviceInfo[] result = null;
            Exception failure = null;

            Thread t = new Thread(delegate()
            {
                try
                {
                    result = EnumerateDevicesOnThread(capture);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            t.IsBackground = true;
            t.Name = "WASAPI enum";
            try
            {
                t.SetApartmentState(ApartmentState.MTA);
            }
            catch (Exception)
            {
                // ignored: thread will still CoInitializeEx itself
            }
            t.Start();
            if (!t.Join(6000))
            {
                return new AudioDeviceInfo[0];
            }
            if (failure != null || result == null)
            {
                return new AudioDeviceInfo[0];
            }
            return result;
        }

        public static string GetDefaultDeviceId(bool capture)
        {
            string id = null;
            Thread t = new Thread(delegate()
            {
                try
                {
                    id = GetDefaultOnThread(capture);
                }
                catch (Exception)
                {
                    id = null;
                }
            });
            t.IsBackground = true;
            t.Name = "WASAPI default";
            try
            {
                t.SetApartmentState(ApartmentState.MTA);
            }
            catch (Exception)
            {
            }
            t.Start();
            if (!t.Join(6000))
            {
                return null;
            }
            return id;
        }

        private static AudioDeviceInfo[] EnumerateDevicesOnThread(bool capture)
        {
            List<AudioDeviceInfo> list = new List<AudioDeviceInfo>();
            int hrCo = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
            bool mustUninit = hrCo >= 0;
            try
            {
                IMMDeviceEnumerator enumerator = CreateEnumerator();
                if (enumerator == null)
                {
                    return list.ToArray();
                }

                IMMDeviceCollection collection;
                int hr = enumerator.EnumAudioEndpoints(capture ? EDataFlow.eCapture : EDataFlow.eRender,
                                                       DEVICE_STATE_ACTIVE, out collection);
                if (hr != 0 || collection == null)
                {
                    return list.ToArray();
                }

                uint count;
                if (collection.GetCount(out count) != 0)
                {
                    return list.ToArray();
                }

                for (uint i = 0; i < count; i++)
                {
                    IMMDevice device;
                    if (collection.Item(i, out device) != 0 || device == null)
                    {
                        continue;
                    }

                    string id = ReadDeviceId(device);
                    if (id == null)
                    {
                        continue;
                    }

                    AudioDeviceInfo info = new AudioDeviceInfo();
                    info.Id = id;
                    info.IsCapture = capture;
                    string friendly = ReadFriendlyName(device);
                    info.Name = (friendly != null && friendly.Length > 0) ? friendly : id;
                    list.Add(info);
                }
            }
            finally
            {
                if (mustUninit)
                {
                    CoUninitialize();
                }
            }
            return list.ToArray();
        }

        private static string GetDefaultOnThread(bool capture)
        {
            int hrCo = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
            bool mustUninit = hrCo >= 0;
            try
            {
                IMMDeviceEnumerator enumerator = CreateEnumerator();
                if (enumerator == null)
                {
                    return null;
                }

                IMMDevice device;
                int hr = enumerator.GetDefaultAudioEndpoint(capture ? EDataFlow.eCapture : EDataFlow.eRender,
                                                            ERole.eConsole, out device);
                if (hr != 0 || device == null)
                {
                    return null;
                }
                return ReadDeviceId(device);
            }
            finally
            {
                if (mustUninit)
                {
                    CoUninitialize();
                }
            }
        }

        private static IMMDeviceEnumerator CreateEnumerator()
        {
            try
            {
                Type t = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
                if (t != null)
                {
                    object o = Activator.CreateInstance(t);
                    IMMDeviceEnumerator e = o as IMMDeviceEnumerator;
                    if (e != null)
                    {
                        return e;
                    }
                }
            }
            catch (Exception)
            {
            }

            try
            {
                return (IMMDeviceEnumerator)(new MMDeviceEnumeratorComObject());
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string ReadDeviceId(IMMDevice device)
        {
            IntPtr p;
            if (device.GetId(out p) != 0 || p == IntPtr.Zero)
            {
                return null;
            }
            try
            {
                return Marshal.PtrToStringUni(p);
            }
            finally
            {
                Marshal.FreeCoTaskMem(p);
            }
        }

        private static string ReadFriendlyName(IMMDevice device)
        {
            IPropertyStore store;
            if (device.OpenPropertyStore(STGM_READ, out store) != 0 || store == null)
            {
                return null;
            }

            PropertyKey key = PKEY_Device_FriendlyName;
            PropVariant pv = new PropVariant();
            if (store.GetValue(ref key, out pv) != 0)
            {
                return null;
            }

            string name = null;
            try
            {
                if (pv.vt == VT_LPWSTR && pv.pointerValue != IntPtr.Zero)
                {
                    name = Marshal.PtrToStringUni(pv.pointerValue);
                }
            }
            finally
            {
                PropVariantClear(ref pv);
            }
            return name;
        }

        // ==================================================================
        // Start / Stop
        // ==================================================================

        public bool Start(string captureDeviceId, string renderDeviceId, int sampleRate, int blockFrames,
                          Action<float[][], float[][], int> processCallback)
        {
            return Start(captureDeviceId, renderDeviceId, sampleRate, blockFrames, processCallback, false);
        }

        /// <summary>
        /// Starts the engine. <paramref name="exclusive"/> selects WASAPI exclusive mode
        /// (direct device access, much lower latency, no mixing with other applications).
        /// </summary>
        public bool Start(string captureDeviceId, string renderDeviceId, int sampleRate, int blockFrames,
                          Action<float[][], float[][], int> processCallback, bool exclusive)
        {
            _exclusive = exclusive;
            lock (_sync)
            {
                if (Thread.VolatileRead(ref _disposed) != 0)
                {
                    _startError = "Engine has been disposed.";
                    return false;
                }
                if (_thread != null)
                {
                    _startError = "Engine is already started; call Stop() first.";
                    return false;
                }
                if (_orphanedThread != null)
                {
                    if (_orphanedThread.IsAlive)
                    {
                        _startError = "A previous audio thread is still alive (it is stuck in the"
                                    + " process callback); cannot restart safely.";
                        return false;
                    }
                    _orphanedThread = null;
                }
                if (blockFrames < 1 || blockFrames > 32768)
                {
                    _startError = "blockFrames out of range (1..32768): " + blockFrames;
                    return false;
                }
                if (sampleRate < 8000 || sampleRate > 384000)
                {
                    _startError = "sampleRate out of range (8000..384000): " + sampleRate;
                    return false;
                }
                if (processCallback == null)
                {
                    _startError = "processCallback must not be null.";
                    return false;
                }

                _captureDeviceId = captureDeviceId;
                _renderDeviceId = renderDeviceId;
                _requestedRate = sampleRate;
                _callback = processCallback;

                _blockFrames = blockFrames;
                _sampleRate = sampleRate;
                _startError = null;
                _glitchError = null;
                _startOk = false;
                Thread.VolatileWrite(ref _cpuLoad, 0.0);
                Thread.VolatileWrite(ref _stopFlag, 0);
                _underrunFrames = 0;
                _capPacketsSeen = 0;
                _virtualAccum = 0;
                _virtualLastTicks = 0;
                _rsCarry = 0;

                _renderStarted = false;
                _captureStarted = false;

                _stopEvent = new ManualResetEvent(false);
                _startedEvent = new ManualResetEvent(false);
                _renderEvent = new ManualResetEvent(false);
                _captureEvent = new ManualResetEvent(false);

                _thread = new Thread(AudioThreadProc);
                _thread.IsBackground = true;
                _thread.Name = "SnapHost WASAPI";
                _thread.Start();

                if (!_startedEvent.WaitOne(12000))
                {
                    _startError = "Audio thread did not finish initialisation within 12 s (device hung?).";
                    Thread.VolatileWrite(ref _stopFlag, 1);
                    try
                    {
                        _stopEvent.Set();
                    }
                    catch (Exception)
                    {
                    }
                    TeardownThread(objectsStillInUse: true);
                    return false;
                }

                if (!_startOk)
                {
                    TeardownThread(objectsStillInUse: false);
                    return false;
                }
                return true;
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                if (_thread == null)
                {
                    return;
                }

                if (Thread.CurrentThread == _thread)
                {
                    // Stop() was called from inside the process callback: never self-join.
                    Thread.VolatileWrite(ref _stopFlag, 1);
                    try
                    {
                        _stopEvent.Set();
                    }
                    catch (Exception)
                    {
                    }
                    return;
                }

                Thread.VolatileWrite(ref _stopFlag, 1);
                try
                {
                    _stopEvent.Set();
                }
                catch (Exception)
                {
                }

                bool joined = _thread.Join(5000);
                if (!joined)
                {
                    _orphanedThread = _thread;
                    _glitchError = "Audio thread did not stop within 5 s (stuck in the process callback?);"
                                 + " it is left running in the background and the engine cannot be restarted.";
                    TeardownThread(objectsStillInUse: true);
                    return;
                }
                TeardownThread(objectsStillInUse: false);
            }

        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            try
            {
                Stop();
            }
            catch (Exception)
            {
            }
        }

        private void TeardownThread(bool objectsStillInUse)
        {
            _thread = null;
            if (objectsStillInUse)
            {
                // The audio thread may still be executing; leaking the events is the
                // only safe option and the thread is a background thread.
                return;
            }
            try
            {
                _stopEvent.Close();
            }
            catch (Exception)
            {
            }
            try
            {
                _startedEvent.Close();
            }
            catch (Exception)
            {
            }
            try
            {
                _renderEvent.Close();
            }
            catch (Exception)
            {
            }
            try
            {
                _captureEvent.Close();
            }
            catch (Exception)
            {
            }
            _stopEvent = null;
            _startedEvent = null;
            _renderEvent = null;
            _captureEvent = null;
            _callback = null;
        }

        // ==================================================================
        // Audio thread
        // ==================================================================

        private void AudioThreadProc()
        {
            bool comInitialised = false;
            IntPtr mmcss = IntPtr.Zero;

            try
            {
                comInitialised = InitialiseCom();

                try
                {
                    uint taskIndex;
                    mmcss = AvSetMmThreadCharacteristics("Pro Audio", out taskIndex);
                }
                catch (Exception)
                {
                    mmcss = IntPtr.Zero;
                }
                if (mmcss == IntPtr.Zero)
                {
                    try
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.Highest;
                    }
                    catch (Exception)
                    {
                    }
                }

                bool ok = OpenStreams();
                _startOk = ok;
                SignalStarted();

                if (ok)
                {
                    RunLoop();
                }
            }
            catch (Exception ex)
            {
                _startError = "Audio thread failed: " + ex.GetType().Name + ": " + ex.Message;
                _startOk = false;
            }
            finally
            {
                try
                {
                    CloseStreams();
                }
                catch (Exception)
                {
                }
                if (mmcss != IntPtr.Zero)
                {
                    try
                    {
                        AvRevertMmThreadCharacteristics(mmcss);
                    }
                    catch (Exception)
                    {
                    }
                }
                if (comInitialised)
                {
                    try
                    {
                        CoUninitialize();
                    }
                    catch (Exception)
                    {
                    }
                }
                SignalStarted();
            }
        }

        private void SignalStarted()
        {
            ManualResetEvent ev = _startedEvent;
            if (ev != null)
            {
                try
                {
                    ev.Set();
                }
                catch (Exception)
                {
                }
            }
        }

        private static bool InitialiseCom()
        {
            int hr = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
            if (hr >= 0)
            {
                return true;
            }
            if (hr == RPC_E_CHANGED_MODE)
            {
                hr = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED);
                return hr >= 0;
            }
            return false;
        }

        private void RunLoop()
        {
            IntPtr[] handles = new IntPtr[3];
            handles[0] = _stopEvent.SafeWaitHandle.DangerousGetHandle();
            uint count = 1;
            if (_captureStarted)
            {
                handles[count] = _captureEvent.SafeWaitHandle.DangerousGetHandle();
                count++;
            }
            if (_renderStarted)
            {
                handles[count] = _renderEvent.SafeWaitHandle.DangerousGetHandle();
                count++;
            }

            long warmupTicks = Stopwatch.Frequency / 1000 * WarmupMs;
            _warmupUntil = Stopwatch.GetTimestamp() + warmupTicks;

            while (Thread.VolatileRead(ref _stopFlag) == 0)
            {
                uint w = WaitForMultipleObjects(count, handles, false, 100);

                if (Thread.VolatileRead(ref _stopFlag) != 0)
                {
                    break;
                }
                if (w == WAIT_FAILED)
                {
                    _glitchError = "WaitForMultipleObjects failed; retrying.";
                    Thread.Sleep(20);
                    continue;
                }

                CapturePump();
                if (!_captureStarted)
                {
                    VirtualCapturePump();
                }
                ProcessBlocks();
                RenderPump();
            }
        }

        private void CapturePump()
        {
            if (!_captureStarted)
            {
                return;
            }

            for (int guard = 0; guard < 64; guard++)
            {
                uint packetSize;
                int hr = _capture.CaptureIo.GetNextPacketSize(out packetSize);
                if (hr != 0 || packetSize == 0)
                {
                    return;
                }

                IntPtr data;
                uint frames;
                uint flags;
                ulong devicePos;
                ulong qpcPos;
                hr = _capture.CaptureIo.GetBuffer(out data, out frames, out flags, out devicePos, out qpcPos);
                if (hr != 0)
                {
                    _glitchError = "IAudioCaptureClient.GetBuffer failed: " + HrToString(hr);
                    if (IsFatalDeviceError(hr))
                    {
                        Thread.VolatileWrite(ref _stopFlag, 1);
                    }
                    return;
                }

                int n = (int)frames;
                if (n > 0)
                {
                    DecodeCapture(data, n, (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0);
                    _capPacketsSeen++;
                }
                _capture.CaptureIo.ReleaseBuffer(frames);
            }
        }

        private void DecodeCapture(IntPtr data, int frames, bool silent)
        {
            int ch = _capture.Channels;
            int total = frames * ch;

            if (silent || data == IntPtr.Zero)
            {
                int len = frames < _capL.Length ? frames : _capL.Length;
                Array.Clear(_capL, 0, len);
                Array.Clear(_capR, 0, len);
                PushCaptureFrames(frames);
                return;
            }

            if (_capture.Kind == SampleKind.Float32)
            {
                if (_capMix == null || _capMix.Length < total)
                {
                    _capMix = new float[total];
                }
                Marshal.Copy(data, _capMix, 0, total);
                Deinterleave(_capMix, frames, ch, _capL, _capR);
            }
            else if (_capture.Kind == SampleKind.Int16)
            {
                if (_capMix16 == null || _capMix16.Length < total)
                {
                    _capMix16 = new short[total];
                }
                Marshal.Copy(data, _capMix16, 0, total);
                int p = 0;
                if (ch == 1)
                {
                    for (int i = 0; i < frames; i++)
                    {
                        float v = _capMix16[p++] * (1.0f / 32768.0f);
                        _capL[i] = v;
                        _capR[i] = v;
                    }
                }
                else
                {
                    for (int i = 0; i < frames; i++)
                    {
                        _capL[i] = _capMix16[p] * (1.0f / 32768.0f);
                        _capR[i] = _capMix16[p + 1] * (1.0f / 32768.0f);
                        p += ch;
                    }
                }
            }
            else
            {
                if (_capMix32 == null || _capMix32.Length < total)
                {
                    _capMix32 = new int[total];
                }
                Marshal.Copy(data, _capMix32, 0, total);
                int p = 0;
                if (ch == 1)
                {
                    for (int i = 0; i < frames; i++)
                    {
                        float v = _capMix32[p++] * (1.0f / 2147483648.0f);
                        _capL[i] = v;
                        _capR[i] = v;
                    }
                }
                else
                {
                    for (int i = 0; i < frames; i++)
                    {
                        _capL[i] = _capMix32[p] * (1.0f / 2147483648.0f);
                        _capR[i] = _capMix32[p + 1] * (1.0f / 2147483648.0f);
                        p += ch;
                    }
                }
            }

            PushCaptureFrames(frames);
        }

        private static void Deinterleave(float[] interleaved, int frames, int channels, float[] left, float[] right)
        {
            if (channels == 1)
            {
                for (int i = 0; i < frames; i++)
                {
                    float v = interleaved[i];
                    left[i] = v;
                    right[i] = v;
                }
                return;
            }
            int p = 0;
            for (int i = 0; i < frames; i++)
            {
                left[i] = interleaved[p];
                right[i] = interleaved[p + 1];
                p += channels;
            }
        }

        private void PushCaptureFrames(int frames)
        {
            if (_capture.Rate == _sampleRate)
            {
                int written = _ringIn.Write(_capDeint, 0, frames);
                if (written < frames)
                {
                    CountGlitch();
                }
                return;
            }

            // Rate mismatch: linear resample from capture rate to engine rate.
            int produced = ResampleCapture(frames);
            int w = _ringIn.Write(_rsDeint, 0, produced);
            if (w < produced)
            {
                CountGlitch();
            }
        }

        private int ResampleCapture(int srcFrames)
        {
            double step = _capture.Rate / (double)_sampleRate;
            double pos = _rsCarry;
            int cap = _rsL.Length;
            int k = 0;
            float[] l = _capL;
            float[] r = _capR;

            while (pos < srcFrames && k < cap)
            {
                int i0 = (int)pos;
                if (i0 < 0)
                {
                    i0 = 0;
                }
                if (i0 >= srcFrames)
                {
                    break;
                }
                int i1 = i0 + 1;
                if (i1 >= srcFrames)
                {
                    i1 = srcFrames - 1;
                }
                float frac = (float)(pos - i0);
                _rsL[k] = l[i0] + (l[i1] - l[i0]) * frac;
                _rsR[k] = r[i0] + (r[i1] - r[i0]) * frac;
                k++;
                pos += step;
            }

            _rsCarry = pos - srcFrames;
            if (_rsCarry < 0)
            {
                _rsCarry = 0;
            }
            return k;
        }

        private void VirtualCapturePump()
        {
            long now = Stopwatch.GetTimestamp();
            if (_virtualLastTicks == 0)
            {
                _virtualLastTicks = now;
                return;
            }

            double elapsed = (now - _virtualLastTicks) / (double)Stopwatch.Frequency;
            _virtualLastTicks = now;
            if (elapsed <= 0)
            {
                return;
            }
            if (elapsed > 0.2)
            {
                elapsed = 0.2;
            }

            _virtualAccum += elapsed * _sampleRate;
            int want = (int)_virtualAccum;
            if (want <= 0)
            {
                return;
            }
            _virtualAccum -= want;

            int free = _ringIn.Free;
            if (want > free)
            {
                want = free;
            }
            while (want > 0)
            {
                int chunk = want > _silence[0].Length ? _silence[0].Length : want;
                _ringIn.Write(_silence, 0, chunk);
                want -= chunk;
            }
        }

        private void ProcessBlocks()
        {
            int bf = _blockFrames;
            while (_ringIn.Available >= bf)
            {
                _ringIn.Read(_blockIn, 0, bf);
                Array.Clear(_blockOut[0], 0, bf);
                Array.Clear(_blockOut[1], 0, bf);

                long t0 = Stopwatch.GetTimestamp();
                try
                {
                    _callback(_blockIn, _blockOut, bf);
                }
                catch (Exception ex)
                {
                    Array.Clear(_blockOut[0], 0, bf);
                    Array.Clear(_blockOut[1], 0, bf);
                    _glitchError = "processCallback threw: " + ex.GetType().Name + ": " + ex.Message;
                }
                long t1 = Stopwatch.GetTimestamp();

                double micros = (t1 - t0) * 1000000.0 / Stopwatch.Frequency;
                double blockMicros = bf * 1000000.0 / _sampleRate;
                double inst = blockMicros > 0 ? (micros / blockMicros) * 100.0 : 0.0;
                double smoothed = Thread.VolatileRead(ref _cpuLoad) * 0.85 + inst * 0.15;
                Thread.VolatileWrite(ref _cpuLoad, smoothed);

                if (_ringOut.Write(_blockOut, 0, bf) < bf)
                {
                    CountGlitch();
                }
            }
        }

        private void RenderPump()
        {
            if (!_renderStarted)
            {
                return;
            }

            uint padding;
            int padHr = _render.Client.GetCurrentPadding(out padding);
            if (padHr != 0)
            {
                if (IsFatalDeviceError(padHr))
                {
                    _glitchError = "Render device lost: " + HrToString(padHr);
                    Thread.VolatileWrite(ref _stopFlag, 1);
                }
                return;
            }

            int need = _render.BufferFrames - (int)padding;
            if (need <= 0)
            {
                return;
            }
            if (need > _render.BufferFrames)
            {
                need = _render.BufferFrames;
            }

            IntPtr data;
            int hr = _render.RenderIo.GetBuffer((uint)need, out data);
            if (hr != 0)
            {
                _glitchError = "IAudioRenderClient.GetBuffer failed: " + HrToString(hr);
                if (IsFatalDeviceError(hr))
                {
                    Thread.VolatileWrite(ref _stopFlag, 1);
                }
                return;
            }

            int got = WriteRenderFrames(data, need, true);
            _render.RenderIo.ReleaseBuffer((uint)need, 0);

            if (got < need)
            {
                if (Stopwatch.GetTimestamp() > _warmupUntil)
                {
                    _underrunFrames += (need - got);
                    if (_underrunFrames <= 4096 || (_underrunFrames & 65535) == 0)
                    {
                        _glitchError = "render underrun: inserted " + _underrunFrames
                                     + " frame(s) of silence (device starved).";
                    }
                }
            }
        }

        /// <summary>Fills the native render buffer; returns frames taken from the ring.</summary>
        private int WriteRenderFrames(IntPtr data, int frames, bool takeFromRing)
        {
            int ch = _render.Channels;
            int got = 0;
            if (takeFromRing)
            {
                got = _ringOut.Read(_renDeint, 0, frames);
            }

            int total = frames * ch;
            // Zeroing first means channels above the stereo pair (and any frames the
            // ring could not supply) are always silence, never stale data.
            Array.Clear(_renMix, 0, total);

            if (ch == 1)
            {
                for (int f = 0; f < frames; f++)
                {
                    if (f < got)
                    {
                        _renMix[f] = 0.5f * (_renDeint[0][f] + _renDeint[1][f]);
                    }
                }
            }
            else
            {
                int p = 0;
                for (int f = 0; f < frames; f++)
                {
                    if (f < got)
                    {
                        _renMix[p] = _renDeint[0][f];
                        _renMix[p + 1] = _renDeint[1][f];
                    }
                    p += ch;
                }
            }

            if (_render.Kind == SampleKind.Float32)
            {
                Marshal.Copy(_renMix, 0, data, total);
                return got;
            }
            if (_render.Kind == SampleKind.Int16)
            {
                if (_renMix16 == null || _renMix16.Length < total)
                {
                    _renMix16 = new short[total];
                }
                for (int i = 0; i < total; i++)
                {
                    float v = _renMix[i];
                    if (v > 1.0f)
                    {
                        v = 1.0f;
                    }
                    else if (v < -1.0f)
                    {
                        v = -1.0f;
                    }
                    _renMix16[i] = (short)(v * 32767.0f);
                }
                Marshal.Copy(_renMix16, 0, data, total);
                return got;
            }

            if (_renMix32 == null || _renMix32.Length < total)
            {
                _renMix32 = new int[total];
            }
            for (int i = 0; i < total; i++)
            {
                double v = _renMix[i];
                if (v > 1.0)
                {
                    v = 1.0;
                }
                else if (v < -1.0)
                {
                    v = -1.0;
                }
                _renMix32[i] = (int)(v * 2147483647.0);
            }
            Marshal.Copy(_renMix32, 0, data, total);
            return got;
        }

        private void CountGlitch()
        {
            if (Stopwatch.GetTimestamp() > _warmupUntil)
            {
                _underrunFrames++;
            }
        }

        // ==================================================================
        // Stream open / close
        // ==================================================================

        private bool OpenStreams()
        {
            _enumerator = CreateEnumerator();
            if (_enumerator == null)
            {
                _startError = "Failed to create MMDeviceEnumerator (COM/WASAPI unavailable).";
                return false;
            }

            if (!OpenRender())
            {
                return false;
            }

            // Capture must be opened before the buffers are sized (it determines their
            // worst-case packet length) and it is asked for the same rate the render
            // side ended up with so that no resampling is usually needed.
            _requestedRate = _render.Rate;

            string captureProblem = null;
            if (_captureDeviceId == null || _captureDeviceId.Length == 0)
            {
                captureProblem = "no capture device id supplied";
            }
            else
            {
                string why;
                if (!OpenCapture(out why))
                {
                    captureProblem = why;
                }
            }

            AllocateBuffers();

            if (!_captureStarted)
            {
                _startError = "Render-only mode: capture unavailable (" + captureProblem
                            + "); silence is fed to the plugin.";
            }

            _sampleRate = _render.Rate;

            // Prime the render device buffer with silence so the first pull is never short.
            PrimeRenderBuffer();

            int hr = _render.Client.Start();
            if (hr != 0)
            {
                _startError = "IAudioClient.Start (render) failed: " + HrToString(hr);
                return false;
            }
            _renderStarted = true;

            if (_captureStarted)
            {
                hr = _capture.Client.Start();
                if (hr != 0)
                {
                    _captureStarted = false;
                    string msg = "IAudioClient.Start (capture) failed: " + HrToString(hr);
                    _startError = "Render-only mode: " + msg + "; silence is fed to the plugin.";
                }
            }

            return true;
        }

        private void PrimeRenderBuffer()
        {
            uint padding;
            if (_render.Client.GetCurrentPadding(out padding) != 0)
            {
                return;
            }
            int need = _render.BufferFrames - (int)padding;
            if (need <= 0)
            {
                return;
            }
            IntPtr data;
            if (_render.RenderIo.GetBuffer((uint)need, out data) != 0)
            {
                return;
            }
            WriteRenderFrames(data, need, false);
            _render.RenderIo.ReleaseBuffer((uint)need, 0);
        }

        private bool OpenRender()
        {
            IMMDevice device;
            int hr;

            if (_renderDeviceId != null && _renderDeviceId.Length > 0)
            {
                hr = _enumerator.GetDevice(_renderDeviceId, out device);
                if (hr != 0 || device == null)
                {
                    _startError = "Render device not found: " + HrToString(hr);
                    return false;
                }
            }
            else
            {
                hr = _enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device);
                if (hr != 0 || device == null)
                {
                    _startError = "No default render endpoint: " + HrToString(hr);
                    return false;
                }
            }

            object raw;
            Guid iid = IID_IAudioClient;
            hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out raw);
            if (hr != 0 || raw == null)
            {
                _startError = "IMMDevice.Activate(IAudioClient, render) failed: " + HrToString(hr);
                return false;
            }

            DeviceStream stream = new DeviceStream();
            stream.Client = raw as IAudioClient;
            if (stream.Client == null)
            {
                _startError = "Render device did not expose IAudioClient.";
                return false;
            }

            if (!NegotiateFormat(stream, "render"))
            {
                return false;
            }
            if (!InitialiseClient(stream, "render"))
            {
                return false;
            }

            object svc;
            Guid renderIid = IID_IAudioRenderClient;
            hr = stream.Client.GetService(ref renderIid, out svc);
            if (hr != 0 || svc == null)
            {
                _startError = "GetService(IAudioRenderClient) failed: " + HrToString(hr);
                return false;
            }
            stream.RenderIo = svc as IAudioRenderClient;
            if (stream.RenderIo == null)
            {
                _startError = "GetService did not return IAudioRenderClient.";
                return false;
            }

            hr = stream.Client.SetEventHandle(_renderEvent.SafeWaitHandle.DangerousGetHandle());
            if (hr != 0)
            {
                _startError = "SetEventHandle(render) failed: " + HrToString(hr);
                return false;
            }

            _render = stream;
            return true;
        }

        private bool OpenCapture(out string why)
        {
            why = null;
            IMMDevice device;
            int hr = _enumerator.GetDevice(_captureDeviceId, out device);
            if (hr != 0 || device == null)
            {
                why = "capture device not found (" + HrToString(hr) + ")";
                return false;
            }

            object raw;
            Guid iid = IID_IAudioClient;
            hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out raw);
            if (hr != 0 || raw == null)
            {
                why = "Activate(IAudioClient, capture) failed: " + HrToString(hr);
                return false;
            }

            DeviceStream stream = new DeviceStream();
            stream.Client = raw as IAudioClient;
            if (stream.Client == null)
            {
                why = "capture device did not expose IAudioClient";
                return false;
            }

            // Capture should run at the engine rate; request it explicitly.
            if (!NegotiateFormat(stream, "capture"))
            {
                why = _startError;
                return false;
            }
            if (!InitialiseClient(stream, "capture"))
            {
                why = _startError;
                return false;
            }

            object svc;
            Guid captureIid = IID_IAudioCaptureClient;
            hr = stream.Client.GetService(ref captureIid, out svc);
            if (hr != 0 || svc == null)
            {
                why = "GetService(IAudioCaptureClient) failed: " + HrToString(hr);
                return false;
            }
            stream.CaptureIo = svc as IAudioCaptureClient;
            if (stream.CaptureIo == null)
            {
                why = "GetService did not return IAudioCaptureClient";
                return false;
            }

            hr = stream.Client.SetEventHandle(_captureEvent.SafeWaitHandle.DangerousGetHandle());
            if (hr != 0)
            {
                why = "SetEventHandle(capture) failed: " + HrToString(hr);
                return false;
            }

            _capture = stream;
            _captureStarted = true;
            return true;
        }

        private void CloseStreams()
        {
            if (_captureStarted && _capture != null && _capture.Client != null)
            {
                try
                {
                    _capture.Client.Stop();
                }
                catch (Exception)
                {
                }
            }
            if (_renderStarted && _render != null && _render.Client != null)
            {
                try
                {
                    _render.Client.Stop();
                }
                catch (Exception)
                {
                }
            }

            if (_capture != null && _capture.Client != null)
            {
                try
                {
                    _capture.Client.Reset();
                }
                catch (Exception)
                {
                }
            }
            if (_render != null && _render.Client != null)
            {
                try
                {
                    _render.Client.Reset();
                }
                catch (Exception)
                {
                }
            }

            // Managed RCWs: drop the references, the CLR releases the underlying COM
            // objects. Calling Marshal.ReleaseComObject here could double-release an RCW
            // that is still shared with another wrapper, hence it is intentionally avoided.
            _capture = null;
            _render = null;
            _enumerator = null;
            _captureStarted = false;
            _renderStarted = false;

            _ringIn = null;
            _ringOut = null;
            _blockIn = null;
            _blockOut = null;
            _silence = null;
            _capDeint = null;
            _renDeint = null;
            _rsDeint = null;
            _capL = null;
            _capR = null;
            _rsL = null;
            _rsR = null;
            _capMix = null;
            _renMix = null;
            _capMix16 = null;
            _renMix16 = null;
            _capMix32 = null;
            _renMix32 = null;
        }

        // ==================================================================
        // Format negotiation
        // ==================================================================

        /// <summary>
        /// Exclusive mode only accepts formats the device supports natively, so the mixer
        /// format cannot be reused blindly. Try, in order: the device's own mix format
        /// (verbatim), 32-bit float at the requested rate, 32-bit float at the device rate,
        /// and finally the "closest match" the driver suggests.
        /// </summary>
        private bool NegotiateExclusiveFormat(DeviceStream stream, string direction)
        {
            IntPtr mixPtr;
            int hr = stream.Client.GetMixFormat(out mixPtr);
            if (hr != 0 || mixPtr == IntPtr.Zero)
            {
                _startError = "GetMixFormat (" + direction + ") failed: " + HrToString(hr);
                return false;
            }

            WaveFormatEx mix;
            WaveFormatExtensible mixExt;
            bool mixIsExt;
            ReadFormat(mixPtr, out mix, out mixExt, out mixIsExt);
            int deviceRate = (int)mix.nSamplesPerSec;
            int deviceChannels = mix.nChannels < 1 ? 2 : mix.nChannels;
            if (deviceRate <= 0) deviceRate = 48000;
            SampleKind mixKind = KindFromFormat(mix, mixIsExt, mixExt);
            bool mixIsFloat = IsFloat(mix, mixIsExt, mixExt);

            System.Text.StringBuilder tries = new System.Text.StringBuilder();
            tries.Append("device mix = " + mix.nChannels + "ch/" + deviceRate + "Hz/"
                         + mix.wBitsPerSample + "bit tag " + mix.wFormatTag + " (" + mixKind + "); ");

            // (a) the device's own format, used verbatim - most likely to be accepted.
            IntPtr closest = IntPtr.Zero;
            int mixHr = stream.Client.IsFormatSupported(AUDCLNT_SHAREMODE_EXCLUSIVE, mixPtr, out closest);
            if (closest != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(closest);
                closest = IntPtr.Zero;
            }
            tries.Append("mix-exclusive hr=" + HrToString(mixHr) + "; ");
            if (mixHr == 0 && mixKind != SampleKind.Unsupported)
            {
                ApplyFormat(stream, mixPtr, mixKind, mix.wBitsPerSample, mixIsFloat, deviceChannels, deviceRate, direction);
                return true;
            }
            Marshal.FreeCoTaskMem(mixPtr);

            // (b) 32-bit float at the requested rate, then at the device rate.
            int wantRate = _requestedRate > 0 ? _requestedRate : deviceRate;
            int[] rates = wantRate == deviceRate ? new int[] { deviceRate } : new int[] { wantRate, deviceRate };
            int[] chans = deviceChannels == 2 ? new int[] { 2 } : new int[] { 2, deviceChannels };

            for (int ri = 0; ri < rates.Length; ri++)
            {
                for (int ci = 0; ci < chans.Length; ci++)
                {
                    IntPtr fmt;
                    bool ok = TryExclusiveFloatFormat(stream.Client, chans[ci], rates[ri], out fmt, tries);
                    if (ok)
                    {
                        ApplyFormat(stream, fmt, SampleKind.Float32, 32, true, chans[ci], rates[ri], direction);
                        return true;
                    }
                }
            }

            _startError = "Exclusive mode rejected by the " + direction + " endpoint. [" + tries + "]"
                        + " Windows only allows exclusive mode when *Settings > System > Sound > device >"
                        + " Advanced > Allow applications to take exclusive control* is enabled, and some"
                        + " audio-interface drivers never expose WASAPI exclusive at all - use ASIO for those.";
            return false;
        }

        private static string DirectionName(string direction)
        {
            return string.Equals(direction, "render", StringComparison.OrdinalIgnoreCase) ? "(speakers)" : "(input)";
        }

        private static bool TryExclusiveFloatFormat(IAudioClient client, int channels, int rate, out IntPtr result,
                                                    System.Text.StringBuilder tries)
        {
            result = IntPtr.Zero;
            if (rate <= 0 || channels <= 0) return false;

            WaveFormatExtensible wf = new WaveFormatExtensible();
            wf.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
            wf.Format.nChannels = (ushort)channels;
            wf.Format.nSamplesPerSec = (uint)rate;
            wf.Format.wBitsPerSample = 32;
            wf.Format.nBlockAlign = (ushort)(channels * 4);
            wf.Format.nAvgBytesPerSec = (uint)(rate * channels * 4);
            wf.Format.cbSize = 22;
            wf.wValidBitsPerSample = 32;
            wf.dwChannelMask = DefaultChannelMask(channels);
            wf.SubFormat = KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;

            IntPtr p = Marshal.AllocCoTaskMem(40);
            Marshal.StructureToPtr(wf, p, false);

            IntPtr closest;
            int hr = client.IsFormatSupported(AUDCLNT_SHAREMODE_EXCLUSIVE, p, out closest);
            if (tries != null)
            {
                tries.Append("float32 " + channels + "ch/" + rate + "Hz hr=" + HrToString(hr) + "; ");
            }
            if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);

            if (hr == 0)
            {
                result = p;
                return true;
            }
            Marshal.FreeCoTaskMem(p);
            return false;
        }

        private bool NegotiateFormat(DeviceStream stream, string direction)
        {
            if (_exclusive)
            {
                return NegotiateExclusiveFormat(stream, direction);
            }

            IntPtr mixPtr;
            int hr = stream.Client.GetMixFormat(out mixPtr);
            if (hr != 0 || mixPtr == IntPtr.Zero)
            {
                _startError = "GetMixFormat (" + direction + ") failed: " + HrToString(hr);
                return false;
            }

            WaveFormatEx mix;
            WaveFormatExtensible mixExt;
            bool mixIsExt;
            ReadFormat(mixPtr, out mix, out mixExt, out mixIsExt);

            int mixChannels = mix.nChannels;
            int mixRate = (int)mix.nSamplesPerSec;
            if (mixChannels < 1)
            {
                mixChannels = 2;
            }

            int wantRate = _requestedRate;
            bool mixIsFloat = IsFloat(mix, mixIsExt, mixExt);

            // Candidate order: requested rate first, then the device rate; stereo first,
            // then the device channel count. In shared mode the engine only accepts its
            // own mixer format, so a 2-channel request normally fails on a >2ch device and
            // we end up at the mixer format and zero the extra channels.
            int[] rates;
            if (wantRate > 0 && wantRate != mixRate)
            {
                rates = new int[] { wantRate, mixRate };
            }
            else
            {
                rates = new int[] { mixRate };
            }

            int[] chans;
            if (mixChannels > 2)
            {
                chans = new int[] { 2, mixChannels };
            }
            else
            {
                chans = new int[] { mixChannels };
            }

            for (int ri = 0; ri < rates.Length; ri++)
            {
                for (int ci = 0; ci < chans.Length; ci++)
                {
                    int r = rates[ri];
                    int c = chans[ci];

                    if (mixIsFloat && r == mixRate && c == mixChannels)
                    {
                        // Exactly the mixer format: use it verbatim, no conversion needed.
                        Marshal.FreeCoTaskMem(mixPtr);
                        IntPtr verbatim = CopyFormatToNative(mix, mixIsExt, mixExt);
                        ApplyFormat(stream, verbatim, SampleKind.Float32, mix.wBitsPerSample, true,
                                    mixChannels, mixRate, direction);
                        return true;
                    }

                    IntPtr floatPtr;
                    if (TryFloatFormat(stream.Client, c, r, out floatPtr))
                    {
                        Marshal.FreeCoTaskMem(mixPtr);
                        ApplyFormat(stream, floatPtr, SampleKind.Float32, 32, true, c, r, direction);
                        return true;
                    }
                }
            }

            // Last resort: keep the device mix format and convert.
            SampleKind kind = KindFromFormat(mix, mixIsExt, mixExt);
            if (kind == SampleKind.Unsupported)
            {
                string desc = mixIsExt ? ("extensible, tag " + mix.wFormatTag + ", " + mix.wBitsPerSample + " bit")
                                       : ("tag " + mix.wFormatTag + ", " + mix.wBitsPerSample + " bit");
                _startError = "Unsupported " + direction + " mix format (" + desc
                            + "); only float32, 16-bit and 32-bit PCM are supported.";
                Marshal.FreeCoTaskMem(mixPtr);
                return false;
            }

            Marshal.FreeCoTaskMem(mixPtr);
            IntPtr mixCopy = CopyFormatToNative(mix, mixIsExt, mixExt);
            ApplyFormat(stream, mixCopy, kind, mix.wBitsPerSample, false, mixChannels, mixRate, direction);
            return true;
        }

        private static void ApplyFormat(DeviceStream stream, IntPtr ptr, SampleKind kind, int validBits,
                                        bool isFloat, int channels, int rate, string direction)
        {
            stream.FormatPtr = ptr;
            stream.Kind = kind;
            stream.ValidBits = validBits;
            stream.IsFloat = isFloat;
            stream.Channels = channels;
            stream.Rate = rate;
            stream.Description = direction + ": " + channels + " ch, " + rate + " Hz, "
                               + (isFloat ? "float32" : (kind == SampleKind.Int16 ? "int16" : "int32"));
        }

        private static IntPtr CopyFormatToNative(WaveFormatEx mix, bool extensible, WaveFormatExtensible ext)
        {
            if (extensible)
            {
                IntPtr p = Marshal.AllocCoTaskMem(40);
                Marshal.StructureToPtr(ext, p, false);
                return p;
            }
            IntPtr q = Marshal.AllocCoTaskMem(18);
            Marshal.StructureToPtr(mix, q, false);
            return q;
        }

        private static bool TryFloatFormat(IAudioClient client, int channels, int rate, out IntPtr result)
        {
            result = IntPtr.Zero;
            if (rate <= 0 || channels <= 0)
            {
                return false;
            }

            WaveFormatExtensible wf = new WaveFormatExtensible();
            wf.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
            wf.Format.nChannels = (ushort)channels;
            wf.Format.nSamplesPerSec = (uint)rate;
            wf.Format.wBitsPerSample = 32;
            wf.Format.nBlockAlign = (ushort)(channels * 4);
            wf.Format.nAvgBytesPerSec = (uint)(rate * channels * 4);
            wf.Format.cbSize = 22;
            wf.wValidBitsPerSample = 32;
            wf.dwChannelMask = DefaultChannelMask(channels);
            wf.SubFormat = KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;

            IntPtr p = Marshal.AllocCoTaskMem(40);
            Marshal.StructureToPtr(wf, p, false);

            IntPtr closest;
            int hr = client.IsFormatSupported(AUDCLNT_SHAREMODE_SHARED, p, out closest);
            if (closest != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(closest);
            }
            if (hr != 0)
            {
                Marshal.FreeCoTaskMem(p);
                return false;
            }

            result = p;
            return true;
        }

        private static void ReadFormat(IntPtr p, out WaveFormatEx wfx, out WaveFormatExtensible ext,
                                       out bool extensible)
        {
            wfx = (WaveFormatEx)Marshal.PtrToStructure(p, typeof(WaveFormatEx));
            ext = new WaveFormatExtensible();
            extensible = false;
            if (wfx.wFormatTag == WAVE_FORMAT_EXTENSIBLE)
            {
                ext = (WaveFormatExtensible)Marshal.PtrToStructure(p, typeof(WaveFormatExtensible));
                extensible = true;
            }
        }

        private static bool IsFloat(WaveFormatEx wfx, bool extensible, WaveFormatExtensible ext)
        {
            if (extensible)
            {
                return ext.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
            }
            return wfx.wFormatTag == WAVE_FORMAT_IEEE_FLOAT;
        }

        private static SampleKind KindFromFormat(WaveFormatEx wfx, bool extensible, WaveFormatExtensible ext)
        {
            bool isFloat;
            bool isPcm;
            if (extensible)
            {
                isFloat = ext.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
                isPcm = ext.SubFormat == KSDATAFORMAT_SUBTYPE_PCM;
            }
            else
            {
                isFloat = wfx.wFormatTag == WAVE_FORMAT_IEEE_FLOAT;
                isPcm = wfx.wFormatTag == WAVE_FORMAT_PCM;
            }

            if (isFloat)
            {
                return wfx.wBitsPerSample == 32 ? SampleKind.Float32 : SampleKind.Unsupported;
            }
            if (!isPcm)
            {
                return SampleKind.Unsupported;
            }

            int container = wfx.wBitsPerSample;
            int valid = extensible ? ext.wValidBitsPerSample : wfx.wBitsPerSample;
            if (valid == 0)
            {
                valid = container;
            }

            if (container == 16)
            {
                return SampleKind.Int16;
            }
            if (container == 32)
            {
                return SampleKind.Int32;
            }
            return SampleKind.Unsupported;
        }

        private static uint DefaultChannelMask(int channels)
        {
            switch (channels)
            {
                case 1:
                    return 0x4; // front center
                case 2:
                    return 0x3; // front left | front right
                case 3:
                    return 0x7;
                case 4:
                    return 0x33;
                case 5:
                    return 0x37;
                case 6:
                    return 0x3F;
                case 8:
                    return 0x63F;
                default:
                    return 0;
            }
        }

        private bool InitialiseClient(DeviceStream stream, string direction)
        {
            long minPeriod;
            long defaultPeriod;
            if (stream.Client.GetDevicePeriod(out defaultPeriod, out minPeriod) != 0)
            {
                minPeriod = 0;
                defaultPeriod = 100000;
            }

            long hnsPerFrame = (long)(HnsPerSecond / stream.Rate);
            // Shared mode needs several mixer periods of slack; exclusive mode wants the
            // smallest period the device allows (that is where the latency win comes from).
            long targetHns = _exclusive
                ? (long)((double)_blockFrames * HnsPerSecond / stream.Rate)
                : (long)((_blockFrames * 4L) * HnsPerSecond / stream.Rate);
            if (targetHns < minPeriod)
            {
                targetHns = minPeriod;
            }
            if (targetHns <= 0)
            {
                targetHns = hnsPerFrame * 4;
            }

            IntPtr fmt = stream.FormatPtr;
            const uint flags = AUDCLNT_STREAMFLAGS_EVENTCALLBACK;

            int shareMode = _exclusive ? AUDCLNT_SHAREMODE_EXCLUSIVE : AUDCLNT_SHAREMODE_SHARED;
            long periodicity = _exclusive ? targetHns : 0;

            int hr = stream.Client.Initialize(shareMode, flags, targetHns, periodicity, fmt, IntPtr.Zero);

            if (hr == AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED)
            {
                uint aligned;
                if (stream.Client.GetBufferSize(out aligned) != 0 || aligned == 0)
                {
                    _startError = "Buffer size alignment query failed (" + direction + ").";
                    return false;
                }
                long alignedHns = (long)((aligned * HnsPerSecond) / stream.Rate + 0.5);
                hr = stream.Client.Initialize(shareMode, flags, alignedHns, _exclusive ? alignedHns : 0, fmt, IntPtr.Zero);
            }

            if (hr != 0)
            {
                _startError = "IAudioClient.Initialize (" + direction + ", " + stream.Description
                            + ") failed: " + HrToString(hr);
                return false;
            }

            uint frames;
            if (stream.Client.GetBufferSize(out frames) != 0 || frames == 0)
            {
                _startError = "IAudioClient.GetBufferSize (" + direction + ") failed.";
                return false;
            }
            stream.BufferFrames = (int)frames;

            if (stream.FormatPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(stream.FormatPtr);
                stream.FormatPtr = IntPtr.Zero;
            }
            return true;
        }

        private void AllocateBuffers()
        {
            int bf = _blockFrames;

            _ringIn = new FloatRingBuffer(2, Math.Max(bf * RingBlocksIn, bf * 2));
            _ringOut = new FloatRingBuffer(2, Math.Max(bf * RingBlocksOut, bf * 2));

            _blockIn = new float[2][];
            _blockIn[0] = new float[bf];
            _blockIn[1] = new float[bf];
            _blockOut = new float[2][];
            _blockOut[0] = new float[bf];
            _blockOut[1] = new float[bf];

            int silenceLen = Math.Max(bf * 4, 4096);
            _silence = new float[2][];
            _silence[0] = new float[silenceLen];
            _silence[1] = new float[silenceLen];

            int renderFrames = _render.BufferFrames;
            _renDeint = new float[2][];
            _renDeint[0] = new float[renderFrames];
            _renDeint[1] = new float[renderFrames];
            _renMix = new float[renderFrames * _render.Channels];

            if (_captureStarted)
            {
                int capFrames = _capture.BufferFrames;
                _capL = new float[capFrames];
                _capR = new float[capFrames];
                _capDeint = new float[2][];
                _capDeint[0] = _capL;
                _capDeint[1] = _capR;
                _capMix = new float[capFrames * _capture.Channels];

                int rsLen = capFrames * 2 + 16;
                _rsL = new float[rsLen];
                _rsR = new float[rsLen];
                _rsDeint = new float[2][];
                _rsDeint[0] = _rsL;
                _rsDeint[1] = _rsR;
            }
            else
            {
                _capL = new float[16];
                _capR = new float[16];
                _capDeint = new float[2][];
                _capDeint[0] = _capL;
                _capDeint[1] = _capR;
                _rsL = new float[16];
                _rsR = new float[16];
                _rsDeint = new float[2][];
                _rsDeint[0] = _rsL;
                _rsDeint[1] = _rsR;
            }

            for (int i = 0; i < PrefillBlocks; i++)
            {
                _ringOut.Write(_silence, 0, bf);
            }
        }

        // ==================================================================
        // Diagnostics
        // ==================================================================

        private static bool IsFatalDeviceError(int hr)
        {
            return hr == AUDCLNT_E_DEVICE_INVALIDATED || hr == AUDCLNT_E_SERVICE_NOT_RUNNING;
        }

        private static string HrToString(int hr)
        {
            switch (hr)
            {
                case 0:
                    return "S_OK";
                case AUDCLNT_E_NOT_INITIALIZED:
                    return "AUDCLNT_E_NOT_INITIALIZED";
                case AUDCLNT_E_DEVICE_INVALIDATED:
                    return "AUDCLNT_E_DEVICE_INVALIDATED";
                case AUDCLNT_E_UNSUPPORTED_FORMAT:
                    return "AUDCLNT_E_UNSUPPORTED_FORMAT";
                case AUDCLNT_E_DEVICE_IN_USE:
                    return "AUDCLNT_E_DEVICE_IN_USE";
                case AUDCLNT_E_ENDPOINT_CREATE_FAILED:
                    return "AUDCLNT_E_ENDPOINT_CREATE_FAILED";
                case AUDCLNT_E_SERVICE_NOT_RUNNING:
                    return "AUDCLNT_E_SERVICE_NOT_RUNNING";
                case AUDCLNT_E_BUFFER_SIZE_ERROR:
                    return "AUDCLNT_E_BUFFER_SIZE_ERROR";
                case AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED:
                    return "AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED";
                case AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED:
                    return "AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED";
                case E_ACCESSDENIED:
                    return "E_ACCESSDENIED (microphone privacy settings?)";
                default:
                    return "0x" + hr.ToString("X8");
            }
        }
    }
}
