using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ChatClip
{
    internal sealed class ChatWindow : IDisposable
    {
        private readonly Placement original;
        private readonly bool originalTopmost;
        private Placement large;
        private Placement? compactPlacement;
        private Rectangle? capturePlacement;
        private const uint MoveWithoutActivating = 0x0014 | 0x0200;

        internal IntPtr Handle { get; private set; }
        internal bool Compact { get; private set; }
        internal bool Exists { get { return IsWindow(Handle); } }
        internal bool Visible { get { return Exists && IsWindowVisible(Handle) && !IsIconic(Handle); } }
        internal bool IsForeground { get { return GetForegroundWindow() == Handle; } }

        internal Rectangle Bounds
        {
            get
            {
                NativeRect area;
                return GetWindowRect(Handle, out area) ? area.ToRectangle() : Rectangle.Empty;
            }
        }

        internal ChatWindow(IntPtr handle)
        {
            Handle = handle;
            original = ReadPlacement();
            large = original;
            if (large.Command == 2) large.Command = (large.Flags & 2) != 0 ? 3u : 1u;
            originalTopmost = (GetLong(handle, -20).ToInt64() & 8) != 0;
        }

        internal void ToggleSize()
        {
            if (Compact)
            {
                compactPlacement = ReadPlacement();
                var smallBounds = compactPlacement.Value.Normal.ToRectangle();
                var largeBounds = large.Normal.ToRectangle();
                if (large.Command != 3 && largeBounds.Width <= smallBounds.Width + 80 && largeBounds.Height <= smallBounds.Height + 80)
                {
                    large.Command = 3;
                    large.Flags = 0;
                }
                ApplyPlacement(large);
                Compact = false;
                return;
            }

            large = ReadPlacement();
            if (compactPlacement.HasValue && compactPlacement.Value.Command == 1)
            {
                ApplyPlacement(compactPlacement.Value);
            }
            else
            {
                var screen = Screen.FromHandle(Handle);
                var area = screen.WorkingArea;
                double dpi = Math.Max(96.0, GetDpiForWindow(Handle));
                int margin = (int)Math.Round(17 * dpi / 96);
                int strip = (int)Math.Round(48 * dpi / 96);
                int width = Math.Min(area.Width - margin * 2, (int)Math.Round(500 * dpi / 96));
                int height = Math.Min(area.Height - margin * 2 - strip, (int)Math.Round(640 * dpi / 96));
                var target = new Rectangle(area.Right - margin - width, area.Top + margin + strip, width, height);
                var normal = large;
                normal.Flags = 0;
                normal.Command = 1;
                var work = target;
                work.Offset(screen.Bounds.Left - area.Left, screen.Bounds.Top - area.Top);
                normal.Normal = new NativeRect(work);
                ApplyPlacement(normal);
                if (!SetWindowPos(Handle, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height, 0x14))
                    throw new InvalidOperationException("无法缩小 ChatGPT 窗口。");
            }
            Compact = true;
        }

        internal void SetTopmost(bool enabled)
        {
            if (Exists) SetWindowPos(Handle, new IntPtr(enabled ? -1 : -2), 0, 0, 0, 0, 0x13);
        }

        internal void Activate()
        {
            if (!Exists) return;
            if (IsIconic(Handle)) ShowWindowAsync(Handle, 9);
            else if (!IsWindowVisible(Handle)) ShowWindowAsync(Handle, 5);
            SetForegroundWindow(Handle);
        }

        internal void MoveOutOfCapture()
        {
            if (!Visible || !IsForeground)
                throw new InvalidOperationException("ChatGPT 已失去焦点，消息未发送。");

            var frame = Bounds;
            if (frame.IsEmpty) throw new InvalidOperationException("无法读取 ChatGPT 窗口的位置。");
            capturePlacement = frame;

            // Keep the native window active so Windows does not have to grant focus again after capture.
            const int shadowMargin = 32;
            var desktop = SystemInformation.VirtualScreen;
            var positions = new[] {
                new Point(desktop.Left - frame.Width - shadowMargin, frame.Top),
                new Point(desktop.Right + shadowMargin, frame.Top),
                new Point(frame.Left, desktop.Top - frame.Height - shadowMargin),
                new Point(frame.Left, desktop.Bottom + shadowMargin)
            };
            var target = positions[0];
            foreach (var position in positions)
                if (Math.Abs(position.X - frame.X) + Math.Abs(position.Y - frame.Y) <
                    Math.Abs(target.X - frame.X) + Math.Abs(target.Y - frame.Y)) target = position;

            if (!SetWindowPos(Handle, IntPtr.Zero, target.X, target.Y, 0, 0, MoveWithoutActivating | 0x0001))
                throw new InvalidOperationException("无法移开助手窗口，截图未发送。");
        }

        internal void VerifyCaptureArea(Rectangle area)
        {
            if (!Visible || !IsForeground)
                throw new InvalidOperationException("截图时 ChatGPT 已失去焦点，消息未发送。");
            if (Bounds.IntersectsWith(area))
                throw new InvalidOperationException("无法排除助手窗口，截图未发送。");
        }

        internal void RestoreAfterCapture()
        {
            if (!capturePlacement.HasValue) return;
            var frame = capturePlacement.Value;
            if (Exists && !SetWindowPos(Handle, IntPtr.Zero, frame.X, frame.Y, frame.Width, frame.Height, MoveWithoutActivating))
                throw new InvalidOperationException("无法恢复 ChatGPT 窗口，消息未发送。");
            capturePlacement = null;
        }

        internal void Own(IntPtr tool)
        {
            if (IntPtr.Size == 8) SetWindowLongPtr(tool, -8, Handle);
            else SetWindowLong(tool, -8, Handle.ToInt32());
        }

        public void Dispose()
        {
            if (!Exists) return;
            if (Visible)
            {
                var restore = original;
                SetWindowPlacement(Handle, ref restore);
            }
            SetTopmost(originalTopmost);
        }

        private Placement ReadPlacement()
        {
            var placement = new Placement { Length = (uint)Marshal.SizeOf(typeof(Placement)) };
            if (!GetWindowPlacement(Handle, ref placement)) throw new InvalidOperationException("无法读取 ChatGPT 窗口的位置。");
            return placement;
        }

        private void ApplyPlacement(Placement placement)
        {
            if (!SetWindowPlacement(Handle, ref placement)) throw new InvalidOperationException("无法切换 ChatGPT 窗口大小。");
        }

        private static IntPtr GetLong(IntPtr window, int field)
        {
            return IntPtr.Size == 8 ? GetWindowLongPtr(window, field) : new IntPtr(GetWindowLong(window, field));
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Placement
        {
            internal uint Length, Flags, Command;
            internal Point Minimum, Maximum;
            internal NativeRect Normal;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            internal int Left, Top, Right, Bottom;
            internal NativeRect(Rectangle rect) { Left = rect.Left; Top = rect.Top; Right = rect.Right; Bottom = rect.Bottom; }
            internal Rectangle ToRectangle() { return Rectangle.FromLTRB(Left, Top, Right, Bottom); }
        }

        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
        [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr window, ref Placement placement);
        [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr window, ref Placement placement);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr z, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int field);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int field);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int field, IntPtr value);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr window, int field, int value);
    }
}
