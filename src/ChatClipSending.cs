using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace ChatClip
{
    internal static partial class ChatDesktop
    {
        private static readonly string[] SendLabels = { "发送", "发送消息", "发送问题", "发送提示", "发送提示词", "发送指令", "发送回复",
            "提交", "提交消息", "提交问题", "Send", "Send message", "Send prompt", "Send question", "Submit", "Submit message", "Submit prompt" };

        private static readonly string[] StandbyLabels = { "停止", "停止生成", "停止回答", "停止回复", "Stop", "Stop generating",
            "开始语音", "开始语音模式", "启动语音模式", "开启语音模式", "语音模式", "Start voice", "Start voice mode", "Voice mode" };
        private static readonly Regex HintFormatting = new Regex(@"[\s\p{Cf}]", RegexOptions.CultureInvariant);

        internal sealed class Draft
        {
            internal readonly IntPtr Window;
            internal readonly AutomationElement Editor;
            internal readonly string Text;
            internal readonly int Attachments;

            internal Draft(IntPtr window, AutomationElement editor, string text, int attachments)
            {
                Window = window;
                Editor = editor;
                Text = text;
                Attachments = attachments;
            }
        }

        internal sealed class SubmitButton
        {
            internal readonly AutomationElement Element;
            internal readonly Rectangle Bounds;
            internal readonly bool Enabled;

            internal SubmitButton(AutomationElement element, Rectangle bounds, bool enabled)
            {
                Element = element;
                Bounds = bounds;
                Enabled = enabled;
            }
        }

        internal static async Task<Rectangle> ReadSendBoundsAsync(IntPtr window, CancellationToken token)
        {
            var button = await WaitForUiAsync(() => FindSendButton(window), candidate => candidate != null, 350, token);
            return button == null ? Rectangle.Empty : button.Bounds;
        }

        internal static async Task<Rectangle> ReadComposerClickAreaAsync(IntPtr window, Rectangle frame, CancellationToken token)
        {
            var area = await WaitForUiAsync(() => FindComposerClickArea(window, frame), found => found.HasValue, 380, token);
            return area.GetValueOrDefault();
        }

        private static Rectangle? FindComposerClickArea(IntPtr window, Rectangle frame)
        {
            var submit = FindSendButton(window);
            if (submit != null) return Rectangle.Intersect(submit.Bounds, frame);

            var root = AutomationElement.FromHandle(window);
            var standby = FindLowestButton(root, StandbyLabels, false);
            return standby == null ? (Rectangle?)null : Rectangle.Intersect(standby.Bounds, frame);
        }

        internal enum ComposerClick { Unknown, Other, Send }

        internal static async Task<ComposerClick> ClassifyComposerClickAsync(IntPtr window, Point point, CancellationToken token)
        {
            var kind = await WaitForUiAsync(() => ClassifyComposerClick(window, point), found => found.HasValue, 450, token);
            return kind.GetValueOrDefault();
        }

        private static ComposerClick? ClassifyComposerClick(IntPtr window, Point point)
        {
            if (GetAncestor(WindowFromPoint(point), 2) != window) return null;
            var element = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
            var walker = TreeWalker.ControlViewWalker;
            for (int depth = 0; element != null && depth < 6; depth++, element = walker.GetParent(element))
            {
                var info = element.Current;
                if (info.ControlType != ControlType.Button || !info.BoundingRectangle.Contains(point.X, point.Y)) continue;
                if (IsSendAction(info) || IsComposerSendFallback(info)) return ComposerClick.Send;
                if (!string.IsNullOrEmpty(info.Name)) return ComposerClick.Other;
            }
            var send = FindSendButton(window, point);
            if (send != null) return ComposerClick.Send;
            return ComposerClick.Other;
        }

        internal static async Task ReplayComposerClickAsync(IntPtr window, Point point, CancellationToken token)
        {
            if (await ClassifyComposerClickAsync(window, point, token) != ComposerClick.Other) return;
            Point current;
            if (!GetCursorPos(out current) || current != point || GetAncestor(WindowFromPoint(point), 2) != window) return;
            SendMouseClick();
        }

        internal static async Task<bool> SetSidebarAsync(IntPtr window, bool collapse, CancellationToken token)
        {
            string wanted = collapse ? "隐藏侧边栏" : "显示侧边栏";
            string english = collapse ? "Hide sidebar" : "Show sidebar";
            var button = await WaitForUiAsync(() => FindNamedButton(window, wanted, english), element => element != null, 280, token);
            if (button == null) return false;
            try
            {
                bool triggered = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    if (GetForegroundWindow() != window) return false;
                    object invoke;
                    if (button.TryGetCurrentPattern(InvokePattern.Pattern, out invoke))
                    {
                        ((InvokePattern)invoke).Invoke();
                        return true;
                    }
                    if (button.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out invoke))
                    {
                        var pattern = (ExpandCollapsePattern)invoke;
                        if (collapse) pattern.Collapse();
                        else pattern.Expand();
                        return true;
                    }
                    return false;
                }, token);
                if (!triggered) return false;
            }
            catch (ElementNotAvailableException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (COMException) { return false; }
            return await WaitForUiAsync(() => FindNamedButton(window, collapse ? "显示侧边栏" : "隐藏侧边栏",
                collapse ? "Show sidebar" : "Hide sidebar") != null, found => found, 500, token);
        }

        private static AutomationElement FindNamedButton(IntPtr window, string label, string english)
        {
            var root = AutomationElement.FromHandle(window);
            var type = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
            var names = new OrCondition(new PropertyCondition(AutomationElement.NameProperty, label),
                new PropertyCondition(AutomationElement.NameProperty, english));
            foreach (AutomationElement candidate in root.FindAll(TreeScope.Descendants, new AndCondition(type, names)))
            {
                if (!candidate.Current.IsOffscreen) return candidate;
            }
            return null;
        }

        internal static async Task<Draft> ReadClickedDraftAsync(IntPtr window, Point click, CancellationToken token)
        {
            if (!IsChatWindow(window)) throw new InvalidOperationException("找不到 ChatGPT 窗口。");
            if (GetForegroundWindow() != window)
            {
                SetForegroundWindow(window);
                if (GetForegroundWindow() != window)
                {
                    uint process;
                    uint foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out process);
                    uint currentThread = GetCurrentThreadId();
                    if (foregroundThread != 0 && foregroundThread != currentThread &&
                        AttachThreadInput(currentThread, foregroundThread, true))
                    {
                        try { SetForegroundWindow(window); }
                        finally { AttachThreadInput(currentThread, foregroundThread, false); }
                    }
                }
            }
            var draft = await WaitForUiAsync(() => ReadClickedDraft(window, click), candidate => candidate != null, 950, token);
            if (draft == null) throw new InvalidOperationException("没有可发送的文字问题，请检查输入框后再点发送。");
            return draft;
        }

        internal static async Task<Draft> ReadActiveDraftAsync(IntPtr window, CancellationToken token, bool requireEditorFocus = false)
        {
            if (!IsChatWindow(window)) throw new InvalidOperationException("找不到当前 ChatGPT 窗口。");
            if (!requireEditorFocus && GetForegroundWindow() != window) SetForegroundWindow(window);
            if (!await WaitAsync(() => GetForegroundWindow() == window, active => active, 550, token))
                throw new InvalidOperationException("未能切回当前 ChatGPT 对话，消息未发送。");

            var draft = await WaitForUiAsync(() =>
            {
                if (GetForegroundWindow() != window) return null;
                var editor = requireEditorFocus ? FindFocusedEditor(window, AutomationElement.FocusedElement)
                    : FindEditor(AutomationElement.FromHandle(window), int.MaxValue);
                if (editor == null) return null;
                string question = ReadDraftText(editor);
                return string.IsNullOrWhiteSpace(question) ? null : new Draft(window, editor, question, CountAttachments(window));
            }, found => found != null, 1100, token);
            if (draft == null)
            {
                if (GetForegroundWindow() != window)
                    throw new InvalidOperationException("ChatGPT 窗口已失去焦点，消息未发送。");
                throw new InvalidOperationException("未读到可以发送的文字，已有草稿会保留。");
            }

            bool sendReady = await WaitForUiAsync(() =>
            {
                var submit = FindDraftSendButton(draft);
                return submit != null && submit.Enabled;
            }, enabled => enabled, 900, token);
            if (!sendReady) throw new InvalidOperationException("ChatGPT 还不能发送，请等当前操作完成。");
            return draft;
        }

        internal enum EnterAction { Unknown, OtherControl, Composition, Screen }

        internal static Task<EnterAction> ReadEnterActionAsync(IntPtr window, CancellationToken token, Func<bool> isComposing = null)
        {
            return WaitForUiAsync(() =>
            {
                if (GetForegroundWindow() != window) return EnterAction.Unknown;
                var focused = AutomationElement.FocusedElement;
                if (focused == null) return EnterAction.Unknown;
                var editor = FindFocusedEditor(window, focused);
                if (editor == null) return EnterAction.OtherControl;
                return (isComposing != null && isComposing()) || ChatComposition.IsActive(window)
                    ? EnterAction.Composition : EnterAction.Screen;
            }, action => action != EnterAction.Unknown, 650, token);
        }

        internal static bool ReplayEnter(IntPtr window)
        {
            EnsureForeground(window);
            if (ModifierPressed() || GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0) return false;
            var keys = new[] { KeyInput(0x0D, 0), KeyInput(0x0D, 2) };
            for (int i = 0; i < keys.Length; i++) keys[i].Data.Keyboard.Extra = SendShortcut.ReplayMarker;
            if (SendInput((uint)keys.Length, keys, Marshal.SizeOf(typeof(Input))) != keys.Length)
                throw new InvalidOperationException("Windows 未能将 Enter 交回聊天窗口。");
            return true;
        }

        private static Draft ReadClickedDraft(IntPtr window, Point click)
        {
            if (GetForegroundWindow() != window) return null;
            var send = FindSendButton(window, click);
            if (send == null || !send.Enabled || !send.Bounds.Contains(click)) return null;
            var root = AutomationElement.FromHandle(window);
            var visibleEditor = FindEditor(root, send.Bounds.Bottom + 10);
            if (visibleEditor == null) return null;
            string value = ReadDraftText(visibleEditor);
            return string.IsNullOrWhiteSpace(value) ? null : new Draft(window, visibleEditor, value, CountAttachments(window));
        }

        private static AutomationElement FindEditor(AutomationElement root, int maxTop)
        {
            var editors = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            AutomationElement visibleEditor = null;
            double lastTop = double.MinValue;
            foreach (AutomationElement edit in editors)
            {
                var info = edit.Current;
                if (!IsComposerEditor(info)) continue;
                if (info.BoundingRectangle.Top > maxTop || info.BoundingRectangle.Top <= lastTop) continue;
                lastTop = info.BoundingRectangle.Top;
                visibleEditor = edit;
            }
            return visibleEditor;
        }

        private static bool IsComposerEditor(AutomationElement.AutomationElementInformation info)
        {
            return !info.IsOffscreen && info.IsEnabled && info.IsKeyboardFocusable && info.ControlType == ControlType.Edit &&
                (info.AutomationId == "prompt-textarea" || (info.ClassName ?? "").StartsWith("ProseMirror", StringComparison.Ordinal));
        }

        private static AutomationElement FindFocusedEditor(IntPtr window, AutomationElement focused)
        {
            var root = AutomationElement.FromHandle(window);
            var walker = TreeWalker.RawViewWalker;
            AutomationElement editor = null;
            for (var node = focused; node != null; node = walker.GetParent(node))
            {
                if (editor == null && IsComposerEditor(node.Current)) editor = node;
                if (node == root && editor != null) return editor;
            }
            editor = FindEditor(root, int.MaxValue);
            return editor != null && ComposerHasFocus(editor) ? editor : null;
        }

        private static string ReadDraftText(AutomationElement editor)
        {
            object readable;
            string value = null;
            if (editor.TryGetCurrentPattern(ValuePattern.Pattern, out readable))
            {
                value = ((ValuePattern)readable).Current.Value;
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            if (editor.TryGetCurrentPattern(TextPattern.Pattern, out readable))
                return ((TextPattern)readable).DocumentRange.GetText(-1) ?? value;
            return value;
        }

        private static bool ComposerHasFocus(AutomationElement editor)
        {
            if (editor.Current.HasKeyboardFocus) return true;
            var walker = TreeWalker.RawViewWalker;
            for (var focused = AutomationElement.FocusedElement; focused != null; focused = walker.GetParent(focused))
            {
                if (focused == editor) return true;
            }
            return false;
        }

        private static SubmitButton FindSendButton(IntPtr window, Point? point = null)
        {
            var root = AutomationElement.FromHandle(window);
            return FindLowestButton(root, SendLabels, true, point);
        }

        private static SubmitButton FindDraftSendButton(Draft draft)
        {
            var composer = TreeWalker.RawViewWalker.GetParent(draft.Editor);
            var button = composer == null ? null : FindLowestButton(composer, SendLabels, true);
            return button ?? FindSendButton(draft.Window);
        }

        private static SubmitButton FindLowestButton(AutomationElement root, string[] labels, bool send, Point? point = null)
        {
            var form = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
            var names = new Condition[labels.Length + (send ? 1 : 0)];
            for (int i = 0; i < labels.Length; i++) names[i] = new PropertyCondition(AutomationElement.NameProperty, labels[i]);
            if (send) names[labels.Length] = new PropertyCondition(AutomationElement.AutomationIdProperty, "composer-submit-button");
            SubmitButton found = null;
            foreach (AutomationElement node in root.FindAll(TreeScope.Descendants, new AndCondition(form, new OrCondition(names))))
            {
                var info = node.Current;
                if (info.IsOffscreen || info.BoundingRectangle.IsEmpty) continue;
                if (send && !IsSendAction(info)) continue;
                var rect = info.BoundingRectangle;
                var bounds = Rectangle.FromLTRB((int)Math.Floor(rect.Left), (int)Math.Floor(rect.Top),
                    (int)Math.Ceiling(rect.Right), (int)Math.Ceiling(rect.Bottom));
                if (point.HasValue && !bounds.Contains(point.Value)) continue;
                if (found == null || bounds.Bottom > found.Bounds.Bottom) found = new SubmitButton(node, bounds, info.IsEnabled);
            }
            if (found == null && send)
            {
                foreach (AutomationElement node in root.FindAll(TreeScope.Descendants, form))
                {
                    var info = node.Current;
                    if (info.IsOffscreen || info.BoundingRectangle.IsEmpty || !IsComposerSendFallback(info)) continue;
                    var rect = info.BoundingRectangle;
                    var bounds = Rectangle.FromLTRB((int)Math.Floor(rect.Left), (int)Math.Floor(rect.Top),
                        (int)Math.Ceiling(rect.Right), (int)Math.Ceiling(rect.Bottom));
                    if (point.HasValue && !bounds.Contains(point.Value)) continue;
                    if (found == null || bounds.Bottom > found.Bounds.Bottom) found = new SubmitButton(node, bounds, info.IsEnabled);
                }
            }
            return found;
        }

        private static bool IsSendAction(AutomationElement.AutomationElementInformation info)
        {
            if (Array.IndexOf(SendLabels, info.Name) >= 0) return true;
            return info.AutomationId == "composer-submit-button" && HasSendLabel(info.Name);
        }

        private static bool IsComposerSendFallback(AutomationElement.AutomationElementInformation info)
        {
            var classes = info.ClassName ?? "";
            return classes.Contains("size-token-button-composer") && classes.Contains("bg-composer-primary") && HasSendLabel(info.Name);
        }

        private static bool HasSendLabel(string label)
        {
            if (string.IsNullOrEmpty(label)) return false;
            return Array.IndexOf(SendLabels, label) >= 0 || label.StartsWith("发送", StringComparison.Ordinal)
                || label.StartsWith("提交", StringComparison.Ordinal) || label.StartsWith("Send ", StringComparison.OrdinalIgnoreCase)
                || label.StartsWith("Submit ", StringComparison.OrdinalIgnoreCase);
        }

        internal static async Task AttachScreenshotAsync(Draft draft, IntPtr owner, Bitmap image, CancellationToken token,
            Action<string> onAttached = null)
        {
            if (!await WaitForUiAsync(() => SameDraft(draft), same => same, 800, token))
                throw new InvalidOperationException(GetForegroundWindow() != draft.Window
                    ? "ChatGPT 窗口已失去焦点，草稿已保留。" : "无法确认当前草稿，消息未发送。");
            if (!await PasteAsync(new Composer(draft.Window, draft.Editor), owner, image, token, draft.Attachments, onAttached))
                throw new InvalidOperationException("未能确认截图附件。请检查当前草稿，消息未发送。");
        }

        internal static async Task<SubmitButton> WaitForAttachmentReadyAsync(Draft draft, CancellationToken token)
        {
            var stable = new Stopwatch();
            bool observedFailure = false;
            var ready = await WaitForUiAsync(() =>
            {
                if (ModifierPressed() || !SameDraft(draft)) { stable.Reset(); return null; }
                var send = FindDraftSendButton(draft);
                if (send == null || CountAttachments(draft.Window) != draft.Attachments + 1)
                {
                    stable.Reset();
                    return null;
                }
                var status = ReadUploadState(draft.Window, send.Bounds);
                observedFailure |= status == UploadState.Failed;
                if (!send.Enabled || status != UploadState.Idle) { stable.Reset(); return null; }
                if (!stable.IsRunning) stable.Start();
                return stable.ElapsedMilliseconds >= 60 ? send : null;
            }, candidate => candidate != null || observedFailure, 26000, token, 45);
            if (ready == null)
                throw new InvalidOperationException(observedFailure ? "截图上传失败，消息未发送。" : "附件未就绪或对话已变化，消息未发送。");
            return ready;
        }

        internal static async Task<bool> SendWhenAttachmentReadyAsync(Draft draft, CancellationToken token, Func<bool> canSubmit)
        {
            var submit = await WaitForAttachmentReadyAsync(draft, token);
            return await ClickAndConfirmAsync(draft, submit, draft.Attachments + 1, token, canSubmit);
        }

        internal static Task<bool> SendTextAsync(Draft draft, CancellationToken token)
        {
            return SubmitDraftAsync(draft, 0, token);
        }

        private static async Task<bool> SubmitDraftAsync(Draft draft, int attachmentCount, CancellationToken token)
        {
            var submit = await WaitForUiAsync(() =>
            {
                if (ModifierPressed() || !SameDraft(draft)) return null;
                var button = FindDraftSendButton(draft);
                return button != null && button.Enabled && CountAttachments(draft.Window) == attachmentCount
                    && ReadUploadState(draft.Window, button.Bounds) == UploadState.Idle ? button : null;
            }, button => button != null, 2600, token);
            if (submit == null) throw new InvalidOperationException("对话或附件状态已变化，消息未发送。");
            return await ClickAndConfirmAsync(draft, submit, attachmentCount, token);
        }

        private static async Task<bool> ClickAndConfirmAsync(Draft draft, SubmitButton submit, int attachmentCount,
            CancellationToken token, Func<bool> canSubmit = null)
        {
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (!SameDraft(draft) || CountAttachments(draft.Window) != attachmentCount)
                    throw new InvalidOperationException("对话、草稿或附件已变化，消息未发送。");
                var current = submit.Element.Current;
                if (!current.IsEnabled || current.IsOffscreen || current.BoundingRectangle.IsEmpty ||
                    (!IsSendAction(current) && !IsComposerSendFallback(current)))
                    throw new InvalidOperationException("ChatGPT 发送按钮已变化，消息未发送。");
                var bounds = current.BoundingRectangle;
                var center = new Point((int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2));
                token.ThrowIfCancellationRequested();
                if (canSubmit != null && !canSubmit())
                    throw new InvalidOperationException("圆钮不可见，截图未发送。");
                ClickSubmitPoint(draft.Window, center);
            }, token);

            // The click is issued once. A slow native response must not post the same draft again.
            return await WaitForUiAsync(() => DraftClearedAfterSubmit(draft.Window, draft.Text), cleared => cleared, 4400, token);
        }

        internal static bool DraftClearedAfterSubmit(IntPtr window, string submittedText)
        {
            if (GetForegroundWindow() != window || CountAttachments(window) != 0) return false;
            var editor = FindEditor(AutomationElement.FromHandle(window), int.MaxValue);
            if (editor == null) return false;
            var value = ReadDraftText(editor);
            if (value == null || string.Equals(value, submittedText, StringComparison.Ordinal)) return false;
            if (string.IsNullOrWhiteSpace(value)) return true;

            // The desktop editor can expose its empty-state hint as its accessibility value.
            var hint = editor.Current.Name;
            if (string.IsNullOrWhiteSpace(hint) ||
                !string.Equals(HintFormatting.Replace(value, ""), HintFormatting.Replace(hint, ""), StringComparison.Ordinal))
                return false;

            var visibleHint = editor.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new PropertyCondition(AutomationElement.NameProperty, hint),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
            return visibleHint != null;
        }

        private static bool SameDraft(Draft draft)
        {
            return GetForegroundWindow() == draft.Window && !draft.Editor.Current.IsOffscreen
                && string.Equals(ReadDraftText(draft.Editor), draft.Text, StringComparison.Ordinal);
        }

        private enum UploadState { Idle, Loading, Failed }

        private static UploadState ReadUploadState(IntPtr window, Rectangle send)
        {
            var root = AutomationElement.FromHandle(window);
            var candidates = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ProgressBar),
                new PropertyCondition(AutomationElement.NameProperty, "上传中"),
                new PropertyCondition(AutomationElement.NameProperty, "正在上传"),
                new PropertyCondition(AutomationElement.NameProperty, "Uploading"),
                new PropertyCondition(AutomationElement.NameProperty, "上传失败"),
                new PropertyCondition(AutomationElement.NameProperty, "附件上传失败"),
                new PropertyCondition(AutomationElement.NameProperty, "Upload failed"));
            UploadState state = UploadState.Idle;
            foreach (AutomationElement element in root.FindAll(TreeScope.Descendants, candidates))
            {
                var info = element.Current;
                if (info.IsOffscreen || info.BoundingRectangle.Bottom < send.Top - 360 || info.BoundingRectangle.Top > send.Bottom + 65) continue;
                if (info.Name.Contains("失败") || info.Name.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0) return UploadState.Failed;
                state = UploadState.Loading;
            }
            return state;
        }

        internal static void ClickSubmitPoint(IntPtr window, Point center)
        {
            if (GetForegroundWindow() != window || GetAncestor(WindowFromPoint(center), 2) != window || ModifierPressed())
                throw new InvalidOperationException("ChatGPT 的发送按钮被遮挡，消息未发送。");
            int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
            int width = GetSystemMetrics(78), height = GetSystemMetrics(79);
            if (width < 1 || height < 1 || !new Rectangle(left, top, width, height).Contains(center))
                throw new InvalidOperationException("找不到发送按钮所在的屏幕，消息未发送。");

            Point original;
            GetCursorPos(out original);
            int x = (int)(((long)(center.X - left) * 65536 + 32768) / width);
            int y = (int)(((long)(center.Y - top) * 65536 + 32768) / height);
            var move = MouseEvent(0xC001);
            move.Data.Mouse.X = x;
            move.Data.Mouse.Y = y;
            try
            {
                var input = new[] { move, MouseEvent(2), MouseEvent(4) };
                if (SendInput(3, input, Marshal.SizeOf(typeof(Input))) != 3)
                    throw new InvalidOperationException("Windows 未能完成提交操作，请查看当前草稿。");
                Thread.Sleep(135);
            }
            finally
            {
                Point position;
                if (GetCursorPos(out position) && Math.Abs(position.X - center.X) <= 1 && Math.Abs(position.Y - center.Y) <= 1)
                    SetCursorPos(original.X, original.Y);
            }
        }

        private static bool ModifierPressed()
        {
            return GetAsyncKeyState(0x10) < 0 || GetAsyncKeyState(0x11) < 0 || GetAsyncKeyState(0x12) < 0;
        }

        private static void SendMouseClick()
        {
            var input = new[] { MouseEvent(2), MouseEvent(4) };
            if (SendInput((uint)input.Length, input, Marshal.SizeOf(typeof(Input))) != input.Length)
                throw new InvalidOperationException("Windows 未能完成这次点击。");
        }

        private static Input MouseEvent(uint flags)
        {
            return new Input { Type = 0, Data = new InputData { Mouse = new MouseInput { Flags = flags, Extra = SendClick.ReplayMarker } } };
        }

        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr widget, uint flags);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    }
}
