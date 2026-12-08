using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("截屏问 ChatGPT")]
[assembly: System.Reflection.AssemblyProduct("截屏问 ChatGPT")]
[assembly: System.Reflection.AssemblyDescription("ChatGPT 桌面端悬浮小窗及随问题发送的屏幕截图")]
[assembly: System.Reflection.AssemblyVersion("1.3.23.0")]

namespace ChatClip
{
    internal static class Program
    {
        internal const string WindowTitle = "截屏问 ChatGPT";
        internal static readonly uint OpenMessage = RegisterWindowMessage("ChatClip.OpenCurrentChat.1");

        [STAThread]
        private static void Main()
        {
            bool firstInstance;
            using (var instance = new Mutex(true, "Local\\ChatClip_Desktop_SingleInstance", out firstInstance))
            {
                if (!firstInstance)
                {
                    var window = FindWindow(null, WindowTitle);
                    uint process;
                    if (window != IntPtr.Zero && GetWindowThreadProcessId(window, out process) != 0)
                    {
                        AllowSetForegroundWindow(process);
                        PostMessage(window, OpenMessage, IntPtr.Zero, IntPtr.Zero);
                    }
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new Capsule());
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string title);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint process);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
    }

    internal sealed class Capsule : Form
    {
        private const string ConnectingSendButton = "识屏开启 · 正在连接发送箭头…";
        private readonly ToolStripMenuItem mode;
        private readonly ToolStripMenuItem pin;
        private readonly ToolStripMenuItem stayOnScreen;
        private readonly ToolStripMenuItem sizeButton;
        private readonly ToolStripMenuItem send;
        private readonly ContextMenuStrip menu = new ContextMenuStrip();
        private readonly ToolTip tips = new ToolTip { ShowAlways = true };
        private string statusMessage;
        private bool statusError;
        private bool hovered;
        private bool connecting;
        private Point? dragOrigin;
        private bool dragged;
        private readonly System.Windows.Forms.Timer tracking = new System.Windows.Forms.Timer { Interval = 130 };
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private ChatWindow chat;
        private CancellationTokenSource sending;
        private bool takingPicture;
        private bool closing;
        private bool changingSize;
        private bool sidebarCollapsed;
        private bool restoringSidebar;
        private bool positionedByUser;
        private Point? dragOffset;
        private IntPtr foregroundBeforeDrag;
        private IntPtr foregroundBeforeMenu;
        private SendShortcut sendShortcut;
        private bool routingEnter;
        private SendClick sendClick;
        private bool probingSendArea;
        private DateTime nextSendAreaProbe;
        private string attachedScreenshotId;
#if CHATCLIP_VERIFY
        internal Func<Rectangle, Bitmap> VerificationFrame;
        internal Func<ChatDesktop.Draft, bool, CancellationToken, Task<bool>> VerificationSubmit;
#endif

        internal Capsule()
        {
            Text = Program.WindowTitle;
            AccessibleName = Program.WindowTitle;
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Microsoft YaHei UI", 9F);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            Cursor = Cursors.Hand;
            ClientSize = new Size(BubbleVisual.Diameter, BubbleVisual.Diameter);

            mode = new ToolStripMenuItem("识屏") { CheckOnClick = true, Checked = true };
            mode.CheckedChanged += delegate { ChangeScreenMode(); };
            pin = new ToolStripMenuItem("置顶") { CheckOnClick = true, Checked = true };
            pin.CheckedChanged += delegate
            {
                if (chat != null) chat.SetTopmost(pin.Checked);
                if (IsHandleCreated) BubbleVisual.SetTopmost(Handle, pin.Checked);
            };
            sizeButton = new ToolStripMenuItem("大窗");
            stayOnScreen = new ToolStripMenuItem("常驻屏幕") { CheckOnClick = true, Checked = true };
            stayOnScreen.CheckedChanged += delegate { Track(); };
            sizeButton.Click += async delegate { await SwitchSizeAsync(); };
            send = new ToolStripMenuItem("识屏发送");
            send.Click += async delegate { menu.Close(); await SendQuestionAsync(false); };
            var exit = new ToolStripMenuItem("退出助手", null, delegate { Close(); });
            menu.Items.AddRange(new ToolStripItem[] { mode, pin, stayOnScreen, sizeButton, send, new ToolStripSeparator(), exit });
            menu.Closed += delegate
            {
                var previous = foregroundBeforeMenu;
                foregroundBeforeMenu = IntPtr.Zero;
                if (!closing && previous != IntPtr.Zero && IsHandleCreated && GetForegroundWindow() == Handle)
                    SetForegroundWindow(previous);
            };
            tracking.Tick += delegate { Track(); };
            UpdateControls();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x00080000;
                return parameters;
            }
        }

