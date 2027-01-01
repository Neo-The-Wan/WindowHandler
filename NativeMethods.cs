using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace WindowHandler;

[StructLayout(LayoutKind.Sequential)]
internal struct POINT
{
  public int X;
  public int Y;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RECT
{
  public int Left;
  public int Top;
  public int Right;
  public int Bottom;

  public readonly int Width => Right - Left;
  public readonly int Height => Bottom - Top;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MONITORINFO
{
  public int cbSize;
  public RECT rcMonitor;
  public RECT rcWork;
  public uint dwFlags;
}

internal static partial class NativeMethods
{
  public const int WM_HOTKEY = 0x0312;
  public const uint MOD_ALT = 0x0001;
  public const uint MOD_CONTROL = 0x0002;
  public const uint MOD_NOREPEAT = 0x4000;

  public const int VK_CONTROL = 0x11;

  public const int GWL_STYLE = -16;
  public const int GWL_EXSTYLE = -20;

  public const int WS_MAXIMIZEBOX = 0x00010000;
  public const int WS_THICKFRAME = 0x00040000;

  public const int WS_EX_TOPMOST = 0x00000008;
  public const int WS_EX_TRANSPARENT = 0x00000020;
  public const int WS_EX_TOOLWINDOW = 0x00000080;
  public const int WS_EX_APPWINDOW = 0x00040000;
  public const int WS_EX_LAYERED = 0x00080000;
  public const int WS_EX_NOACTIVATE = 0x08000000;

  public const uint GA_ROOT = 2;
  public const uint MONITOR_DEFAULTTONEAREST = 2;

  public const int SW_SHOWNORMAL = 1;
  public const int SW_MAXIMIZE = 3;

  public const uint SWP_NOSIZE = 0x0001;
  public const uint SWP_NOMOVE = 0x0002;
  public const uint SWP_NOZORDER = 0x0004;
  public const uint SWP_NOACTIVATE = 0x0010;
  public const uint SWP_FRAMECHANGED = 0x0020;

  public static readonly nint HWND_TOPMOST = new(-1);
  public static readonly nint HWND_NOTOPMOST = new(-2);

  public const uint LWA_COLORKEY = 0x00000001;
  public const uint LWA_ALPHA = 0x00000002;

  public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
  public const int DWMWA_CLOAKED = 14;
  public const int DWMWA_BORDER_COLOR = 34;
  /// <summary>Sentinel value for <see cref="DWMWA_BORDER_COLOR"/> that restores the system default border.</summary>
  public const uint DWMWA_COLOR_DEFAULT = 0xFFFFFFFF;

  public const uint EVENT_OBJECT_DESTROY = 0x8001;
  public const int OBJID_WINDOW = 0;
  public const int CHILDID_SELF = 0;
  public const uint WINEVENT_OUTOFCONTEXT = 0x0000;

  public delegate void WinEventProc(
    nint hWinEventHook,
    uint eventType,
    nint hwnd,
    int idObject,
    int idChild,
    uint idEventThread,
    uint dwmsEventTime);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  public static partial nint SetWinEventHook(
    uint eventMin,
    uint eventMax,
    nint hmodWinEventProc,
    WinEventProc lpfnWinEventProc,
    uint idProcess,
    uint idThread,
    uint dwFlags);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool UnhookWinEvent(nint hWinEventHook);

  [LibraryImport("user32.dll", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

  [LibraryImport("user32.dll", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool UnregisterHotKey(nint hWnd, int id);

  public delegate bool EnumWindowsProc(nint hWnd, nint lParam);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  public static partial nint GetForegroundWindow();

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  public static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  public static partial nint GetAncestor(nint hWnd, uint gaFlags);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool IsWindow(nint hWnd);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool IsWindowVisible(nint hWnd);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool IsIconic(nint hWnd);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool IsZoomed(nint hWnd);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool IsHungAppWindow(nint hWnd);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool ShowWindowAsync(nint hWnd, int nCmdShow);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool GetWindowRect(nint hWnd, out RECT lpRect);

  [LibraryImport("user32.dll", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

  [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  public static partial int GetWindowLong(nint hWnd, int nIndex);

  [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  public static partial int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool GetLayeredWindowAttributes(nint hWnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool SetLayeredWindowAttributes(nint hWnd, uint crKey, byte bAlpha, uint dwFlags);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool GetCursorPos(out POINT lpPoint);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  public static partial short GetAsyncKeyState(int vKey);

  [LibraryImport("user32.dll", EntryPoint = "GetWindowTextLengthW")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  public static partial int GetWindowTextLength(nint hWnd);

  /// <summary>Blittable UTF-16 wrapper around <c>GetWindowTextW</c> for zero-allocation stack or pooled char spans.</summary>
  public static int GetWindowText(nint hWnd, ref char lpString, int nMaxCount) =>
    GetWindowTextW(hWnd, ref Unsafe.As<char, ushort>(ref lpString), nMaxCount);

  /// <summary>Blittable UTF-16 wrapper around <c>GetClassNameW</c> for zero-allocation stack or pooled char spans.</summary>
  public static int GetClassName(nint hWnd, ref char lpClassName, int nMaxCount) =>
    GetClassNameW(hWnd, ref Unsafe.As<char, ushort>(ref lpClassName), nMaxCount);

  [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  private static partial int GetWindowTextW(nint hWnd, ref ushort lpString, int nMaxCount);

  [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  private static partial int GetClassNameW(nint hWnd, ref ushort lpClassName, int nMaxCount);

  [LibraryImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  public static partial nint MonitorFromWindow(nint hWnd, uint dwFlags);

  [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [return: MarshalAs(UnmanagedType.Bool)]
  public static partial bool GetMonitorInfo(nint hMonitor, ref MONITORINFO lpmi);

  [LibraryImport("dwmapi.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  public static partial int DwmGetWindowAttribute(nint hWnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

  [LibraryImport("dwmapi.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  public static partial int DwmGetWindowAttribute(nint hWnd, int dwAttribute, out int pvAttribute, int cbAttribute);

  [LibraryImport("dwmapi.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  public static partial int DwmSetWindowAttribute(nint hWnd, int dwAttribute, ref uint pvAttribute, int cbAttribute);
}
