using System.Runtime.InteropServices;

namespace LikeShot.Native;

internal static class Win32
{
    public const int SM_XVIRTUALSCREEN = 76;
    public const int SM_YVIRTUALSCREEN = 77;
    public const int SM_CXVIRTUALSCREEN = 78;
    public const int SM_CYVIRTUALSCREEN = 79;

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000;

    public const uint WM_HOTKEY = 0x0312;

    public const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;

    public const int WH_KEYBOARD_LL = 13;
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_KEYUP = 0x0101;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_SYSKEYUP = 0x0105;
    public const int LLKHF_ALTDOWN = 0x00000020;
    public const int LLKHF_UP = 0x00000080;

    public const int GWL_EXSTYLE = -20;
    public const long WS_EX_TRANSPARENT = 0x00000020;
    public const long WS_EX_TOOLWINDOW = 0x00000080;
    public const long WS_EX_LAYERED = 0x00080000;

    public const uint GA_ROOTOWNER = 3;

    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    public const int DWMWA_CLOAKED = 14;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    /// <summary>第三个参数是指向 RECT 的指针；用 nint 收，避免委托里带 ref 参数没法写 lambda。</summary>
    public delegate bool MonitorEnumProc(nint monitor, nint hdc, nint lprcMonitor, nint data);

    public delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

