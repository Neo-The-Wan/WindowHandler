using System;
using System.Collections.Generic;

namespace WindowHandler;

internal sealed partial class WindowController
{
  /// <summary>
  /// Positions and optionally sizes the target within its monitor work area, compensating for DWM frame insets.
  /// Restores maximized or minimized windows asynchronously via <c>ShowWindowAsync</c> and queues a pending restore-snap
  /// unless <see cref="SuppressRestoreSnap"/> is set.
  /// </summary>
  public bool SnapWindow(nint? hWnd, double? wRatio, double? hRatio, double alignX, double alignY)
  {
    if (!TryGetResponsiveTarget(hWnd, out var target)) return false;

    if (SuppressRestoreSnap && (NativeMethods.IsZoomed(target) || NativeMethods.IsIconic(target)))
      return true;

    nint? monitorOpt = !NativeMethods.IsIconic(target)
      ? NativeMethods.MonitorFromWindow(target, NativeMethods.MONITOR_DEFAULTTONEAREST)
      : null;

    _pendingStateTransitions.Remove(target);
    _failedRestoreSnaps.Remove(target);
    CancelPendingSnapHoldFor(target);

    if (NativeMethods.IsZoomed(target) || NativeMethods.IsIconic(target))
    {
      if (!NativeMethods.ShowWindowAsync(target, NativeMethods.SW_SHOWNORMAL)) return false;
      if (!HasReachedWindowState(target, NativeMethods.SW_SHOWNORMAL))
      {
        _transitionOrder++;
        _pendingRestoreSnaps[target] = new PendingRestoreSnap(
          _transitionOrder, target, GetWindowProcessId(target), wRatio, hRatio, alignX, alignY, monitorOpt, Environment.TickCount64, NextApplyTick: 0, CurrentTick);
        return true;
      }
    }

    _pendingRestoreSnaps.Remove(target);
    return ApplySnap(target, wRatio, hRatio, alignX, alignY, monitorOpt);
  }

  /// <summary>Toggles maximize/restore asynchronously; returns <see langword="true"/> as a no-op when the window lacks <c>WS_MAXIMIZEBOX</c>.</summary>
  public bool ToggleMaximizeWindow(nint? hWnd)
  {
    if (!TryGetResponsiveTarget(hWnd, out var target)) return false;

    _pendingRestoreSnaps.Remove(target);
    _failedRestoreSnaps.Remove(target);
    CancelPendingSnapHoldFor(target);

    int desiredState;
    if (NativeMethods.IsZoomed(target))
      desiredState = NativeMethods.SW_SHOWNORMAL;
    else if (!TryGetWindowLong(target, NativeMethods.GWL_STYLE, out var style))
      return false;
    else if ((style & NativeMethods.WS_MAXIMIZEBOX) != 0)
      desiredState = NativeMethods.SW_MAXIMIZE;
    else
      return true;

    if (!NativeMethods.ShowWindowAsync(target, desiredState)) return false;

    if (HasReachedWindowState(target, desiredState))
    {
      _pendingStateTransitions.Remove(target);
    }
    else
    {
      _transitionOrder++;
      _pendingStateTransitions[target] = new PendingStateTransition(
        _transitionOrder, GetWindowProcessId(target), desiredState, Environment.TickCount64, CurrentTick);
    }

    return true;
  }

