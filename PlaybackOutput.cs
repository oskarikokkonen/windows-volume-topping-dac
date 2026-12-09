using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Dx1Volume
{
    internal sealed class PlaybackRoute
    {
        internal readonly int Revision;
        internal readonly string EndpointId;
        internal readonly string HidPath;

        internal PlaybackRoute(int revision, string endpointId, string hidPath)
        {
            Revision = revision;
            EndpointId = endpointId;
            HidPath = hidPath;
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    internal sealed class PlaybackOutput : IEndpointNotifications, IDisposable
    {
        internal const int RefreshIntervalMs = 1000;
        private const int Render = 0;
        private const int ConsoleRole = 0;
        private const uint Active = 1;
        private static readonly Guid DeviceEnumeratorClass = new Guid("bcde0395-e52f-467c-8e3d-c4579291692e");
        private readonly Action wakeWorker;
        private readonly Stopwatch sinceRefresh = Stopwatch.StartNew();
        private IAudioDevices devices;
        private bool registered;
        private int revision;
        private int resolvedRevision = -1;
        private volatile PlaybackRoute route;

        internal PlaybackOutput(Action wakeWorker)
        {
            this.wakeWorker = wakeWorker;
        }

        // The keyboard hook only reads this snapshot. Core Audio and HID calls run on the worker.
        internal PlaybackRoute Current
        {
            get
            {
                PlaybackRoute snapshot = route;
                return snapshot != null && snapshot.Revision == Thread.VolatileRead(ref revision) ? snapshot : null;
            }
        }

        internal bool Refresh()
        {
            int requestedRevision = Thread.VolatileRead(ref revision);
            if (resolvedRevision == requestedRevision && sinceRefresh.ElapsedMilliseconds < RefreshIntervalMs)
                return false;

            resolvedRevision = requestedRevision;
            sinceRefresh.Restart();
            PlaybackRoute previous = route;
            route = ResolveRoute(requestedRevision, previous);
            return !ReferenceEquals(previous, route);
        }

        private PlaybackRoute ResolveRoute(int requestedRevision, PlaybackRoute previous)
        {
            IAudioDevice endpoint = null;
            try
            {
                endpoint = GetDefaultEndpoint();
                string id = GetActiveId(endpoint);
                if (id == null)
                    return null;
                if (previous != null && previous.Revision == requestedRevision && previous.EndpointId == id)
                    return previous;

                string path = HidDevice.FindDx1Path(GetContainerId(endpoint));
                return path != null ? new PlaybackRoute(requestedRevision, id, path) : null;
            }
            catch (COMException)
            {
                ReleaseEnumerator();
                return null;
            }
            catch (IOException)
            {
                return null;
            }
            finally
            {
                if (endpoint != null)
                    Marshal.ReleaseComObject(endpoint);
            }
        }

        internal bool IsStillDefault(PlaybackRoute expected)
        {
            if (!ReferenceEquals(Current, expected))
                return false;

            IAudioDevice endpoint = null;
            try
            {
                endpoint = GetDefaultEndpoint();
                if (GetActiveId(endpoint) == expected.EndpointId)
                    return ReferenceEquals(Current, expected);
            }
            catch (COMException)
            {
                ReleaseEnumerator();
            }
            finally
            {
                if (endpoint != null)
                    Marshal.ReleaseComObject(endpoint);
            }

            Invalidate();
            return false;
        }

        internal void Invalidate()
        {
            Interlocked.Increment(ref revision);
            wakeWorker();
        }

        private IAudioDevice GetDefaultEndpoint()
        {
            if (devices == null)
            {
                devices = (IAudioDevices)Activator.CreateInstance(Type.GetTypeFromCLSID(DeviceEnumeratorClass));
                registered = devices.RegisterEndpointNotificationCallback(this) == 0;
            }

            IAudioDevice endpoint;
            const int noDefaultEndpoint = unchecked((int)0x80070490);
            int result = devices.GetDefaultAudioEndpoint(Render, ConsoleRole, out endpoint);
            if (result == noDefaultEndpoint)
                return null;
            Marshal.ThrowExceptionForHR(result);
            return endpoint;
        }

        private static string GetActiveId(IAudioDevice endpoint)
        {
            if (endpoint == null)
                return null;

            uint state;
            endpoint.GetState(out state);
            if (state != Active)
                return null;

            string id;
            endpoint.GetId(out id);
            return id;
        }

        private static Guid GetContainerId(IAudioDevice endpoint)
        {
            IPropertyStore properties;
            endpoint.OpenPropertyStore(0, out properties); // STGM_READ
            try
            {
                var key = PropertyKey.ContainerId;
                PropertyValue value;
                properties.GetValue(ref key, out value);
                try
                {
                    const ushort clsidVariant = 72;
                    if (value.Type == clsidVariant && value.Pointer != IntPtr.Zero)
                        return (Guid)Marshal.PtrToStructure(value.Pointer, typeof(Guid));
                    return Guid.Empty;
                }
                finally
                {
                    PropVariantClear(ref value);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(properties);
            }
        }

        int IEndpointNotifications.OnDefaultDeviceChanged(int flow, int role, string deviceId)
        {
            if (flow == Render && role == ConsoleRole)
                Invalidate();
            return 0;
        }

        int IEndpointNotifications.OnDeviceStateChanged(string deviceId, uint newState)
        {
            if (newState != Active)
                InvalidateEndpoint(deviceId);
            return 0;
        }

        int IEndpointNotifications.OnDeviceRemoved(string deviceId)
        {
            InvalidateEndpoint(deviceId);
            return 0;
        }

        int IEndpointNotifications.OnDeviceAdded(string deviceId) { return 0; }
        int IEndpointNotifications.OnPropertyValueChanged(string deviceId, PropertyKey key) { return 0; }

        private void InvalidateEndpoint(string deviceId)
        {
            PlaybackRoute snapshot = Current;
            if (snapshot != null && snapshot.EndpointId == deviceId)
                Invalidate();
        }

        private void ReleaseEnumerator()
        {
            if (devices == null)
                return;
            if (registered)
                devices.UnregisterEndpointNotificationCallback(this);
            Marshal.ReleaseComObject(devices);
            registered = false;
            devices = null;
        }

        public void Dispose()
        {
            ReleaseEnumerator();
        }

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropertyValue value);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PropertyKey
    {
        internal static readonly PropertyKey ContainerId = new PropertyKey
        {
            Format = new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), Id = 2
        };

        internal Guid Format;
        internal uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyValue
    {
        internal ushort Type, Reserved1, Reserved2, Reserved3;
        internal IntPtr Pointer, Extra;
    }

    [ComImport, Guid("a95664d2-9614-4f35-a746-de8db63617e6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioDevices
    {
        void EnumAudioEndpoints(int flow, uint mask, out IntPtr collection);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IAudioDevice endpoint);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IAudioDevice endpoint);
        [PreserveSig] int RegisterEndpointNotificationCallback(IEndpointNotifications client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IEndpointNotifications client);
    }

    [ComImport, Guid("d666063f-1587-4e43-81f1-b948e807363f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioDevice
    {
        void Activate(ref Guid iid, uint clsContext, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        void OpenPropertyStore(int mode, out IPropertyStore store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out uint state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropertyValue value);
    }

    [ComImport, Guid("7991eec9-7e89-4d85-8390-6c703cec60c0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IEndpointNotifications
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, uint newState);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, PropertyKey key);
    }
}
