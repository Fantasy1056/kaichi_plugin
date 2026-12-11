using System;
using System.Runtime.InteropServices;
using System.Text;

namespace SnapHost
{
    /// <summary>
    /// Low level VST3 ABI plumbing.
    ///
    /// Facts established by probing this specific plugin (SNAP 1.2.4, VST 3.8.0 / JUCE):
    ///  * IPluginFactory::createInstance() takes *binary* TUID pointers as FIDString
    ///    (the SDK memcmp()s 16 bytes), not text ids.
    ///  * The plugin was compiled with COM_COMPATIBLE defined, so every interface id is laid
    ///    out like a Windows GUID: Data1 little endian, Data2/Data3 little endian as 16 bit
    ///    halves, Data4 big endian. Using the plain big endian layout silently fails.
    ///  * VST 3.8 IEditController has no normalizeParamID, and IPlugView has onKeyDown/onKeyUp
    ///    before getSize.
    /// </summary>
    internal static class Vst3
    {
        public const int kResultOk = 0;
        public const int kResultTrue = 0;
        public const int kResultFalse = 1;
        public const int kInvalidArgument = 2;
        public const int kNotImplemented = 3;
        public const int kNoInterface = unchecked((int)0x80004002);

        public const int kAudio = 0;
        public const int kEvent = 1;
        public const int kInput = 0;
        public const int kOutput = 1;

        public const long kStereo = 0x3;
        public const long kMono = 0x80000;      // 1 << 19 (kSpeakerM)
        public const long kEmpty = 0;

        public const int kSample32 = 0;
        public const int kRealtime = 0;

        public static IntPtr Vtbl(IntPtr obj, int slot)
        {
            return Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size);
        }

        public static T Get<T>(IntPtr obj, int slot) where T : class
        {
            Delegate d = Marshal.GetDelegateForFunctionPointer(Vtbl(obj, slot), typeof(T));
            return (T)(object)d;
        }

        /// <summary>Builds a TUID in the COM_COMPATIBLE (Windows GUID) memory layout.</summary>
        public static byte[] Guid(uint l1, uint l2, uint l3, uint l4)
        {
            return new byte[]
            {
                (byte)(l1 & 0xFF), (byte)((l1 >> 8) & 0xFF), (byte)((l1 >> 16) & 0xFF), (byte)((l1 >> 24) & 0xFF),
                (byte)((l2 >> 16) & 0xFF), (byte)((l2 >> 24) & 0xFF),
                (byte)(l2 & 0xFF), (byte)((l2 >> 8) & 0xFF),
                (byte)((l3 >> 24) & 0xFF), (byte)((l3 >> 16) & 0xFF), (byte)((l3 >> 8) & 0xFF), (byte)(l3 & 0xFF),
                (byte)((l4 >> 24) & 0xFF), (byte)((l4 >> 16) & 0xFF), (byte)((l4 >> 8) & 0xFF), (byte)(l4 & 0xFF)
            };
        }

        /// <summary>Plain big endian (non COM_COMPATIBLE) layout, accepted as a fallback.</summary>
        public static byte[] GuidBe(uint l1, uint l2, uint l3, uint l4)
        {
            byte[] r = new byte[16];
            uint[] v = { l1, l2, l3, l4 };
            for (int g = 0; g < 4; g++)
            {
                r[g * 4 + 0] = (byte)(v[g] >> 24);
                r[g * 4 + 1] = (byte)(v[g] >> 16);
                r[g * 4 + 2] = (byte)(v[g] >> 8);
                r[g * 4 + 3] = (byte)v[g];
            }
            return r;
        }

        public static string Hex(byte[] b)
        {
            StringBuilder sb = new StringBuilder(b.Length * 2);
            foreach (byte x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        public static IntPtr Alloc(byte[] data)
        {
            IntPtr p = Marshal.AllocHGlobal(data.Length);
            Marshal.Copy(data, 0, p, data.Length);
            return p;
        }

        public static string ReadUtf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return "";
            return Marshal.PtrToStringAnsi(p);
        }

        public static void WriteFixedString(IntPtr dest, int maxBytes, string s)
        {
            for (int i = 0; i < maxBytes; i++) Marshal.WriteByte(dest, i, 0);
            if (string.IsNullOrEmpty(s)) return;
            byte[] b = Encoding.UTF8.GetBytes(s);
            int n = Math.Min(b.Length, maxBytes - 1);
            Marshal.Copy(b, 0, dest, n);
        }

        public static string ReadFixedString(IntPtr src, int maxBytes)
        {
            int n = 0;
            while (n < maxBytes && Marshal.ReadByte(src, n) != 0) n++;
            byte[] b = new byte[n];
            Marshal.Copy(src, b, 0, n);
            return Encoding.UTF8.GetString(b);
        }

        // VST 3 uses char16 (UTF-16) for String128 / TChar on Windows.
        public static void WriteFixedString16(IntPtr dest, int characters, string s)
        {
            for (int i = 0; i < characters * 2; i++) Marshal.WriteByte(dest, i, 0);
            if (string.IsNullOrEmpty(s)) return;
            byte[] b = Encoding.Unicode.GetBytes(s);
            int n = Math.Min(b.Length, (characters - 1) * 2);
            Marshal.Copy(b, 0, dest, n);
        }

        public static string ReadFixedString16(IntPtr src, int characters)
        {
            int n = 0;
            while (n < characters)
            {
                int lo = Marshal.ReadByte(src, n * 2);
                int hi = Marshal.ReadByte(src, n * 2 + 1);
                if (lo == 0 && hi == 0) break;
                n++;
            }
            byte[] b = new byte[n * 2];
            if (n > 0) Marshal.Copy(src, b, 0, n * 2);
            return Encoding.Unicode.GetString(b);
        }
    }