  /// <summary>
  /// Snaps immediately when given an explicit handle. For global hotkeys on resizable windows while Ctrl and
  /// <paramref name="vkCode"/> remain held, defers the snap by 500 ms so holding scales by <see cref="VkHoldRatio"/>
  /// and releasing early performs the normal snap; absorbs key repeat via cooldown after a hold completes.
  /// </summary>
  public bool SnapHoldWindow(nint? hWnd, int vkCode, double wRatio, double hRatio, double alignX, double alignY)
  {
    if (hWnd.HasValue && (hWnd.Value != nint.Zero))
      return SnapWindow(hWnd, wRatio, hRatio, alignX, alignY);

    if ((vkCode == _lastHoldVirtualKey) && ((Environment.TickCount64 - _lastHoldTimestamp) < VkHoldCooldownMs)) return true;

    PendingSnapHold? pendingToFlush = null;
    if (_pendingSnapHold.HasValue)
    {
      var pending = _pendingSnapHold.Value;
      _pendingSnapHold = null;

      if (pending.WaitingForRelease)
      {
        _lastHoldVirtualKey = pending.VkCode;
        _lastHoldTimestamp = Environment.TickCount64;
        if (pending.VkCode == vkCode) return true;
      }
      else if (IsSameWindow(pending.Target, pending.ProcessId))
      {
        pendingToFlush = pending;
      }
    }

    var target = GetWindowHandle(strict: false);
    if (pendingToFlush.HasValue && (!target.HasValue || (pendingToFlush.Value.Target != target.Value)))
    {
      var pending = pendingToFlush.Value;
      SnapWindow(pending.Target, pending.WRatio, pending.HRatio, pending.AlignX, pending.AlignY);
    }

    if (!target.HasValue) return false;

    if (!IsWindowResizable(target.Value) ||
        !IsVirtualKeyPressed(NativeMethods.VK_CONTROL) ||
        !IsVirtualKeyPressed(vkCode))
      return SnapWindow(target.Value, wRatio, hRatio, alignX, alignY);

    _pendingSnapHold = new PendingSnapHold(
      target.Value,
      GetWindowProcessId(target.Value),
      vkCode,
      wRatio,
      hRatio,
      alignX,
      alignY,
      Environment.TickCount64,
      WaitingForRelease: false,
      CurrentTick);
    return true;
  }

  private static bool ApplySnap(nint target, double? wRatio, double? hRatio, double alignX, double alignY, nint? monitorOpt)
  {
    var workArea = monitorOpt.HasValue && TryGetMonitorWorkArea(monitorOpt.Value, out var monitorWorkArea)
      ? monitorWorkArea
      : GetWindowWorkArea(target);

    if (!IsWindowResizable(target))
    {
      wRatio = null;
      hRatio = null;
    }

    var waW = workArea.Width;
    var waH = workArea.Height;
    int? initW = wRatio.HasValue ? RoundToInt(waW * wRatio.Value) : null;
    int? initH = hRatio.HasValue ? RoundToInt(waH * hRatio.Value) : null;

    var startMonitor = NativeMethods.MonitorFromWindow(target, NativeMethods.MONITOR_DEFAULTTONEAREST);
    var insets = GetWindowDwmInsets(target);
    var estInitW = initW;
    var estInitH = initH;
    if ((!estInitW.HasValue || !estInitH.HasValue) && NativeMethods.GetWindowRect(target, out var curRect))
    {
      estInitW ??= curRect.Width - insets.Horizontal;
      estInitH ??= curRect.Height - insets.Vertical;
    }

    int? initX = estInitW.HasValue ? RoundToInt((waW - estInitW.Value) * alignX) : null;
    int? initY = estInitH.HasValue ? RoundToInt((waH - estInitH.Value) * alignY) : null;

    var winPos = MoveWindow(initX, initY, initW, initH, workArea, insets, target);
    if (!winPos.HasValue) return false;

    var newInsets = TryGetWindowDwmInsets(target, knownRect: null, out var measuredInsets) ? measuredInsets : insets;
    var endMonitor = NativeMethods.MonitorFromWindow(target, NativeMethods.MONITOR_DEFAULTTONEAREST);
    var sizeMismatch = (initW.HasValue && (winPos.Value.Width != initW.Value)) ||
                       (initH.HasValue && (winPos.Value.Height != initH.Value));
    // Re-measure after the first move in case crossing monitors (DPI change) altered DWM frame insets or clamping.
    if ((newInsets != insets) || ((endMonitor != startMonitor) && sizeMismatch))
    {
      winPos = MoveWindow(null, null, initW, initH, workArea, newInsets, target);
      if (!winPos.HasValue) return false;
    }

    var finalX = RoundToInt((waW - winPos.Value.Width) * alignX);
    var finalY = RoundToInt((waH - winPos.Value.Height) * alignY);
    if ((winPos.Value.X != (workArea.Left + finalX)) || (winPos.Value.Y != (workArea.Top + finalY)))
      return MoveWindow(finalX, finalY, null, null, workArea, newInsets, target).HasValue;

    return true;
  }

