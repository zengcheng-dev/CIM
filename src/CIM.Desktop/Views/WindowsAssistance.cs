using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using CIM.Core;
using Microsoft.Win32.SafeHandles;

namespace CIM.Desktop;

// Keep input window-scoped. In particular, a focus change must never redirect a click
// or a key to CIM, the consent UI, a system dialog, or another application.
internal sealed class WindowsAssistance : IAssistanceTarget
{
    internal readonly record struct AppWindow(nint Handle, uint Process, uint Thread, PixelSize Screen, string Name);
    private readonly AppWindow _app;
    private readonly nint _toolbar;
    private nint _pressed;
    private int _button;
    private PointI? _lastCursor;
    private bool _atConsent;
    private long _localUntil;

    internal WindowsAssistance(AppWindow app, nint toolbar)
    {
        _app = app;
        _toolbar = toolbar;
        // The allow button disappears. Only this initial, unchanged pointer position
        // may leave the bar. Returning the local pointer to either stop button always wins.
        if (GetCursorPos(out var cursor)) { _lastCursor = cursor; _atConsent = true; }
    }

    private static readonly HashSet<string> Restricted = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp",
        "SystemSettings", "ApplicationFrameHost", "Taskmgr", "regedit", "mmc", "msiexec", "consent",
        "CredentialUIBroker", "LogonUI", "SecurityHealthSystray", "SecHealthUI", "conhost", "cmd",
        "powershell", "powershell_ise", "pwsh", "WindowsTerminal", "OpenConsole", "CIM.Desktop"
    };

    private static PixelSize Primary => new(GetSystemMetrics(0), GetSystemMetrics(1));
    internal static bool IsToolbarAt(nint hwnd, PixelPoint position) =>
        GetAncestor(WindowFromPoint(new PointI { X = position.X, Y = position.Y }), 2) == hwnd;
    private static bool Eligible(nint root)
    {
        if (root == 0 || root != GetAncestor(root, 2) || !IsWindowVisible(root) ||
            !IsWindowEnabled(root) || IsIconic(root)) return false;
        var name = new StringBuilder(128);
        return GetClassNameW(root, name, name.Capacity) > 0 &&
            name.ToString() is not ("#32770" or "ConsoleWindowClass" or "Shell_TrayWnd" or "Progman" or "WorkerW");
    }

    internal static AppWindow? Candidate()
    {
        if (!OperatingSystem.IsWindows() || !Interactive()) return null;
        var root = GetForegroundWindow();
        if (!Eligible(root)) return null;
        var thread = GetWindowThreadProcessId(root, out uint pid);
        if (thread == 0 || pid == 0 || pid == Environment.ProcessId) return null;
        using var self = OpenProcess(0x1000, false, (uint)Environment.ProcessId);
        using var process = OpenProcess(0x1000, false, pid);
        if (!Ordinary(self) || !Ordinary(process)) return null;
        int length = 1024;
        var path = new StringBuilder(length);
        if (!QueryFullProcessImageNameW(process, 0, path, ref length)) return null;
        string name = Path.GetFileNameWithoutExtension(path.ToString());
        var screen = Primary;
        if (Restricted.Contains(name) || string.IsNullOrWhiteSpace(name) || screen.Width <= 0 || screen.Height <= 0 ||
            !GetWindowRect(root, out var rect) || rect.Right <= 0 || rect.Bottom <= 0 ||
            rect.Left >= screen.Width || rect.Top >= screen.Height) return null;
        return new(root, pid, thread, screen, name);
    }

    private static bool Ordinary(SafeProcessHandle process)
    {
        if (process.IsInvalid || !OpenProcessToken(process, 8, out var token)) return false;
        using (token)
            return GetTokenInformation(token, 20, out int elevated, 4, out _) && elevated == 0 &&
                GetTokenInformation(token, 26, out int uiAccess, 4, out _) && uiAccess == 0;
    }

    private static bool Interactive()
    {
        var desktop = OpenInputDesktop(0, false, 1);
        if (desktop == 0) return false;
        try
        {
            var name = new StringBuilder(64);
            return GetUserObjectInformationW(desktop, 2, name, name.Capacity * 2, out _) &&
                name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    private bool Belongs(nint handle) => handle != 0 && GetAncestor(handle, 2) == _app.Handle &&
        GetWindowThreadProcessId(handle, out uint process) == _app.Thread && process == _app.Process &&
        IsWindowEnabled(handle) && IsWindowVisible(handle);

    public bool IsCurrent => Interactive() && GetForegroundWindow() == _app.Handle &&
        _app.Screen == Primary && Belongs(_app.Handle) && !IsIconic(_app.Handle);

    public bool Apply(RemoteInput input)
    {
        // Do not combine remote actions with locally pressed mouse buttons or modifiers.
        if (Down(1) || Down(2) || Down(4) || Down(16) || Down(17) || Down(18) || Down(91) || Down(92))
        {
            Cancel();
            return true;
        }
        var gui = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
        if (!GetGUIThreadInfo(_app.Thread, ref gui) || gui.Active != _app.Handle ||
            gui.Menu != 0 || gui.MoveSize != 0 || (gui.Capture != 0 && gui.Capture != _pressed)) return false;
        if (input.Kind is RemoteInputKind.KeyDown or RemoteInputKind.KeyUp)
        {
            if (!Belongs(gui.Focus) || !RemoteInput.AllowedKey(input.Value)) return false;
            bool down = input.Kind == RemoteInputKind.KeyDown;
            uint scan = MapVirtualKeyW((uint)input.Value, 0) << 16;
            if (input.Value is >= 33 and <= 40 or 46) scan |= 1u << 24;
            var flags = scan | 1 | (down ? 0u : 0xc0000000u);
            return PostMessageW(gui.Focus, down ? 0x100u : 0x101u, input.Value, unchecked((int)flags));
        }

        var pixel = AssistanceInput.ToPixels(_app.Screen, input);
        var point = new PointI { X = pixel.X, Y = pixel.Y };
        var child = WindowFromPoint(point);
        var client = point;
        if (!Belongs(child) || !ScreenToClient(child, ref client) || !GetClientRect(child, out var bounds) ||
            !bounds.Contains(client) || !GetWindowRect(_toolbar, out var bar) || bar.Contains(point))
        {
            // The rest of the shared desktop is view-only, including the title bar.
            Cancel();
            return true;
        }
        if (_pressed != 0 && _pressed != child) { Cancel(); return true; }
        if (input.Kind == RemoteInputKind.Move)
        {
            // Let the person being helped move their cursor to the emergency stop at any time.
            if (!GetCursorPos(out var cursor)) return false;
            if (_lastCursor is { } last && (last.X != cursor.X || last.Y != cursor.Y))
            {
                _localUntil = Environment.TickCount64 + 600;
                _atConsent = false;
            }
            _lastCursor = cursor;
            if ((_atConsent || !bar.Contains(cursor)) && Environment.TickCount64 >= _localUntil &&
                SetCursorPos(point.X, point.Y))
            {
                _lastCursor = point;
                _atConsent = false;
            }
        }
        int button = input.Kind is RemoteInputKind.LeftDown or RemoteInputKind.LeftUp ? 1 : 2;
        switch (input.Kind)
        {
            case RemoteInputKind.Move:
                return PostMessageW(child, 0x200, _button, client.Packed);
            case RemoteInputKind.Wheel:
                return PostMessageW(child, 0x20a, input.Value << 16, point.Packed);
            case RemoteInputKind.LeftDown:
            case RemoteInputKind.RightDown:
                if (_pressed != 0) return false;
                _pressed = child;
                _button = button;
                return PostMessageW(child, button == 1 ? 0x201u : 0x204u, button, client.Packed);
            case RemoteInputKind.LeftUp:
            case RemoteInputKind.RightUp:
                if (_pressed != child || _button != button) return true;
                if (!PostMessageW(child, button == 1 ? 0x202u : 0x205u, 0, client.Packed)) return false;
                _pressed = 0;
                _button = 0;
                return true;
            default: return false;
        }
    }

    public void Cancel()
    {
        if (Belongs(_pressed)) _ = PostMessageW(_pressed, 0x1f, 0, 0); // WM_CANCELMODE
        _pressed = 0;
        _button = 0;
    }

    private static bool Down(int key) => GetAsyncKeyState(key) < 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, Menu, MoveSize, Caret;
        public RectI CaretBounds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointI
    {
        public int X, Y;
        public readonly int Packed => (X & 0xffff) | (Y << 16);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectI
    {
        public int Left, Top, Right, Bottom;
        public readonly bool Contains(PointI p) => p.X >= Left && p.X < Right && p.Y >= Top && p.Y < Bottom;
    }

    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, uint process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder name, ref int size);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeProcessHandle process, int access, out SafeFileHandle token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(SafeFileHandle token, int type, out int value, int size, out int needed);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(int flags, bool inherit, int access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(nint desktop, int index, StringBuilder text, int length, out int needed);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out RectI bounds);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out RectI bounds);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint window, ref PointI point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointI point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(PointI point);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern uint MapVirtualKeyW(uint key, uint mode);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
}
