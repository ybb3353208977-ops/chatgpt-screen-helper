using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace ChatClip
{
    internal static class ChatComposition
    {
        internal static bool IsActive(IntPtr window)
        {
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
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
        [DllImport("imm32.dll")] private static extern IntPtr ImmGetContext(IntPtr window);
        [DllImport("imm32.dll")] private static extern bool ImmReleaseContext(IntPtr window, IntPtr context);
        [DllImport("imm32.dll", EntryPoint = "ImmGetCompositionStringW")]
        private static extern int ImmGetCompositionString(IntPtr context, uint index, IntPtr buffer, uint capacity);
    }
}
