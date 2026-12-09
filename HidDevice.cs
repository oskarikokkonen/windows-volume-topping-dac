using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Dx1Volume
{
    internal sealed class HidDevice : IDisposable
    {
        internal const int ReportLength = 17;
        private readonly SafeFileHandle handle;
        private readonly ManualResetEvent ioReady = new ManualResetEvent(false);

        private HidDevice(SafeFileHandle handle)
        {
            this.handle = handle;
        }

        internal static string FindDx1Path(Guid container)
        {
            if (container == Guid.Empty)
                return null;

            foreach (string path in PresentHidPaths())
            {
                if (path.IndexOf("hid#vid_152a&pid_8750&", StringComparison.OrdinalIgnoreCase) < 0 || !InContainer(path, container))
                    continue;

                using (SafeFileHandle file = OpenControl(path))
                {
                    if (file != null)
                        return path;
                }
            }
            return null;
        }

        internal static HidDevice OpenDx1(string path)
        {
            SafeFileHandle file = OpenControl(path);
            return file != null ? new HidDevice(file) : null;
        }

        private static SafeFileHandle OpenControl(string path)
        {
            const uint readWrite = 0xC0000000;
            const uint shareReadWrite = 3;
            const uint openExisting = 3;
            const uint overlapped = 0x40000000;

            if (path == null)
                return null;
            SafeFileHandle file = CreateFile(path, readWrite, shareReadWrite, IntPtr.Zero,
                openExisting, overlapped, IntPtr.Zero);
            try
            {
                if (!file.IsInvalid && IsDx1ControlInterface(file))
                    return file;
            }
            catch
            {
                file.Dispose();
                throw;
            }
            file.Dispose();
            return null;
        }

        private static bool InContainer(string path, Guid container)
        {
            const uint guidProperty = 0x0D;
            var key = PropertyKey.ContainerId;
            Guid value;
            uint type;
            uint size = 16;
            return CM_Get_Device_Interface_Property(path, ref key, out type, out value, ref size, 0) == 0
                && type == guidProperty && size == 16 && value == container;
        }

        private static string[] PresentHidPaths()
        {
            const int bufferTooSmall = 0x1A;
            Guid hidClass;
            HidD_GetHidGuid(out hidClass);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                int length;
                if (CM_Get_Device_Interface_List_Size(out length, ref hidClass, null, 0) != 0)
                    break;

                var paths = new char[length];
                int result = CM_Get_Device_Interface_List(ref hidClass, null, paths, length, 0);
                if (result == 0)
                    return new string(paths).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
                if (result != bufferTooSmall)
                    break;
            }
            throw new IOException("Windows could not enumerate HID devices.");
        }

        private static bool IsDx1ControlInterface(SafeFileHandle file)
        {
            IntPtr preparsed;
            if (!HidD_GetPreparsedData(file, out preparsed))
                return false;

            try
            {
                HidCaps caps;
                const int hidpSuccess = 0x110000;
                if (HidP_GetCaps(preparsed, out caps) != hidpSuccess || caps.InputLength != ReportLength
                    || caps.OutputLength != ReportLength || caps.UsagePage != 1 || caps.Usage != 0)
                    return false;
            }
            finally
            {
                HidD_FreePreparsedData(preparsed);
            }

            var name = new StringBuilder(128);
            if (!HidD_GetProductString(file, name, name.Capacity * sizeof(char)))
                return false;

            string product = name.ToString().Normalize(NormalizationForm.FormKC).ToUpperInvariant().Replace(" ", "");
            return product == "DX1II" || product == "TOPPINGDX1II";
        }

        internal void Write(byte[] report)
        {
            if (Transfer(report, true, 500) != report.Length)
                throw new IOException("Windows sent an incomplete HID report.");
        }

        internal int Read(byte[] report, int timeoutMs)
        {
            return Transfer(report, false, timeoutMs);
        }

        private unsafe int Transfer(byte[] buffer, bool write, int timeoutMs)
        {
            const int ioPending = 997;
            const int operationAborted = 995;
            ioReady.Reset();
            var request = new Overlapped { Event = ioReady.SafeWaitHandle.DangerousGetHandle() };

            // Windows can access the buffer and request until the I/O completes or is canceled.
            fixed (byte* bytes = buffer)
            {
                bool complete = write
                    ? WriteFile(handle, bytes, buffer.Length, IntPtr.Zero, &request)
                    : ReadFile(handle, bytes, buffer.Length, IntPtr.Zero, &request);
                bool timedOut = false;
                if (!complete)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != ioPending)
                        throw new Win32Exception(error);

                    timedOut = !ioReady.WaitOne(timeoutMs);
                    if (timedOut)
                        CancelIoEx(handle, &request);
                }

                int transferred;
                if (GetOverlappedResult(handle, &request, out transferred, timedOut))
                    return transferred;

                int completionError = Marshal.GetLastWin32Error();
                if (timedOut && completionError == operationAborted)
                    throw new TimeoutException("The DX1 II USB report timed out.");
                throw new Win32Exception(completionError);
            }
        }

        public void Dispose()
        {
            handle.Dispose();
            ioReady.Dispose();
        }

        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct HidCaps
        {
            internal ushort Usage;
            internal ushort UsagePage;
            internal ushort InputLength;
            internal ushort OutputLength;
            internal ushort FeatureLength;
            internal fixed ushort OtherFields[27];
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Overlapped
        {
            internal UIntPtr Internal;
            internal UIntPtr InternalHigh;
            internal uint Offset;
            internal uint OffsetHigh;
            internal IntPtr Event;
        }

        [DllImport("hid.dll")]
        private static extern void HidD_GetHidGuid(out Guid guid);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_Interface_List_Size(out int length, ref Guid guid, string device, int flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_Interface_List(ref Guid guid, string device, [Out] char[] paths, int length, int flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_Interface_Property(string path, ref PropertyKey key, out uint type,
            out Guid value, ref uint size, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetPreparsedData(SafeFileHandle file, out IntPtr data);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_FreePreparsedData(IntPtr data);

        [DllImport("hid.dll")]
        private static extern int HidP_GetCaps(IntPtr preparsed, out HidCaps caps);

        [DllImport("hid.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetProductString(SafeFileHandle file, StringBuilder name, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern unsafe bool ReadFile(SafeFileHandle file, byte* buffer, int length, IntPtr read, Overlapped* request);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern unsafe bool WriteFile(SafeFileHandle file, byte* buffer, int length, IntPtr written, Overlapped* request);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern unsafe bool CancelIoEx(SafeFileHandle file, Overlapped* request);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern unsafe bool GetOverlappedResult(SafeFileHandle file, Overlapped* request, out int transferred, bool wait);
    }
}
