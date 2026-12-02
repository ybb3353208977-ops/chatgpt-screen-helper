using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace ChatClip
{
    internal sealed class SendShortcut : IDisposable
    {
        private readonly IntPtr targetWindow;
        private readonly Action<bool> onSend;
        private readonly Func<bool> canCapture;
        private readonly ChatCompositionMonitor composition;
        private readonly Thread thread;
        private readonly HookCallback callback;
        private readonly ManualResetEventSlim started = new ManualResetEventSlim();
        private IntPtr hook;
        private uint threadId;
        private int modifiers;
        private bool interceptedReturn;
        private bool imeReturnHeld;
        private bool plainReturn;
        private volatile bool stopping;
        private int inputVersion;

        internal int InputVersion { get { return Volatile.Read(ref inputVersion); } }
        internal bool IsComposing { get { return composition.IsComposing; } }
        internal void ClearComposition() { composition.Clear(); }

        internal SendShortcut(IntPtr targetWindow, Action<bool> onSend, Func<bool> canCapture)
        {
            this.targetWindow = targetWindow;
            this.onSend = onSend;
            this.canCapture = canCapture;
            composition = new ChatCompositionMonitor(targetWindow);
            callback = ProcessKey;
            thread = new Thread(MessageLoop) { IsBackground = true, Name = "ChatGPT send shortcut" };
            thread.Start();
            if (started.Wait(2000) && hook != IntPtr.Zero) return;
            Dispose();
            throw new InvalidOperationException("Windows 未能连接聊天输入框的 Enter 键。");
        }

        private void MessageLoop()
        {
            threadId = GetCurrentThreadId();
            NativeMessage message;
            PeekMessage(out message, IntPtr.Zero, 0, 0, 0);
            for (uint key = 0xA0; key <= 0xA5; key++)
                if (GetAsyncKeyState((int)key) < 0) modifiers |= 1 << (int)(key - 0xA0);
            if (GetAsyncKeyState(0x5B) < 0) modifiers |= 0x40;
            if (GetAsyncKeyState(0x5C) < 0) modifiers |= 0x80;
            if (!stopping) hook = SetWindowsHookEx(13, callback, GetModuleHandle(null), 0);
            started.Set();
            if (hook == IntPtr.Zero) return;
            try { while (!stopping && GetMessage(out message, IntPtr.Zero, 0, 0) > 0) { } }
            finally { UnhookWindowsHookEx(hook); }
        }

        private IntPtr ProcessKey(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0 && !stopping)
            {
                var key = (NativeKey)Marshal.PtrToStructure(data, typeof(NativeKey));
                bool down = (key.Flags & 0x80) == 0;
                if (down && key.Code != 0x0D)
                {
                    if (GetForegroundWindow() == targetWindow)
                    {
                        Interlocked.Increment(ref inputVersion);
                        if (modifiers == 0 && IsComposing)
                        {
                            if (key.Code == 0x08) composition.Backspace();
                            else if (key.Code == 0x1B || (SelectsPinyinCandidate(key.Code) && ChatComposition.UsesSimplifiedChineseKeyboard(targetWindow)))
                                ClearComposition();
                        }
                    }
                    else ClearComposition();
                }
                int modifier = ModifierMask(key);
                if (modifier != 0)
                {
                    if (down) modifiers |= modifier;
                    else modifiers &= ~modifier;
                }
                else if (key.Code == 0x0D && key.Extra != ReplayMarker && HandleReturn(down, key.Flags))
                    return new IntPtr(1);
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        private bool HandleReturn(bool down, uint flags)
        {
            if (!down)
            {
                imeReturnHeld = false;
                if (!interceptedReturn) return false;
                interceptedReturn = false;
                if (GetForegroundWindow() == targetWindow && canCapture()) onSend(plainReturn);
                return true;
            }
            if (interceptedReturn || imeReturnHeld) return true;
            const int control = 0x0C;
            const int otherModifiers = 0xf3;
            if ((flags & 0x22) != 0 || (modifiers & otherModifiers) != 0
                || GetForegroundWindow() != targetWindow || !canCapture()) return false;

            plainReturn = (modifiers & control) == 0;
            if (plainReturn && (IsComposing || ChatComposition.HasNativeCompositionWindow(targetWindow)))
            {
                // Pass the original press to the IME and suppress repeats until the key is released.
                ClearComposition();
                imeReturnHeld = true;
                return false;
            }
            interceptedReturn = true;
            return true;
        }

        private static bool SelectsPinyinCandidate(uint key)
        {
            // Chromium can omit the final accessibility event. Microsoft's Pinyin commits with
            // Space or a candidate number.
            return key == 0x20 || (key >= 0x31 && key <= 0x39) || (key >= 0x61 && key <= 0x69);
        }

        private static int ModifierMask(NativeKey key)
        {
            if (key.Code >= 0xA0 && key.Code <= 0xA5) return 1 << (int)(key.Code - 0xA0);
            if (key.Code == 0x10) return key.Scan == 0x36 ? 2 : 1;
            if (key.Code == 0x11) return (key.Flags & 1) != 0 ? 8 : 4;
            if (key.Code == 0x12) return (key.Flags & 1) != 0 ? 32 : 16;
            if (key.Code == 0x5B) return 0x40;
            if (key.Code == 0x5C) return 0x80;
            return 0;
        }

        internal static readonly UIntPtr ReplayMarker = new UIntPtr(0x434C4B59u);

        public void Dispose()
        {
            stopping = true;
            composition.Dispose();
            if (thread.IsAlive) PostThreadMessage(threadId, 0x0012, IntPtr.Zero, IntPtr.Zero);
            if (thread.Join(500)) started.Dispose();
        }

        private delegate IntPtr HookCallback(int code, IntPtr message, IntPtr data);
        [StructLayout(LayoutKind.Sequential)] private struct NativeKey
        {
            internal uint Code, Scan, Flags, Time;
            internal UIntPtr Extra;
        }
        [StructLayout(LayoutKind.Sequential)] private struct NativeMessage
        {
            internal IntPtr Window;
            internal uint Message;
            internal UIntPtr Wparam;
            internal IntPtr Lparam;
            internal uint Time;
            internal int X, Y;
            internal uint Private;
        }

        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SetWindowsHookEx(int id, HookCallback callback, IntPtr module, uint thread);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PeekMessage(out NativeMessage message, IntPtr window, uint min, uint max, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetMessage(out NativeMessage message, IntPtr window, uint min, uint max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostThreadMessage(uint thread, uint message, IntPtr wparam, IntPtr lparam);
    }
}
