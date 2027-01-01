using System;
using System.Buffers;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WindowHandler;

internal sealed partial class WindowController
{
  public static string GetWindowClass(nint hWnd)
  {
    Span<char> buffer = stackalloc char[257];
    var copied = NativeMethods.GetClassName(hWnd, ref MemoryMarshal.GetReference(buffer), buffer.Length);
    return copied > 0 ? new string(buffer[..copied]) : string.Empty;
  }

  public static nint? GetWindowHandle(bool strict)
  {
    var hWnd = GetRootWindow(NativeMethods.GetForegroundWindow());
    return HasVisibleNonSystemState(hWnd, strict);
  }

  /// <summary>Reads the window title, retrying up to 3 times if it grows between length query and copy.</summary>
  public static string GetWindowTitle(nint hWnd)
  {
    var len = NativeMethods.GetWindowTextLength(hWnd);
    if (len <= 0) return string.Empty;

    Span<char> stackBuffer = stackalloc char[256];
    char[]? rented = null;
    try
    {
      var capacity = len + 1;
      for (var attempt = 0; attempt < 3; attempt++)
      {
        if ((capacity > stackBuffer.Length) && ((rented == null) || (rented.Length < capacity)))
        {
          if (rented != null) ArrayPool<char>.Shared.Return(rented);
          rented = ArrayPool<char>.Shared.Rent(capacity);
        }

        var buffer = capacity <= stackBuffer.Length ? stackBuffer[..capacity] : rented.AsSpan(0, capacity);
        var copied = NativeMethods.GetWindowText(hWnd, ref MemoryMarshal.GetReference(buffer), capacity);
        if (copied <= 0) return string.Empty;
        if ((copied < (capacity - 1)) || (attempt == 2)) return new string(buffer[..copied]);

        var newLen = NativeMethods.GetWindowTextLength(hWnd);
        if (newLen <= len) return new string(buffer[..copied]);

        len = newLen;
        capacity = newLen + 1;
      }

      return string.Empty;
    }
    finally
    {
      if (rented != null) ArrayPool<char>.Shared.Return(rented);
    }
  }

  /// <summary>Compares the window title to <paramref name="expected"/> without heap allocation for titles up to 254 characters.</summary>
  internal static bool IsWindowTitleEqual(nint hWnd, string expected)
  {
    var len = NativeMethods.GetWindowTextLength(hWnd);
    if (len != expected.Length) return false;
    if (len <= 0) return true;

    // Allocate len + 2 so a title that grew by 1 char since GetWindowTextLength is detected as a mismatch.
    var capacity = len + 2;
    char[]? rented = null;
    Span<char> buffer = capacity <= 256
      ? stackalloc char[capacity]
      : (rented = ArrayPool<char>.Shared.Rent(capacity));
    try
    {
      var copied = NativeMethods.GetWindowText(hWnd, ref MemoryMarshal.GetReference(buffer), capacity);
      return (copied == len) && buffer[..copied].SequenceEqual(expected.AsSpan());
    }
    finally
    {
      if (rented != null) ArrayPool<char>.Shared.Return(rented);
    }
  }

  internal static uint GetWindowProcessId(nint hWnd)
  {
    if (hWnd == nint.Zero) return 0;

    _ = NativeMethods.GetWindowThreadProcessId(hWnd, out var pid);
    return pid;
  }

  /// <summary>Verifies <paramref name="hWnd"/> is still valid and, when <paramref name="processId"/> is non-zero, still owned by that PID.</summary>
  internal static bool IsSameWindow(nint hWnd, uint processId)
  {
    return NativeMethods.IsWindow(hWnd) &&
           ((processId == 0) || (GetWindowProcessId(hWnd) == processId));
  }

  internal static void CleanWindowMap<T>(Dictionary<nint, T> windows, Func<T, uint> pidSelector)
  {
    if (windows.Count == 0) return;

    List<nint>? toRemove = null;
    foreach (var (hWnd, state) in windows)
      if (!IsSameWindow(hWnd, pidSelector(state))) (toRemove ??= []).Add(hWnd);

    if (toRemove != null)
      foreach (var hWnd in toRemove) windows.Remove(hWnd);
  }

