using System;
using System.Runtime.InteropServices;
using System.Text;

namespace SnapHost
{
    /// <summary>
    /// Reads the Windows endpoint volume / mute state for the capture and render endpoints.
    /// A muted or zero-level capture endpoint produces silence in WASAPI regardless of the
    /// signal arriving at the interface.
    /// </summary>
    internal static class CaptureVolumeProbe
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
            [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
                                       [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetState(out uint state);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int GetChannelCount(out uint count);
            [PreserveSig] int SetMasterVolumeLevel(float level, Guid context);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, Guid context);
            [PreserveSig] int GetMasterVolumeLevel(out float level);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, Guid context);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, Guid context);
            [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, Guid context);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
            [PreserveSig] int GetVolumeStepInfo(out uint step, out uint stepCount);
            [PreserveSig] int VolumeStepUp(Guid context);
            [PreserveSig] int VolumeStepDown(Guid context);
            [PreserveSig] int QueryHardwareSupport(out uint mask);
            [PreserveSig] int GetVolumeRange(out float min, out float max, out float inc);
        }

        private static readonly Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            string wanted = args.Length > 0 ? args[0] : null;
            Dump("capture", 1, wanted);
            Dump("render", 0, wanted);
            return 0;
        }

        private static void Dump(string label, int flow, string wantedId)
        {
            try
            {
                IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                IMMDevice dev;
                int hr;
                if (wantedId != null) hr = en.GetDevice(wantedId, out dev);
                else hr = en.GetDefaultAudioEndpoint(flow, flow == 1 ? 1 : 0, out dev);
                if (hr != 0 || dev == null) { Console.WriteLine(label + ": no endpoint (hr=0x" + hr.ToString("X8") + ")"); return; }

                string id;
                dev.GetId(out id);

                object raw;
                Guid iid = IID_IAudioEndpointVolume;
                hr = dev.Activate(ref iid, 23, IntPtr.Zero, out raw);
                if (hr != 0 || raw == null) { Console.WriteLine(label + ": Activate failed 0x" + hr.ToString("X8")); return; }

                IAudioEndpointVolume vol = (IAudioEndpointVolume)raw;
                uint channels;
                vol.GetChannelCount(out channels);
                float master;
                vol.GetMasterVolumeLevelScalar(out master);
                bool mute;
                vol.GetMute(out mute);
                float min, max, inc;
                vol.GetVolumeRange(out min, out max, out inc);
                uint hw;
                vol.QueryHardwareSupport(out hw);

                Console.WriteLine(label + ": " + id);
                Console.WriteLine("   channels=" + channels + "  master=" + (master * 100f).ToString("0.0") + "%" +
                                  "  muted=" + mute + "  rangeDb=" + min.ToString("0.0") + ".." + max.ToString("0.0"));
                for (uint c = 0; c < channels && c < 4; c++)
                {
                    float cv;
                    vol.GetChannelVolumeLevelScalar(c, out cv);
                    Console.WriteLine("   ch" + c + " = " + (cv * 100f).ToString("0.0") + "%");
                }
                if (mute || master < 0.01f)
                    Console.WriteLine("   >>> WARNING: this endpoint is muted / at zero level in Windows");
            }
            catch (Exception ex)
            {
                Console.WriteLine(label + ": threw " + ex.GetType().Name + " " + ex.Message);
            }
        }
    }
}