    public delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int x, int y);

    public const int IDC_ARROW = 32512;

    [StructLayout(LayoutKind.Sequential)]
    public struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public nint hCursor;
        public POINT ptScreenPos;
    }

    [DllImport("user32.dll")]
    public static extern bool GetCursorInfo(ref CURSORINFO info);

    [DllImport("user32.dll")]
    public static extern nint LoadCursor(nint hInstance, nint cursorName);

    /// <summary>
    /// 让系统重新问一遍鼠标底下那个窗口要什么光标。
    /// 同一个坐标再 SetCursorPos 一次不会产生 WM_SETCURSOR——窗口销毁后光标就一直是旧样子，
    /// 截图层的十字挂在桌面上就是这么来的。先挪 1px 再挪回来：肉眼看不出，但足够触发重算。
    /// </summary>
    public static void RefreshCursor()
    {
        if (!GetCursorPos(out var p)) return;
        SetCursorPos(p.X + 1, p.Y);
        SetCursorPos(p.X, p.Y);
    }

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc proc, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFOEX info);

    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(nint hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(nint hWnd, int id);

    [DllImport("user32.dll")]
    public static extern nint SetWindowsHookEx(int idHook, LowLevelKeyboardProc proc, nint hInstance, uint threadId);

    [DllImport("user32.dll")]
    public static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    public static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    public delegate void WinEventProc(nint hook, uint eventType, nint hWnd, int idObject, int idChild, uint threadId, uint eventTime);

    /// <summary>
    /// 系统级事件回调。Out-of-context 模式下回调打在安装钩子的那个线程上，
    /// 所以必须由有消息泵的线程（我们的 UI 线程）安装。
    /// </summary>
    [DllImport("user32.dll")]
    public static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint module, WinEventProc callback,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    public static extern bool UnhookWinEvent(nint hook);

    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint EVENT_OBJECT_SHOW = 0x8002;
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc proc, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(nint hWnd, System.Text.StringBuilder className, int maxCount);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(nint hWnd, out RECT rect);

    [DllImport("user32.dll")]
    public static extern nint GetAncestor(nint hWnd, uint gaFlags);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(nint hWnd, int attribute, out RECT value, int size);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(nint hWnd, int attribute, out int value, int size);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int SetWindowLong(nint hWnd, int index, long newStyle);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int GetWindowLong(nint hWnd, int index);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(nint hWnd, nint after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    public static extern bool BringWindowToTop(nint hWnd);

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    public static extern bool SetProcessWorkingSetSize(nint hProcess, nint min, nint max);

    [DllImport("kernel32.dll")]
    public static extern nint GetCurrentProcess();

    /// <summary>
    /// 顶到最前并且真的把键盘焦点抢过来。系统有个「前台锁」：不是最后一个收到输入的进程，
    /// 就不许它换前台。所以从键盘钩子里叫起来的全屏层常常只盖得住、抢不到焦点，
    /// Enter / Esc 全打在原来那个窗口上。先临时挂到对方线程的输入队列上再叫，才叫得动。
    /// </summary>
    public static bool ForceForeground(nint hWnd)
    {
        nint fg = GetForegroundWindow();
        if (fg == hWnd) return true;
        uint ours = GetCurrentThreadId();
        uint other = fg == nint.Zero ? 0u : GetWindowThreadProcessId(fg, out _);
        bool attached = other != 0 && other != ours && AttachThreadInput(ours, other, true);
        try
        {
            BringWindowToTop(hWnd);
            return SetForegroundWindow(hWnd);
        }
        finally
        {
            if (attached) AttachThreadInput(ours, other, false);
        }
    }

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const nint HWND_TOPMOST = -1;

    [DllImport("user32.dll")]
    public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    public static extern void mouse_event(uint dwFlags, uint dx, uint dy, int data, UIntPtr extraInfo);

    public const uint MOUSEEVENTF_MOVE = 0x0001;
    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    [DllImport("user32.dll")]
    public static extern nint WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    public static extern int SetWindowRgn(nint hWnd, nint hRgn, bool bRedraw);

    [DllImport("gdi32.dll")]
    public static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    /// <summary>强制目标窗口立刻重绘一遍。长截图首拍前用它踢醒被截图层盖了一路的目标窗口。</summary>
    [DllImport("user32.dll")]
    public static extern bool RedrawWindow(nint hWnd, nint lprcUpdate, nint hrgnUpdate, uint flags);

    public const uint RDW_INVALIDATE = 0x0001;
    public const uint RDW_ERASE = 0x0004;
    public const uint RDW_ALLCHILDREN = 0x0080;
    public const uint RDW_UPDATENOW = 0x0100;
    public const uint RDW_FRAME = 0x0400;

    /// <summary>滚轮消息：wParam 的高位 WORD 是有符号的格数，lParam 是屏幕坐标。</summary>
    public const uint WM_MOUSEWHEEL = 0x020A;
    public const uint WM_MOUSEHWHEEL = 0x020E;
    public const uint WM_MOUSEMOVE = 0x0200;

    /// <summary>把 WM_MOUSEWHEEL 的 wParam 拼成 MAKEWPARAM(0, delta)：delta 按 SHORT 进高位。</summary>
    public static nint WheelWParam(int delta) => new(((long)(uint)(ushort)(short)delta) << 16);

    public static nint ScreenPointLParam(int x, int y) => new(((y & 0xffffL) << 16) | (x & 0xffffL));

    public const uint MOUSEEVENTF_WHEEL = 0x0800;
    public const uint MOUSEEVENTF_HWHEEL = 0x1000;
    public const int WHEEL_DELTA = 120;

    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("gdi32.dll")]
    public static extern int GetDeviceCaps(nint hdc, int index);

    [DllImport("user32.dll")]
    public static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(nint hWnd, nint hdc);

    [DllImport("gdi32.dll")]
    public static extern bool BitBlt(nint dest, int x, int y, int w, int h, nint src, int srcX, int srcY, uint rop);

    public const uint SRCCOPY = 0x00CC0020;
    public const uint CAPTUREBLT = 0x40000000;

    /// <summary>把屏幕 (x,y) 处 w×h 的物理像素拷到目标 DC 的 (0,0)。CAPTUREBLT 保证分层窗口（菜单/提示气泡）也在内。</summary>
    public static void BitBltFromScreen(nint destHdc, int x, int y, int w, int h)
    {
        nint src = GetDC(nint.Zero);
        try
        {
            BitBlt(destHdc, 0, 0, w, h, src, x, y, SRCCOPY | CAPTUREBLT);
        }
        finally
        {
            ReleaseDC(nint.Zero, src);
        }
    }

    public const int DESKTOPVERTRES = 101;
    public const int DESKTOPHORZRES = 108;

    public const int MONITORINFOF_PRIMARY = 1;
    public const int EFFECTIVE_DPI = 0;
}
