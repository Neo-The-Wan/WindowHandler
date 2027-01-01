using System;
using System.Collections.Generic;

namespace WindowHandler;

internal sealed partial class WindowController
{
  /// <summary>
  /// Applies alpha opacity via <c>LWA_ALPHA</c>. Skips (returning <see langword="true"/>) layered windows that use color keying,
  /// lack alpha mode, or cannot be queried (e.g., <c>UpdateLayeredWindow</c>). Strips <c>WS_EX_LAYERED</c> at alpha 255
  /// only when added by this controller and not currently tracked as click-through.
  /// </summary>
  public bool SetWindowTrans(byte alpha, nint? hWnd)
  {
    if (!TryGetResponsiveTarget(hWnd, out var wnd)) return false;
    if (!TryGetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, out var exStyle) || !NativeMethods.IsWindow(wnd)) return false;

    var pid = GetWindowProcessId(wnd);
    if ((exStyle & NativeMethods.WS_EX_LAYERED) != 0)
    {
      if (!NativeMethods.GetLayeredWindowAttributes(wnd, out _, out var currentAlpha, out var flags)) return true;
      if (((flags & NativeMethods.LWA_ALPHA) == 0) || ((flags & NativeMethods.LWA_COLORKEY) != 0)) return true;

      var ownedByApp = _layeredByApp.TryGetValue(wnd, out var owner) && (owner.ProcessId == pid);
      var trackedClickThrough = _clickThroughWindows.TryGetValue(wnd, out var ctState) && (ctState.ProcessId == pid);
      if ((alpha == 255) &&
          (flags == NativeMethods.LWA_ALPHA) &&
          ownedByApp &&
          !trackedClickThrough &&
          TryRemoveLayeredStyle(wnd, exStyle))
      {
        _layeredByApp.Remove(wnd);
        return true;
      }

      return (currentAlpha == alpha) || NativeMethods.SetLayeredWindowAttributes(wnd, 0, alpha, NativeMethods.LWA_ALPHA);
    }

