using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace ChatClip
{
    internal static class ChatComposition
    {
        internal static bool UsesSimplifiedChineseKeyboard(IntPtr window)
        {
            uint process;
            uint thread = GetWindowThreadProcessId(window, out process);
            return thread != 0 && (GetKeyboardLayout(thread).ToInt64() & 0xffff) == 0x0804;
        }

        internal static bool HasNativeCompositionWindow(IntPtr window)
        {
            IntPtr candidate = IntPtr.Zero;
            while ((candidate = FindWindowEx(IntPtr.Zero, candidate, "MSCTFIME Composition", null)) != IntPtr.Zero)
                if (IsWindowVisible(candidate) && GetAncestor(candidate, 3) == window) return true;
            return false;
        }

        internal static bool IsActive(IntPtr window)
        {
            if (HasNativeCompositionWindow(window)) return true;
            uint process;
            uint thread = GetWindowThreadProcessId(window, out process);
            var gui = new GuiThreadInfo { Size = (uint)Marshal.SizeOf(typeof(GuiThreadInfo)) };
            if (thread != 0 && GetGUIThreadInfo(thread, ref gui) && gui.Focus != IntPtr.Zero)
            {
                IntPtr context = ImmGetContext(gui.Focus);
                if (context != IntPtr.Zero)
                {
                    try
                    {
                        const uint compositionString = 0x0008;
                        if (ImmGetCompositionString(context, compositionString, IntPtr.Zero, 0) > 0) return true;
                    }
                    finally { ImmReleaseContext(gui.Focus, context); }
                }
            }

            // Chromium can retain an accessibility composition range after the candidate is committed.
            return HasVisibleCandidates(window);
        }

        private static bool HasVisibleCandidates(IntPtr chat)
        {
            var inputProcesses = new HashSet<uint>();
            foreach (var name in new[] { "TextInputHost", "ChsIME", "ctfmon" })
                foreach (var process in Process.GetProcessesByName(name))
                    using (process) inputProcesses.Add((uint)process.Id);

            var windows = new List<IntPtr>();
            EnumWindows((window, unused) =>
            {
                if (window == chat || !IsWindowVisible(window)) return true;
                uint pid;
                GetWindowThreadProcessId(window, out pid);
                if (inputProcesses.Contains(pid) || GetAncestor(window, 3) == chat) windows.Add(window);
                return true;
            }, IntPtr.Zero);

            var conversionList = new AndCondition(
                new PropertyCondition(AutomationElement.AutomationIdProperty, "IME_Candidate_Window"),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false));

            foreach (var window in windows)
            {
                try
                {
                    var element = AutomationElement.FromHandle(window);
                    var candidates = element.FindFirst(TreeScope.Subtree, conversionList);
                    if (candidates != null && !candidates.Current.BoundingRectangle.IsEmpty) return true;
                }
                catch (ElementNotAvailableException) { }
                catch (COMException) { }
            }
            return false;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            internal uint Size, Flags;
            internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            internal int Left, Top, Right, Bottom;
        }

        private delegate bool WindowCallback(IntPtr window, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(
            IntPtr parent, IntPtr after, string windowClass, string title);
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint thread);
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
        [DllImport("imm32.dll")] private static extern IntPtr ImmGetContext(IntPtr window);
        [DllImport("imm32.dll")] private static extern bool ImmReleaseContext(IntPtr window, IntPtr context);
        [DllImport("imm32.dll", EntryPoint = "ImmGetCompositionStringW")]
        private static extern int ImmGetCompositionString(IntPtr context, uint index, IntPtr buffer, uint capacity);
    }

    internal sealed class ChatCompositionMonitor : IDisposable
    {
        private readonly object lifetime = new object();
        private readonly IntPtr window;
        private bool stopped;
        private int composing;

        internal ChatCompositionMonitor(IntPtr window)
        {
            this.window = window;
            var worker = new Thread(Listen) { IsBackground = true, Name = "ChatGPT input composition" };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        internal bool IsComposing { get { return Volatile.Read(ref composing) != 0; } }

        internal void Clear() { Volatile.Write(ref composing, 0); }

        internal void Backspace() { Interlocked.CompareExchange(ref composing, 0, 1); }

        private void Listen()
        {
            IntPtr automation = IntPtr.Zero, root = IntPtr.Zero, updateHandler = IntPtr.Zero, finalizeHandler = IntPtr.Zero;
            RemoveTextEditHandler remove = null;
            try
            {
                var clsid = new Guid("e22ad333-b25f-460c-83d0-0581107395c9"); // CUIAutomation8
                var iid = new Guid("73d768da-9b51-4b89-936e-c209290973e7"); // IUIAutomation3
                if (CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out automation) < 0) return;
                // These slots are defined by IUIAutomation and IUIAutomation3 in UIAutomationClient.h.
                var element = (ElementFromHandle)Method(automation, 6, typeof(ElementFromHandle));
                if (element(automation, window, out root) < 0 || root == IntPtr.Zero) return;
                var add = (AddTextEditHandler)Method(automation, 64, typeof(AddTextEditHandler));
                remove = (RemoveTextEditHandler)Method(automation, 65, typeof(RemoveTextEditHandler));
                updateHandler = Marshal.GetComInterfaceForObject(new Handler(this), typeof(IChatCompositionTextEditHandler));
                finalizeHandler = Marshal.GetComInterfaceForObject(new Handler(this), typeof(IChatCompositionTextEditHandler));
                const int subtree = 7;
                if (add(automation, root, subtree, Composition, IntPtr.Zero, updateHandler) < 0) return;
                add(automation, root, subtree, CompositionFinalized, IntPtr.Zero, finalizeHandler);
                lock (lifetime) while (!stopped) Monitor.Wait(lifetime);
            }
            catch (COMException) { }
            catch (ArgumentException) { }
            finally
            {
                if (updateHandler != IntPtr.Zero) { remove(automation, root, updateHandler); Marshal.Release(updateHandler); }
                if (finalizeHandler != IntPtr.Zero) { remove(automation, root, finalizeHandler); Marshal.Release(finalizeHandler); }
                if (root != IntPtr.Zero) Marshal.Release(root);
                if (automation != IntPtr.Zero) Marshal.Release(automation);
                Clear();
            }
        }

        private void Changed(int change, IntPtr eventStrings)
        {
            int length = change == Composition ? ReadCompositionLength(eventStrings) : 0;
            lock (lifetime)
            {
                if (!stopped) Volatile.Write(ref composing, length);
            }
        }

        private static int ReadCompositionLength(IntPtr strings)
        {
            // UI Automation reports one composition string. Use only its length to detect the last Backspace.
            int first;
            IntPtr value;
            if (strings == IntPtr.Zero || SafeArrayGetLBound(strings, 1, out first) < 0 ||
                SafeArrayGetElement(strings, ref first, out value) < 0) return -1;
            try { return (int)SysStringLen(value); }
            finally { SysFreeString(value); }
        }

        public void Dispose()
        {
            lock (lifetime)
            {
                stopped = true;
                Clear();
                Monitor.Pulse(lifetime);
            }
        }

        private const int Composition = 2, CompositionFinalized = 3;

        [ComVisible(true)]
        [ClassInterface(ClassInterfaceType.None)]
        private sealed class Handler : IChatCompositionTextEditHandler
        {
            private readonly ChatCompositionMonitor monitor;
            internal Handler(ChatCompositionMonitor monitor) { this.monitor = monitor; }

            public int HandleTextEditTextChangedEvent(IntPtr sender, int change, IntPtr eventStrings)
            {
                monitor.Changed(change, eventStrings);
                return 0;
            }
        }

        private static Delegate Method(IntPtr instance, int slot, Type signature)
        {
            var table = Marshal.ReadIntPtr(instance);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, slot * IntPtr.Size), signature);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ElementFromHandle(IntPtr self, IntPtr window, out IntPtr element);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AddTextEditHandler(
            IntPtr self, IntPtr element, int scope, int change, IntPtr cache, IntPtr handler);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int RemoveTextEditHandler(IntPtr self, IntPtr element, IntPtr handler);
        [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int context,
            ref Guid iid, out IntPtr result);
        [DllImport("oleaut32.dll")] private static extern int SafeArrayGetLBound(IntPtr array, uint dimension, out int index);
        [DllImport("oleaut32.dll")] private static extern int SafeArrayGetElement(IntPtr array, ref int index, out IntPtr value);
        [DllImport("oleaut32.dll")] private static extern uint SysStringLen(IntPtr value);
        [DllImport("oleaut32.dll")] private static extern void SysFreeString(IntPtr value);
    }

    [ComVisible(true)]
    [Guid("92faa680-e704-4156-931a-e32d5bb38f3f")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IChatCompositionTextEditHandler
    {
        [PreserveSig] int HandleTextEditTextChangedEvent(IntPtr sender, int change, IntPtr eventStrings);
    }
}
