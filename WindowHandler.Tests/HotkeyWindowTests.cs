using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Xunit;

namespace WindowHandler.Tests;

public sealed class HotkeyWindowTests
{
  [DllImport("user32.dll")]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

  [Fact]
  public void HotkeyWindow_DispatchesWmHotkeyAndDisposesIdempotently()
  {
    int? receivedId = null;
    using var window = new HotkeyWindow(id => receivedId = id);

    Assert.NotEqual(nint.Zero, window.Handle);
    SendMessage(window.Handle, NativeMethods.WM_HOTKEY, 42, nint.Zero);
    Assert.Equal(42, receivedId);

    window.Dispose();
    Assert.Equal(nint.Zero, window.Handle);
    window.Dispose();
  }

  [Fact]
  public void HotkeyWindow_RegisterReturnsFalseForInvalidModifiers()
  {
    using var window = new HotkeyWindow(_ => { });
    Assert.False(window.Register(1, 0xFFFF, 0xFF));
  }

  [Fact]
  public void HotkeyWindow_RegisterAndDisposeSucceedForAvailableHotkey()
  {
    using var window = new HotkeyWindow(_ => { });
    const uint modifiers = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT;
    uint registeredVk = 0;
    for (uint vk = 0x7F; vk <= 0x87; vk++)
    {
      if (window.Register(1, modifiers, vk))
      {
        registeredVk = vk;
        break;
      }
    }

    Assert.NotEqual(0u, registeredVk);
    window.Dispose();
    Assert.Equal(nint.Zero, window.Handle);

    using var secondWindow = new HotkeyWindow(_ => { });
    Assert.True(secondWindow.Register(1, modifiers, registeredVk));
  }

  [Fact]
  public void WinEventHook_LibraryImportReceivesDestroyEventAndUnhooksCleanly()
  {
    RunOnSta(() =>
    {
      var destroyedTarget = nint.Zero;
      var observedDestroy = false;
      NativeMethods.WinEventProc proc = (_, eventType, hwnd, idObject, idChild, _, _) =>
      {
        if ((eventType == NativeMethods.EVENT_OBJECT_DESTROY) &&
            (idObject == NativeMethods.OBJID_WINDOW) &&
            (idChild == NativeMethods.CHILDID_SELF) &&
            (hwnd == destroyedTarget))
          observedDestroy = true;
      };

      var hook = NativeMethods.SetWinEventHook(
        NativeMethods.EVENT_OBJECT_DESTROY,
        NativeMethods.EVENT_OBJECT_DESTROY,
        nint.Zero,
        proc,
        idProcess: (uint)Environment.ProcessId,
        idThread: 0,
        NativeMethods.WINEVENT_OUTOFCONTEXT);
      Assert.NotEqual(nint.Zero, hook);
      var unhooked = false;
      try
      {
        using var form = new Form { Text = "HookTest", ShowInTaskbar = false };
        form.Show();
        Application.DoEvents();
        destroyedTarget = form.Handle;
        form.Close();
        Application.DoEvents();
        Assert.True(observedDestroy);
      }
      finally
      {
        unhooked = NativeMethods.UnhookWinEvent(hook);
        GC.KeepAlive(proc);
      }

      Assert.True(unhooked);
    });
  }

  [Fact]
  public void ContextBindings_HaveUniqueHotkeysAndHandlerNamesAndTooltipFitsLimit()
  {
    var bindings = WindowHandlerContext.BuildBindings(new WindowController());

    Assert.NotEmpty(bindings);

    HashSet<(uint Modifiers, uint VirtualKey)> keys = [];
    HashSet<string> names = new(StringComparer.Ordinal);
    foreach (var binding in bindings)
    {
      Assert.True(keys.Add((binding.Modifiers, binding.VirtualKey)), $"Duplicate hotkey '{binding.Label}'.");
      Assert.True(names.Add(binding.HandlerName), $"Duplicate handler '{binding.HandlerName}'.");
      Assert.False(string.IsNullOrWhiteSpace(binding.Label));
      Assert.NotNull(binding.Action);
    }

    var defaultTooltip = $"WindowHandler {WindowHandlerContext.TrayToolTipSummary}";
    Assert.InRange(defaultTooltip.Length, 1, WindowHandlerContext.MaxNotifyIconTextLength);
  }

