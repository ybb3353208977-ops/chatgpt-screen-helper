using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;

namespace ChatClip
{
    internal sealed class SendClick : IDisposable
    {
        internal static readonly UIntPtr ReplayMarker = new UIntPtr(0x434C4950u);
        private readonly Action<Point> onSend;
        private readonly Func<bool> canCapture;
        private readonly Thread thread;
        private readonly HookCallback callback;
        private readonly ManualResetEventSlim started = new ManualResetEventSlim();
        private IntPtr hook;
        private uint threadId;
        private volatile Target target;
        private Target pressed;

        internal SendClick(Action<Point> onSend, Func<bool> canCapture)
        {
            this.onSend = onSend;
            this.canCapture = canCapture;
            callback = ProcessClick;
            thread = new Thread(MessageLoop) { IsBackground = true, Name = "ChatGPT send click" };
            thread.Start();
            started.Wait();
            if (hook == IntPtr.Zero)
            {
                Dispose();
                throw new InvalidOperationException("Windows 未能连接发送按钮。");
            }
        }

        internal void Watch(IntPtr window, Rectangle sendBounds)
        {
            target = sendBounds.IsEmpty ? null : new Target(window, sendBounds);
        }

        private void MessageLoop()
        {
            threadId = GetCurrentThreadId();
            NativeMessage message;
            PeekMessage(out message, IntPtr.Zero, 0, 0, 0);
            hook = SetWindowsHookEx(14, callback, GetModuleHandle(null), 0);
            started.Set();
            if (hook == IntPtr.Zero) return;
            while (GetMessage(out message, IntPtr.Zero, 0, 0) > 0) { }
            UnhookWindowsHookEx(hook);
        }

        private IntPtr ProcessClick(int code, IntPtr message, IntPtr data)
        {
            int kind = message.ToInt32();
            if (code >= 0 && (kind == 0x0201 || kind == 0x0202))
            {
                var click = (NativeMouse)Marshal.PtrToStructure(data, typeof(NativeMouse));
                // Trackpad and accessibility clicks can also come through Windows as injected input.
                if (click.Extra != ReplayMarker && (click.Flags & 2) == 0
                    && RouteClick(kind == 0x0201, click.Position)) return new IntPtr(1);
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        private bool RouteClick(bool down, Point location)
        {
            if (down)
            {
                pressed = target;
                if (pressed != null && Hits(pressed, location) && canCapture()) return true;
                pressed = null;
                return false;
            }
            if (pressed == null) return false;
            var original = pressed;
            pressed = null;
            var current = target;
            if (current != null && original.Window == current.Window
                && (Hits(original, location) || Hits(current, location)) && canCapture()) onSend(location);
            return true;
        }

        private static bool Hits(Target candidate, Point location)
        {
            return candidate.Bounds.Contains(location) && GetAncestor(WindowFromPoint(location), 2) == candidate.Window;
        }

        public void Dispose()
        {
            target = null;
            if (thread.IsAlive)
            {
                PostThreadMessage(threadId, 0x0012, IntPtr.Zero, IntPtr.Zero);
                thread.Join(500);
            }
            started.Dispose();
        }

        private sealed class Target
        {
            internal readonly IntPtr Window;
            internal readonly Rectangle Bounds;
            internal Target(IntPtr window, Rectangle bounds) { Window = window; Bounds = bounds; }
        }

        private delegate IntPtr HookCallback(int code, IntPtr message, IntPtr data);
        [StructLayout(LayoutKind.Sequential)] private struct NativeMouse
        {
            internal Point Position;
            internal uint MouseData, Flags, Time;
            internal UIntPtr Extra;
        }
        [StructLayout(LayoutKind.Sequential)] private struct NativeMessage
        {
            internal IntPtr Window;
            internal uint Message;
            internal UIntPtr Wparam;
            internal IntPtr Lparam;
            internal uint Time;
            internal Point Position;
            internal uint Private;
        }

        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SetWindowsHookEx(int id, HookCallback callback, IntPtr module, uint thread);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PeekMessage(out NativeMessage msg, IntPtr window, uint min, uint max, uint flag);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetMessage(out NativeMessage msg, IntPtr window, uint min, uint max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr wparam, IntPtr lparam);
    }
}
