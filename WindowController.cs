using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace WindowHandler;

/// <summary>
/// Manages snapping, async state transitions, opacity, always-on-top, and click-through state for Win32 windows.
/// Not thread-safe; all methods must run on the UI (STA) thread.
/// </summary>
internal sealed partial class WindowController
{
  private const int MaxDwmInset = 64;
  private const int VkHoldCooldownMs = 125;
  private const int VkHoldDelayMs = 500;
  internal const double VkHoldRatio = 2.0 / 3.0;
  private const uint WindowClickThroughColor = 0x0000FF00; // Win32 COLORREF (BGR): green
  private const uint WindowOnTopColor = 0x0000A5FF;        // Win32 COLORREF (BGR): orange
  private const int WindowClickThroughExStyle = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT;
  private const int WindowStateTimeoutMs = 1000;
  private const int RestoreApplyRetryDelayMs = 100;
  internal const int MaxCloakedPauseMs = 30_000;
  private const uint MaxStaleDestroyAgeMs = 3_600_000;

  [GeneratedRegex(
    @"^(?:Progman|WorkerW|Shell_(?:Secondary)?TrayWnd|" +
    @"Windows\.UI\.Core\.CoreWindow|MultitaskingViewFrame|XamlExplorerHostIslandWindow|" +
    @"NotifyIconOverflowWindow|TopLevelWindowForOverflowXamlIsland|TaskListThumbnailWnd|" +
    @"#32768|tooltips_class32|" +
    @"ForegroundStaging|ApplicationManager_DesktopShellWindow)$")]
  private static partial Regex SystemClassesRegex();

  private readonly Dictionary<nint, ClickThroughState> _clickThroughWindows = new();
  private readonly Dictionary<nint, OnTopState> _onTopWindows = new();
  private readonly Dictionary<nint, PendingRestoreSnap> _pendingRestoreSnaps = new();
  private readonly Dictionary<nint, PendingStateTransition> _pendingStateTransitions = new();
  private readonly Dictionary<nint, FailedRestoreSnap> _failedRestoreSnaps = new();
  private readonly Dictionary<nint, LayeredState> _layeredByApp = new();

  private long _trackedOrder;
  private long _transitionOrder;
  private long _lastHoldTimestamp;
  private int _lastHoldVirtualKey;
  private PendingSnapHold? _pendingSnapHold;

  /// <summary>Non-zero wrapping 32-bit tick counter matching Win32 <c>dwmsEventTime</c>; reserves <c>0</c> as the unset sentinel.</summary>
  internal static uint CurrentTick
  {
    get
    {
      var tick = unchecked((uint)Environment.TickCount64);
      return tick != 0 ? tick : 1u;
    }
  }

  /// <summary>When <see langword="true"/>, <see cref="SnapWindow"/> skips restoring maximized or minimized windows and reports success.</summary>
  internal bool SuppressRestoreSnap { get; set; }

  internal bool HasPendingWindowTransition(nint hWnd)
  {
    return _pendingRestoreSnaps.ContainsKey(hWnd) || _pendingStateTransitions.ContainsKey(hWnd);
  }

  /// <summary>Returns the highest pending transition order ID for <paramref name="hWnd"/>, or <c>0</c> if no restore-snap or state transition is queued.</summary>
  internal long GetPendingTransitionId(nint hWnd)
  {
    long id = 0;
    if (_pendingRestoreSnaps.TryGetValue(hWnd, out var restore)) id = restore.Order;
    if (_pendingStateTransitions.TryGetValue(hWnd, out var state) && (state.Order > id)) id = state.Order;
    return id;
  }

  internal bool HasPendingRestoreSnap(nint hWnd) => _pendingRestoreSnaps.ContainsKey(hWnd);

  internal void CancelPendingWindowTransitions(nint hWnd)
  {
    _pendingRestoreSnaps.Remove(hWnd);
    _pendingStateTransitions.Remove(hWnd);
    _failedRestoreSnaps.Remove(hWnd);
  }

  /// <summary>Consumes a recorded restore-snap failure if it matches <paramref name="processId"/> and optional <paramref name="transitionOrder"/>.</summary>
  internal bool TryConsumeFailedRestore(nint hWnd, uint processId, long transitionOrder = 0)
  {
    if (!_failedRestoreSnaps.Remove(hWnd, out var failed)) return false;
    return (failed.ProcessId == processId) && ((transitionOrder == 0) || (failed.Order == transitionOrder));
  }

  public void PollPendingOperations()
  {
    PollPendingSnapHold();
    PollPendingStateTransitions();
    PollPendingRestoreSnaps();
  }