  private static RectBox? MoveWindow(
    int? x,
    int? y,
    int? width,
    int? height,
    RECT workArea,
    DwmInsets? insetsOpt,
    nint? hWnd)
  {
    if (!TryGetResponsiveTarget(hWnd, out var target)) return null;

    var insets = insetsOpt ?? GetWindowDwmInsets(target);

    if (!IsWindowResizable(target))
    {
      width = null;
      height = null;
    }

    var hasPos = x.HasValue || y.HasValue;
    var hasSize = width.HasValue || height.HasValue;
    if (hasPos || hasSize)
    {
      if (!NativeMethods.GetWindowRect(target, out var cur)) return null;

      var targetX = x.HasValue ? workArea.Left + x.Value - insets.Left : cur.Left;
      var targetY = y.HasValue ? workArea.Top + y.Value - insets.Top : cur.Top;
      var targetW = width.HasValue ? width.Value + insets.Horizontal : cur.Width;
      var targetH = height.HasValue ? height.Value + insets.Vertical : cur.Height;

      var flags = NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE;
      if (!hasPos) flags |= NativeMethods.SWP_NOMOVE;
      if (!hasSize) flags |= NativeMethods.SWP_NOSIZE;

      if (!NativeMethods.SetWindowPos(target, nint.Zero, targetX, targetY, targetW, targetH, flags)) return null;
    }

    if (!NativeMethods.GetWindowRect(target, out var updated)) return null;

    return new RectBox(
      updated.Left + insets.Left,
      updated.Top + insets.Top,
      updated.Width - insets.Horizontal,
      updated.Height - insets.Vertical);
  }

  private static int RoundToInt(double value)
  {
    return (int)Math.Round(value, MidpointRounding.AwayFromZero);
  }

  private void CancelPendingSnapHoldFor(nint target)
  {
    if (_pendingSnapHold is { WaitingForRelease: false } hold && (hold.Target == target))
      _pendingSnapHold = null;
  }

  private void PollPendingRestoreSnaps()
  {
    if (_pendingRestoreSnaps.Count == 0) return;

    var now = Environment.TickCount64;
    List<nint>? toRemove = null;
    List<PendingRestoreSnap>? toApply = null;
    List<(nint Target, PendingRestoreSnap Pending)>? toUpdate = null;

    foreach (var (target, pending) in _pendingRestoreSnaps)
    {
      if (!IsSameWindow(target, pending.ProcessId))
      {
        (toRemove ??= []).Add(target);
        continue;
      }

      if (IsWindowCloaked(target))
      {
        // Pause the timeout budget while DWM-cloaked (e.g., virtual desktop switch), capped at MaxCloakedPauseMs.
        if (pending.CloakedSinceTick == 0)
          (toUpdate ??= []).Add((target, pending with { CloakedSinceTick = now }));
        else if ((now - pending.CloakedSinceTick) >= MaxCloakedPauseMs)
          MarkRestoreFailed(target, pending);

        continue;
      }

      var activePending = pending;
      if (pending.CloakedSinceTick != 0)
      {
        var pausedMs = now - pending.CloakedSinceTick;
        activePending = pending with
        {
          StartTick = pending.StartTick + pausedMs,
          NextApplyTick = pending.NextApplyTick > 0 ? pending.NextApplyTick + pausedMs : 0,
          CloakedSinceTick = 0
        };
        (toUpdate ??= []).Add((target, activePending));
      }

      var hung = NativeMethods.IsHungAppWindow(target);
      if (!hung && HasReachedWindowState(target, NativeMethods.SW_SHOWNORMAL) && (now >= activePending.NextApplyTick))
        (toApply ??= []).Add(activePending);
      else if ((now - activePending.StartTick) >= WindowStateTimeoutMs)
        MarkRestoreFailed(target, activePending);
    }

    if (toRemove != null)
      foreach (var target in toRemove) _pendingRestoreSnaps.Remove(target);

    if (toUpdate != null)
      foreach (var (target, updated) in toUpdate) _pendingRestoreSnaps[target] = updated;

    if (toApply == null) return;

    foreach (var pending in toApply)
    {
      if (!IsCurrent(pending)) continue;

      var applied = ApplySnap(pending.Target, pending.WRatio, pending.HRatio, pending.AlignX, pending.AlignY, pending.Monitor);
      // Re-check identity/order in case a re-entrant call or destroy event replaced this pending entry.
      if (!IsCurrent(pending)) continue;

      if (applied)
      {
        _failedRestoreSnaps.Remove(pending.Target);
        _pendingRestoreSnaps.Remove(pending.Target);
        continue;
      }

      if (!IsSameWindow(pending.Target, pending.ProcessId))
      {
        _pendingRestoreSnaps.Remove(pending.Target);
        continue;
      }

      var afterApply = Environment.TickCount64;
      if ((afterApply - pending.StartTick) >= WindowStateTimeoutMs)
      {
        _failedRestoreSnaps[pending.Target] = new FailedRestoreSnap(pending.Order, pending.ProcessId, CurrentTick);
        _pendingRestoreSnaps.Remove(pending.Target);
      }
      else
      {
        _pendingRestoreSnaps[pending.Target] = pending with { NextApplyTick = afterApply + RestoreApplyRetryDelayMs };
      }
    }

    bool IsCurrent(PendingRestoreSnap pending) =>
      _pendingRestoreSnaps.TryGetValue(pending.Target, out var current) &&
      (current.Order == pending.Order) &&
      (current.ProcessId == pending.ProcessId);

    void MarkRestoreFailed(nint target, PendingRestoreSnap pending)
    {
      _failedRestoreSnaps[target] = new FailedRestoreSnap(pending.Order, pending.ProcessId, CurrentTick);
      (toRemove ??= []).Add(target);
    }
  }

