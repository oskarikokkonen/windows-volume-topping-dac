using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("DX1 II Volume")]
[assembly: AssemblyProduct("DX1 II Volume")]
[assembly: AssemblyVersion("1.1.0.0")]

namespace Dx1Volume
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            using (var instance = new Mutex(false, @"Local\DX1IIVolume"))
            {
                try
                {
                    if (!instance.WaitOne(0))
                    {
                        MessageBox.Show("DX1 II Volume is running in the system tray by the clock.",
                            "DX1 II Volume", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                }
                catch (AbandonedMutexException)
                {
                    // This instance now owns the mutex.
                }

                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    using (var tray = new TrayApp())
                        Application.Run(tray);
                }
                finally
                {
                    instance.ReleaseMutex();
                }
            }
        }
    }

    internal enum VolumeKey
    {
        Mute = 0xAD,
        Down = 0xAE,
        Up = 0xAF
    }

    internal sealed class TrayApp : ApplicationContext
    {
        private const string AppName = "DX1 II Volume";
        private readonly Icon onIcon = LoadIcon("On.ico");
        private readonly Icon offIcon = LoadIcon("Off.ico");
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly ToolStripMenuItem toggle = new ToolStripMenuItem("Enabled");
        private readonly ToolStripMenuItem statusItem = new ToolStripMenuItem { Enabled = false };
        private readonly ContextMenuStrip menu = new ContextMenuStrip();
        private readonly WindowsFormsSynchronizationContext ui = new WindowsFormsSynchronizationContext();
        private readonly BlockingCollection<Request> requests = new BlockingCollection<Request>(32);
        private readonly PlaybackOutput playback;
        private readonly VolumeKeyHook keyboard;
        private volatile int generation;
        private bool enabled;

        internal TrayApp()
        {
            playback = new PlaybackOutput(WakeWorker);
            keyboard = new VolumeKeyHook(QueueKey);
            toggle.Click += delegate { SetEnabled(!enabled); };
            menu.Items.Add(toggle);
            menu.Items.Add(statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit", null, delegate { ExitThread(); }));
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                    SetEnabled(!enabled);
            };
            tray.Icon = offIcon;
            tray.Text = AppName;
            tray.Visible = true;

            var worker = new Thread(ProcessRequests) { IsBackground = true, Name = "DX1 II USB" };
            worker.Start();
            SetEnabled(true);
        }

        internal void SetEnabled(bool value)
        {
            if (value == enabled)
                return;

            generation++;
            if (value)
            {
                try
                {
                    keyboard.Start();
                }
                catch (Win32Exception)
                {
                    ShowStatus("Could not capture volume keys", true);
                    return;
                }
                enabled = true;
                ShowPlaybackStatus();
                return;
            }

            enabled = false;
            keyboard.Dispose();
            Request discarded;
            while (requests.TryTake(out discarded)) { }
            ShowStatus("Off", false);
        }

        private bool QueueKey(VolumeKey key)
        {
            PlaybackRoute target = playback.Current;
            if (!enabled || target == null)
                return false;

            requests.TryAdd(new Request { Generation = generation, Key = key, Target = target });
            return true;
        }

        private void WakeWorker()
        {
            // A full queue already keeps the worker awake. The empty request just signals a refresh.
            try { requests.TryAdd(default(Request)); }
            catch (InvalidOperationException) { } // A notification can race with shutdown.
        }

        private void ProcessRequests()
        {
            using (playback)
                RunWorker();
        }

        private void RunWorker()
        {
            Request? next = null;
            while (true)
            {
                if (requests.IsAddingCompleted)
                    return;
                if (playback.Refresh())
                    PostToTray(ShowPlaybackStatus);

                Request request;
                if (next.HasValue)
                {
                    request = next.Value;
                    next = null;
                }
                else if (!requests.TryTake(out request, PlaybackOutput.RefreshIntervalMs))
                {
                    continue;
                }

                if (request.Target == null || !IsCurrent(request))
                    continue;

                string status = null;
                try
                {
                    using (HidDevice device = HidDevice.OpenDx1(request.Target.HidPath))
                    {
                        if (device == null)
                            playback.Invalidate();
                        else if (IsCurrent(request))
                        {
                            OutputState output = Dx1Protocol.ReadOutput(device);
                            int steps = 1;
                            if (request.Key == VolumeKey.Up || request.Key == VolumeKey.Down)
                            {
                                // Apply adjacent wheel detents together if they arrived during the USB read.
                                Request pending;
                                while (steps < requests.BoundedCapacity && requests.TryTake(out pending))
                                {
                                    if (pending.Generation != request.Generation || pending.Key != request.Key
                                        || !ReferenceEquals(pending.Target, request.Target))
                                    {
                                        next = pending;
                                        break;
                                    }
                                    steps++;
                                }
                            }
                            VolumeChange change = output.ForKey(request.Key, steps);
                            // Query Windows again after the USB read and before submitting the write.
                            if (change.Index != 0 && IsCurrent(request) && playback.IsStillDefault(request.Target)
                                && IsCurrent(request))
                                Dx1Protocol.WriteOutput(device, change);
                            if (output.FixedVolume)
                                status = "DX1 II volume is fixed at 0 dB";
                        }
                    }
                }
                catch (TimeoutException) { status = "DX1 II did not respond"; }
                catch (InvalidDataException) { status = "DX1 II volume status unavailable"; }
                catch (IOException) { status = "Could not open DX1 II over USB"; }
                catch (Win32Exception) { status = "DX1 II USB connection lost"; }

                if (IsCurrent(request))
                {
                    PostToTray(delegate
                    {
                        if (enabled && IsCurrent(request))
                            ShowStatus(status ?? "On", status != null);
                    });
                }
            }
        }

        private bool IsCurrent(Request request)
        {
            return request.Generation == generation && ReferenceEquals(request.Target, playback.Current);
        }

        private void PostToTray(Action action)
        {
            if (!requests.IsAddingCompleted)
            {
                try { ui.Post(_ => action(), null); }
                catch (InvalidOperationException)
                {
                    if (!requests.IsAddingCompleted)
                        throw;
                }
            }
        }

        private void ShowPlaybackStatus()
        {
            if (enabled)
            {
                bool waiting = playback.Current == null;
                ShowStatus(waiting ? "Waiting for DX1 II as default" : "On", waiting);
            }
        }

        private void ShowStatus(string status, bool showInMenu)
        {
            toggle.Checked = enabled;
            statusItem.Text = status;
            statusItem.Visible = showInMenu;
            tray.Icon = enabled ? onIcon : offIcon;
            tray.Text = AppName + " - " + status;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SetEnabled(false);
                requests.CompleteAdding();
                tray.Visible = false;
                tray.Dispose();
                menu.Dispose();
                onIcon.Dispose();
                offIcon.Dispose();
                ui.Dispose();
            }
            base.Dispose(disposing);
        }

        private static Icon LoadIcon(string name)
        {
            using (Stream stream = typeof(TrayApp).Assembly.GetManifestResourceStream(name))
                return new Icon(stream);
        }

        private struct Request
        {
            internal int Generation;
            internal VolumeKey Key;
            internal PlaybackRoute Target;
        }
    }

    internal sealed class VolumeKeyHook : IDisposable
    {
        private readonly HookProc callback;
        private readonly Func<VolumeKey, bool> onKey;
        private IntPtr hook;
        private int consumedDown;
        private int forwardedDown;

        internal VolumeKeyHook(Func<VolumeKey, bool> onKey)
        {
            this.onKey = onKey;
            callback = HandleKey;
        }

        internal void Start()
        {
            const int lowLevelKeyboard = 13;
            hook = SetWindowsHookEx(lowLevelKeyboard, callback, GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            consumedDown = 0;
            forwardedDown = 0;
        }

        private IntPtr HandleKey(int code, IntPtr message, IntPtr data)
        {
            if (code == 0)
            {
                int key = Marshal.ReadInt32(data);
                if (key >= (int)VolumeKey.Mute && key <= (int)VolumeKey.Up)
                {
                    int kind = message.ToInt32();
                    int bit = 1 << (key - (int)VolumeKey.Mute);
                    if (kind == 0x100 || kind == 0x104) // WM_KEYDOWN and WM_SYSKEYDOWN
                    {
                        bool repeatedMute = key == (int)VolumeKey.Mute && (consumedDown & bit) != 0;
                        if (repeatedMute || onKey((VolumeKey)key))
                        {
                            consumedDown |= bit;
                            return new IntPtr(1);
                        }
                        forwardedDown |= bit;
                    }
                    else if (kind == 0x101 || kind == 0x105) // WM_KEYUP and WM_SYSKEYUP
                    {
                        // Windows needs the release if it received any keydown during this press.
                        bool consume = (consumedDown & bit) != 0 && (forwardedDown & bit) == 0;
                        consumedDown &= ~bit;
                        forwardedDown &= ~bit;
                        if (consume)
                            return new IntPtr(1);
                    }
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        public void Dispose()
        {
            if (hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(hook);
                hook = IntPtr.Zero;
            }
        }

        private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int type, HookProc callback, IntPtr module, uint threadId);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string name);
    }
}