    /// <summary>Interface ids used by the host (COM_COMPATIBLE memory layout).</summary>
    internal static class Iids
    {
        public static readonly byte[] FUnknown = Vst3.Guid(0x00000000, 0x00000000, 0xC0000000, 0x00000046);
        public static readonly byte[] IPluginBase = Vst3.Guid(0x22888DDB, 0x156E45AE, 0x8358B348, 0x08190625);
        public static readonly byte[] IComponent = Vst3.Guid(0xE831FF31, 0xF2D54301, 0x928EBBEE, 0x25697802);
        public static readonly byte[] IAudioProcessor = Vst3.Guid(0x42043F99, 0xB7DA453C, 0xA569E79D, 0x9AAEC33D);
        public static readonly byte[] IEditController = Vst3.Guid(0xDCD7BBE3, 0x7742448D, 0xA874AACC, 0x979C759E);
        public static readonly byte[] IConnectionPoint = Vst3.Guid(0x70A4156F, 0x6E6E4026, 0x989148BF, 0xAA60D8D1);
        public static readonly byte[] IPlugView = Vst3.Guid(0x5BC32507, 0xD06049EA, 0xA6151B52, 0x2B755B29);
        public static readonly byte[] IPlugFrame = Vst3.Guid(0x367FAF01, 0xAFA94693, 0x8D4DA2A0, 0xED0882A3);
        public static readonly byte[] IComponentHandler = Vst3.Guid(0x93A0BEA3, 0x0BD045DB, 0x8E890B0C, 0xC1E46AC6);
        public static readonly byte[] IComponentHandler2 = Vst3.Guid(0xF040B4B3, 0xA36045EC, 0xABCDC045, 0xB4D5A2CC);
        public static readonly byte[] IHostApplication = Vst3.Guid(0x58E595CC, 0xDB2D4969, 0x8B6AAF8C, 0x36A664E5);
        public static readonly byte[] IParameterChanges = Vst3.Guid(0xA4779663, 0x0BB64A56, 0xB44384A8, 0x466FEB9D);
        public static readonly byte[] IParamValueQueue = Vst3.Guid(0x36F6B0A8, 0x7E2D4C1A, 0x9A51F2B0, 0xE2C7E4A6);
        public static readonly byte[] IEventList = Vst3.Guid(0x3A2C4214, 0x346349FE, 0xB2C4F397, 0xB9695A44);
        public static readonly byte[] IBStream = Vst3.Guid(0xC3BF6EA2, 0x30994752, 0x9B6BF990, 0x1EE33E9B);
        public static readonly byte[] IPlugInterfaceSupport = Vst3.Guid(0x0E4B9C7F, 0x1035F4AC, 0x9D3A5B34, 0x8F5DD1D2);
        public static readonly byte[] IPluginFactory = Vst3.Guid(0x7A4D811C, 0x52114A1F, 0xAED9D2EE, 0x0B43BF9F);
        public static readonly byte[] IUnitInfo = Vst3.Guid(0x3D4BD6B5, 0x913A4FD2, 0xA886E768, 0xA5EB92C1);
    }