  [Fact]
  public void HotkeyWindow_RegisterReturnsFalseAfterDispose()
  {
    var window = new HotkeyWindow(_ => { });
    window.Dispose();

    Assert.False(window.Register(1, NativeMethods.MOD_CONTROL, 0x65));
  }

  [Fact]
  public void TruncateNotifyIconText_PreservesLimitAndDoesNotSplitSurrogatePair()
  {
    var exact = new string('a', WindowHandlerContext.MaxNotifyIconTextLength);
    Assert.Equal(exact, WindowHandlerContext.TruncateNotifyIconText(exact));

    var withBoundarySurrogate = new string('a', WindowHandlerContext.MaxNotifyIconTextLength - 1) + "😀";
    var truncated = WindowHandlerContext.TruncateNotifyIconText(withBoundarySurrogate);
    Assert.Equal(WindowHandlerContext.MaxNotifyIconTextLength - 1, truncated.Length);
    Assert.False(char.IsHighSurrogate(truncated[^1]));
  }

  [Fact]
  public void RuleLoop_ShortCircuitsKnownForegroundWindowAndDetectsPidOrTitleChange()
  {
    RunOnSta(() =>
    {
      using var form = new Form { Text = "ShortCircuit", ShowInTaskbar = false };
      form.Show();
      Application.DoEvents();
      var pid = WindowController.GetWindowProcessId(form.Handle);

      using var context = new WindowHandlerContext("TestApp", []);
      Assert.False(context.TryShortCircuitKnownWindow(nint.Zero));
      Assert.False(context.TryShortCircuitKnownWindow(form.Handle));

      context.MarkWindowUnmatched(form.Handle, pid, "ShortCircuit");
      Assert.True(context.TryShortCircuitKnownWindow(form.Handle));
      form.Text = "ShortCircuit Updated";
      Assert.False(context.TryShortCircuitKnownWindow(form.Handle));
      context.MarkWindowUnmatched(form.Handle, pid + 1, form.Text);
      Assert.False(context.TryShortCircuitKnownWindow(form.Handle));

      context.MarkWindowTracked(form.Handle, pid + 1);
      Assert.False(context.TryShortCircuitKnownWindow(form.Handle));
      context.MarkWindowTracked(form.Handle, pid);
      Assert.True(context.TryShortCircuitKnownWindow(form.Handle));
    });
  }

  [Fact]
  public void RuleLoop_RetriesFromFailedActionWithoutRerunningSucceededOnes()
  {
    using var context = new WindowHandlerContext("TestApp", []);
    const nint hWnd = 1234;
    const uint pid = 56;
    var firstCalls = 0;
    var secondCalls = 0;

    List<Func<nint?, bool>> actions =
    [
      _ => { firstCalls++; return true; },
      _ => { secondCalls++; return secondCalls >= 2; }
    ];

    context.ExecuteRuleActions(hWnd, pid, actions, attempts: 1);

    Assert.Equal(1, firstCalls);
    Assert.Equal(1, secondCalls);
    Assert.True(context.HasPendingRuleRetry(hWnd));
    Assert.False(context.IsWindowTracked(hWnd));

    context.ProcessPendingRuleRetry(hWnd, pid);
    Assert.Equal(1, secondCalls);

    context.ProcessPendingRuleRetry(hWnd, pid, forceDue: true);
    Assert.Equal(1, firstCalls);
    Assert.Equal(2, secondCalls);
    Assert.False(context.HasPendingRuleRetry(hWnd));
    Assert.True(context.IsWindowTracked(hWnd));
  }

  [Fact]
  public void RuleLoop_StopsRetryingAfterMaxAttemptsAndTracksWindow()
  {
    using var context = new WindowHandlerContext("TestApp", []);
    const nint hWnd = 4321;
    const uint pid = 78;
    var calls = 0;

    context.ExecuteRuleActions(hWnd, pid, [_ => { calls++; return false; }], attempts: 1);
    for (var i = 1; i < WindowHandlerContext.MaxRuleRetries; i++)
    {
      Assert.True(context.HasPendingRuleRetry(hWnd));
      Assert.False(context.IsWindowTracked(hWnd));
      context.ProcessPendingRuleRetry(hWnd, pid, forceDue: true);
    }

    Assert.Equal(WindowHandlerContext.MaxRuleRetries, calls);
    Assert.False(context.HasPendingRuleRetry(hWnd));
    Assert.True(context.IsWindowTracked(hWnd));
  }