  public void RefreshTrackedWindows(bool refreshBorders)
  {
    List<nint>? staleLayered = null;
    foreach (var (hWnd, state) in _layeredByApp)
    {
      if (!IsSameWindow(hWnd, state.ProcessId) ||
          (!IsWindowCloaked(hWnd) &&
           !NativeMethods.IsHungAppWindow(hWnd) &&
           TryGetWindowLong(hWnd, NativeMethods.GWL_EXSTYLE, out var exStyle) &&
           ((exStyle & NativeMethods.WS_EX_LAYERED) == 0)))
        (staleLayered ??= []).Add(hWnd);
    }

    if (staleLayered != null)
      foreach (var hWnd in staleLayered) _layeredByApp.Remove(hWnd);

    CleanWindowMap(_failedRestoreSnaps, static state => state.ProcessId);

    RefreshTrackedWindows(
      _clickThroughWindows,
      WindowClickThroughExStyle,
      WindowClickThroughColor,
      refreshBorders,
      static state => state.ProcessId,
      ensureTopMost: true,
      onDropped: OnClickThroughDropped);
    RefreshTrackedWindows(
      _onTopWindows,
      NativeMethods.WS_EX_TOPMOST,
      WindowOnTopColor,
      refreshBorders,
      static state => state.ProcessId);
  }

  internal void OnWindowDestroyed(nint hWnd, uint eventTime = 0)
  {
    var isLiveHandle = (eventTime != 0) && NativeMethods.IsWindow(hWnd);
    RemoveOnDestroy(_clickThroughWindows, hWnd, eventTime, isLiveHandle, static state => state.Tick);
    RemoveOnDestroy(_onTopWindows, hWnd, eventTime, isLiveHandle, static state => state.Tick);
    RemoveOnDestroy(_layeredByApp, hWnd, eventTime, isLiveHandle, static state => state.Tick);
    RemoveOnDestroy(_pendingRestoreSnaps, hWnd, eventTime, isLiveHandle, static state => state.Tick);
    RemoveOnDestroy(_pendingStateTransitions, hWnd, eventTime, isLiveHandle, static state => state.Tick);
    RemoveOnDestroy(_failedRestoreSnaps, hWnd, eventTime, isLiveHandle, static state => state.Tick);
    if (_pendingSnapHold is { Target: var target, Tick: var tick } &&
        (target == hWnd) &&
        ShouldClearOnDestroy(isLiveHandle, tick, eventTime))
      _pendingSnapHold = null;
  }

  /// <summary>
  /// Returns <see langword="true"/> if a destroy event should clear state recorded at <paramref name="recordTick"/>.
  /// Preserves live handles whose <paramref name="eventTime"/> predates the record (stale event after handle reuse),
  /// while still clearing on missing timestamps or differences beyond <see cref="MaxStaleDestroyAgeMs"/>.
  /// </summary>
  internal static bool ShouldClearOnDestroy(bool isLiveHandle, uint recordTick, uint eventTime)
  {
    if (!isLiveHandle || (eventTime == 0) || (recordTick == 0)) return true;

    var diff = unchecked((int)(eventTime - recordTick));
    return (diff > 0) || (unchecked((uint)-diff) > MaxStaleDestroyAgeMs);
  }

  internal static void RemoveOnDestroy<T>(
    Dictionary<nint, T> map,
    nint hWnd,
    uint eventTime,
    bool isLiveHandle,
    Func<T, uint> tickSelector)
  {
    if (map.TryGetValue(hWnd, out var state) && ShouldClearOnDestroy(isLiveHandle, tickSelector(state), eventTime))
      map.Remove(hWnd);
  }

  private readonly record struct ClickThroughState(
    long Order,
    uint ProcessId,
    bool WasTopMost,
    bool WasTrackedOnTop,
    bool WasLayered,
    bool WasTransparent,
    uint Tick = 0);

  private readonly record struct DwmInsets(int Left, int Top, int Right, int Bottom)
  {
    public int Horizontal => Left + Right;
    public int Vertical => Top + Bottom;
  }

  private readonly record struct FailedRestoreSnap(long Order, uint ProcessId, uint Tick = 0);

  private readonly record struct LayeredState(uint ProcessId, uint Tick = 0);

  private readonly record struct OnTopState(long Order, uint ProcessId, bool WasTopMost, uint Tick = 0);

  private readonly record struct PendingRestoreSnap(
    long Order,
    nint Target,
    uint ProcessId,
    double? WRatio,
    double? HRatio,
    double AlignX,
    double AlignY,
    nint? Monitor,
    long StartTick,
    long NextApplyTick = 0,
    uint Tick = 0,
    long CloakedSinceTick = 0);

  private readonly record struct PendingStateTransition(
    long Order,
    uint ProcessId,
    int TargetState,
    long StartTick,
    uint Tick = 0,
    long CloakedSinceTick = 0);

  private readonly record struct PendingSnapHold(
    nint Target,
    uint ProcessId,
    int VkCode,
    double WRatio,
    double HRatio,
    double AlignX,
    double AlignY,
    long StartTick,
    bool WaitingForRelease,
    uint Tick = 0);

  private readonly record struct RectBox(int X, int Y, int Width, int Height);
}
