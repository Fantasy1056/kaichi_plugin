using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace SnapHost
{
    /// <summary>Maps interface ids to the facet object that implements them.</summary>
    internal sealed class ComGroup
    {
        private readonly Dictionary<string, ComFacet> map = new Dictionary<string, ComFacet>();

        public void Register(ComFacet facet, byte[] iid)
        {
            map[Vst3.Hex(iid)] = facet;
            // Also accept the plain big endian layout so the host keeps working with
            // plug-ins that were not compiled with COM_COMPATIBLE.
            map[Vst3.Hex(Vst3.GuidBe(Long1(iid), Long2(iid), Long3(iid), Long4(iid)))] = facet;
        }

        public ComFacet Lookup(byte[] iid)
        {
            ComFacet f;
            return map.TryGetValue(Vst3.Hex(iid), out f) ? f : null;
        }

        private static uint Long1(byte[] g) { return (uint)(g[0] | (g[1] << 8) | (g[2] << 16) | (g[3] << 24)); }
        private static uint Long2(byte[] g) { return (uint)(((g[6] | (g[7] << 8)) << 16) | (g[4] | (g[5] << 8))); }
        private static uint Long3(byte[] g) { return (uint)((g[8] << 24) | (g[9] << 16) | (g[10] << 8) | g[11]); }
        private static uint Long4(byte[] g) { return (uint)((g[12] << 24) | (g[13] << 16) | (g[14] << 8) | g[15]); }
    }

    /// <summary>
    /// Base class for a COM style object exposed to the plug-in: one native vtable whose
    /// entries are managed thunks, plus a GCHandle so thunks can find their instance.
    /// Every thunk is exception safe - a managed exception must never unwind into native code.
    /// </summary>
    internal abstract class ComFacet
    {
        public static Action<string> DebugLog;
        private static void D(string s) { if (DebugLog != null) { try { DebugLog(s); } catch { } } }

        public static Action<string> Trace;

        protected static void T(string s) { if (Trace != null) Trace(s); }

        protected IntPtr block;
        protected IntPtr vtbl;
        protected ComGroup group;
        private GCHandle selfHandle;
        private readonly List<Delegate> keepAlive = new List<Delegate>();

        protected void Build(ComGroup g, int slotCount)
        {
            group = g;
            vtbl = Marshal.AllocHGlobal(IntPtr.Size * slotCount);
            for (int i = 0; i < slotCount; i++) Marshal.WriteIntPtr(vtbl, i * IntPtr.Size, IntPtr.Zero);
            block = Marshal.AllocHGlobal(IntPtr.Size * 2);
            Marshal.WriteIntPtr(block, 0, vtbl);
            selfHandle = GCHandle.Alloc(this);
            Marshal.WriteIntPtr(block, IntPtr.Size, GCHandle.ToIntPtr(selfHandle));
            Set(0, new Fn_Query(QueryThunk));
            Set(1, new Fn_AddRef(AddRefThunk));
            Set(2, new Fn_Release(ReleaseThunk));
        }

        protected void Set(int slot, Delegate d)
        {
            keepAlive.Add(d);
            Marshal.WriteIntPtr(vtbl, slot * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(d));
        }

        public IntPtr Ptr { get { return block; } }

        private static ComFacet FromSelf(IntPtr self)
        {
            D("FromSelf self=0x" + self.ToInt64().ToString("X"));
            IntPtr h = Marshal.ReadIntPtr(self, IntPtr.Size);
            return (ComFacet)GCHandle.FromIntPtr(h).Target;
        }

        private int QueryThunk(IntPtr self, IntPtr iid, IntPtr obj)
        {
            D("QueryThunk enter self=0x" + self.ToInt64().ToString("X"));
            try { return FromSelf(self).QueryIid(iid, obj); }
            catch (Exception ex) { T("queryInterface threw: " + ex.Message); if (obj != IntPtr.Zero) Marshal.WriteIntPtr(obj, IntPtr.Zero); return Vst3.kNoInterface; }
        }

        // Host objects live for the whole process; refusing to free them keeps the plug-in
        // safe even if it mis-balances refcounts.
        private uint AddRefThunk(IntPtr self) { return 2; }
        private uint ReleaseThunk(IntPtr self) { return 1; }

        protected int QueryIid(IntPtr iidPtr, IntPtr objOut)
        {
            D("QueryIid enter");
            if (iidPtr == IntPtr.Zero || objOut == IntPtr.Zero) return Vst3.kNoInterface;
            byte[] b = new byte[16];
            Marshal.Copy(iidPtr, b, 0, 16);
            string key = Vst3.Hex(b);
            ComFacet f = group.Lookup(b);
            if (f != null)
            {
                T("queryInterface(" + key + ") -> supported");
                Marshal.WriteIntPtr(objOut, f.block);
                return Vst3.kResultOk;
            }
            T("queryInterface(" + key + ") -> no interface");
            Marshal.WriteIntPtr(objOut, IntPtr.Zero);
            return Vst3.kNoInterface;
        }
    }

    // -------------------------------------------------------------------------
    // IHostApplication + IPlugInterfaceSupport (the plug-in context)
    // -------------------------------------------------------------------------
    internal sealed class HostApplicationFacet : ComFacet
    {
        private readonly string hostName;

        public HostApplicationFacet(ComGroup group, string hostName)
        {
            this.hostName = hostName;
            Build(group, 5);
            group.Register(this, Iids.FUnknown);
            group.Register(this, Iids.IHostApplication);
            Set(3, new Fn_GetName(GetNameThunk));
            Set(4, new Fn_CreateInstance(CreateInstanceThunk));
        }

        private int GetNameThunk(IntPtr self, IntPtr name)
        {
            try
            {
                T("IHostApplication::getName");
                Vst3.WriteFixedString16(name, 128, hostName);
                return Vst3.kResultOk;
            }
            catch (Exception ex) { T("getName threw: " + ex.Message); return Vst3.kResultFalse; }
        }

        private int CreateInstanceThunk(IntPtr self, IntPtr cid, IntPtr iid, IntPtr obj)
        {
            try
            {
                T("IHostApplication::createInstance");
                if (obj != IntPtr.Zero) Marshal.WriteIntPtr(obj, IntPtr.Zero);
                return Vst3.kNotImplemented;
            }
            catch { return Vst3.kNotImplemented; }
        }
    }

    internal sealed class PlugInterfaceSupportFacet : ComFacet
    {
        public PlugInterfaceSupportFacet(ComGroup group)
        {
            Build(group, 4);
            group.Register(this, Iids.FUnknown);
            group.Register(this, Iids.IPlugInterfaceSupport);
            Set(3, new Fn_IsPlugInterfaceSupported(IsSupportedThunk));
        }

        private int IsSupportedThunk(IntPtr self, IntPtr iid) { return Vst3.kResultTrue; }
    }

    // -------------------------------------------------------------------------
    // IComponentHandler / IComponentHandler2 (parameter edits coming from the GUI)
    // -------------------------------------------------------------------------
    internal sealed class HandlerCallbacks
    {
        public Action<uint> BeginEdit;
        public Action<uint, double> PerformEdit;
        public Action<uint> EndEdit;
        public Action<int> RestartComponent;
        public Action<bool> SetDirty;
        public Action<string> RequestOpenEditor;
        public Action StartGroupEdit;
        public Action FinishGroupEdit;
    }

    internal sealed class ComponentHandlerFacet : ComFacet
    {
        private readonly HandlerCallbacks cb;

        public ComponentHandlerFacet(ComGroup group, HandlerCallbacks callbacks)
        {
            cb = callbacks;
            Build(group, 7);
            group.Register(this, Iids.FUnknown);
            group.Register(this, Iids.IComponentHandler);
            Set(3, new Fn_BeginEdit(BeginEditThunk));
            Set(4, new Fn_PerformEdit(PerformEditThunk));
            Set(5, new Fn_EndEdit(EndEditThunk));
            Set(6, new Fn_RestartComponent(RestartThunk));
        }

        private int BeginEditThunk(IntPtr self, uint id)
        {
            try { if (cb.BeginEdit != null) cb.BeginEdit(id); } catch (Exception ex) { T("beginEdit: " + ex.Message); }
            return Vst3.kResultOk;
        }

        private int PerformEditThunk(IntPtr self, uint id, double value)
        {
            try { if (cb.PerformEdit != null) cb.PerformEdit(id, value); } catch (Exception ex) { T("performEdit: " + ex.Message); }
            return Vst3.kResultOk;
        }

        private int EndEditThunk(IntPtr self, uint id)
        {
            try { if (cb.EndEdit != null) cb.EndEdit(id); } catch (Exception ex) { T("endEdit: " + ex.Message); }
            return Vst3.kResultOk;
        }

        private int RestartThunk(IntPtr self, int flags)
        {
            try { if (cb.RestartComponent != null) cb.RestartComponent(flags); } catch (Exception ex) { T("restartComponent: " + ex.Message); }
            return Vst3.kResultOk;
        }
    }

    internal sealed class ComponentHandler2Facet : ComFacet
    {
        private readonly HandlerCallbacks cb;

        public ComponentHandler2Facet(ComGroup group, HandlerCallbacks callbacks)
        {
            cb = callbacks;
            Build(group, 7);
            group.Register(this, Iids.FUnknown);
            group.Register(this, Iids.IComponentHandler2);
            Set(3, new Fn_SetDirty(SetDirtyThunk));
            Set(4, new Fn_RequestOpenEditor(RequestOpenThunk));
            Set(5, new Fn_Simple(StartGroupThunk));
            Set(6, new Fn_Simple(FinishGroupThunk));
        }

        private int SetDirtyThunk(IntPtr self, byte state) { if (cb.SetDirty != null) cb.SetDirty(state != 0); return Vst3.kResultOk; }
        private int RequestOpenThunk(IntPtr self, IntPtr name) { if (cb.RequestOpenEditor != null) cb.RequestOpenEditor(Vst3.ReadUtf8(name)); return Vst3.kResultOk; }
        private int StartGroupThunk(IntPtr self) { if (cb.StartGroupEdit != null) cb.StartGroupEdit(); return Vst3.kResultOk; }
        private int FinishGroupThunk(IntPtr self) { if (cb.FinishGroupEdit != null) cb.FinishGroupEdit(); return Vst3.kResultOk; }
    }

    // -------------------------------------------------------------------------
    // IPlugFrame - the plug-in asks the host to resize its view
    // -------------------------------------------------------------------------
    internal sealed class PlugFrameFacet : ComFacet
    {
        public Action<IntPtr, ViewRect> ResizeRequested;

        public PlugFrameFacet(ComGroup group)
        {
            Build(group, 4);
            group.Register(this, Iids.FUnknown);
            group.Register(this, Iids.IPlugFrame);
            Set(3, new Fn_ResizeView(ResizeThunk));
        }

        private int ResizeThunk(IntPtr self, IntPtr view, IntPtr rect)
        {
            try
            {
                if (ResizeRequested != null && rect != IntPtr.Zero)
                {
                    ViewRect r = (ViewRect)Marshal.PtrToStructure(rect, typeof(ViewRect));
                    T("IPlugFrame::resizeView " + r.Width + "x" + r.Height);
                    ResizeRequested(view, r);
                }
                return Vst3.kResultOk;
            }
            catch (Exception ex) { T("resizeView threw: " + ex.Message); return Vst3.kResultFalse; }
        }
    }

    // -------------------------------------------------------------------------
    // IParamValueQueue / IParameterChanges - parameter automation to the processor
    // -------------------------------------------------------------------------
    internal sealed class ParamQueueFacet : ComFacet
    {
        private const int MaxPoints = 64;
        public uint ParameterId;
        public readonly int[] SampleOffsets = new int[MaxPoints];
        public readonly double[] Values = new double[MaxPoints];
        public int PointCount;

        public ParamQueueFacet(ComGroup group)
        {
            Build(group, 7);
            group.Register(this, Iids.FUnknown);
            group.Register(this, Iids.IParamValueQueue);
            Set(3, new Fn_QueueGetId(GetIdThunk));
            Set(4, new Fn_QueueGetPointCount(GetPointCountThunk));
            Set(5, new Fn_QueueGetPoint(GetPointThunk));
            Set(6, new Fn_QueueAddPoint(AddPointThunk));
        }

        public void Reset(uint id) { ParameterId = id; PointCount = 0; }

        public void Add(int sampleOffset, double value)
        {
            if (PointCount >= MaxPoints) return;
            SampleOffsets[PointCount] = sampleOffset;
            Values[PointCount] = value;
            PointCount++;
        }

        private uint GetIdThunk(IntPtr self) { return ParameterId; }
        private int GetPointCountThunk(IntPtr self) { return PointCount; }

        private int GetPointThunk(IntPtr self, int index, IntPtr sampleOffset, IntPtr value)
        {
            if (index < 0 || index >= PointCount) return Vst3.kResultFalse;
            if (sampleOffset != IntPtr.Zero) Marshal.WriteInt32(sampleOffset, SampleOffsets[index]);
            if (value != IntPtr.Zero) Marshal.WriteInt64(value, BitConverter.DoubleToInt64Bits(Values[index]));
            return Vst3.kResultOk;
        }

        private int AddPointThunk(IntPtr self, int sampleOffset, double value, IntPtr index)
        {
            int idx = PointCount;
            Add(sampleOffset, value);
            if (index != IntPtr.Zero) Marshal.WriteInt32(index, idx);
            return Vst3.kResultOk;
        }
    }

    internal sealed class ParamChangesFacet : ComFacet
    {
        private const int MaxQueues = 16;
        public readonly ParamQueueFacet[] Queues = new ParamQueueFacet[MaxQueues];
        public int QueueCount;

        public ParamChangesFacet(ComGroup group)
        {
            for (int i = 0; i < MaxQueues; i++)
                Queues[i] = new ParamQueueFacet(new ComGroup());
            Build(group, 6);
            group.Register(this, Iids.FUnknown);
            group.Register(this, Iids.IParameterChanges);
            Set(3, new Fn_GetParameterCount(GetCountThunk));
            Set(4, new Fn_GetParameterData(GetDataThunk));
            Set(5, new Fn_AddParameterData(AddDataThunk));
        }

        public void Clear() { QueueCount = 0; }

        public ParamQueueFacet AddQueue(uint id)
        {
            if (QueueCount >= MaxQueues) return null;
            ParamQueueFacet q = Queues[QueueCount];
            q.Reset(id);
            QueueCount++;
            return q;
        }

        private int GetCountThunk(IntPtr self) { return QueueCount; }

        private int GetDataThunk(IntPtr self, int index, IntPtr queue)
        {
            if (queue == IntPtr.Zero) return Vst3.kResultFalse;
            if (index < 0 || index >= QueueCount) { Marshal.WriteIntPtr(queue, IntPtr.Zero); return Vst3.kResultFalse; }
            Marshal.WriteIntPtr(queue, Queues[index].Ptr);
            return Vst3.kResultOk;
        }

        private int AddDataThunk(IntPtr self, IntPtr id, IntPtr index)
        {
            uint pid = (uint)Marshal.ReadInt32(id);
            ParamQueueFacet q = AddQueue(pid);
            if (index != IntPtr.Zero) Marshal.WriteInt32(index, q == null ? -1 : QueueCount - 1);
            return Vst3.kResultOk;
        }
    }

    // -------------------------------------------------------------------------
    // IEventList - empty event list (this plug-in is an audio effect, no MIDI)
    // -------------------------------------------------------------------------
    internal sealed class EventListFacet : ComFacet
    {
        public EventListFacet(ComGroup group)
        {
            Build(group, 6);
            group.Register(this, Iids.FUnknown);
            group.Register(this, Iids.IEventList);
            Set(3, new Fn_GetEventCount(GetCountThunk));
            Set(4, new Fn_GetEvent(GetEventThunk));
            Set(5, new Fn_AddEvent(AddEventThunk));
        }

        private int GetCountThunk(IntPtr self) { return 0; }
        private int GetEventThunk(IntPtr self, int index, IntPtr ev) { return Vst3.kResultFalse; }
        private int AddEventThunk(IntPtr self, IntPtr ev) { return Vst3.kResultFalse; }
    }

    // -------------------------------------------------------------------------
    // IBStream over a managed byte buffer, used for preset / state transfer
    // -------------------------------------------------------------------------
    internal sealed class MemoryStreamFacet : ComFacet
    {
        private byte[] data;
        private int position;

        public MemoryStreamFacet(ComGroup group, byte[] initial)
        {
            data = initial ?? new byte[0];
            Build(group, 7);
            group.Register(this, Iids.FUnknown);
            group.Register(this, Iids.IBStream);
            Set(3, new Fn_StreamRead(ReadThunk));
            Set(4, new Fn_StreamWrite(WriteThunk));
            Set(5, new Fn_StreamSeek(SeekThunk));
            Set(6, new Fn_StreamTell(TellThunk));
        }

        public MemoryStreamFacet(byte[] initial) : this(new ComGroup(), initial) { }

        public byte[] Data { get { return data; } }
        public void Rewind() { position = 0; }

        private int ReadThunk(IntPtr self, IntPtr buffer, int numBytes, IntPtr numRead)
        {
            try
            {
                int avail = Math.Max(0, data.Length - position);
                int n = Math.Min(numBytes, avail);
                if (n > 0)
                {
                    Marshal.Copy(data, position, buffer, n);
                    position += n;
                }
                if (numRead != IntPtr.Zero) Marshal.WriteInt32(numRead, n);
                return Vst3.kResultOk;
            }
            catch (Exception ex) { T("stream read threw: " + ex.Message); return Vst3.kResultFalse; }
        }

        private int WriteThunk(IntPtr self, IntPtr buffer, int numBytes, IntPtr numWritten)
        {
            try
            {
                int needed = position + numBytes;
                if (needed > data.Length)
                {
                    byte[] grown = new byte[Math.Max(needed, data.Length * 2 + 64)];
                    Array.Copy(data, grown, data.Length);
                    data = grown;
                }
                Marshal.Copy(buffer, data, position, numBytes);
                position += numBytes;
                if (numWritten != IntPtr.Zero) Marshal.WriteInt32(numWritten, numBytes);
                return Vst3.kResultOk;
            }
            catch (Exception ex) { T("stream write threw: " + ex.Message); return Vst3.kResultFalse; }
        }

        private int SeekThunk(IntPtr self, long pos, int mode, IntPtr result)
        {
            long target;
            if (mode == 0) target = pos;
            else if (mode == 1) target = position + pos;
            else target = data.Length + pos;
            if (target < 0) target = 0;
            if (target > int.MaxValue) target = int.MaxValue;
            position = (int)target;
            if (result != IntPtr.Zero) Marshal.WriteInt64(result, position);
            return Vst3.kResultOk;
        }

        private int TellThunk(IntPtr self, IntPtr pos)
        {
            if (pos != IntPtr.Zero) Marshal.WriteInt64(pos, position);
            return Vst3.kResultOk;
        }
    }
}