  [Fact]
  public void RuleLoop_WaitsForActionInitiatedTransitionBeforeRunningNextAction()
  {
    RunOnSta(() =>
    {
      using var form = new Form { Text = "RuleTransition", ShowInTaskbar = false };
      form.Show();
      Application.DoEvents();
      var pid = WindowController.GetWindowProcessId(form.Handle);
      var followUpCalls = 0;

      using var context = new WindowHandlerContext("TestApp", []);
      List<Func<nint?, bool>> actions =
      [
        h => context.Controller.ToggleMaximizeWindow(h),
        _ => { followUpCalls++; return true; }
      ];

      context.ExecuteRuleActions(form.Handle, pid, actions, attempts: 1);
      Assert.True(context.Controller.HasPendingWindowTransition(form.Handle));
      Assert.Equal(0, followUpCalls);
      Assert.True(context.HasPendingRuleRetry(form.Handle));

      context.ProcessPendingRuleRetry(form.Handle, pid, forceDue: true);
      Assert.Equal(0, followUpCalls);

      var start = Environment.TickCount64;
      while (context.Controller.HasPendingWindowTransition(form.Handle) && ((Environment.TickCount64 - start) < 2000))
      {
        context.Controller.PollPendingOperations();
        Application.DoEvents();
        Thread.Sleep(10);
      }

      context.ProcessPendingRuleRetry(form.Handle, pid, forceDue: true);

      Assert.Equal(1, followUpCalls);
      Assert.False(context.HasPendingRuleRetry(form.Handle));
      Assert.True(context.IsWindowTracked(form.Handle));
    });
  }

  [Fact]
  public void RuleLoop_DoesNotPauseOnUnrelatedPreExistingTransition()
  {
    RunOnSta(() =>
    {
      using var form = new Form { Text = "PreExistingTransition", ShowInTaskbar = false };
      form.Show();
      Application.DoEvents();
      var pid = WindowController.GetWindowProcessId(form.Handle);
      var calls = 0;

      using var context = new WindowHandlerContext("TestApp", []);
      Assert.True(context.Controller.ToggleMaximizeWindow(form.Handle));

      List<Func<nint?, bool>> actions =
      [
        _ => { calls++; return true; },
        _ => { calls++; return true; }
      ];

      context.ExecuteRuleActions(form.Handle, pid, actions, attempts: 1);

      Assert.Equal(2, calls);
      Assert.False(context.HasPendingRuleRetry(form.Handle));
      Assert.True(context.IsWindowTracked(form.Handle));
    });
  }

  [Fact]
  public void RuleLoop_ProcessPendingRuleRetries_AdvancesDueEntriesAndPrunesStaleHandles()
  {
    RunOnSta(() =>
    {
      using var form = new Form { Text = "BgRetry", ShowInTaskbar = false };
      form.Show();
      Application.DoEvents();
      var pid = WindowController.GetWindowProcessId(form.Handle);

      const nint staleHandle = 999999;
      var calls = 0;

      using var context = new WindowHandlerContext("TestApp", []);
      context.ExecuteRuleActions(staleHandle, processId: 1, [_ => false], attempts: 1);
      context.ExecuteRuleActions(form.Handle, pid, [_ => { calls++; return calls >= 2; }], attempts: 1);

      Assert.True(context.HasPendingRuleRetry(staleHandle));
      Assert.True(context.HasPendingRuleRetry(form.Handle));
      Assert.Equal(1, calls);

      Thread.Sleep(WindowHandlerContext.RuleRetryDelayMs + 40);
      context.ProcessPendingRuleRetries();

      Assert.False(context.HasPendingRuleRetry(staleHandle));
      Assert.False(context.IsWindowTracked(staleHandle));
      Assert.Equal(2, calls);
      Assert.False(context.HasPendingRuleRetry(form.Handle));
      Assert.True(context.IsWindowTracked(form.Handle));
    });
  }