  private void PollPendingStateTransitions()
  {
    if (_pendingStateTransitions.Count == 0) return;

    var now = Environment.TickCount64;
    List<nint>? toRemove = null;
    List<(nint Target, PendingStateTransition Pending)>? toUpdate = null;
    foreach (var (target, pending) in _pendingStateTransitions)
    {
      if (!IsSameWindow(target, pending.ProcessId) || HasReachedWindowState(target, pending.TargetState))
      {
        (toRemove ??= []).Add(target);
        continue;
      }

      if (IsWindowCloaked(target))
      {
        // Pause the timeout budget while DWM-cloaked (e.g., virtual desktop switch), capped at MaxCloakedPauseMs.
        if (pending.CloakedSinceTick == 0)
          (toUpdate ??= []).Add((target, pending with { CloakedSinceTick = now }));
        else if ((now - pending.CloakedSinceTick) >= MaxCloakedPauseMs)
          (toRemove ??= []).Add(target);

        continue;
      }

      var activePending = pending;
      if (pending.CloakedSinceTick != 0)
      {
        activePending = pending with
        {
          StartTick = pending.StartTick + (now - pending.CloakedSinceTick),
          CloakedSinceTick = 0
        };
        (toUpdate ??= []).Add((target, activePending));
      }

      if ((now - activePending.StartTick) >= WindowStateTimeoutMs)
        (toRemove ??= []).Add(target);
    }

    if (toUpdate != null)
      foreach (var (target, updated) in toUpdate) _pendingStateTransitions[target] = updated;

    if (toRemove != null)
      foreach (var target in toRemove) _pendingStateTransitions.Remove(target);
  }

  private void PollPendingSnapHold()
  {
    if (!_pendingSnapHold.HasValue) return;

    var hold = _pendingSnapHold.Value;
    var vkPressed = IsVirtualKeyPressed(hold.VkCode);

    if (hold.WaitingForRelease)
    {
      if (!vkPressed)
      {
        _lastHoldVirtualKey = hold.VkCode;
        _lastHoldTimestamp = Environment.TickCount64;
        _pendingSnapHold = null;
      }

      return;
    }

    if (!IsSameWindow(hold.Target, hold.ProcessId))
    {
      _pendingSnapHold = null;
      return;
    }

    if (!vkPressed || !IsVirtualKeyPressed(NativeMethods.VK_CONTROL))
    {
      _pendingSnapHold = null;
      SnapWindow(hold.Target, hold.WRatio, hold.HRatio, hold.AlignX, hold.AlignY);
      return;
    }

    if ((Environment.TickCount64 - hold.StartTick) >= VkHoldDelayMs)
    {
      _pendingSnapHold = hold with { WaitingForRelease = true };
      SnapWindow(hold.Target, hold.WRatio * VkHoldRatio, hold.HRatio * VkHoldRatio, hold.AlignX, hold.AlignY);
    }
  }
}
