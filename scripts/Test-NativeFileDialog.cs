using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class LocalWhiteboardNativeFileDialog
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadInfo
    {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Rect CaretBounds;
    }

    private delegate bool Enumerator(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Enumerator callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, Enumerator callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr parent, int id);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref ThreadInfo information);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder buffer, int capacity);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder buffer, int capacity);

    [DllImport("user32.dll", EntryPoint="SendMessageTimeoutW", CharSet=CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr parameter, IntPtr data, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", EntryPoint="SendMessageTimeoutW", CharSet=CharSet.Unicode)]
    private static extern IntPtr SendText(IntPtr window, uint message, IntPtr parameter, string data, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", EntryPoint="SendMessageTimeoutW", CharSet=CharSet.Unicode)]
    private static extern IntPtr ReadText(IntPtr window, uint message, IntPtr parameter, StringBuilder data, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", EntryPoint="PostMessageW")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr parameter, IntPtr data);

    public static bool TryComplete(uint process, string caption, string filename, out string detail)
    {
        List<IntPtr> dialogs = VisibleDialogs(process, caption);
        detail = "Expected one visible #32770 with the exact caption and packaged process or owner; found " + dialogs.Count + ".";
        if (dialogs.Count != 1)
            return false;

        IntPtr dialog = dialogs[0];
        IntPtr edit = FileNameEdit(dialog, out detail);
        if (edit == IntPtr.Zero || !OwnedBy(dialog, process) || !IsEditableChild(dialog, edit))
            return false;
        if (!Replace(edit, filename))
        {
            detail += " The native edit did not accept or echo the scratch path.";
            return false;
        }

        IntPtr accept = GetDlgItem(dialog, 1);
        if (accept == IntPtr.Zero)
        {
            EnumChildWindows(dialog, delegate(IntPtr child, IntPtr unused) {
                if (GetDlgCtrlID(child) != 1 || ClassName(child) != "Button" || !IsWindowVisible(child))
                    return true;
                accept = child;
                return false;
            }, IntPtr.Zero);
        }
        if (accept != IntPtr.Zero && (!IsChild(dialog, accept) || !IsWindowEnabled(accept)))
        {
            detail += " Its confirmation button is unavailable.";
            return false;
        }
        if (!OwnedBy(dialog, process) || !IsWindowVisible(dialog) || Caption(dialog) != caption ||
            !PostMessage(dialog, 0x111, new IntPtr(1), accept))
        {
            detail += " The verified dialog did not accept the submit command.";
            return false;
        }
        return true;
    }

    public static bool TryClickMessageBox(uint process, string caption, string message, int buttonId, out string detail)
    {
        if ((buttonId != 1 && buttonId != 6) || string.IsNullOrEmpty(message))
            throw new ArgumentException("Provide expected message text and the native OK or Yes button ID.");

        List<IntPtr> dialogs = VisibleDialogs(process, caption);
        detail = "Expected one visible #32770 message box with the exact caption and packaged process or owner; found " + dialogs.Count + ".";
        if (dialogs.Count != 1)
            return false;

        IntPtr dialog = dialogs[0];
        bool matchedText = false;
        EnumChildWindows(dialog, delegate(IntPtr child, IntPtr unused) {
            if (ClassName(child) != "Static" || !IsWindowVisible(child) ||
                ControlText(child).IndexOf(message, StringComparison.Ordinal) < 0)
                return true;
            matchedText = true;
            return false;
        }, IntPtr.Zero);
        if (!matchedText)
        {
            detail = "The message box did not contain the expected native static text: " + message;
            return false;
        }

        IntPtr button = GetDlgItem(dialog, buttonId);
        if (buttonId == 1 && !IsEnabledButton(dialog, button))
        {
            // Windows can expose an OK-only message box's sole actual button with the Cancel control ID.
            var buttons = new List<IntPtr>();
            EnumChildWindows(dialog, delegate(IntPtr child, IntPtr unused) {
                if (IsEnabledButton(dialog, child)) buttons.Add(child);
                return true;
            }, IntPtr.Zero);
            if (buttons.Count == 1 && ControlText(buttons[0]).Replace("&", "") == "OK")
                button = buttons[0];
        }
        if (!IsEnabledButton(dialog, button) || !IsMatchingDialog(dialog, process, caption))
        {
            detail = buttonId == 1 ? "The verified message box has no enabled IDOK or uniquely labeled OK fallback."
                : "The verified message box has no enabled native Yes button with ID 6.";
            return false;
        }

        string label = ControlText(button);
        int actualId = GetDlgCtrlID(button);
        if (actualId < 1 || !PostMessage(dialog, 0x111, new IntPtr(actualId), button))
        {
            detail = "The verified message box did not accept native button ID " + actualId + ".";
            return false;
        }
        detail = "Submitted verified native message box button '" + label + "' with ID " + actualId + ".";
        return true;
    }

    private static bool IsEnabledButton(IntPtr dialog, IntPtr button) =>
        button != IntPtr.Zero && IsChild(dialog, button) && ClassName(button) == "Button" &&
        IsWindowVisible(button) && IsWindowEnabled(button);

    private static List<IntPtr> VisibleDialogs(uint process, string caption)
    {
        List<IntPtr> dialogs = new List<IntPtr>();
        EnumWindows(delegate(IntPtr window, IntPtr unused) {
            if (IsMatchingDialog(window, process, caption))
                dialogs.Add(window);
            return true;
        }, IntPtr.Zero);
        return dialogs;
    }

    private static bool IsMatchingDialog(IntPtr window, uint process, string caption) =>
        IsWindowVisible(window) && ClassName(window) == "#32770" && OwnedBy(window, process) && Caption(window) == caption;

    private static string ControlText(IntPtr window)
    {
        StringBuilder text = new StringBuilder(4096);
        IntPtr ignored;
        return ReadText(window, 0xD, new IntPtr(text.Capacity), text, 2, 1000, out ignored) != IntPtr.Zero
            ? text.ToString() : string.Empty;
    }

    private static IntPtr FileNameEdit(IntPtr dialog, out string detail)
    {
        List<IntPtr> edits = new List<IntPtr>();
        EnumChildWindows(dialog, delegate(IntPtr child, IntPtr unused) {
            if (IsEditableChild(dialog, child)) edits.Add(child);
            return true;
        }, IntPtr.Zero);
        foreach (IntPtr edit in edits)
        {
            for (IntPtr parent = edit; parent != IntPtr.Zero && parent != dialog; parent = GetParent(parent))
            {
                if (GetDlgCtrlID(parent) == 1148)
                {
                    detail = "Used the edit inside the native filename combo (1148).";
                    return edit;
                }
            }
        }
        uint ignored;
        uint thread = GetWindowThreadProcessId(dialog, out ignored);
        ThreadInfo information = new ThreadInfo { Size = (uint)Marshal.SizeOf(typeof(ThreadInfo)) };
        if (thread != 0 && GetGUIThreadInfo(thread, ref information) && IsEditableChild(dialog, information.Focus))
        {
            detail = "Used the GUI thread's focused edit inside the verified dialog.";
            return information.Focus;
        }
        foreach (IntPtr edit in edits)
        {
            int id = GetDlgCtrlID(edit);
            if (id == 1001 || id == 1152)
            {
                detail = "Used the native filename edit control ID " + id + ".";
                return edit;
            }
        }
        detail = "The verified dialog has " + edits.Count + " visible enabled Edit descendants.";
        return edits.Count == 1 ? edits[0] : IntPtr.Zero;
    }

    private static bool IsEditableChild(IntPtr dialog, IntPtr edit)
    {
        return edit != IntPtr.Zero && IsChild(dialog, edit) && IsWindowVisible(edit) && IsWindowEnabled(edit) && ClassName(edit) == "Edit";
    }

    private static bool OwnedBy(IntPtr window, uint expectedProcess)
    {
        for (int depth = 0; depth < 16 && window != IntPtr.Zero; depth++, window = GetWindow(window, 4))
        {
            uint process;
            if (GetWindowThreadProcessId(window, out process) != 0 && process == expectedProcess)
                return true;
        }
        return false;
    }

    private static string Caption(IntPtr window)
    {
        StringBuilder text = new StringBuilder(260);
        GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }

    private static string ClassName(IntPtr window)
    {
        StringBuilder text = new StringBuilder(128);
        GetClassName(window, text, text.Capacity);
        return text.ToString();
    }

    private static bool Replace(IntPtr edit, string filename)
    {
        IntPtr ignored;
        StringBuilder echo = new StringBuilder(filename.Length + 2);
        return SendMessage(edit, 0xB1, IntPtr.Zero, new IntPtr(-1), 2, 4000, out ignored) != IntPtr.Zero &&
               SendText(edit, 0xC2, new IntPtr(1), filename, 2, 4000, out ignored) != IntPtr.Zero &&
               ReadText(edit, 0xD, new IntPtr(echo.Capacity), echo, 2, 4000, out ignored) != IntPtr.Zero &&
               echo.ToString() == filename;
    }
}