  [Fact]
  public void RuleLoop_ProcessPendingRuleRetries_StopsRetryingMinimizedOrHiddenWindows()
  {
    RunOnSta(() =>
    {
      using var minimized = new Form { Text = "MinRetry", ShowInTaskbar = false };
      using var hidden = new Form { Text = "HiddenRetry", ShowInTaskbar = false };
      minimized.Show();
      hidden.Show();
      Application.DoEvents();

      var minPid = WindowController.GetWindowProcessId(minimized.Handle);
      var hiddenPid = WindowController.GetWindowProcessId(hidden.Handle);
      var minCalls = 0;
      var hiddenCalls = 0;

      using var context = new WindowHandlerContext("TestApp", []);
      context.ExecuteRuleActions(minimized.Handle, minPid, [_ => { minCalls++; return false; }], attempts: 1);
      context.ExecuteRuleActions(hidden.Handle, hiddenPid, [_ => { hiddenCalls++; return false; }], attempts: 1);

      minimized.WindowState = FormWindowState.Minimized;
      hidden.Hide();
      Application.DoEvents();

      Thread.Sleep(WindowHandlerContext.RuleRetryDelayMs + 40);
      context.ProcessPendingRuleRetries();

      Assert.Equal(1, minCalls);
      Assert.Equal(1, hiddenCalls);
      Assert.False(context.HasPendingRuleRetry(minimized.Handle));
      Assert.False(context.HasPendingRuleRetry(hidden.Handle));
      Assert.True(context.IsWindowTracked(minimized.Handle));
      Assert.True(context.IsWindowTracked(hidden.Handle));
    });
  }

  [Fact]
  public void BuildHandlers_IncludesAllHoldRuleHandlersAndScalesWindowToTwoThirds()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      var bindings = WindowHandlerContext.BuildBindings(controller);
      var handlers = WindowHandlerContext.BuildHandlers(controller, bindings);

      Assert.Equal(bindings.Length + 10, handlers.Count);
      for (var digit = 0; digit <= 9; digit++)
      {
        var holdName = $"NumpadCtrl{digit}Hold";
        Assert.True(handlers.ContainsKey(holdName), $"Missing handler '{holdName}'.");
        Assert.DoesNotContain(bindings, b => string.Equals(b.HandlerName, holdName, StringComparison.Ordinal));
      }

      using var form = new Form { Text = "HoldHandler", Size = new System.Drawing.Size(220, 140), ShowInTaskbar = false };
      form.Show();
      Application.DoEvents();

      var wa = Screen.FromHandle(form.Handle).WorkingArea;
      Assert.True(handlers["NumpadCtrl5Hold"](form.Handle));

      var expectedW = (int)Math.Round(wa.Width * 0.5 * WindowController.VkHoldRatio, MidpointRounding.AwayFromZero);
      var expectedH = (int)Math.Round(wa.Height * 0.5 * WindowController.VkHoldRatio, MidpointRounding.AwayFromZero);
      if (NativeMethods.DwmGetWindowAttribute(
            form.Handle, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS, out RECT frame, Marshal.SizeOf<RECT>()) != 0)
        Assert.True(NativeMethods.GetWindowRect(form.Handle, out frame));