        protected override void OnLoad(EventArgs args)
        {
            ApplyDpi();
            var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(screen.Left + 16, screen.Top + 96);
            base.OnLoad(args);
        }

        protected override async void OnShown(EventArgs args)
        {
            base.OnShown(args);
            BubbleVisual.SetTopmost(Handle, pin.Checked);
            tracking.Start();
            await OpenCurrentChatAsync();
        }

        private async Task OpenCurrentChatAsync()
        {
            if (closing || connecting) return;
            if (chat != null && chat.Exists)
            {
                chat.Activate();
                return;
            }
            if (chat != null)
            {
                if (sending != null || changingSize) return;
                ForgetClosedChat();
            }

            connecting = true;
            SetStatus("正在连接 ChatGPT 桌面端…");
            try
            {
                IntPtr handle = await ChatDesktop.OpenAsync(message => SetStatus(message), lifetime.Token, true);
                lifetime.Token.ThrowIfCancellationRequested();
                chat = new ChatWindow(handle);
                chat.SetTopmost(pin.Checked);
                BubbleVisual.SetTopmost(Handle, pin.Checked);
                await SwitchSizeAsync();
                ChangeScreenMode();
            }
            catch (OperationCanceledException) { }
            catch (InvalidOperationException error) { SetStatus(error.Message, true); }
            catch (ExternalException) { SetStatus("连接 ChatGPT 窗口失败，请点击圆钮重试。", true); }
            finally
            {
                connecting = false;
                if (!IsDisposed) UpdateControls();
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (Program.OpenMessage != 0 && message.Msg == Program.OpenMessage)
            {
                if (IsHandleCreated && !closing) BeginInvoke((Action)(async delegate { await OpenCurrentChatAsync(); }));
                return;
            }
            if (message.Msg == 0x0021)
            {
                long mouseMessage = (message.LParam.ToInt64() >> 16) & 0xffff;
                if (mouseMessage == 0x0204)
                {
                    foregroundBeforeMenu = GetForegroundWindow();
                    message.Result = new IntPtr(1);
                    return;
                }
                bool leftPress = mouseMessage == 0x0201 || mouseMessage == 0x0203;
                if (leftPress && !SendingInProgress)
                {
                    foregroundBeforeDrag = GetForegroundWindow();
                    message.Result = new IntPtr(1);
                    return;
                }
                message.Result = new IntPtr(3);
                return;
            }
            bool changedDpi = message.Msg == 0x02E0;
            base.WndProc(ref message);
            if (changedDpi && IsHandleCreated) BeginInvoke((Action)ApplyDpi);
        }

        private bool SendingInProgress { get { return sending != null || routingEnter; } }

        protected override void OnMouseEnter(EventArgs args)
        {
            base.OnMouseEnter(args);
            hovered = true;
            RenderBubble();
        }

        protected override void OnMouseLeave(EventArgs args)
        {
            base.OnMouseLeave(args);
            hovered = false;
            RenderBubble();
        }

        protected override void OnMouseDown(MouseEventArgs args)
        {
            base.OnMouseDown(args);
            if (args.Button != MouseButtons.Left || SendingInProgress) return;
            var pointer = Cursor.Position;
            dragOrigin = pointer;
            dragOffset = new Point(pointer.X - Left, pointer.Y - Top);
            dragged = false;
            tips.Hide(this);
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs args)
        {
            base.OnMouseMove(args);
            if (!dragOffset.HasValue || !dragOrigin.HasValue) return;
            var pointer = Cursor.Position;
            var threshold = SystemInformation.DragSize;
            if (!dragged && Math.Abs(pointer.X - dragOrigin.Value.X) < Math.Max(3, threshold.Width / 2) &&
                Math.Abs(pointer.Y - dragOrigin.Value.Y) < Math.Max(3, threshold.Height / 2)) return;
            dragged = true;
            positionedByUser = true;
            Location = new Point(pointer.X - dragOffset.Value.X, pointer.Y - dragOffset.Value.Y);
        }

        protected override async void OnMouseUp(MouseEventArgs args)
        {
            base.OnMouseUp(args);
            if (args.Button == MouseButtons.Right)
            {
                tips.Hide(this);
                menu.Show(this, args.Location);
                return;
            }
            if (args.Button != MouseButtons.Left) return;
            bool open = dragOrigin.HasValue && !dragged && ClientRectangle.Contains(args.Location);
            if (open) foregroundBeforeDrag = IntPtr.Zero;
            Capture = false;
            if (open) await OpenCurrentChatAsync();
        }

        protected override void OnMouseCaptureChanged(EventArgs args)
        {
            base.OnMouseCaptureChanged(args);
            if (Capture) return;
            dragOffset = null;
            dragOrigin = null;
            var previous = foregroundBeforeDrag;
            foregroundBeforeDrag = IntPtr.Zero;
            if (previous != IntPtr.Zero && IsHandleCreated && GetForegroundWindow() == Handle) SetForegroundWindow(previous);
        }

        protected override AccessibleObject CreateAccessibilityInstance()
        {
            return new BubbleAccessibility(this);
        }

        private sealed class BubbleAccessibility : ControlAccessibleObject
        {
            private readonly Capsule bubble;
            internal BubbleAccessibility(Capsule bubble) : base(bubble) { this.bubble = bubble; }
            public override AccessibleRole Role { get { return AccessibleRole.PushButton; } }
            public override string Description { get { return bubble.statusMessage; } }
            public override string Help { get { return bubble.statusMessage; } }
            public override string DefaultAction { get { return "打开当前 ChatGPT 对话"; } }
            public override void DoDefaultAction()
            {
                if (bubble.IsHandleCreated)
                    bubble.BeginInvoke((Action)(async delegate { await bubble.OpenCurrentChatAsync(); }));
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs args)
        {
            closing = true;
            RemoveSendShortcut();
            RemoveSendClick();
            if (sending != null && args.CloseReason == CloseReason.UserClosing)
            {
                sending.Cancel();
                args.Cancel = true;
            }
            else if (sidebarCollapsed && chat != null && chat.Visible && args.CloseReason == CloseReason.UserClosing)
            {
                args.Cancel = true;
                if (!restoringSidebar)
                {
                    restoringSidebar = true;
                    BeginInvoke((Action)(async delegate
                    {
                        try { await ChatDesktop.SetSidebarAsync(chat.Handle, false, lifetime.Token); }
                        finally { sidebarCollapsed = false; Close(); }
                    }));
                }
            }
            base.OnFormClosing(args);
        }

        protected override void OnFormClosed(FormClosedEventArgs args)
        {
            closing = true;
            lifetime.Cancel();
            tracking.Dispose();
            RemoveSendShortcut();
            RemoveSendClick();
            if (chat != null) chat.Dispose();
            attachedScreenshotId = null;
            tips.Dispose();
            menu.Dispose();
            lifetime.Dispose();
            base.OnFormClosed(args);
        }

        private async Task SwitchSizeAsync()
        {
            if (chat == null || changingSize || sending != null) return;
            changingSize = true;
            UpdateControls();
            try
            {
                chat.ToggleSize();
                MoveAlongsideChat();
                if (chat.Compact) sidebarCollapsed |= await ChatDesktop.SetSidebarAsync(chat.Handle, true, lifetime.Token);
                else if (sidebarCollapsed && await ChatDesktop.SetSidebarAsync(chat.Handle, false, lifetime.Token)) sidebarCollapsed = false;
            }
            catch (OperationCanceledException) { }
            catch (InvalidOperationException error) { SetStatus(error.Message, true); }
            finally { changingSize = false; if (!IsDisposed) UpdateControls(); }
        }

        private void ChangeScreenMode()
        {
            if (chat == null || closing) return;
            send.Text = mode.Checked ? "识屏发送" : "发送";
            if (!mode.Checked)
            {
                RemoveSendShortcut();
                RemoveSendClick();
                SetStatus("识屏关闭 · 发送文字");
                return;
            }
            IntPtr bubbleWindow = Handle;
            IntPtr chatWindow = chat.Handle;
            Func<bool> canCapture = () => BubbleVisual.CanCapture(bubbleWindow, chatWindow);
            try
            {
                if (sendShortcut == null) sendShortcut = new SendShortcut(chatWindow, QueueKeyboardSend, canCapture);
            }
            catch (InvalidOperationException) { }
            try
            {
                if (sendClick == null) sendClick = new SendClick(QueueNativeSend, canCapture);
                nextSendAreaProbe = DateTime.MinValue;
                SetStatus(sendShortcut != null ? "识屏开启 · Enter 发送" : ConnectingSendButton);
                RefreshSendArea();
            }
            catch (InvalidOperationException)
            {
                SetStatus(sendShortcut != null ? "识屏开启 · Enter 发送" : "识屏开启 · 请点「识屏发送」", true);
            }
        }

        private void Track()
        {
            if (takingPicture || closing) return;
            if (!BubbleVisual.IsShown(Handle) || (!stayOnScreen.Checked && (chat == null || !chat.Visible)))
            {
                Close();
                return;
            }
            if (pin.Checked && !menu.Visible && !BubbleVisual.IsUncovered(Handle))
                BubbleVisual.SetTopmost(Handle, true);
            if (chat == null) return;
            if (!chat.Visible)
            {
                if (sending != null) sending.Cancel();
                if (sendShortcut != null) sendShortcut.ClearComposition();
                if (!chat.Exists && sending == null && !changingSize)
                {
                    ForgetClosedChat();
                    SetStatus("点击圆钮打开 ChatGPT");
                }
                sizeButton.Enabled = send.Enabled = false;
                return;
            }
            sizeButton.Enabled = send.Enabled = sending == null && !changingSize;
            if (!chat.IsForeground && sendShortcut != null) sendShortcut.ClearComposition();
            MoveAlongsideChat();
            if (sending != null && mode.Checked && !CanStartScreenCapture()) sending.Cancel();
            RefreshSendArea();
        }

        private void ForgetClosedChat()
        {
            RemoveSendShortcut();
            RemoveSendClick();
            chat = null;
            sidebarCollapsed = false;
            attachedScreenshotId = null;
        }

        private bool CanStartScreenCapture()
        {
            return !closing && !takingPicture && mode.Checked && chat != null && IsHandleCreated &&
                BubbleVisual.CanCapture(Handle, chat.Handle);
        }

        private async void RefreshSendArea()
        {
            var click = sendClick;
            var target = chat;
            if (click == null || target == null || closing || sending != null || changingSize ||
                probingSendArea || DateTime.UtcNow < nextSendAreaProbe) return;
            if (!CanStartScreenCapture())
            {
                click.Watch(target.Handle, Rectangle.Empty);
                return;
            }

            var frame = target.Bounds;
            nextSendAreaProbe = DateTime.UtcNow.AddMilliseconds(340);
            probingSendArea = true;
            try
            {
                var area = await ChatDesktop.ReadComposerClickAreaAsync(target.Handle, frame, lifetime.Token);
                if (sendClick == click && chat == target && target.Bounds == frame && CanStartScreenCapture())
                {
                    click.Watch(target.Handle, area);
                    if (!area.IsEmpty && statusMessage == ConnectingSendButton)
                        SetStatus("识屏开启 · 点聊天框的发送箭头");
                }
            }
            catch (OperationCanceledException) { }
            finally { probingSendArea = false; }
        }

        private void QueueNativeSend(Point point)
        {
            long startedAt = Stopwatch.GetTimestamp();
            try
            {
                BeginInvoke((Action)(async delegate
                {
                    if (sendClick == null || !CanStartScreenCapture()) return;
                    try
                    {
                        var target = chat.Handle;
                        var click = await ChatDesktop.ClassifyComposerClickAsync(target, point, lifetime.Token);
                        if (!CanStartScreenCapture())
                            throw new InvalidOperationException("圆钮不可见，截图未发送。");
                        if (click == ChatDesktop.ComposerClick.Send)
                            await SendQuestionAsync(false, point, startedAt);
                        else if (click == ChatDesktop.ComposerClick.Other)
                            await ChatDesktop.ReplayComposerClickAsync(target, point, lifetime.Token);
                    }
                    catch (OperationCanceledException) { }
                    catch (InvalidOperationException error) { SetStatus(error.Message, true); }
                }));
            }
            catch (InvalidOperationException) { }
        }

        private void QueueKeyboardSend(bool plainEnter)
        {
            long startedAt = Stopwatch.GetTimestamp();
            var source = sendShortcut;
            int inputVersion = source == null ? 0 : source.InputVersion;
            try
            {
                BeginInvoke((Action)(async delegate
                {
                    if (source == null || sendShortcut != source || !CanStartScreenCapture() || !chat.IsForeground || routingEnter)
                        return;
                    if (!plainEnter)
                    {
                        await SendQuestionAsync(true, startedAt: startedAt);
                        return;
                    }

                    routingEnter = true;
                    try
                    {
                        if (sending == null) SetStatus("正在检查 Enter 发送…");
                        var target = chat.Handle;
                        var action = await ChatDesktop.ReadEnterActionAsync(target, lifetime.Token, () => source.IsComposing);
                        if (sendShortcut != source || source.InputVersion != inputVersion || !CanStartScreenCapture() || !chat.IsForeground) return;
                        if (action == ChatDesktop.EnterAction.OtherControl)
                        {
                            ChatDesktop.ReplayEnter(target);
                            if (sending == null)
                                SetStatus("识屏开启 · 在聊天输入框按 Enter 发送");
                        }
                        else if (action == ChatDesktop.EnterAction.Screen && !source.IsComposing)
                            await SendQuestionAsync(true, startedAt: startedAt);
                        else if ((action == ChatDesktop.EnterAction.Composition || source.IsComposing) && sending == null)
                        {
                            var bubbleWindow = Handle;
                            bool handled = await Task.Run(() =>
                            {
                                if (source.InputVersion != inputVersion ||
                                    GetForegroundWindow() != target || (!source.IsComposing && !ChatComposition.IsActive(target)) ||
                                    source.InputVersion != inputVersion || !BubbleVisual.CanCapture(bubbleWindow, target)) return false;
                                if (!ChatDesktop.ReplayEnter(target)) return false;
                                source.ClearComposition();
                                return true;
                            }, lifetime.Token);
                            SetStatus(handled ? "Enter 已交给输入法 · 完成输入后按 Enter 发送"
                                : "输入状态已变化 · 完成输入后按 Enter 发送");
                        }
                        else if (sending == null)
                            SetStatus("暂时无法判断输入状态，草稿已保留。", true);
                    }
                    catch (OperationCanceledException) { }
                    catch (InvalidOperationException error) { SetStatus(error.Message, true); }
                    finally { routingEnter = false; RenderBubble(); }
                }));
            }
            catch (InvalidOperationException) { }
        }

        private void RemoveSendShortcut()
        {
            var shortcut = sendShortcut;
            sendShortcut = null;
            if (shortcut != null) shortcut.Dispose();
        }

        private void RemoveSendClick()
        {
            var click = sendClick;
            sendClick = null;
            if (click != null) click.Dispose();
        }

        private void MoveAlongsideChat()
        {
            if (chat == null || takingPicture || closing || !chat.Visible) return;
            if (!positionedByUser && !dragOffset.HasValue)
            {
                var frame = chat.Bounds;
                if (frame.IsEmpty) return;
                var workArea = Screen.FromHandle(chat.Handle).WorkingArea;
                int gap = Math.Max(6, (int)Math.Round(8 * GetDpiForWindow(chat.Handle) / 96.0));
                var position = FindToolbarPosition(frame, workArea, Size, gap);
                if (Location != position) Location = position;
            }
        }

        internal static Point FindToolbarPosition(Rectangle frame, Rectangle workArea, Size toolbar, int gap)
        {
            int maxLeft = Math.Max(workArea.Left, workArea.Right - toolbar.Width - gap);
            int maxTop = Math.Max(workArea.Top, workArea.Bottom - toolbar.Height - gap);
            int leftOfWindow = frame.Left - toolbar.Width - gap;
            if (leftOfWindow >= workArea.Left + gap)
                return new Point(Math.Min(leftOfWindow, maxLeft), Math.Min(Math.Max(workArea.Top + gap, frame.Top + gap), maxTop));

            int alignedLeft = Math.Min(Math.Max(workArea.Left, frame.Left) + gap, maxLeft);
            int aboveWindow = frame.Top - toolbar.Height - gap;
            if (aboveWindow >= workArea.Top + gap)
                return new Point(alignedLeft, Math.Min(aboveWindow, maxTop));

            int belowWindow = frame.Bottom + gap;
            if (belowWindow >= workArea.Top + gap && belowWindow <= maxTop)
                return new Point(alignedLeft, belowWindow);

            // A maximized window fills the work area. Keep the toolbar below its title bar and app header.
            int belowHeader = Math.Max(workArea.Top + gap, frame.Top + 10 * gap);
            return new Point(alignedLeft, Math.Min(belowHeader, maxTop));
        }

        private async Task SendQuestionAsync(bool fromKeyboard, Point? nativeClick = null, long startedAt = 0)
        {
            if (chat == null || sending != null || changingSize || closing) return;
            if (startedAt == 0) startedAt = Stopwatch.GetTimestamp();
            bool screenMode = mode.Checked;
            if (screenMode && !CanStartScreenCapture()) return;
            using (var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                sending = operation;
                UpdateControls();
                try
                {
                    SetStatus("正在确认要发送的问题…");
                    if (fromKeyboard) await WaitForShortcutReleaseAsync(operation.Token);
                    var draft = nativeClick.HasValue
                        ? await ChatDesktop.ReadClickedDraftAsync(chat.Handle, nativeClick.Value, operation.Token)
                        : await ChatDesktop.ReadActiveDraftAsync(chat.Handle, operation.Token, fromKeyboard);
                    var previousScreenshot = attachedScreenshotId;
                    if (previousScreenshot != null && draft.Attachments > 0 &&
                        await Task.Run(() => ChatDesktop.ReadAttachmentIds(draft.Window).Contains(previousScreenshot), operation.Token))
                        throw new InvalidOperationException("请移除上次的截图后重试，文字仍在输入框中。");
                    attachedScreenshotId = null;

                    if (!screenMode)
                    {
                        if (draft.Attachments != 0) throw new InvalidOperationException("识屏关闭时，悬浮条仅发送纯文字。请先移除输入框里的附件。");
                        bool sent = await SubmitAsync(draft, false, operation.Token);
                        SetStatus(sent ? "已向 ChatGPT 提交文字" : "ChatGPT 尚未确认提交，请查看当前对话。", !sent);
                        return;
                    }

                    SetStatus("正在截取屏幕…");
                    using (var image = await CaptureWithoutAssistantAsync(Screen.FromHandle(chat.Handle).Bounds, operation.Token))
                    {
                        operation.Token.ThrowIfCancellationRequested();
                        if (!CanStartScreenCapture())
                            throw new InvalidOperationException("圆钮不可见，截图未发送。");
                        SetStatus("正在添加截图…");
                        await ChatDesktop.AttachScreenshotAsync(draft, Handle, image, operation.Token,
                            id => attachedScreenshotId = id);
                    }
                    SetStatus("等待截图上传…");
                    if (!CanStartScreenCapture())
                        throw new InvalidOperationException("圆钮不可见，截图未发送。");
                    bool confirmed = await SubmitAsync(draft, true, operation.Token);
                    if (confirmed) attachedScreenshotId = null;
                    double seconds = (Stopwatch.GetTimestamp() - startedAt) / (double)Stopwatch.Frequency;
                    SetStatus(confirmed ? string.Format("已向 ChatGPT 提交文字和截图 · {0:0.0} 秒", seconds)
                        : "ChatGPT 尚未确认提交，请查看当前对话。", !confirmed);
                }
                catch (OperationCanceledException) { }
                catch (InvalidOperationException error) { SetStatus(error.Message, true); }
                catch (Win32Exception) { SetStatus("截图或提交失败，请检查 ChatGPT，工具不会自动重发。", true); }
                catch (ExternalException) { SetStatus("截图或上传失败，请检查 ChatGPT 输入框。", true); }
                catch (Exception) { SetStatus("识屏发送未完成，请检查 ChatGPT 输入框。", true); }
                finally
                {
                    sending = null;
                    if (closing) Close();
                    else UpdateControls();
                }
            }
        }

        private static async Task WaitForShortcutReleaseAsync(CancellationToken token)
        {
            for (int i = 0; i < 125; i++)
            {
                if ((GetAsyncKeyState(0x11) & 0x8000) == 0 && (GetAsyncKeyState(0x0D) & 0x8000) == 0) return;
                await Task.Delay(20, token);
            }
            throw new InvalidOperationException("请松开快捷键后重新发送，当前草稿已保留。");
        }

        private Task<bool> SubmitAsync(ChatDesktop.Draft draft, bool withScreen, CancellationToken token)
        {
#if CHATCLIP_VERIFY
            if (VerificationSubmit != null) return VerificationSubmit(draft, withScreen, token);
#endif
            if (!withScreen) return ChatDesktop.SendTextAsync(draft, token);
            var bubbleWindow = Handle;
            return ChatDesktop.SendWhenAttachmentReadyAsync(draft, token,
                () => BubbleVisual.CanCapture(bubbleWindow, draft.Window));
        }

        private async Task<Bitmap> CaptureWithoutAssistantAsync(Rectangle bounds, CancellationToken token)
        {
            if (!CanStartScreenCapture())
                throw new InvalidOperationException("圆钮不可见，截图未执行。");
            IntPtr bubbleWindow = Handle;
            Bitmap image = null;
            takingPicture = true;
            try
            {
                try
                {
                    tips.Hide(this);
                    menu.Close();
                    if (!BubbleVisual.SetCaptureVisibility(bubbleWindow, false))
                        throw new InvalidOperationException("无法隐藏圆钮，截图未执行。");
                    chat.MoveOutOfCapture();
                    image = await Task.Run(() =>
                    {
                        chat.VerifyCaptureArea(bounds);
                        if (BubbleVisual.IsShown(bubbleWindow))
                            throw new InvalidOperationException("无法排除圆钮，截图未执行。");
                        token.ThrowIfCancellationRequested();
                        return CaptureFrame(bounds);
                    }, token);
                }
                finally
                {
                    try { chat.RestoreAfterCapture(); }
                    finally
                    {
                        takingPicture = false;
                        if (!closing && (chat.Visible || stayOnScreen.Checked))
                        {
                            MoveAlongsideChat();
                            if (!BubbleVisual.SetCaptureVisibility(bubbleWindow, true))
                                throw new InvalidOperationException("无法恢复圆钮，截图未发送。");
                        }
                    }
                }
                return image;
            }
            catch
            {
                if (image != null) image.Dispose();
                throw;
            }
        }

        private Bitmap CaptureFrame(Rectangle bounds)
        {
#if CHATCLIP_VERIFY
            if (VerificationFrame != null) return VerificationFrame(bounds);
#endif
            return ChatDesktop.Capture(bounds);
        }

        private void UpdateControls()
        {
            bool ready = chat != null && chat.Visible && sending == null && !changingSize;
            mode.Enabled = pin.Enabled = sending == null && !changingSize;
            sizeButton.Enabled = ready;
            send.Enabled = ready;
            sizeButton.Text = chat != null && chat.Compact ? "大窗" : "小窗";
            RenderBubble();
        }

        private void SetStatus(string message, bool error = false)
        {
            if (IsDisposed) return;
            statusMessage = message;
            statusError = error;
            AccessibleDescription = message;
            tips.SetToolTip(this, message);
            if (IsHandleCreated)
            {
                var on = mode.Checked && chat != null && (sendShortcut != null || sendClick != null);
                SetProp(Handle, "ChatClip.ScreenMode", new IntPtr(on ? 1 : 2));
                if (error && Visible) tips.Show(message, this, Width + 7, 6, 4000);
            }
            RenderBubble();
        }

        private void ApplyDpi()
        {
            if (IsDisposed || !IsHandleCreated) return;
            var ratio = GetDpiForWindow(Handle) / 96.0;
            if (ratio <= 0) return;
            int size = (int)Math.Round(BubbleVisual.Diameter * ratio);
            ClientSize = new Size(size, size);
            RenderBubble();
        }

        private void RenderBubble()
        {
            if (IsDisposed || !IsHandleCreated || ClientSize.Width <= 0) return;
            using (var image = BubbleVisual.Draw(ClientSize.Width, mode.Checked, connecting || SendingInProgress, statusError, hovered))
                BubbleVisual.Present(Handle, image);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr window, string name, IntPtr value);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    }
}