    // ---------------------------------------------------------------------
    // Plain data structures (layouts confirmed against the VST 3.8.0 headers)
    // ---------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    internal struct ViewRect
    {
        public int left, top, right, bottom;
        public int Width { get { return right - left; } }
        public int Height { get { return bottom - top; } }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessSetup
    {
        public int processMode;
        public int symbolicSampleSize;
        public int maxSamplesPerBlock;
        public double sampleRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioBusBuffers
    {
        public int numChannels;
        public long silenceFlags;
        public IntPtr channelBuffers;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessData
    {
        public int processMode;
        public int symbolicSampleSize;
        public int numSamples;
        public int numInputs;
        public int numOutputs;
        public IntPtr inputs;
        public IntPtr outputs;
        public IntPtr inputParameterChanges;
        public IntPtr outputParameterChanges;
        public IntPtr inputEvents;
        public IntPtr outputEvents;
        public IntPtr processContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ParameterInfo
    {
        public uint id;
        public IntPtr title;        // replaced by inline buffer access helpers below
    }

    internal static class BusInfoLayout
    {
        public const int MediaType = 0;
        public const int Direction = 4;
        public const int ChannelCount = 8;
        public const int Name = 12;         // char16[128] = 256 bytes
        public const int BusType = 268;
        public const int Flags = 272;
        public const int Size = 276;
    }

    internal static class ParameterInfoLayout
    {
        // ParamID id; String128 title; String128 shortTitle; String128 units;
        // int32 stepCount; ParamValue defaultNormalizedValue; UnitID unitId; int32 flags;
        // String128 is char16[128] (256 bytes) on Windows.
        public const int Id = 0;
        public const int Title = 4;         // char16[128]
        public const int ShortTitle = 260;
        public const int Units = 516;
        public const int StepCount = 772;
        public const int DefaultValue = 776; // double
        public const int UnitId = 784;
        public const int Flags = 788;
        public const int Size = 792;
    }

    internal static class ProcessContextLayout
    {
        public const int State = 0;
        public const int SampleRate = 8;
        public const int ProjectTimeSamples = 16;
        public const int SystemTime = 24;
        public const int ContinuousTimeSamples = 32;
        public const int Tempo = 72;
        public const int TimeSigNumerator = 80;
        public const int TimeSigDenominator = 84;
        public const int Size = 104;
    }

    // ---------------------------------------------------------------------
    // Delegate types mirroring the C++ virtual method signatures
    // ---------------------------------------------------------------------

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_Query(IntPtr self, IntPtr iid, IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate uint Fn_AddRef(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate uint Fn_Release(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_Init(IntPtr self, IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_Term(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_TuidOut(IntPtr self, IntPtr tuid);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetBusCount(IntPtr self, int mediaType, int dir);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetBusInfo(IntPtr self, int mediaType, int dir, int index, IntPtr busInfo);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_ActivateBus(IntPtr self, int mediaType, int dir, int index, byte state);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_SetActive(IntPtr self, byte state);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetState(IntPtr self, IntPtr stream);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_SetState(IntPtr self, IntPtr stream);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_SetBusArrangements(IntPtr self, IntPtr inputs, int numIns, IntPtr outputs, int numOuts);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetBusArrangement(IntPtr self, int dir, int index, IntPtr arrangement);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_CanProcessSampleSize(IntPtr self, int symbolicSampleSize);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate uint Fn_GetUInt32(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_SetupProcessing(IntPtr self, IntPtr setup);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_SetProcessing(IntPtr self, byte state);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_Process(IntPtr self, IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetArrangement(IntPtr self, int dir, int index, ref long arr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetParameterCount(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetParameterInfo(IntPtr self, int index, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetParamStringByValue(IntPtr self, uint id, double value, IntPtr str);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate double Fn_ParamValue(IntPtr self, uint id);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_SetParamNormalized(IntPtr self, uint id, double value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_SetComponentHandler(IntPtr self, IntPtr handler);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate IntPtr Fn_CreateView(IntPtr self, IntPtr name);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_IsPlatformTypeSupported(IntPtr self, IntPtr type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_Attached(IntPtr self, IntPtr parent, IntPtr type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_Simple(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetSize(IntPtr self, IntPtr rect);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_OnSize(IntPtr self, IntPtr rect);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_OnFocus(IntPtr self, byte state);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_SetFrame(IntPtr self, IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_CanResize(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_OnWheel(IntPtr self, float distance);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_Connect(IntPtr self, IntPtr other);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_Disconnect(IntPtr self, IntPtr other);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_Notify(IntPtr self, IntPtr message);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetName(IntPtr self, IntPtr name);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_CreateInstance(IntPtr self, IntPtr cid, IntPtr iid, IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_IsPlugInterfaceSupported(IntPtr self, IntPtr iid);

    // host side callbacks implemented in HostObjects.cs
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_BeginEdit(IntPtr self, uint id);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_PerformEdit(IntPtr self, uint id, double value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_EndEdit(IntPtr self, uint id);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_RestartComponent(IntPtr self, int flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_SetDirty(IntPtr self, byte state);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_RequestOpenEditor(IntPtr self, IntPtr name);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_ResizeView(IntPtr self, IntPtr view, IntPtr rect);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_StreamRead(IntPtr self, IntPtr buffer, int numBytes, IntPtr numRead);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_StreamWrite(IntPtr self, IntPtr buffer, int numBytes, IntPtr numWritten);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_StreamSeek(IntPtr self, long pos, int mode, IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_StreamTell(IntPtr self, IntPtr pos);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetParameterData(IntPtr self, int index, IntPtr queue);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_AddParameterData(IntPtr self, IntPtr id, IntPtr index);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate uint Fn_QueueGetId(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_QueueGetPointCount(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_QueueGetPoint(IntPtr self, int index, IntPtr sampleOffset, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_QueueAddPoint(IntPtr self, int sampleOffset, double value, IntPtr index);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetEventCount(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetEvent(IntPtr self, int index, IntPtr ev);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_AddEvent(IntPtr self, IntPtr ev);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetFactoryInfo(IntPtr self, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_CountClasses(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetClassInfo(IntPtr self, int index, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_GetClassInfo2(IntPtr self, int index, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_CreateInstanceFactory(IntPtr self, IntPtr cid, IntPtr iid, IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate IntPtr Fn_GetPluginFactory();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_InitDll();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int Fn_ExitDll();
}
