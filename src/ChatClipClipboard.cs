using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ChatClip
{
    internal sealed class ClipboardImage : IDisposable
    {
        private const uint BitmapFormat = 2;
        private const uint MoveableMemory = 2;
        private readonly IntPtr owner;
        private readonly List<ClipboardHandle> previous = new List<ClipboardHandle>();
        private bool active;

        internal ClipboardImage(IntPtr owner, Bitmap image)
        {
            this.owner = owner;
            uint png = RegisterClipboardFormat("PNG");
            uint exclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
            if (png == 0 || exclude == 0) throw ClipboardError();
            using (var exclusion = ClipboardHandle.FromBytes(exclude, new byte[4], 4))
            using (var encoded = EncodePng(image, png))
            using (var bitmap = new ClipboardHandle(BitmapFormat, image.GetHbitmap()))
            {
                if (!TryOpen(owner)) throw ClipboardError();
                try
                {
                    RememberClipboard();
                    if (!EmptyClipboard()) throw ClipboardError();
                    active = true;
                    try
                    {
                        exclusion.Publish();
                        encoded.Publish();
                        bitmap.Publish();
                    }
                    catch { RestoreOpenedClipboard(); throw; }
                }
                catch
                {
                    foreach (var entry in previous) entry.Dispose();
                    throw;
                }
                finally { CloseClipboard(); }
            }
        }

        private static ClipboardHandle EncodePng(Bitmap image, uint format)
        {
            using (var data = new MemoryStream())
            {
                try
                {
                    image.Save(data, ImageFormat.Png);
                    return ClipboardHandle.FromBytes(format, data.GetBuffer(), checked((int)data.Length));
                }
                finally
                {
                    byte[] bytes = data.GetBuffer();
                    Array.Clear(bytes, 0, bytes.Length);
                }
            }
        }

        private void RememberClipboard()
        {
            for (uint format = EnumClipboardFormats(0); format != 0; format = EnumClipboardFormats(format))
            {
                IntPtr current = GetClipboardData(format);
                if (current == IntPtr.Zero) continue;
                IntPtr duplicate = OleDuplicateData(current, (ushort)format, MoveableMemory);
                if (duplicate == IntPtr.Zero)
                    throw new InvalidOperationException("无法暂存当前剪贴板内容。复制一小段文字后再试。");
                previous.Add(new ClipboardHandle(format, duplicate));
            }
        }

        public void Dispose()
        {
            if (!active) return;
            try
            {
                if (GetClipboardOwner() != owner) return;
                if (!TryOpen(owner)) throw ClipboardError();
                try { if (GetClipboardOwner() == owner) RestoreOpenedClipboard(); }
                finally { CloseClipboard(); }
            }
            finally
            {
                active = false;
                foreach (var entry in previous) entry.Dispose();
            }
        }

        private void RestoreOpenedClipboard()
        {
            if (!EmptyClipboard()) throw ClipboardError();
            foreach (var entry in previous) entry.Publish();
            active = false;
        }

        private static bool TryOpen(IntPtr window)
        {
            for (int attempt = 0; attempt < 30; attempt++)
            {
                if (OpenClipboard(window)) return true;
                Thread.Sleep(15);
            }
            return false;
        }

        private static InvalidOperationException ClipboardError()
        {
            return new InvalidOperationException("Windows 剪贴板忙，请重试。");
        }

        private sealed class ClipboardHandle : IDisposable
        {
            private readonly uint format;
            private IntPtr value;

            internal ClipboardHandle(uint format, IntPtr value)
            {
                this.format = format;
                this.value = value;
            }

            internal static ClipboardHandle FromBytes(uint format, byte[] bytes, int count)
            {
                IntPtr block = GlobalAlloc(MoveableMemory, (UIntPtr)count);
                if (block == IntPtr.Zero) throw ClipboardError();
                IntPtr write = GlobalLock(block);
                if (write == IntPtr.Zero)
                {
                    GlobalFree(block);
                    throw ClipboardError();
                }
                try { Marshal.Copy(bytes, 0, write, count); }
                finally { GlobalUnlock(block); }
                return new ClipboardHandle(format, block);
            }

            internal void Publish()
            {
                if (value == IntPtr.Zero || SetClipboardData(format, value) == IntPtr.Zero) throw ClipboardError();
                value = IntPtr.Zero;
            }

            public void Dispose()
            {
                if (value == IntPtr.Zero) return;
                switch (format)
                {
                    case BitmapFormat:
                    case 9:
                    case 0x82:
                        DeleteObject(value);
                        break;
                    case 14:
                    case 0x8E:
                        DeleteEnhMetaFile(value);
                        break;
                    case 3:
                    case 0x83:
                        IntPtr memory = GlobalLock(value);
                        if (memory != IntPtr.Zero)
                        {
                            DeleteMetaFile(Marshal.ReadIntPtr(memory, IntPtr.Size == 8 ? 16 : 12));
                            GlobalUnlock(value);
                        }
                        GlobalFree(value);
                        break;
                    default:
                        GlobalFree(value);
                        break;
                }
                value = IntPtr.Zero;
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
        [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr window);
        [DllImport("user32.dll")] private static extern bool CloseClipboard();
        [DllImport("user32.dll")] private static extern bool EmptyClipboard();
        [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
        [DllImport("user32.dll")] private static extern uint EnumClipboardFormats(uint format);
        [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
        [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr value);
        [DllImport("ole32.dll")] private static extern IntPtr OleDuplicateData(IntPtr value, ushort format, uint flags);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
        [DllImport("gdi32.dll")] private static extern bool DeleteMetaFile(IntPtr value);
        [DllImport("gdi32.dll")] private static extern bool DeleteEnhMetaFile(IntPtr value);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr value);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr value);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr value);
    }
}
