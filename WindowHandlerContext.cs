using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace WindowHandler;

/// <summary>
/// Application context hosting global hotkeys, the tray icon, the <c>EVENT_OBJECT_DESTROY</c> hook,
/// the polling timer, and automatic JSON rule evaluation on the UI (STA) thread.
/// </summary>
internal sealed class WindowHandlerContext : ApplicationContext
{
  internal const string TrayToolTipSummary =
    "(Ctrl+[Numpad])\n" +
    "0-9:Snap(Hold:2/3)\n" +
    "*:Center | /:3/4 | .:Max\n" +
    "+:Top | -:Click-Thru(+Alt:Off)\n" +
    "+Alt 0-9:Alpha(0=100%)";

  private const int WindowBorderRefreshInterval = 4;
  private const int WindowCreateDelayMs = 25;
  internal const int MaxNotifyIconTextLength = 127;
  internal const int MaxRuleRetries = 10;
  internal const int RuleRetryDelayMs = 50;
  internal const int MaxFailedRestoreRetries = 2;

  private static readonly SnapPreset[] SnapPresets =
  [
    new(0x60, "Ctrl+Numpad0", "NumpadCtrl0", 1.0, 1.0, 0.5, 0.5),
    new(0x61, "Ctrl+Numpad1", "NumpadCtrl1", 0.5, 0.5, 0.0, 1.0),
    new(0x62, "Ctrl+Numpad2", "NumpadCtrl2", 1.0, 0.5, 0.5, 1.0),
    new(0x63, "Ctrl+Numpad3", "NumpadCtrl3", 0.5, 0.5, 1.0, 1.0),
    new(0x64, "Ctrl+Numpad4", "NumpadCtrl4", 0.5, 1.0, 0.0, 0.5),
    new(0x65, "Ctrl+Numpad5", "NumpadCtrl5", 0.5, 0.5, 0.5, 0.5),
    new(0x66, "Ctrl+Numpad6", "NumpadCtrl6", 0.5, 1.0, 1.0, 0.5),
    new(0x67, "Ctrl+Numpad7", "NumpadCtrl7", 0.5, 0.5, 0.0, 0.0),
    new(0x68, "Ctrl+Numpad8", "NumpadCtrl8", 1.0, 0.5, 0.5, 0.0),
    new(0x69, "Ctrl+Numpad9", "NumpadCtrl9", 0.5, 0.5, 1.0, 0.0),
  ];

  private readonly string _appName;
  private readonly WindowController _controller = new();
  private readonly HotkeyBinding[] _bindings;
  private readonly Dictionary<string, Func<nint?, bool>> _handlers;
  private readonly Dictionary<int, Action> _hotkeyActions = new();
  private readonly List<WindowRule> _windowDefinitions;
  private readonly Dictionary<nint, TrackedWindowState> _trackedWindows = new();
  private readonly Dictionary<nint, UnmatchedWindowState> _unmatchedWindowTitles = new();
  private readonly Dictionary<nint, PendingRuleRetry> _pendingRuleRetries = new();

  private readonly HotkeyWindow? _hotkeyWindow;
  private readonly NotifyIcon? _notifyIcon;
  private readonly Icon? _customIcon;
  private readonly System.Windows.Forms.Timer? _timer;
  private readonly NativeMethods.WinEventProc? _winEventProc;
  private nint _winEventHook;

  private int _borderRefreshCounter;
  private long _pendingTimestamp;
  private uint _pendingWndTick;
  private nint _pendingWnd;
  private string _pendingTitle = string.Empty;

  /// <summary><see langword="true"/> if startup succeeded; <see langword="false"/> when hotkey registration failed (already reported via <see cref="MessageBox"/>).</summary>
  public bool Initialized { get; }

  internal WindowController Controller => _controller;

  /// <summary>Test-only constructor that skips Win32 resources (hotkey window, tray icon, timer, and WinEvent hook).</summary>
  internal WindowHandlerContext(string appName, List<WindowRule> windowDefinitions)
  {
    _appName = appName;
    _bindings = BuildBindings(_controller);
    _handlers = BuildHandlers(_controller, _bindings);
    _windowDefinitions = windowDefinitions;
  }

