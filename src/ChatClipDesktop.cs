using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace ChatClip
{
    internal static partial class ChatDesktop
    {
        private const string PackageFamily = "OpenAI.Codex_2p2nqsd0c76g0";
        private const int Alt = 0x12;
        private const int Control = 0x11;

        internal static async Task<IntPtr> OpenAsync(Action<string> status, CancellationToken token, bool bindVisibleWindow = false)
        {
            IntPtr target = GetForegroundWindow();
            if (IsChatWindow(target)) return target;
            target = FindMainWindow();
            if (target == IntPtr.Zero)
            {
                try { Process.Start(new ProcessStartInfo("shell:AppsFolder\\" + PackageFamily + "!App") { UseShellExecute = true }); }
                catch (Win32Exception) { throw new InvalidOperationException("请先打开已登录的 ChatGPT 桌面端。"); }
                target = await WaitAsync(FindMainWindow, window => window != IntPtr.Zero, 7000, token);
                if (target == IntPtr.Zero) throw new InvalidOperationException("未找到 ChatGPT 桌面端，请先打开它。");
            }

            if (IsIconic(target)) ShowWindowAsync(target, 9);
            SetForegroundWindow(target);
            await Task.Delay(140, token);
            IntPtr foreground = GetForegroundWindow();
            if (IsChatWindow(foreground)) return foreground;

            // A shortcut received while another app has focus can be subject to Windows' activation rules.
            uint otherProcess;
            uint otherThread = GetWindowThreadProcessId(foreground, out otherProcess);
            uint currentThread = GetCurrentThreadId();
            if (otherThread != 0 && otherThread != currentThread && AttachThreadInput(currentThread, otherThread, true))
            {
                try { SetForegroundWindow(target); }
                finally { AttachThreadInput(currentThread, otherThread, false); }
            }

            if (bindVisibleWindow && IsWindowVisible(target) && !IsIconic(target)) return target;
            if (!IsChatWindow(GetForegroundWindow())) status("请切到 ChatGPT 窗口");
            foreground = await WaitAsync(GetForegroundWindow, IsChatWindow, 5500, token);
            if (!IsChatWindow(foreground)) throw new InvalidOperationException("请打开 ChatGPT 桌面端后重试。");
            return foreground;
        }

        internal static async Task<Composer> GetRegularComposerAsync(IntPtr window, CancellationToken token)
        {
            var composer = await WaitForRegularComposerAsync(550, token);
            if (composer != null) return composer;

            SendChord(window, Alt, 0x31);
            composer = await WaitForRegularComposerAsync(1350, token);
            if (composer != null) return composer;

            // Chat mode is also available from the new-chat page when launched from Work or Codex.
            IntPtr foreground = GetForegroundWindow();
            SendChord(foreground, Control, 0x4E);
            composer = await WaitForRegularComposerAsync(1400, token);
            if (composer != null) return composer;

            SendChord(GetForegroundWindow(), Alt, 0x31);
            composer = await WaitForRegularComposerAsync(2600, token);
            if (composer == null) throw new InvalidOperationException("请在桌面端打开一个普通 ChatGPT 对话后重试。");
            return composer;
        }

        internal static async Task<Composer> GetSelectedComposerAsync(bool requireNew, CancellationToken token)
        {
            var composer = await WaitForRegularComposerAsync(950, token, requireNew);
            if (composer == null) throw new InvalidOperationException(requireNew ?
                "先打开空白新对话，再点放入所选对话。" : "先切到选好的普通对话，再点放入所选对话。");
            return composer;
        }

        internal static async Task ShowChatPickerAsync(CancellationToken token)
        {
            if (await WaitForRegularComposerAsync(350, token) != null) return;
            IntPtr foreground = GetForegroundWindow();
            if (IsChatWindow(foreground)) SendChord(foreground, Alt, 0x31);
        }

        internal static async Task<Composer> TryOpenNewComposerAsync(IntPtr window, CancellationToken token)
        {
            var composer = await WaitForRegularComposerAsync(350, token, true);
            if (composer != null) return composer;

            SendChord(window, Control, 0x4E);
            composer = await WaitForRegularComposerAsync(1250, token, true);
            if (composer != null) return composer;

            IntPtr foreground = GetForegroundWindow();
            if (!IsChatWindow(foreground)) return null;
            SendChord(foreground, Alt, 0x31);
            composer = await WaitForRegularComposerAsync(950, token, true);
            if (composer != null) return composer;

            foreground = GetForegroundWindow();
            if (!IsChatWindow(foreground)) return null;
            SendChord(foreground, Control, 0x10, 0x4F);
            return await WaitForRegularComposerAsync(1100, token, true);
        }

        private static Task<Composer> WaitForRegularComposerAsync(int milliseconds, CancellationToken token, bool requireNew = false)
        {
            return WaitForUiAsync(() =>
            {
                IntPtr window = GetForegroundWindow();
                return IsChatWindow(window) ? InspectRegularComposer(window, requireNew) : null;
            }, candidate => candidate != null, milliseconds, token);
        }

        internal static async Task<bool> PasteAsync(Composer composer, IntPtr clipboardOwner,
            Bitmap screenshot, CancellationToken token, int? expectedAttachments = null, Action<string> onAttached = null)
        {
            try
            {
                EnsureForeground(composer.Window);
                var existing = await WaitForUiAsync(() =>
                {
                    if (GetForegroundWindow() != composer.Window) return null;
                    if (!ComposerHasFocus(composer.Editor)) composer.Editor.SetFocus();
                    return ComposerHasFocus(composer.Editor) ? ReadAttachmentControls(composer.Window) : null;
                }, controls => controls != null, 900, token);
                if (existing == null)
                    throw new InvalidOperationException("ChatGPT 输入框未获得焦点，请重试。");
                if (expectedAttachments.HasValue && existing.Count != expectedAttachments.Value)
                    throw new InvalidOperationException("输入框附件已变化，截图未发送。");
                var previousIds = onAttached == null ? null : AttachmentIds(existing);
                using (var clipboard = new ClipboardImage(clipboardOwner, screenshot))
                {
                    screenshot.Dispose();
                    token.ThrowIfCancellationRequested();
                    if (!await WaitForUiAsync(() => GetForegroundWindow() == composer.Window &&
                        ComposerHasFocus(composer.Editor), ready => ready, 260, token, 45))
                        throw new InvalidOperationException("ChatGPT 对话已切换，请重新截屏。");
                    SendChord(composer.Window, Control, 0x56);
                    var current = await WaitForUiAsync(() => ReadAttachmentControls(composer.Window),
                        controls => controls != null && controls.Count == existing.Count + 1, 9000, token, 45);
                    if (current == null) return false;
                    // A renderer update can recreate the attachment controls. Their IDs are only
                    // used to recognize a leftover screenshot, never to confirm that paste succeeded.
                    if (onAttached != null)
                    {
                        var currentIds = AttachmentIds(current);
                        if (previousIds.Count == existing.Count && currentIds.Count == current.Count)
                        {
                            var added = FindAddedAttachment(previousIds, currentIds);
                            if (added != null) onAttached(added);
                        }
                    }
                    return true;
                }
            }
            finally { screenshot.Dispose(); }
        }

        internal static Bitmap Capture(Rectangle bounds)
        {
            DwmFlush();
            var image = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            try
            {
                using (var canvas = Graphics.FromImage(image))
                {
                    IntPtr source = GetDC(IntPtr.Zero);
                    if (source == IntPtr.Zero) throw new Win32Exception();
                    try
                    {
                        IntPtr destination = canvas.GetHdc();
                        try
                        {
                            if (!BitBlt(destination, 0, 0, bounds.Width, bounds.Height, source, bounds.X, bounds.Y, 0x40CC0020))
                                throw new Win32Exception();
                        }
                        finally { canvas.ReleaseHdc(destination); }
                    }
                    finally { ReleaseDC(IntPtr.Zero, source); }
                }
                return image;
            }
            catch { image.Dispose(); throw; }
        }

        private static Composer InspectRegularComposer(IntPtr window, bool requireNew)
        {
            if (GetForegroundWindow() != window) return null;
            var root = AutomationElement.FromHandle(window);
            if (LooksTemporary(root)) return null;
            var edits = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            foreach (AutomationElement edit in edits)
            {
                var current = edit.Current;
                if (current.IsOffscreen || !current.IsEnabled || !current.IsKeyboardFocusable) continue;
                string name = current.Name ?? "";
                if (current.AutomationId == "prompt-textarea" || ((current.ClassName ?? "").StartsWith("ProseMirror", StringComparison.Ordinal)
                    && (name == "询问 ChatGPT" || name == "给 ChatGPT 发消息" || name == "向 ChatGPT 提问"
                        || name == "Ask ChatGPT" || name == "Ask anything" || name == "Message ChatGPT")))
                    return !requireNew || IsBlankNewChat(root, edit, window) ? new Composer(window, edit) : null;
            }
            return null;
        }

        private static bool IsBlankNewChat(AutomationElement root, AutomationElement editor, IntPtr window)
        {
            // In the regular new-chat view the temporary-chat toggle is visible while it is off.
            string[] labels = { "临时聊天", "临时对话", "Temporary chat", "Temporary Chat" };
            var names = new Condition[labels.Length];
            for (int i = 0; i < labels.Length; i++) names[i] = new PropertyCondition(AutomationElement.NameProperty, labels[i]);
            var buttons = root.FindAll(TreeScope.Descendants, new AndCondition(new OrCondition(names),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)));
            foreach (AutomationElement button in buttons)
            {
                if (button.Current.IsOffscreen) continue;
                var placeholder = editor.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.NameProperty, editor.Current.Name),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)));
                return placeholder != null && !placeholder.Current.IsOffscreen && CountAttachments(window) == 0;
            }
            return false;
        }

        private static bool LooksTemporary(AutomationElement root)
        {
            string[] labels = { "Temporary chat", "Temporary Chat", "临时聊天", "临时对话",
                "退出临时聊天", "关闭临时聊天", "Exit temporary chat", "Close temporary chat", "Turn off temporary chat" };
            var condition = new Condition[labels.Length];
            for (int i = 0; i < labels.Length; i++) condition[i] = new PropertyCondition(AutomationElement.NameProperty, labels[i]);
            foreach (AutomationElement candidate in root.FindAll(TreeScope.Descendants, new OrCondition(condition)))
            {
                var current = candidate.Current;
                if (current.IsOffscreen || current.ControlType != ControlType.Button) continue;
                if (current.Name.StartsWith("退出") || current.Name.StartsWith("关闭")
                    || current.Name.StartsWith("Exit") || current.Name.StartsWith("Close") || current.Name.StartsWith("Turn off"))
                    return true;
                object pattern;
                if (candidate.TryGetCurrentPattern(TogglePattern.Pattern, out pattern)
                    && ((TogglePattern)pattern).Current.ToggleState == ToggleState.On) return true;
            }
            return false;
        }

        internal static int CountAttachments(IntPtr window)
        {
            return ReadAttachmentControls(window).Count;
        }

        internal static string FindAddedAttachment(HashSet<string> previous, HashSet<string> current)
        {
            if (current.Count != previous.Count + 1 || !previous.IsSubsetOf(current)) return null;
            foreach (var id in current)
                if (!previous.Contains(id)) return id;
            return null;
        }

        internal static HashSet<string> ReadAttachmentIds(IntPtr window)
        {
            return AttachmentIds(ReadAttachmentControls(window));
        }

        private static HashSet<string> AttachmentIds(List<AutomationElement> controls)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var control in controls)
            {
                try
                {
                    var id = control.GetRuntimeId();
                    if (id != null && id.Length > 0) ids.Add(string.Join(",", id));
                }
                catch (ElementNotAvailableException) { }
                catch (InvalidOperationException) { }
                catch (COMException) { }
            }
            return ids;
        }

        private static List<AutomationElement> ReadAttachmentControls(IntPtr window)
        {
            var controls = new List<AutomationElement>();
            if (GetForegroundWindow() != window) return controls;
            var root = AutomationElement.FromHandle(window);
            var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
            cache.Add(AutomationElement.ClassNameProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            cache.Add(AutomationElementIdentifiers.RuntimeIdProperty);
            using (cache.Activate())
            {
                var buttons = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                foreach (AutomationElement button in buttons)
                {
                    var current = button.Cached;
                    if ((current.ClassName ?? "").Contains("composer-attachment-surface") && !current.IsOffscreen)
                        controls.Add(button);
                }
            }
            return controls;
        }

        private static async Task<T> WaitAsync<T>(Func<T> check, Func<T, bool> found, int milliseconds, CancellationToken token)
        {
            var clock = Stopwatch.StartNew();
            do
            {
                token.ThrowIfCancellationRequested();
                T result = check();
                if (found(result)) return result;
                await Task.Delay(90, token);
            }
            while (clock.ElapsedMilliseconds < milliseconds);
            return default(T);
        }

        private static async Task<T> WaitForUiAsync<T>(Func<T> check, Func<T, bool> found,
            int milliseconds, CancellationToken token, int retryInterval = 110)
        {
            var clock = Stopwatch.StartNew();
            do
            {
                token.ThrowIfCancellationRequested();
                var probe = Task.Run(() =>
                {
                    try { return check(); }
                    catch (ElementNotAvailableException) { return default(T); }
                    catch (InvalidOperationException) { return default(T); }
                    catch (COMException) { return default(T); }
                }, token);
                int remaining = Math.Max(1, milliseconds - (int)clock.ElapsedMilliseconds);
                if (await Task.WhenAny(probe, Task.Delay(remaining, token)) != probe)
                {
                    token.ThrowIfCancellationRequested();
                    return default(T);
                }
                T result = await probe;
                if (found(result)) return result;
                await Task.Delay(retryInterval, token);
            }
            while (clock.ElapsedMilliseconds < milliseconds);
            return default(T);
        }

        private static void EnsureForeground(IntPtr target)
        {
            if (GetForegroundWindow() != target || !IsChatWindow(target))
                throw new InvalidOperationException("ChatGPT 窗口失去焦点，请重试。");
        }

        internal static void SendChord(IntPtr target, params ushort[] keys)
        {
            EnsureForeground(target);
            var inputs = new Input[keys.Length * 2];
            for (int i = 0; i < keys.Length; i++)
            {
                inputs[i] = KeyInput(keys[i], 0);
                inputs[inputs.Length - 1 - i] = KeyInput(keys[i], 2);
            }
            if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Input))) != inputs.Length)
                throw new InvalidOperationException("Windows 未能将快捷键交给 ChatGPT。");
        }

        private static Input KeyInput(ushort key, uint flags)
        {
            return new Input { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Key = key, Flags = flags } } };
        }

        private static IntPtr FindMainWindow()
        {
            foreach (var process in Process.GetProcessesByName("ChatGPT"))
            {
                using (process)
                {
                    try
                    {
                        IntPtr window = process.MainWindowHandle;
                        if (IsChatWindow(window)) return window;
                    }
                    catch (InvalidOperationException) { }
                }
            }
            return IntPtr.Zero;
        }

        private static bool IsChatWindow(IntPtr window)
        {
            if (window == IntPtr.Zero) return false;
            uint processId;
            if (GetWindowThreadProcessId(window, out processId) == 0) return false;
            IntPtr process = OpenProcess(0x1000, false, processId);
            if (process == IntPtr.Zero) return false;
            try
            {
                uint length = 127;
                var name = new StringBuilder((int)length);
                return GetPackageFamilyName(process, ref length, name) == 0
                    && name.ToString().Equals(PackageFamily, StringComparison.OrdinalIgnoreCase);
            }
            finally { CloseHandle(process); }
        }

        internal sealed class Composer
        {
            internal readonly IntPtr Window;
            internal readonly AutomationElement Editor;
            internal Composer(IntPtr window, AutomationElement editor) { Window = window; Editor = editor; }
        }

        [StructLayout(LayoutKind.Sequential)] private struct Input { internal uint Type; internal InputData Data; }
        [StructLayout(LayoutKind.Explicit)] private struct InputData
        {
            [FieldOffset(0)] internal KeyboardInput Keyboard;
            [FieldOffset(0)] internal MouseInput Mouse;
        }
        [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput
        {
            internal ushort Key, Scan;
            internal uint Flags, Time;
            internal UIntPtr Extra;
        }
        [StructLayout(LayoutKind.Sequential)] private struct MouseInput
        {
            internal int X, Y;
            internal uint Data, Flags, Time;
            internal UIntPtr Extra;
        }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint current, uint target, bool attach);
        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] input, int size);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetPackageFamilyName(IntPtr process, ref uint length, StringBuilder name);
        [DllImport("dwmapi.dll")] private static extern int DwmFlush();
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height,
            IntPtr source, int sourceX, int sourceY, int operation);
    }
}