  internal static nint GetRootWindow(nint hWnd)
  {
    if (hWnd == nint.Zero) return nint.Zero;

    var root = NativeMethods.GetAncestor(hWnd, NativeMethods.GA_ROOT);
    return root != nint.Zero ? root : hWnd;
  }

  /// <summary>
  /// Returns <see langword="true"/> if <paramref name="hWnd"/> visually blocks cursor hit-testing for windows beneath it.
  /// Ignores click-through windows, untitled tool windows, non-activatable non-app windows, and zero-alpha layered overlays.
  /// </summary>
  internal static bool IsOccludingWindow(nint hWnd)
  {
    if (!TryGetWindowLong(hWnd, NativeMethods.GWL_EXSTYLE, out var exStyle)) return false;
    if ((exStyle & WindowClickThroughExStyle) == WindowClickThroughExStyle) return false;
    if (((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0) && (GetWindowTitle(hWnd).Length == 0)) return false;
    if (((exStyle & NativeMethods.WS_EX_NOACTIVATE) != 0) && ((exStyle & NativeMethods.WS_EX_APPWINDOW) == 0)) return false;

    if (((exStyle & NativeMethods.WS_EX_LAYERED) != 0) &&
        NativeMethods.GetLayeredWindowAttributes(hWnd, out _, out var alpha, out var flags) &&
        ((flags & NativeMethods.LWA_ALPHA) != 0) &&
        (alpha == 0))
      return false;

    return true;
  }

  internal static bool IsWindowCloaked(nint hWnd)
  {
    return (NativeMethods.DwmGetWindowAttribute(hWnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0) &&
           (cloaked != 0);
  }

  private static nint? GetTargetWindow(nint? hWnd)
  {
    if (!hWnd.HasValue || (hWnd.Value == nint.Zero)) return GetWindowHandle(strict: false);

    return HasVisibleNonSystemState(GetRootWindow(hWnd.Value), strict: false);
  }

  private static bool TryGetResponsiveTarget(nint? hWnd, out nint target)
  {
    var targetOpt = GetTargetWindow(hWnd);
    if (targetOpt.HasValue && !NativeMethods.IsHungAppWindow(targetOpt.Value))
    {
      target = targetOpt.Value;
      return true;
    }

    target = nint.Zero;
    return false;
  }

  private static DwmInsets GetWindowDwmInsets(nint hWnd, RECT? knownRect = null)
  {
    return TryGetWindowDwmInsets(hWnd, knownRect, out var insets) ? insets : default;
  }

  private static bool TryGetWindowDwmInsets(nint hWnd, RECT? knownRect, out DwmInsets insets)
  {
    insets = default;
    RECT winRect;
    if (knownRect.HasValue)
      winRect = knownRect.Value;
    else if (!NativeMethods.GetWindowRect(hWnd, out winRect))
      return false;

    if (NativeMethods.DwmGetWindowAttribute(
          hWnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS, out RECT frame, Marshal.SizeOf<RECT>()) != 0)
      return false;

    var left = frame.Left - winRect.Left;
    var top = frame.Top - winRect.Top;
    var right = winRect.Right - frame.Right;
    var bottom = winRect.Bottom - frame.Bottom;

    // Reject negative or implausibly large insets caused by DWM transitions or mismatched DPI metrics.
    if ((left is < 0 or > MaxDwmInset) ||
        (top is < 0 or > MaxDwmInset) ||
        (right is < 0 or > MaxDwmInset) ||
        (bottom is < 0 or > MaxDwmInset))
      return false;

    insets = new DwmInsets(left, top, right, bottom);
    return true;
  }

  private static bool TryGetMonitorWorkArea(nint monitor, out RECT workArea)
  {
    MONITORINFO info = new() { cbSize = Marshal.SizeOf<MONITORINFO>() };
    if ((monitor != nint.Zero) && NativeMethods.GetMonitorInfo(monitor, ref info))
    {
      workArea = info.rcWork;
      return true;
    }

    workArea = default;
    return false;
  }

  private static RECT GetWindowWorkArea(nint hWnd)
  {
    var monitor = NativeMethods.MonitorFromWindow(hWnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
    if (TryGetMonitorWorkArea(monitor, out var workArea)) return workArea;

    var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
    return new RECT { Left = wa.Left, Top = wa.Top, Right = wa.Right, Bottom = wa.Bottom };
  }

  private static bool HasReachedWindowState(nint hWnd, int state)
  {
    return state switch
    {
      NativeMethods.SW_SHOWNORMAL => !NativeMethods.IsIconic(hWnd) && !NativeMethods.IsZoomed(hWnd),
      NativeMethods.SW_MAXIMIZE => NativeMethods.IsZoomed(hWnd),
      _ => NativeMethods.IsWindowVisible(hWnd)
    };
  }

  private static nint? HasVisibleNonSystemState(nint hWnd, bool strict)
  {
    return (hWnd != nint.Zero) && NativeMethods.IsWindowVisible(hWnd) && !IsSystemWindow(hWnd, strict)
      ? hWnd
      : null;
  }

  // Strict mode (automatic rules) also excludes minimized, untitled, tool, and non-activatable non-app windows.
  private static bool IsSystemWindow(nint hWnd, bool strict = true)
  {
    if ((hWnd == nint.Zero) || !NativeMethods.IsWindowVisible(hWnd)) return true;
    if ((NativeMethods.GetAncestor(hWnd, NativeMethods.GA_ROOT) != hWnd) || IsWindowCloaked(hWnd)) return true;
    if (!TryGetWindowLong(hWnd, NativeMethods.GWL_EXSTYLE, out var exStyle)) return true;

    if (strict)
    {
      if (NativeMethods.IsIconic(hWnd)) return true;
      if (NativeMethods.GetWindowTextLength(hWnd) == 0) return true;
      if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0) return true;
      if (((exStyle & NativeMethods.WS_EX_NOACTIVATE) != 0) && ((exStyle & NativeMethods.WS_EX_APPWINDOW) == 0)) return true;
    }

    return IsSystemClass(hWnd);
  }

  private static bool IsSystemClass(nint hWnd)
  {
    Span<char> buffer = stackalloc char[257];
    var copied = NativeMethods.GetClassName(hWnd, ref MemoryMarshal.GetReference(buffer), buffer.Length);
    return (copied <= 0) || SystemClassesRegex().IsMatch(buffer[..copied]);
  }

  private static bool IsVirtualKeyPressed(int vkCode)
  {
    return (NativeMethods.GetAsyncKeyState(vkCode) & 0x8000) != 0;
  }

  private static bool IsWindowResizable(nint hWnd)
  {
    return (hWnd != nint.Zero) &&
           TryGetWindowLong(hWnd, NativeMethods.GWL_STYLE, out var style) &&
           ((style & NativeMethods.WS_THICKFRAME) != 0);
  }

  private static void NotifyFrameChanged(nint hWnd)
  {
    NativeMethods.SetWindowPos(
      hWnd, nint.Zero, 0, 0, 0, 0,
      NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_FRAMECHANGED);
  }

  private static bool SetTopMost(nint hWnd, bool topMost)
  {
    return NativeMethods.SetWindowPos(
      hWnd,
      topMost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST,
      0, 0, 0, 0,
      NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
  }

  private static void SetWindowBorderColor(nint hWnd, uint color)
  {
    _ = NativeMethods.DwmSetWindowAttribute(hWnd, NativeMethods.DWMWA_BORDER_COLOR, ref color, sizeof(uint));
  }

  private static bool TrySetTopMost(nint hWnd, bool topMost, out int style)
  {
    style = 0;
    if (!SetTopMost(hWnd, topMost)) return false;

    if (!TryGetWindowLong(hWnd, NativeMethods.GWL_EXSTYLE, out style))
    {
      if (topMost) SetTopMost(hWnd, false);
      return false;
    }

    return ((style & NativeMethods.WS_EX_TOPMOST) != 0) == topMost;
  }

  private static bool TryGetWindowLong(nint hWnd, int index, out int value)
  {
    // Clear last error because Win32 returns 0 both on failure and when the style value itself is 0.
    Marshal.SetLastPInvokeError(0);
    value = NativeMethods.GetWindowLong(hWnd, index);
    return (value != 0) || (Marshal.GetLastPInvokeError() == 0);
  }

  private static bool TrySetWindowLong(nint hWnd, int index, int newValue)
  {
    Marshal.SetLastPInvokeError(0);
    var prev = NativeMethods.SetWindowLong(hWnd, index, newValue);
    return (prev != 0) || (Marshal.GetLastPInvokeError() == 0);
  }
}