      Assert.InRange(frame.Width, expectedW - 2, expectedW + 2);
      Assert.InRange(frame.Height, expectedH - 2, expectedH + 2);
    });
  }

  [Fact]
  public void OnWindowDestroyed_ClearsContextAndControllerStateImmediately()
  {
    RunOnSta(() =>
    {
      using var form = new Form { Text = "Destroyed", ShowInTaskbar = false };
      form.Show();
      Application.DoEvents();

      var pid = WindowController.GetWindowProcessId(form.Handle);
      using var context = new WindowHandlerContext("TestApp", []);
      context.MarkWindowTracked(form.Handle, pid);
      context.MarkWindowUnmatched(form.Handle, pid, "Destroyed");
      context.ExecuteRuleActions(form.Handle, pid, [_ => false], attempts: 1);
      Assert.True(context.Controller.SetWindowOnTop(true, form.Handle));

      context.OnWindowDestroyed(form.Handle);

      Assert.False(context.IsWindowTracked(form.Handle));
      Assert.False(context.HasPendingRuleRetry(form.Handle));
      Assert.False(context.TryShortCircuitKnownWindow(form.Handle));
      Assert.Null(context.Controller.GetTrackedOnTopWindow());
    });
  }

  [Fact]
  public void OnWindowDestroyed_StaleEventTimePreservesLiveWindowState()
  {
    RunOnSta(() =>
    {
      using var form = new Form { Text = "ReusedHandle", ShowInTaskbar = false };
      form.Show();
      Application.DoEvents();

      var pid = WindowController.GetWindowProcessId(form.Handle);
      var staleEventTime = unchecked(WindowController.CurrentTick - 1000u);
      using var context = new WindowHandlerContext("TestApp", []);
      context.MarkWindowTracked(form.Handle, pid);
      context.MarkWindowUnmatched(form.Handle, pid, "ReusedHandle");
      context.ExecuteRuleActions(form.Handle, pid, [_ => false], attempts: 1);
      Assert.True(context.Controller.SetWindowOnTop(true, form.Handle));

      context.OnWindowDestroyed(form.Handle, staleEventTime);

      Assert.True(context.IsWindowTracked(form.Handle));
      Assert.True(context.HasPendingRuleRetry(form.Handle));
      Assert.Equal(form.Handle, context.Controller.GetTrackedOnTopWindow());

      context.OnWindowDestroyed(form.Handle, unchecked(WindowController.CurrentTick + 1000u));

      Assert.False(context.IsWindowTracked(form.Handle));
      Assert.False(context.HasPendingRuleRetry(form.Handle));
      Assert.Null(context.Controller.GetTrackedOnTopWindow());
    });
  }

  [Fact]
  public void RuleLoop_ProcessPendingRuleRetries_CancelsPendingTransitionWhenMinimizedOrHidden()
  {
    RunOnSta(() =>
    {
      using var form = new Form { Text = "CancelOnMin", ShowInTaskbar = false };
      form.Show();
      Application.DoEvents();

      var pid = WindowController.GetWindowProcessId(form.Handle);
      using var context = new WindowHandlerContext("TestApp", []);
      context.ExecuteRuleActions(
        form.Handle,
        pid,
        [h => context.Controller.ToggleMaximizeWindow(h), _ => true],
        attempts: 1);

      Assert.True(context.Controller.HasPendingWindowTransition(form.Handle));

      Assert.True(context.HasPendingRuleRetry(form.Handle));
      form.WindowState = FormWindowState.Minimized;
      Assert.True(NativeMethods.IsIconic(form.Handle));

      context.ProcessPendingRuleRetries();

      Assert.False(context.HasPendingRuleRetry(form.Handle));
      Assert.False(context.Controller.HasPendingWindowTransition(form.Handle));
      Assert.True(context.IsWindowTracked(form.Handle));
    });
  }

  [Fact]
  public void RuleLoop_SuppressesRestoreSnapAfterMaxFailedRestoreRetriesAndRunsFollowUpActions()
  {
    RunOnSta(() =>
    {
      using var form = new Form { Text = "SuppressRestore", ShowInTaskbar = false };
      form.Show();
      form.WindowState = FormWindowState.Maximized;
      Application.DoEvents();
      Assert.True(NativeMethods.IsZoomed(form.Handle));

      var pid = WindowController.GetWindowProcessId(form.Handle);
      var followUpCalls = 0;
      using var context = new WindowHandlerContext("TestApp", []);

      context.ExecuteRuleActions(
        form.Handle,
        pid,
        [
          h => context.Controller.SnapWindow(h, 0.5, 0.5, 0.5, 0.5),
          _ => { followUpCalls++; return true; }
        ],
        attempts: 1,
        failedRestores: WindowHandlerContext.MaxFailedRestoreRetries);

      Assert.False(context.Controller.HasPendingRestoreSnap(form.Handle));
      Assert.False(context.Controller.SuppressRestoreSnap);
      Assert.Equal(1, followUpCalls);
      Assert.True(context.IsWindowTracked(form.Handle));
      Assert.True(NativeMethods.IsZoomed(form.Handle));
    });
  }

  [Fact]
  public void ShouldClearOnDestroy_HandlesStaleRecentAndWrappedTimestamps()
  {
    const uint recordTick = 10_000;

    Assert.True(WindowController.ShouldClearOnDestroy(isLiveHandle: false, recordTick, recordTick - 500));
    Assert.True(WindowController.ShouldClearOnDestroy(isLiveHandle: true, recordTick, eventTime: 0));
    Assert.True(WindowController.ShouldClearOnDestroy(isLiveHandle: true, recordTick: 0, eventTime: 500));
    Assert.False(WindowController.ShouldClearOnDestroy(isLiveHandle: true, recordTick, recordTick - 1_000));
    Assert.False(WindowController.ShouldClearOnDestroy(isLiveHandle: true, recordTick, recordTick));
    Assert.True(WindowController.ShouldClearOnDestroy(isLiveHandle: false, recordTick, recordTick));
    Assert.True(WindowController.ShouldClearOnDestroy(isLiveHandle: true, recordTick, recordTick + 1_000));
    Assert.True(WindowController.ShouldClearOnDestroy(isLiveHandle: true, recordTick, unchecked(recordTick + 0x9000_0000u)));
    Assert.True(WindowController.ShouldClearOnDestroy(isLiveHandle: true, recordTick, unchecked(recordTick + (uint)int.MinValue)));
    Assert.NotEqual(0u, WindowController.CurrentTick);
  }

  [Fact]
  public void RuleLoop_ProcessPendingRuleRetries_HandlesReEntrantInvocation()
  {
    RunOnSta(() =>
    {
      using var first = new Form { Text = "ReEntrant1", ShowInTaskbar = false };
      using var second = new Form { Text = "ReEntrant2", ShowInTaskbar = false };
      using var third = new Form { Text = "ReEntrant3", ShowInTaskbar = false };
      using var fourth = new Form { Text = "ReEntrant4", ShowInTaskbar = false };
      first.Show();
      second.Show();
      third.Show();
      fourth.Show();
      Application.DoEvents();

      var pid1 = WindowController.GetWindowProcessId(first.Handle);
      var pid2 = WindowController.GetWindowProcessId(second.Handle);
      var pid3 = WindowController.GetWindowProcessId(third.Handle);
      var pid4 = WindowController.GetWindowProcessId(fourth.Handle);
      var reEntered = false;
      var firstCalls = 0;
      var secondCalls = 0;
      var staleThirdCalls = 0;
      var replacementThirdCalls = 0;
      var staleFourthCalls = 0;
      var replacementFourthCalls = 0;

      using var context = new WindowHandlerContext("TestApp", []);
      context.ExecuteRuleActions(first.Handle, pid1, [_ =>
      {
        firstCalls++;
        if (firstCalls == 2 && !reEntered)
        {
          reEntered = true;
          context.OnWindowDestroyed(second.Handle);
          context.OnWindowDestroyed(third.Handle);
          context.ExecuteRuleActions(third.Handle, pid3, [_ => { replacementThirdCalls++; return false; }], attempts: 1);
          context.OnWindowDestroyed(fourth.Handle);
          context.ExecuteRuleActions(fourth.Handle, pid4, [_ => { replacementFourthCalls++; return false; }], attempts: 1);
          context.ProcessPendingRuleRetries();
        }
        return firstCalls >= 2;
      }], attempts: 1);

      context.ExecuteRuleActions(second.Handle, pid2, [_ =>
      {
        secondCalls++;
        return secondCalls >= 2;
      }], attempts: 1);

      context.ExecuteRuleActions(third.Handle, pid3, [_ =>
      {
        staleThirdCalls++;
        return false;
      }], attempts: 1);

      context.ExecuteRuleActions(fourth.Handle, pid4 + 1, [_ =>
      {
        staleFourthCalls++;
        return false;
      }], attempts: 1);

      Thread.Sleep(WindowHandlerContext.RuleRetryDelayMs + 40);
      context.ProcessPendingRuleRetries();

      Assert.True(reEntered);
      Assert.True(context.IsWindowTracked(first.Handle));
      Assert.False(context.HasPendingRuleRetry(second.Handle));
      Assert.False(context.IsWindowTracked(second.Handle));
      Assert.Equal(1, secondCalls);
      Assert.Equal(1, staleThirdCalls);
      Assert.Equal(1, replacementThirdCalls);
      Assert.True(context.HasPendingRuleRetry(third.Handle));
      Assert.Equal(1, staleFourthCalls);
      Assert.Equal(1, replacementFourthCalls);
      Assert.True(context.HasPendingRuleRetry(fourth.Handle));
    });
  }

  [Fact]
  public void RuleLoop_ProcessPendingRuleRetries_PausesWhileCloakedAndResumesAfterUncloak()
  {
    // DWMWA_CLOAK (13) sets cloaking state, distinct from read-only DWMWA_CLOAKED (14).
    const int dwmwaCloak = 13;
    RunOnSta(() =>
    {
      using var form = new Form { Text = "CloakedRetry", ShowInTaskbar = false };
      form.Show();
      Application.DoEvents();
      var pid = WindowController.GetWindowProcessId(form.Handle);
      var calls = 0;

      using var context = new WindowHandlerContext("TestApp", []);
      context.ExecuteRuleActions(form.Handle, pid, [_ => { calls++; return calls >= 2; }], attempts: 1);
      Assert.Equal(1, calls);

      uint cloak = 1;
      Assert.Equal(0, NativeMethods.DwmSetWindowAttribute(form.Handle, dwmwaCloak, ref cloak, sizeof(uint)));
      try
      {
        Thread.Sleep(WindowHandlerContext.RuleRetryDelayMs + 40);
        context.ProcessPendingRuleRetries();

        Assert.Equal(1, calls);
        Assert.True(context.HasPendingRuleRetry(form.Handle));
        Assert.False(context.IsWindowTracked(form.Handle));
      }
      finally
      {
        cloak = 0;
        NativeMethods.DwmSetWindowAttribute(form.Handle, dwmwaCloak, ref cloak, sizeof(uint));
      }

      context.ProcessPendingRuleRetries();

      Assert.Equal(2, calls);
      Assert.False(context.HasPendingRuleRetry(form.Handle));
      Assert.True(context.IsWindowTracked(form.Handle));
    });
  }

  [Fact]
  public void RuleLoop_ProcessPendingRuleRetries_PrunesLiveWindowWithMismatchedPid()
  {
    RunOnSta(() =>
    {
      using var form = new Form { Text = "PidMismatchRetry", ShowInTaskbar = false };
      form.Show();
      Application.DoEvents();
      var pid = WindowController.GetWindowProcessId(form.Handle);
      var calls = 0;

      using var context = new WindowHandlerContext("TestApp", []);
      context.ExecuteRuleActions(form.Handle, pid + 1, [_ => { calls++; return false; }], attempts: 1);
      Assert.Equal(1, calls);

      Thread.Sleep(WindowHandlerContext.RuleRetryDelayMs + 40);
      context.ProcessPendingRuleRetries();

      Assert.Equal(1, calls);
      Assert.False(context.HasPendingRuleRetry(form.Handle));
      Assert.False(context.IsWindowTracked(form.Handle));
    });
  }

  [Fact]
  public void RuleLoop_ShortCircuit_DetectsLongTitleChangeBeyondStackBuffer()
  {
    RunOnSta(() =>
    {
      var baseTitle = new string('T', 300);
      using var form = new Form { Text = baseTitle + "1", ShowInTaskbar = false };
      form.Show();
      Application.DoEvents();
      var pid = WindowController.GetWindowProcessId(form.Handle);

      using var context = new WindowHandlerContext("TestApp", []);
      context.MarkWindowUnmatched(form.Handle, pid, baseTitle + "1");

      Assert.True(context.TryShortCircuitKnownWindow(form.Handle));
      form.Text = baseTitle + "2";
      Assert.False(context.TryShortCircuitKnownWindow(form.Handle));
    });
  }

  private static void RunOnSta(Action testBody)
  {
    Exception? failure = null;
    var thread = new Thread(() =>
    {
      try
      {
        testBody();
      }
      catch (Exception ex)
      {
        failure = ex;
      }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();

    if (failure != null)
      System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
  }
}