    if (alpha == 255) return true;
    if (!TrySetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_LAYERED)) return false;
    if (!TryGetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, out var newExStyle) || ((newExStyle & NativeMethods.WS_EX_LAYERED) == 0))
    {
      TrySetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, exStyle);
      NotifyFrameChanged(wnd);
      return false;
    }

    var applied = NativeMethods.SetLayeredWindowAttributes(wnd, 0, alpha, NativeMethods.LWA_ALPHA);
    if (applied)
      _layeredByApp[wnd] = new LayeredState(pid, CurrentTick);
    else
      TrySetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, exStyle);

    NotifyFrameChanged(wnd);
    return applied;
  }

  public nint? GetTrackedClickThroughWindow()
  {
    return GetTrackedWindow(_clickThroughWindows, static state => state.Order, static state => state.ProcessId);
  }

  public nint? GetTrackedOnTopWindow()
  {
    return GetTrackedWindow(_onTopWindows, static state => state.Order, static state => state.ProcessId);
  }

  /// <summary>
  /// Enables or disables click-through mode while snapshotting prior topmost, on-top tracking, layered ownership,
  /// and transparent style so disabling (or external style removal) restores the original state.
  /// </summary>
  public bool SetWindowClickThrough(bool enable, nint? hWnd)
  {
    return enable ? EnableClickThrough(hWnd) : DisableClickThrough(hWnd);
  }

  /// <summary>
  /// Toggles always-on-top tracking with a DWM border highlight without clearing pre-existing <c>WS_EX_TOPMOST</c>.
  /// Enabling on a click-through window reasserts topmost while preserving click-through tracking and border color.
  /// </summary>
  public bool SetWindowOnTop(bool onTop, nint? hWnd)
  {
    if (!onTop)
    {
      if (!TryGetTrackedWindow(_onTopWindows, hWnd, static state => state.ProcessId, out var target, out var hung))
        return !hung;

      var state = _onTopWindows[target];
      if (!state.WasTopMost && !TrySetTopMost(target, false, out _)) return false;

      _onTopWindows.Remove(target);
      SetWindowBorderColor(target, NativeMethods.DWMWA_COLOR_DEFAULT);
      return true;
    }

    if (!TryGetResponsiveTarget(hWnd, out var wnd)) return false;
    if (!NativeMethods.IsWindow(wnd)) return false;

    var pid = GetWindowProcessId(wnd);
    if (_onTopWindows.TryGetValue(wnd, out var existingOnTop))
    {
      if (existingOnTop.ProcessId == pid) return EnsureTopMostWithBorder(wnd, WindowOnTopColor);
      _onTopWindows.Remove(wnd);
    }

    if (_clickThroughWindows.TryGetValue(wnd, out var existingClickThrough))
    {
      if (existingClickThrough.ProcessId == pid) return EnsureTopMostWithBorder(wnd, WindowClickThroughColor);
      _clickThroughWindows.Remove(wnd);
    }

    if (!TryGetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, out var style)) return false;

    var wasTopMost = (style & NativeMethods.WS_EX_TOPMOST) != 0;
    if (!wasTopMost && !TrySetTopMost(wnd, true, out _)) return false;

    _trackedOrder++;
    _onTopWindows[wnd] = new OnTopState(_trackedOrder, pid, wasTopMost, CurrentTick);
    SetWindowBorderColor(wnd, WindowOnTopColor);
    return true;
  }

  private static bool EnsureTopMostWithBorder(nint wnd, uint borderColor)
  {
    if (!TryGetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, out var curStyle)) return false;
    if ((curStyle & NativeMethods.WS_EX_TOPMOST) != 0) return true;
    if (!TrySetTopMost(wnd, true, out _)) return false;

    SetWindowBorderColor(wnd, borderColor);
    return true;
  }

  private static nint? GetTrackedWindow<T>(
    Dictionary<nint, T> windows,
    Func<T, long> orderSelector,
    Func<T, uint> pidSelector)
  {
    if (windows.Count == 0) return null;

    // Prefer the topmost tracked window under the cursor, stopping at the first occluding non-system window.
    if (NativeMethods.GetCursorPos(out var mouse))
    {
      var hit = nint.Zero;
      NativeMethods.EnumWindows((cur, _) =>
      {
        if (!NativeMethods.IsWindowVisible(cur) || NativeMethods.IsIconic(cur) || IsWindowCloaked(cur)) return true;
        if (!NativeMethods.GetWindowRect(cur, out var rect)) return true;

        var insets = GetWindowDwmInsets(cur, rect);
        if ((mouse.X < (rect.Left + insets.Left)) || (mouse.X >= (rect.Right - insets.Right)) ||
            (mouse.Y < (rect.Top + insets.Top)) || (mouse.Y >= (rect.Bottom - insets.Bottom)))
          return true;

        if (windows.TryGetValue(cur, out var tracked) && IsSameWindow(cur, pidSelector(tracked)))
        {
          hit = cur;
          return false;
        }

        if (!IsSystemWindow(cur, strict: false) && IsOccludingWindow(cur))
          return false;

        return true;
      }, nint.Zero);

      if (hit != nint.Zero) return hit;
    }

    CleanWindowMap(windows, pidSelector);

    long lastOrder = -1;
    var lastWnd = nint.Zero;
    foreach (var (hWnd, value) in windows)
    {
      var order = orderSelector(value);
      if (!IsSameWindow(hWnd, pidSelector(value)) ||
          !NativeMethods.IsWindowVisible(hWnd) ||
          NativeMethods.IsIconic(hWnd) ||
          IsWindowCloaked(hWnd) ||
          (order <= lastOrder))
        continue;

      lastOrder = order;
      lastWnd = hWnd;
    }

    return lastWnd != nint.Zero ? lastWnd : null;
  }

  private static void RefreshTrackedWindows<T>(
    Dictionary<nint, T> windows,
    int requiredExStyle,
    uint borderColor,
    bool refreshBorders,
    Func<T, uint> pidSelector,
    bool ensureTopMost = false,
    Action<nint, T>? onDropped = null)
  {
    if (windows.Count == 0) return;

    CleanWindowMap(windows, pidSelector);
    List<(nint Hwnd, T State)>? toRemove = null;

    foreach (var (hWnd, state) in windows)
    {
      // Skip cloaked/hung windows so transient DWM states or stalled apps do not drop tracking.
      if (IsWindowCloaked(hWnd) || NativeMethods.IsHungAppWindow(hWnd)) continue;
      if (!TryGetWindowLong(hWnd, NativeMethods.GWL_EXSTYLE, out var exStyle)) continue;

      if ((exStyle & requiredExStyle) != requiredExStyle)
      {
        (toRemove ??= []).Add((hWnd, state));
      }
      else if (refreshBorders)
      {
        if (ensureTopMost && ((exStyle & NativeMethods.WS_EX_TOPMOST) == 0))
          SetTopMost(hWnd, true);

        SetWindowBorderColor(hWnd, borderColor);
      }
    }

    if (toRemove != null)
      foreach (var (hWnd, state) in toRemove)
      {
        windows.Remove(hWnd);
        if (onDropped != null)
          onDropped(hWnd, state);
        else
          SetWindowBorderColor(hWnd, NativeMethods.DWMWA_COLOR_DEFAULT);
      }
  }

  private static bool TryApplyClickThroughStyle(nint wnd, int style, bool currentTopMost)
  {
    var alreadyLayered = (style & NativeMethods.WS_EX_LAYERED) != 0;
    var alreadyTransparent = (style & NativeMethods.WS_EX_TRANSPARENT) != 0;
    var desiredStyle = alreadyLayered
      ? style | NativeMethods.WS_EX_TRANSPARENT
      : style | WindowClickThroughExStyle;

    void Rollback(bool restoreStyle)
    {
      if (restoreStyle)
      {
        TrySetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, style);
        NotifyFrameChanged(wnd);
      }

      if (!currentTopMost) SetTopMost(wnd, false);
    }

    if (!TrySetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, desiredStyle))
    {
      Rollback(restoreStyle: false);
      return false;
    }

    if (!TryGetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, out var newStyle))
    {
      Rollback(restoreStyle: true);
      return false;
    }

    if ((newStyle & WindowClickThroughExStyle) != WindowClickThroughExStyle)
    {
      var stripMask = ((!alreadyLayered && ((newStyle & NativeMethods.WS_EX_LAYERED) != 0)) ? NativeMethods.WS_EX_LAYERED : 0) |
                      ((!alreadyTransparent && ((newStyle & NativeMethods.WS_EX_TRANSPARENT) != 0)) ? NativeMethods.WS_EX_TRANSPARENT : 0);
      if (stripMask != 0)
      {
        TrySetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, newStyle & ~stripMask);
        NotifyFrameChanged(wnd);
      }

      if (!currentTopMost) SetTopMost(wnd, false);
      return false;
    }

    if (!alreadyLayered && !NativeMethods.SetLayeredWindowAttributes(wnd, 0, 255, NativeMethods.LWA_ALPHA))
    {
      Rollback(restoreStyle: true);
      return false;
    }

    NotifyFrameChanged(wnd);
    return true;
  }

  private static bool TryGetTrackedWindow<T>(
    Dictionary<nint, T> windows,
    nint? hWnd,
    Func<T, uint> pidSelector,
    out nint target,
    out bool hung)
  {
    target = nint.Zero;
    hung = false;
    if (!hWnd.HasValue || (hWnd.Value == nint.Zero)) return false;

    target = GetRootWindow(hWnd.Value);
    if (!windows.TryGetValue(target, out var state)) return false;

    if (!IsSameWindow(target, pidSelector(state)))
    {
      windows.Remove(target);
      return false;
    }

    hung = NativeMethods.IsHungAppWindow(target);
    return !hung;
  }

  private static bool TryRemoveLayeredStyle(nint hWnd, int exStyle)
  {
    if (!TrySetWindowLong(hWnd, NativeMethods.GWL_EXSTYLE, exStyle & ~NativeMethods.WS_EX_LAYERED)) return false;
    if (!TryGetWindowLong(hWnd, NativeMethods.GWL_EXSTYLE, out var updatedStyle) ||
        ((updatedStyle & NativeMethods.WS_EX_LAYERED) != 0))
      return false;

    NotifyFrameChanged(hWnd);
    return true;
  }

  private bool DisableClickThrough(nint? hWnd)
  {
    if (!TryGetTrackedWindow(_clickThroughWindows, hWnd, static state => state.ProcessId, out var target, out var hung))
      return !hung;
    if (!TryGetWindowLong(target, NativeMethods.GWL_EXSTYLE, out var exStyle)) return false;

    var state = _clickThroughWindows[target];
    var clearedTopMost = false;
    var isAlreadyNotTopMost = (exStyle & NativeMethods.WS_EX_TOPMOST) == 0;
    if (!state.WasTrackedOnTop && !state.WasTopMost && !isAlreadyNotTopMost)
    {
      if (!TrySetTopMost(target, false, out exStyle)) return false;
      clearedTopMost = true;
    }

    var mask = GetClickThroughCleanupMask(target, exStyle, state);
    if ((exStyle & mask) != 0)
    {
      if (!TrySetWindowLong(target, NativeMethods.GWL_EXSTYLE, exStyle & ~mask))
      {
        if (clearedTopMost) SetTopMost(target, true);
        return false;
      }

      if (!TryGetWindowLong(target, NativeMethods.GWL_EXSTYLE, out exStyle) ||
          (!state.WasTransparent && ((exStyle & NativeMethods.WS_EX_TRANSPARENT) != 0)))
      {
        NotifyFrameChanged(target);
        if (clearedTopMost) SetTopMost(target, true);
        return false;
      }

      NotifyFrameChanged(target);
    }

    if (!state.WasLayered)
      UpdateLayeredOwnershipAfterClickThrough(target, exStyle, state.ProcessId);

    _clickThroughWindows.Remove(target);
    RestoreFromClickThrough(target, state, topMostAlreadyCleared: clearedTopMost || isAlreadyNotTopMost);
    return true;
  }

  private bool EnableClickThrough(nint? hWnd)
  {
    if (!TryGetResponsiveTarget(hWnd, out var wnd)) return false;
    if (!NativeMethods.IsWindow(wnd)) return false;

    var pid = GetWindowProcessId(wnd);
    if (_clickThroughWindows.TryGetValue(wnd, out var existingClickThrough))
    {
      if (existingClickThrough.ProcessId == pid)
      {
        if (!TryGetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, out var curStyle)) return false;

        var isTopMost = (curStyle & NativeMethods.WS_EX_TOPMOST) != 0;
        var hasClickThroughStyle = (curStyle & WindowClickThroughExStyle) == WindowClickThroughExStyle;
        if (isTopMost && hasClickThroughStyle) return true;

        if (!isTopMost && !TrySetTopMost(wnd, true, out curStyle)) return false;
        var hadLayered = (curStyle & NativeMethods.WS_EX_LAYERED) != 0;
        if (((curStyle & WindowClickThroughExStyle) != WindowClickThroughExStyle) &&
            !TryApplyClickThroughStyle(wnd, curStyle, isTopMost))
          return false;

        if (!hadLayered && existingClickThrough.WasLayered)
          _clickThroughWindows[wnd] = existingClickThrough with { WasLayered = false, Tick = CurrentTick };

        SetWindowBorderColor(wnd, WindowClickThroughColor);
        return true;
      }

      _clickThroughWindows.Remove(wnd);
    }

    if (!TryGetWindowLong(wnd, NativeMethods.GWL_EXSTYLE, out var style)) return false;

    var wasTrackedOnTop = _onTopWindows.TryGetValue(wnd, out var onTopState) && (onTopState.ProcessId == pid);
    if (!wasTrackedOnTop) _onTopWindows.Remove(wnd);

    var currentTopMost = (style & NativeMethods.WS_EX_TOPMOST) != 0;
    var priorTopMost = wasTrackedOnTop ? onTopState.WasTopMost : currentTopMost;
    var ownedLayered = _layeredByApp.TryGetValue(wnd, out var owner) && (owner.ProcessId == pid);
    var wasLayered = ((style & NativeMethods.WS_EX_LAYERED) != 0) && !ownedLayered;
    var wasTransparent = (style & NativeMethods.WS_EX_TRANSPARENT) != 0;

    if (!currentTopMost && !TrySetTopMost(wnd, true, out style)) return false;

    if (((style & WindowClickThroughExStyle) != WindowClickThroughExStyle) &&
        !TryApplyClickThroughStyle(wnd, style, currentTopMost))
      return false;

    _trackedOrder++;
    _clickThroughWindows[wnd] = new ClickThroughState(_trackedOrder, pid, priorTopMost, wasTrackedOnTop, wasLayered, wasTransparent, CurrentTick);
    _onTopWindows.Remove(wnd);
    SetWindowBorderColor(wnd, WindowClickThroughColor);
    return true;
  }

  private void OnClickThroughDropped(nint target, ClickThroughState state)
  {
    var topMostAlreadyCleared = false;
    if (TryGetWindowLong(target, NativeMethods.GWL_EXSTYLE, out var exStyle))
    {
      var mask = GetClickThroughCleanupMask(target, exStyle, state);
      if (((exStyle & mask) != 0) && TrySetWindowLong(target, NativeMethods.GWL_EXSTYLE, exStyle & ~mask))
      {
        NotifyFrameChanged(target);
        if (TryGetWindowLong(target, NativeMethods.GWL_EXSTYLE, out var updatedExStyle))
          exStyle = updatedExStyle;
      }

      topMostAlreadyCleared = (exStyle & NativeMethods.WS_EX_TOPMOST) == 0;
      if (!state.WasLayered)
        UpdateLayeredOwnershipAfterClickThrough(target, exStyle, state.ProcessId);
    }

    RestoreFromClickThrough(target, state, topMostAlreadyCleared);
  }

  private static int GetClickThroughCleanupMask(nint target, int exStyle, ClickThroughState state)
  {
    // Strip WS_EX_LAYERED only if we added it and opacity is still default 255 (preserve user translucency).
    var stripLayered = !state.WasLayered &&
                       ((exStyle & NativeMethods.WS_EX_LAYERED) != 0) &&
                       NativeMethods.GetLayeredWindowAttributes(target, out _, out var alpha, out var flags) &&
                       (flags == NativeMethods.LWA_ALPHA) &&
                       (alpha == 255);

    return (stripLayered ? NativeMethods.WS_EX_LAYERED : 0) |
           (state.WasTransparent ? 0 : NativeMethods.WS_EX_TRANSPARENT);
  }

  private void RestoreFromClickThrough(nint target, ClickThroughState state, bool topMostAlreadyCleared = false)
  {
    if (!IsSameWindow(target, state.ProcessId)) return;

    var keepOnTop = state.WasTrackedOnTop
      ? !TryGetWindowLong(target, NativeMethods.GWL_EXSTYLE, out var exStyle) ||
        ((exStyle & NativeMethods.WS_EX_TOPMOST) != 0)
      : !topMostAlreadyCleared && !state.WasTopMost && !TrySetTopMost(target, false, out _);

    if (keepOnTop)
    {
      _trackedOrder++;
      _onTopWindows[target] = new OnTopState(_trackedOrder, state.ProcessId, state.WasTopMost, CurrentTick);
      SetWindowBorderColor(target, WindowOnTopColor);
      return;
    }

    SetWindowBorderColor(target, NativeMethods.DWMWA_COLOR_DEFAULT);
  }

  private void UpdateLayeredOwnershipAfterClickThrough(nint target, int exStyle, uint processId)
  {
    // Transfer layered ownership so returning to alpha 255 later can strip WS_EX_LAYERED.
    if (((exStyle & NativeMethods.WS_EX_LAYERED) != 0) &&
        NativeMethods.GetLayeredWindowAttributes(target, out _, out _, out var flags) &&
        (flags == NativeMethods.LWA_ALPHA))
      _layeredByApp[target] = new LayeredState(processId, CurrentTick);
    else
      _layeredByApp.Remove(target);
  }
}