  public WindowHandlerContext(string appName)
  {
    _appName = appName;
    _bindings = BuildBindings(_controller);
    _handlers = BuildHandlers(_controller, _bindings);
    _windowDefinitions = [];

    try
    {
      _hotkeyWindow = new HotkeyWindow(id =>
      {
        if (_hotkeyActions.TryGetValue(id, out var action)) action();
      });

      try
      {
        if (!string.IsNullOrEmpty(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
          _customIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
      }
      catch
      {
        _customIcon = null;
      }

      var tooltip = TruncateNotifyIconText($"{_appName} {TrayToolTipSummary}");

      _notifyIcon = new NotifyIcon
      {
        Icon = _customIcon ?? SystemIcons.Application,
        Text = tooltip
      };

      _timer = new System.Windows.Forms.Timer { Interval = WindowCreateDelayMs };
      _timer.Tick += (_, _) => ActiveWindowHandler();

      _windowDefinitions = WindowRuleLoader.Load(
        Path.Combine(AppContext.BaseDirectory, $"{_appName}.json"),
        _appName,
        _handlers);

      if (!RegisterHotkeys()) return;

      _winEventProc = OnWinEvent;
      _winEventHook = NativeMethods.SetWinEventHook(
        NativeMethods.EVENT_OBJECT_DESTROY,
        NativeMethods.EVENT_OBJECT_DESTROY,
        nint.Zero,
        _winEventProc,
        idProcess: 0,
        idThread: 0,
        NativeMethods.WINEVENT_OUTOFCONTEXT);
      if (_winEventHook == nint.Zero)
        Trace.TraceWarning("SetWinEventHook(EVENT_OBJECT_DESTROY) failed; falling back to polling cleanup.");

      _notifyIcon.Visible = true;
      _timer.Start();
      Initialized = true;
    }
    catch
    {
      Dispose(disposing: true);
      throw;
    }
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing)
    {
      if (_winEventHook != nint.Zero)
      {
        var hook = _winEventHook;
        _winEventHook = nint.Zero;
        NativeMethods.UnhookWinEvent(hook);
      }

      _timer?.Stop();
      _timer?.Dispose();
      if (_notifyIcon != null)
      {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
      }

      _customIcon?.Dispose();
      _hotkeyWindow?.Dispose();
    }

    base.Dispose(disposing);
  }

  /// <summary>Truncates text to <see cref="MaxNotifyIconTextLength"/> without splitting a trailing UTF-16 surrogate pair.</summary>
  internal static string TruncateNotifyIconText(string text)
  {
    if (text.Length <= MaxNotifyIconTextLength) return text;

    var length = MaxNotifyIconTextLength;
    if (char.IsHighSurrogate(text[length - 1])) length--;
    return text[..length];
  }

  internal static HotkeyBinding[] BuildBindings(WindowController controller)
  {
    const uint ctrl = NativeMethods.MOD_CONTROL;
    const uint ctrlAlt = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT;

    return
    [
      .. SnapPresets.Select(p => new HotkeyBinding(
        ctrl, p.VirtualKey, p.Label, p.HandlerName, h => controller.SnapHoldWindow(h, (int)p.VirtualKey, p.WRatio, p.HRatio, p.AlignX, p.AlignY))),
      new(ctrl,    0x6A, "Ctrl+NumpadMult",    "NumpadCtrlMult",   h => controller.SnapWindow(h, null, null, 0.5, 0.5)),
      new(ctrl,    0x6F, "Ctrl+NumpadDiv",     "NumpadCtrlDiv",    h => controller.SnapWindow(h, 0.75, 0.75, 0.5, 0.5)),
      new(ctrl,    0x6E, "Ctrl+NumpadDot",     "NumpadCtrlDot",    controller.ToggleMaximizeWindow),
      new(ctrl,    0x6B, "Ctrl+NumpadAdd",     "NumpadCtrlAdd",    h => controller.SetWindowOnTop(true, h)),
      new(ctrlAlt, 0x6B, "Ctrl+Alt+NumpadAdd", "NumpadCtrlAltAdd", h => controller.SetWindowOnTop(false, h ?? controller.GetTrackedOnTopWindow())),
      new(ctrl,    0x6D, "Ctrl+NumpadSub",     "NumpadCtrlSub",    h => controller.SetWindowClickThrough(true, h)),
      new(ctrlAlt, 0x6D, "Ctrl+Alt+NumpadSub", "NumpadCtrlAltSub", h => controller.SetWindowClickThrough(false, h ?? controller.GetTrackedClickThroughWindow())),
      new(ctrlAlt, 0x60, "Ctrl+Alt+Numpad0",   "NumpadCtrlAlt0",   h => controller.SetWindowTrans(255, h)),
      new(ctrlAlt, 0x61, "Ctrl+Alt+Numpad1",   "NumpadCtrlAlt1",   h => controller.SetWindowTrans(26, h)),
      new(ctrlAlt, 0x62, "Ctrl+Alt+Numpad2",   "NumpadCtrlAlt2",   h => controller.SetWindowTrans(51, h)),
      new(ctrlAlt, 0x63, "Ctrl+Alt+Numpad3",   "NumpadCtrlAlt3",   h => controller.SetWindowTrans(77, h)),
      new(ctrlAlt, 0x64, "Ctrl+Alt+Numpad4",   "NumpadCtrlAlt4",   h => controller.SetWindowTrans(102, h)),
      new(ctrlAlt, 0x65, "Ctrl+Alt+Numpad5",   "NumpadCtrlAlt5",   h => controller.SetWindowTrans(128, h)),
      new(ctrlAlt, 0x66, "Ctrl+Alt+Numpad6",   "NumpadCtrlAlt6",   h => controller.SetWindowTrans(153, h)),
      new(ctrlAlt, 0x67, "Ctrl+Alt+Numpad7",   "NumpadCtrlAlt7",   h => controller.SetWindowTrans(179, h)),
      new(ctrlAlt, 0x68, "Ctrl+Alt+Numpad8",   "NumpadCtrlAlt8",   h => controller.SetWindowTrans(204, h)),
      new(ctrlAlt, 0x69, "Ctrl+Alt+Numpad9",   "NumpadCtrlAlt9",   h => controller.SetWindowTrans(230, h)),
    ];
  }

  /// <summary>Builds the handler map from hotkey bindings plus rule-only <c>*Hold</c> variants scaled by <see cref="WindowController.VkHoldRatio"/>.</summary>
  internal static Dictionary<string, Func<nint?, bool>> BuildHandlers(WindowController controller, HotkeyBinding[] bindings)
  {
    var handlers = bindings.ToDictionary(b => b.HandlerName, b => b.Action, StringComparer.Ordinal);
    foreach (var preset in SnapPresets)
    {
      var wRatio = preset.WRatio * WindowController.VkHoldRatio;
      var hRatio = preset.HRatio * WindowController.VkHoldRatio;
      handlers[$"{preset.HandlerName}Hold"] = h => controller.SnapWindow(h, wRatio, hRatio, preset.AlignX, preset.AlignY);
    }

    return handlers;
  }

  private bool RegisterHotkeys()
  {
    for (var i = 0; i < _bindings.Length; i++)
    {
      var binding = _bindings[i];
      var id = i + 1;
      if (_hotkeyWindow == null || !_hotkeyWindow.Register(id, binding.Modifiers | NativeMethods.MOD_NOREPEAT, binding.VirtualKey))
      {
        MessageBox.Show(
          $"Activation hotkey '{binding.Label}' already set!",
          _appName,
          MessageBoxButtons.OK,
          MessageBoxIcon.Error);
        return false;
      }

      var callback = binding.Action;
      _hotkeyActions[id] = () => callback(null);
    }

    return true;
  }

  /// <summary>
  /// Clears context and controller tracking for <paramref name="hWnd"/>, guarding live reused handles
  /// against stale events via <paramref name="eventTime"/>.
  /// </summary>
  internal void OnWindowDestroyed(nint hWnd, uint eventTime = 0)
  {
    var isLiveHandle = (eventTime != 0) && NativeMethods.IsWindow(hWnd);
    WindowController.RemoveOnDestroy(_trackedWindows, hWnd, eventTime, isLiveHandle, static state => state.Tick);
    WindowController.RemoveOnDestroy(_unmatchedWindowTitles, hWnd, eventTime, isLiveHandle, static state => state.Tick);
    WindowController.RemoveOnDestroy(_pendingRuleRetries, hWnd, eventTime, isLiveHandle, static state => state.Tick);
    if ((_pendingWnd == hWnd) && WindowController.ShouldClearOnDestroy(isLiveHandle, _pendingWndTick, eventTime))
      ResetPendingDebounce();

    _controller.OnWindowDestroyed(hWnd, eventTime);
  }

  private void OnWinEvent(
    nint hWinEventHook,
    uint eventType,
    nint hwnd,
    int idObject,
    int idChild,
    uint idEventThread,
    uint dwmsEventTime)
  {
    if ((_winEventHook == nint.Zero) ||
        (eventType != NativeMethods.EVENT_OBJECT_DESTROY) ||
        (idObject != NativeMethods.OBJID_WINDOW) ||
        (idChild != NativeMethods.CHILDID_SELF) ||
        (hwnd == nint.Zero))
      return;

    OnWindowDestroyed(hwnd, dwmsEventTime);
  }

  private void ActiveWindowHandler()
  {
    _controller.PollPendingOperations();

    var refreshBorders = ++_borderRefreshCounter >= WindowBorderRefreshInterval;
    if (refreshBorders) _borderRefreshCounter = 0;

    _controller.RefreshTrackedWindows(refreshBorders);

    if (_windowDefinitions.Count > 0) ProcessActiveWindowRules(cleanupMaps: refreshBorders);
  }

  internal bool IsWindowTracked(nint hWnd) => _trackedWindows.ContainsKey(hWnd);

  internal bool HasPendingRuleRetry(nint hWnd) => _pendingRuleRetries.ContainsKey(hWnd);

  internal void MarkWindowTracked(nint hWnd, uint processId) =>
    _trackedWindows[hWnd] = new TrackedWindowState(processId, WindowController.CurrentTick);

  internal void MarkWindowUnmatched(nint hWnd, uint processId, string title) =>
    _unmatchedWindowTitles[hWnd] = new UnmatchedWindowState(processId, title, WindowController.CurrentTick);

  /// <summary>
  /// Fast path skipping full title allocation when the foreground root window is already tracked
  /// or previously unmatched with an unchanged PID and title.
  /// </summary>
  internal bool TryShortCircuitKnownWindow(nint fgWnd)
  {
    if (fgWnd == nint.Zero) return false;

    var fgRoot = WindowController.GetRootWindow(fgWnd);
    var pid = WindowController.GetWindowProcessId(fgRoot);
    if (_trackedWindows.TryGetValue(fgRoot, out var tracked) && (tracked.ProcessId == pid))
    {
      ResetPendingDebounce();
      return true;
    }

    if (_unmatchedWindowTitles.TryGetValue(fgRoot, out var unmatched) &&
        (unmatched.ProcessId == pid) &&
        WindowController.IsWindowTitleEqual(fgRoot, unmatched.Title))
    {
      ResetPendingDebounce();
      return true;
    }

    return false;
  }

  private void ProcessActiveWindowRules(bool cleanupMaps)
  {
    if (cleanupMaps)
    {
      WindowController.CleanWindowMap(_trackedWindows, static state => state.ProcessId);
      WindowController.CleanWindowMap(_unmatchedWindowTitles, static state => state.ProcessId);
      WindowController.CleanWindowMap(_pendingRuleRetries, static state => state.ProcessId);
    }

    ProcessPendingRuleRetries();

    if (TryShortCircuitKnownWindow(NativeMethods.GetForegroundWindow()))
      return;

    var activeWnd = WindowController.GetWindowHandle(strict: true);
    if (!activeWnd.HasValue)
    {
      ResetPendingDebounce();
      return;
    }

    var hActive = activeWnd.Value;
    var pid = WindowController.GetWindowProcessId(hActive);
    if (_trackedWindows.TryGetValue(hActive, out var tracked))
    {
      if (tracked.ProcessId == pid)
      {
        ResetPendingDebounce();
        return;
      }

      _trackedWindows.Remove(hActive);
    }

    if (_pendingRuleRetries.TryGetValue(hActive, out var retry))
    {
      if (retry.ProcessId != pid)
      {
        _pendingRuleRetries.Remove(hActive);
      }
      else
      {
        ResetPendingDebounce();
        return;
      }
    }

    var title = WindowController.GetWindowTitle(hActive);
    if (_unmatchedWindowTitles.TryGetValue(hActive, out var unmatched))
    {
      if ((unmatched.ProcessId == pid) && string.Equals(title, unmatched.Title, StringComparison.Ordinal))
      {
        ResetPendingDebounce();
        return;
      }

      if (unmatched.ProcessId != pid) _unmatchedWindowTitles.Remove(hActive);
    }

    if ((_pendingWnd != hActive) || !string.Equals(_pendingTitle, title, StringComparison.Ordinal))
    {
      _pendingWnd = hActive;
      _pendingTitle = title;
      _pendingTimestamp = Environment.TickCount64;
      _pendingWndTick = WindowController.CurrentTick;
      return;
    }

    if ((Environment.TickCount64 - _pendingTimestamp) < WindowCreateDelayMs) return;

    ResetPendingDebounce();
    EvaluateActiveWindowRule(hActive, pid, title);
  }

  private void EvaluateActiveWindowRule(nint hActive, uint pid, string title)
  {
    List<Func<nint?, bool>>? matchedActions = null;
    foreach (var rule in _windowDefinitions)
      if (rule.Matcher.IsMatch(hActive, title))
        (matchedActions ??= []).AddRange(rule.Actions);

    if (matchedActions == null)
    {
      _unmatchedWindowTitles[hActive] = new UnmatchedWindowState(pid, title, WindowController.CurrentTick);
      return;
    }

    _unmatchedWindowTitles.Remove(hActive);
    if (!WindowController.IsSameWindow(hActive, pid) ||
        !NativeMethods.IsWindowVisible(hActive) ||
        NativeMethods.IsIconic(hActive) ||
        WindowController.IsWindowCloaked(hActive))
      return;

    ExecuteRuleActions(hActive, pid, matchedActions, attempts: 1);
  }

  private void ResetPendingDebounce()
  {
    _pendingWnd = nint.Zero;
    _pendingWndTick = 0;
    _pendingTitle = string.Empty;
  }

  /// <summary>
  /// Advances due rule retries using a snapshot to tolerate re-entrant mutations and destroy events.
  /// Stops retrying and marks windows tracked when minimized, hidden, or cloaked past <see cref="WindowController.MaxCloakedPauseMs"/>.
  /// </summary>
  internal void ProcessPendingRuleRetries()
  {
    if (_pendingRuleRetries.Count == 0) return;

    List<(nint Hwnd, PendingRuleRetry Retry)> snapshot = new(_pendingRuleRetries.Count);
    foreach (var (hWnd, retry) in _pendingRuleRetries)
      snapshot.Add((hWnd, retry));

    foreach (var (hWnd, snapshotRetry) in snapshot)
    {
      if (!_pendingRuleRetries.TryGetValue(hWnd, out var retry) || (retry.ProcessId != snapshotRetry.ProcessId))
        continue;

      if (!WindowController.IsSameWindow(hWnd, retry.ProcessId))
      {
        _pendingRuleRetries.Remove(hWnd);
        continue;
      }

      if (!NativeMethods.IsWindowVisible(hWnd) || NativeMethods.IsIconic(hWnd))
      {
        _pendingRuleRetries.Remove(hWnd);
        _controller.CancelPendingWindowTransitions(hWnd);
        MarkWindowTracked(hWnd, retry.ProcessId);
        continue;
      }

      if (WindowController.IsWindowCloaked(hWnd))
      {
        var now = Environment.TickCount64;
        if (retry.CloakedSinceTick == 0)
          _pendingRuleRetries[hWnd] = retry with { CloakedSinceTick = now };
        else if ((now - retry.CloakedSinceTick) >= WindowController.MaxCloakedPauseMs)
        {
          _pendingRuleRetries.Remove(hWnd);
          _controller.CancelPendingWindowTransitions(hWnd);
          MarkWindowTracked(hWnd, retry.ProcessId);
        }

        continue;
      }

      if (retry.CloakedSinceTick != 0)
        _pendingRuleRetries[hWnd] = retry with { CloakedSinceTick = 0 };

      ProcessPendingRuleRetry(hWnd, retry.ProcessId);
    }
  }

  internal void ProcessPendingRuleRetry(nint hWnd, uint processId, bool forceDue = false)
  {
    if (!_pendingRuleRetries.TryGetValue(hWnd, out var retry)) return;
    if (_controller.HasPendingWindowTransition(hWnd) || (!forceDue && (Environment.TickCount64 < retry.NextRetryTick)))
      return;

    var nextAttempt = retry.Attempts + 1;
    if ((retry.PendingTransitionAction != null) &&
        _controller.TryConsumeFailedRestore(hWnd, processId, retry.PendingTransitionOrder))
    {
      var failedRestores = retry.FailedRestores + 1;
      if (failedRestores >= MaxFailedRestoreRetries)
      {
        if (retry.Actions.Count > 0)
        {
          ExecuteRuleActions(hWnd, processId, retry.Actions, nextAttempt, failedRestores);
        }
        else
        {
          _pendingRuleRetries.Remove(hWnd);
          MarkWindowTracked(hWnd, processId);
        }

        return;
      }

      ScheduleRuleRetry(hWnd, processId, [retry.PendingTransitionAction, .. retry.Actions], nextAttempt, failedRestores);
      return;
    }

    ExecuteRuleActions(hWnd, processId, retry.Actions, nextAttempt, retry.FailedRestores);
  }

  private void ScheduleRuleRetry(nint hWnd, uint processId, List<Func<nint?, bool>> remaining, int attempts, int failedRestores = 0)
  {
    if (attempts >= MaxRuleRetries)
    {
      _pendingRuleRetries.Remove(hWnd);
      MarkWindowTracked(hWnd, processId);
      return;
    }

    _pendingRuleRetries[hWnd] = new PendingRuleRetry(
      processId,
      remaining,
      attempts,
      Environment.TickCount64 + RuleRetryDelayMs,
      PendingTransitionAction: null,
      failedRestores,
      PendingTransitionOrder: 0,
      WindowController.CurrentTick);
  }

  /// <summary>
  /// Executes rule actions sequentially, resuming from the first failure or pausing when an action initiates
  /// a new async window transition (ignoring pre-existing transitions on the same handle) without consuming a retry attempt.
  /// After <see cref="MaxFailedRestoreRetries"/>, temporarily suppresses restore-snaps so follow-up actions still run.
  /// </summary>
  internal void ExecuteRuleActions(nint hWnd, uint processId, List<Func<nint?, bool>> actions, int attempts, int failedRestores = 0)
  {
    List<Func<nint?, bool>>? remaining = null;
    Func<nint?, bool>? pendingTransitionAction = null;
    long pendingTransitionOrder = 0;
    var previousSuppress = _controller.SuppressRestoreSnap;
    if (failedRestores >= MaxFailedRestoreRetries)
      _controller.SuppressRestoreSnap = true;
    try
    {
      for (var i = 0; i < actions.Count; i++)
      {
        var beforeTransition = _controller.GetPendingTransitionId(hWnd);
        if (!actions[i](hWnd))
        {
          remaining = actions.GetRange(i, actions.Count - i);
          break;
        }

        var afterTransition = _controller.GetPendingTransitionId(hWnd);
        if ((afterTransition != 0) && (afterTransition != beforeTransition))
        {
          remaining = (i + 1) < actions.Count ? actions.GetRange(i + 1, actions.Count - (i + 1)) : [];
          pendingTransitionAction = actions[i];
          pendingTransitionOrder = afterTransition;
          break;
        }
      }
    }
    finally
    {
      _controller.SuppressRestoreSnap = previousSuppress;
    }

    if (pendingTransitionAction != null)
    {
      _pendingRuleRetries[hWnd] = new PendingRuleRetry(
        processId,
        remaining!,
        Math.Max(0, attempts - 1),
        Environment.TickCount64,
        pendingTransitionAction,
        failedRestores,
        pendingTransitionOrder,
        WindowController.CurrentTick);
    }
    else if (remaining == null)
    {
      _pendingRuleRetries.Remove(hWnd);
      MarkWindowTracked(hWnd, processId);
    }
    else
    {
      ScheduleRuleRetry(hWnd, processId, remaining, attempts, failedRestores);
    }
  }

  private readonly record struct PendingRuleRetry(
    uint ProcessId,
    List<Func<nint?, bool>> Actions,
    int Attempts,
    long NextRetryTick,
    Func<nint?, bool>? PendingTransitionAction,
    int FailedRestores = 0,
    long PendingTransitionOrder = 0,
    uint Tick = 0,
    long CloakedSinceTick = 0);

  private readonly record struct SnapPreset(
    uint VirtualKey,
    string Label,
    string HandlerName,
    double WRatio,
    double HRatio,
    double AlignX,
    double AlignY);

  private readonly record struct TrackedWindowState(uint ProcessId, uint Tick = 0);

  private readonly record struct UnmatchedWindowState(uint ProcessId, string Title, uint Tick = 0);
}
