using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ChatClip
{
    internal static class BubbleVisual
    {
        internal const int Diameter = 42;

        internal static bool IsShown(IntPtr window)
        {
            return window != IntPtr.Zero && IsWindowVisible(window) && !IsIconic(window);
        }

        internal static bool SetCaptureVisibility(IntPtr window, bool visible)
        {
            const uint keepPositionAndFocus = 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0200;
            const uint show = 0x0040, hide = 0x0080;
            // Showing a topmost WinForms window can activate it, even with ShowWithoutActivation.
            return SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, keepPositionAndFocus | (visible ? show : hide))
                && IsWindowVisible(window) == visible;
        }

        internal static bool CanCapture(IntPtr bubble, IntPtr chat)
        {
            return IsShown(chat) && IsUncovered(bubble);
        }

        internal static void SetTopmost(IntPtr bubble, bool enabled)
        {
            const uint keepPositionAndFocus = 0x0001 | 0x0002 | 0x0010 | 0x0200;
            SetWindowPos(bubble, new IntPtr(enabled ? -1 : -2), 0, 0, 0, 0, keepPositionAndFocus);
        }

        internal static bool IsUncovered(IntPtr bubble)
        {
            if (!IsShown(bubble)) return false;
            uint cloaked;
            if (DwmGetWindowAttribute(bubble, 14, out cloaked, sizeof(uint)) != 0 || cloaked != 0) return false;
            WindowRect bounds;
            if (!GetWindowRect(bubble, out bounds) || bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top) return false;
            var center = new Point(bounds.Left + (bounds.Right - bounds.Left) / 2,
                bounds.Top + (bounds.Bottom - bounds.Top) / 2);
            return MonitorFromPoint(center, 0) != IntPtr.Zero && GetAncestor(WindowFromPoint(center), 2) == bubble;
        }

        internal static Bitmap Draw(int size, bool enabled, bool busy, bool error, bool hovered)
        {
            var image = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
            using (var graphics = Graphics.FromImage(image))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.ScaleTransform(size / (float)Diameter, size / (float)Diameter);
                var accent = error ? Color.FromArgb(254, 178, 151) :
                    busy ? Color.FromArgb(156, 200, 248) :
                    enabled ? Color.FromArgb(132, 231, 197) : Color.FromArgb(181, 195, 204);

                using (var shadow = new SolidBrush(Color.FromArgb(65, 5, 13, 18)))
                    graphics.FillEllipse(shadow, 1.5f, 2.5f, 39, 38.5f);
                using (var fill = new SolidBrush(hovered ? Color.FromArgb(34, 57, 59) : Color.FromArgb(22, 39, 44)))
                    graphics.FillEllipse(fill, 1.5f, 1.5f, 39, 39);
                using (var ring = new Pen(Color.FromArgb(145, accent), 1.1f))
                    graphics.DrawEllipse(ring, 2.2f, 2.2f, 37.6f, 37.6f);

                using (var glyph = new Pen(accent, 1.65f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                using (var corners = new GraphicsPath())
                {
                    corners.AddLines(new[] { new PointF(12.8f, 17.8f), new PointF(12.8f, 13.5f), new PointF(17.1f, 13.5f) });
                    corners.StartFigure();
                    corners.AddLines(new[] { new PointF(24.9f, 13.5f), new PointF(29.2f, 13.5f), new PointF(29.2f, 17.8f) });
                    corners.StartFigure();
                    corners.AddLines(new[] { new PointF(29.2f, 24.2f), new PointF(29.2f, 28.5f), new PointF(24.9f, 28.5f) });
                    corners.StartFigure();
                    corners.AddLines(new[] { new PointF(17.1f, 28.5f), new PointF(12.8f, 28.5f), new PointF(12.8f, 24.2f) });
                    graphics.DrawPath(glyph, corners);
                    graphics.DrawEllipse(glyph, 18, 18, 6, 6);
                }
            }
            return image;
        }

        internal static void Present(IntPtr window, Bitmap image)
        {
            var size = image.Size;
            var dc = CreateCompatibleDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return;
            IntPtr bitmap = IntPtr.Zero;
            IntPtr previous = IntPtr.Zero;
            try
            {
                var header = new BitmapHeader { HeaderSize = 40, Width = size.Width, Height = -size.Height, Planes = 1, BitCount = 32 };
                IntPtr buffer;
                bitmap = CreateDIBSection(dc, ref header, 0, out buffer, IntPtr.Zero, 0);
                if (bitmap == IntPtr.Zero || buffer == IntPtr.Zero) return;

                var data = image.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    int rowSize = size.Width * 4;
                    var row = new byte[rowSize];
                    for (int y = 0; y < size.Height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, rowSize);
                        Marshal.Copy(row, 0, IntPtr.Add(buffer, y * rowSize), rowSize);
                    }
                }
                finally { image.UnlockBits(data); }

                previous = SelectObject(dc, bitmap);
                var origin = Point.Empty;
                var blend = new Blend { Alpha = 255, Format = 1 };
                UpdateLayeredWindow(window, IntPtr.Zero, IntPtr.Zero, ref size, dc, ref origin, 0, ref blend, 2);
            }
            finally
            {
                if (previous != IntPtr.Zero) SelectObject(dc, previous);
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                DeleteDC(dc);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapHeader
        {
            internal uint HeaderSize;
            internal int Width, Height;
            internal ushort Planes, BitCount;
            internal uint Compression, ImageSize;
            internal int XPelsPerMeter, YPelsPerMeter;
            internal uint ColorsUsed, ColorsImportant;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct Blend { internal byte Operation, Flags, Alpha, Format; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowRect { internal int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter,
            int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out WindowRect bounds);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out uint value, uint size);
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr destination, IntPtr location,
            ref Size size, IntPtr source, ref Point origin, uint colorKey, ref Blend blend, uint flags);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapHeader header, uint usage,
            out IntPtr buffer, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr item);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    }
}
