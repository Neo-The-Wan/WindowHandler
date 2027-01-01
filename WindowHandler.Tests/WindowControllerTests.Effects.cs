using System.Windows.Forms;
using Xunit;

namespace WindowHandler.Tests;

public sealed partial class WindowControllerTests
{
  [Fact]
  public void SetWindowTrans_AddsAndStripsLayeredStyleCleanlyForAppManagedWindow()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("Opacity");

      Assert.True(controller.SetWindowTrans(255, form.Handle));
      Assert.Equal(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_LAYERED);

      Assert.True(controller.SetWindowTrans(128, form.Handle));
      Assert.NotEqual(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_LAYERED);
      Assert.True(NativeMethods.GetLayeredWindowAttributes(form.Handle, out _, out var alpha, out var flags));
      Assert.Equal(NativeMethods.LWA_ALPHA, flags);
      Assert.Equal(128, alpha);

      Assert.True(controller.SetWindowTrans(255, form.Handle));
      Assert.Equal(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_LAYERED);
    });
  }

  [Fact]
  public void SetWindowTrans_PreservesExternallyLayeredAndColorKeyWindows()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();

      using (var layered = CreateTestForm("ExternalLayered"))
      {
        var exStyle = GetExStyle(layered.Handle);
        NativeMethods.SetWindowLong(layered.Handle, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_LAYERED);
        Assert.True(NativeMethods.SetLayeredWindowAttributes(layered.Handle, 0, 200, NativeMethods.LWA_ALPHA));

        Assert.True(controller.SetWindowTrans(255, layered.Handle));
        Assert.NotEqual(0, GetExStyle(layered.Handle) & NativeMethods.WS_EX_LAYERED);
        Assert.True(NativeMethods.GetLayeredWindowAttributes(layered.Handle, out _, out var alpha, out _));
        Assert.Equal(255, alpha);
      }

      using (var colorKey = CreateTestForm("ColorKey"))
      {
        const uint key = 0x00FF00FF;
        var exStyle = GetExStyle(colorKey.Handle);
        NativeMethods.SetWindowLong(colorKey.Handle, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_LAYERED);
        Assert.True(NativeMethods.SetLayeredWindowAttributes(colorKey.Handle, key, 0, NativeMethods.LWA_COLORKEY));

        Assert.True(controller.SetWindowTrans(128, colorKey.Handle));
        Assert.True(NativeMethods.GetLayeredWindowAttributes(colorKey.Handle, out var actualKey, out _, out var flags));
        Assert.Equal(NativeMethods.LWA_COLORKEY, flags);
        Assert.Equal(key, actualKey);
      }
    });
  }

  [Fact]
  public void RefreshTrackedWindows_PrunesLayeredOwnershipWhenClearedExternally()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("ExternalLayeredReset");

      Assert.True(controller.SetWindowTrans(128, form.Handle));

      var exStyle = GetExStyle(form.Handle);
      NativeMethods.SetWindowLong(form.Handle, NativeMethods.GWL_EXSTYLE, exStyle & ~NativeMethods.WS_EX_LAYERED);
      controller.RefreshTrackedWindows(refreshBorders: false);

      exStyle = GetExStyle(form.Handle);
      NativeMethods.SetWindowLong(form.Handle, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_LAYERED);
      Assert.True(NativeMethods.SetLayeredWindowAttributes(form.Handle, 0, 200, NativeMethods.LWA_ALPHA));

      Assert.True(controller.SetWindowTrans(255, form.Handle));
      Assert.NotEqual(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_LAYERED);
    });
  }

  [Fact]
  public void SetWindowOnTop_TogglesTopMostAndPreservesPreExistingTopMostState()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();

      using (var normal = CreateTestForm("NormalTop"))
      {
        Assert.True(controller.SetWindowOnTop(true, normal.Handle));
        Assert.True(controller.SetWindowOnTop(true, normal.Handle));
        Assert.NotEqual(0, GetExStyle(normal.Handle) & NativeMethods.WS_EX_TOPMOST);

        Assert.True(controller.SetWindowOnTop(false, normal.Handle));
        Assert.Equal(0, GetExStyle(normal.Handle) & NativeMethods.WS_EX_TOPMOST);
      }

      using (var alreadyTop = CreateTestForm("AlreadyTop"))
      {
        alreadyTop.TopMost = true;
        Assert.NotEqual(0, GetExStyle(alreadyTop.Handle) & NativeMethods.WS_EX_TOPMOST);

        Assert.True(controller.SetWindowOnTop(true, alreadyTop.Handle));
        Assert.True(controller.SetWindowOnTop(false, alreadyTop.Handle));
        Assert.NotEqual(0, GetExStyle(alreadyTop.Handle) & NativeMethods.WS_EX_TOPMOST);
      }
    });
  }

  [Fact]
  public void SetWindowOnTop_ReassertsTopMostWhenStrippedExternallyBeforeRefresh()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("ReassertTopMost");

      Assert.True(controller.SetWindowOnTop(true, form.Handle));
      Assert.NotEqual(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_TOPMOST);

      NativeMethods.SetWindowPos(
        form.Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
      Assert.Equal(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_TOPMOST);

      Assert.True(controller.SetWindowOnTop(true, form.Handle));
      Assert.NotEqual(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_TOPMOST);

      controller.RefreshTrackedWindows(refreshBorders: false);
      Assert.Equal(form.Handle, controller.GetTrackedOnTopWindow());
    });
  }

  [Fact]
  public void GetTrackedOnTopWindow_SkipsMinimizedAndHiddenWindowsInFallback()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var visible = CreateTestForm("VisibleTracked");
      using var hidden = CreateTestForm("HiddenTracked", topMost: true);
      using var minimized = CreateTestForm("MinimizedTracked", topMost: true);

      Assert.True(controller.SetWindowOnTop(true, visible.Handle));
      Assert.True(controller.SetWindowOnTop(true, hidden.Handle));
      Assert.True(controller.SetWindowOnTop(true, minimized.Handle));

      hidden.Hide();
      minimized.WindowState = FormWindowState.Minimized;

      Assert.Equal(visible.Handle, controller.GetTrackedOnTopWindow());
    });
  }

  [Fact]
  public void ClickThrough_CleansUpLayeredStyleWhenOpaqueAndPreservesCustomOpacity()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();

      using (var plain = CreateTestForm("ClickThroughPlain"))
      {
        Assert.True(controller.SetWindowClickThrough(true, plain.Handle));
        var enabledStyle = GetExStyle(plain.Handle);
        Assert.NotEqual(0, enabledStyle & NativeMethods.WS_EX_TOPMOST);
        Assert.NotEqual(0, enabledStyle & NativeMethods.WS_EX_LAYERED);
        Assert.NotEqual(0, enabledStyle & NativeMethods.WS_EX_TRANSPARENT);

        Assert.True(controller.SetWindowClickThrough(false, plain.Handle));
        var disabledStyle = GetExStyle(plain.Handle);
        Assert.Equal(0, disabledStyle & NativeMethods.WS_EX_TRANSPARENT);
        Assert.Equal(0, disabledStyle & NativeMethods.WS_EX_LAYERED);
        Assert.Equal(0, disabledStyle & NativeMethods.WS_EX_TOPMOST);
      }

      using (var translucent = CreateTestForm("ClickThroughAlpha"))
      {
        Assert.True(controller.SetWindowClickThrough(true, translucent.Handle));
        Assert.True(controller.SetWindowTrans(128, translucent.Handle));

        Assert.True(controller.SetWindowClickThrough(false, translucent.Handle));
        var afterDisable = GetExStyle(translucent.Handle);
        Assert.Equal(0, afterDisable & NativeMethods.WS_EX_TRANSPARENT);
        Assert.NotEqual(0, afterDisable & NativeMethods.WS_EX_LAYERED);
        Assert.True(NativeMethods.GetLayeredWindowAttributes(translucent.Handle, out _, out var alpha, out _));
        Assert.Equal(128, alpha);

        Assert.True(controller.SetWindowTrans(255, translucent.Handle));
        Assert.Equal(0, GetExStyle(translucent.Handle) & NativeMethods.WS_EX_LAYERED);
      }
    });
  }

  [Fact]
  public void ClickThrough_RestoresOnTopTrackingWhenDisabled()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("OnTopThenClickThrough");

      Assert.True(controller.SetWindowOnTop(true, form.Handle));
      Assert.True(controller.SetWindowClickThrough(true, form.Handle));
      Assert.True(controller.SetWindowClickThrough(false, form.Handle));

      Assert.NotEqual(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_TOPMOST);
      Assert.Null(controller.GetTrackedClickThroughWindow());
      Assert.Equal(form.Handle, controller.GetTrackedOnTopWindow());
    });
  }

  [Fact]
  public void ClickThrough_PreservesPreExistingLayeredAndTopMostStates()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("PreLayeredTop");
      form.TopMost = true;
      var exStyle = GetExStyle(form.Handle);
      NativeMethods.SetWindowLong(form.Handle, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_LAYERED);
      Assert.True(NativeMethods.SetLayeredWindowAttributes(form.Handle, 0, 200, NativeMethods.LWA_ALPHA));

      Assert.True(controller.SetWindowClickThrough(true, form.Handle));
      Assert.True(controller.SetWindowClickThrough(false, form.Handle));

      var afterStyle = GetExStyle(form.Handle);
      Assert.Equal(0, afterStyle & NativeMethods.WS_EX_TRANSPARENT);
      Assert.NotEqual(0, afterStyle & NativeMethods.WS_EX_LAYERED);
      Assert.NotEqual(0, afterStyle & NativeMethods.WS_EX_TOPMOST);
      Assert.True(NativeMethods.GetLayeredWindowAttributes(form.Handle, out _, out var alpha, out _));
      Assert.Equal(200, alpha);
    });
  }

  [Fact]
  public void ClickThrough_PreservesPreExistingTransparentStyleWhenDisabled()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("PreTransparent");
      var exStyle = GetExStyle(form.Handle);
      NativeMethods.SetWindowLong(form.Handle, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_TRANSPARENT);

      Assert.True(controller.SetWindowClickThrough(true, form.Handle));
      Assert.NotEqual(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_LAYERED);
      Assert.NotEqual(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_TRANSPARENT);

      Assert.True(controller.SetWindowClickThrough(false, form.Handle));
      var afterStyle = GetExStyle(form.Handle);
      Assert.Equal(0, afterStyle & NativeMethods.WS_EX_LAYERED);
      Assert.NotEqual(0, afterStyle & NativeMethods.WS_EX_TRANSPARENT);
    });
  }

  [Fact]
  public void ClickThrough_ReassertsStrippedTopMostAndStylesOnRepeatedEnableOrOnTop()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("CTReassert");

      Assert.True(controller.SetWindowClickThrough(true, form.Handle));

      NativeMethods.SetWindowPos(
        form.Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
      Assert.Equal(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_TOPMOST);

      Assert.True(controller.SetWindowOnTop(true, form.Handle));
      Assert.NotEqual(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_TOPMOST);
      Assert.Equal(form.Handle, controller.GetTrackedClickThroughWindow());

      NativeMethods.SetWindowPos(
        form.Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
      var style = GetExStyle(form.Handle);
      NativeMethods.SetWindowLong(
        form.Handle,
        NativeMethods.GWL_EXSTYLE,
        style & ~(NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT));

      Assert.True(controller.SetWindowClickThrough(true, form.Handle));
      var restored = GetExStyle(form.Handle);
      Assert.NotEqual(0, restored & NativeMethods.WS_EX_TOPMOST);
      Assert.NotEqual(0, restored & NativeMethods.WS_EX_LAYERED);
      Assert.NotEqual(0, restored & NativeMethods.WS_EX_TRANSPARENT);
    });
  }

  [Fact]
  public void CombinedActions_AlphaOnTopClickThroughSequenceStaysConsistent()
  {
    RunOnSta(() =>
    {
      const int managedStyles = NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT;
      var controller = new WindowController();
      using var form = CreateTestForm("CombinedSequence");

      Assert.True(controller.SetWindowTrans(128, form.Handle));
      Assert.True(controller.SetWindowOnTop(true, form.Handle));
      Assert.True(controller.SetWindowClickThrough(true, form.Handle));
      Assert.Null(controller.GetTrackedOnTopWindow());
      Assert.Equal(form.Handle, controller.GetTrackedClickThroughWindow());
      Assert.Equal(managedStyles, GetExStyle(form.Handle) & managedStyles);
      Assert.True(NativeMethods.GetLayeredWindowAttributes(form.Handle, out _, out var alpha, out _));
      Assert.Equal(128, alpha);

      Assert.True(controller.SetWindowOnTop(true, form.Handle));
      Assert.True(controller.SetWindowOnTop(false, form.Handle));
      Assert.Equal(form.Handle, controller.GetTrackedClickThroughWindow());
      Assert.Equal(managedStyles, GetExStyle(form.Handle) & managedStyles);

      Assert.True(controller.SetWindowTrans(255, form.Handle));
      Assert.Equal(managedStyles, GetExStyle(form.Handle) & managedStyles);

      Assert.True(controller.SetWindowClickThrough(false, form.Handle));
      Assert.Null(controller.GetTrackedClickThroughWindow());
      Assert.Equal(form.Handle, controller.GetTrackedOnTopWindow());
      Assert.Equal(NativeMethods.WS_EX_TOPMOST, GetExStyle(form.Handle) & managedStyles);

      Assert.True(controller.SetWindowOnTop(false, form.Handle));
      Assert.Null(controller.GetTrackedOnTopWindow());
      Assert.Equal(0, GetExStyle(form.Handle) & managedStyles);
    });
  }

  [Fact]
  public void RefreshTrackedWindows_DropsClickThroughWhenTransparentClearedExternally()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();

      using (var plain = CreateTestForm("CTDropPlain"))
      {
        Assert.True(controller.SetWindowClickThrough(true, plain.Handle));
        var style = GetExStyle(plain.Handle);
        NativeMethods.SetWindowLong(plain.Handle, NativeMethods.GWL_EXSTYLE, style & ~NativeMethods.WS_EX_TRANSPARENT);

        controller.RefreshTrackedWindows(refreshBorders: false);

        Assert.Null(controller.GetTrackedClickThroughWindow());
        Assert.Equal(0, GetExStyle(plain.Handle) & NativeMethods.WS_EX_TOPMOST);
        Assert.Equal(0, GetExStyle(plain.Handle) & NativeMethods.WS_EX_LAYERED);
      }

      using (var translucent = CreateTestForm("CTDropAlpha"))
      {
        Assert.True(controller.SetWindowClickThrough(true, translucent.Handle));
        Assert.True(controller.SetWindowTrans(128, translucent.Handle));
        var style = GetExStyle(translucent.Handle);
        NativeMethods.SetWindowLong(translucent.Handle, NativeMethods.GWL_EXSTYLE, style & ~NativeMethods.WS_EX_TRANSPARENT);

        controller.RefreshTrackedWindows(refreshBorders: false);

        Assert.Null(controller.GetTrackedClickThroughWindow());
        Assert.NotEqual(0, GetExStyle(translucent.Handle) & NativeMethods.WS_EX_LAYERED);
        Assert.True(controller.SetWindowTrans(255, translucent.Handle));
        Assert.Equal(0, GetExStyle(translucent.Handle) & NativeMethods.WS_EX_LAYERED);
      }

      using (var fromOnTop = CreateTestForm("CTDropFromOnTop"))
      {
        Assert.True(controller.SetWindowOnTop(true, fromOnTop.Handle));
        Assert.True(controller.SetWindowClickThrough(true, fromOnTop.Handle));
        var style = GetExStyle(fromOnTop.Handle);
        NativeMethods.SetWindowLong(fromOnTop.Handle, NativeMethods.GWL_EXSTYLE, style & ~NativeMethods.WS_EX_TRANSPARENT);

        controller.RefreshTrackedWindows(refreshBorders: false);

        Assert.Null(controller.GetTrackedClickThroughWindow());
        Assert.Equal(fromOnTop.Handle, controller.GetTrackedOnTopWindow());
        Assert.NotEqual(0, GetExStyle(fromOnTop.Handle) & NativeMethods.WS_EX_TOPMOST);
      }
    });
  }

  [Fact]
  public void RefreshTrackedWindows_DoesNotClaimLayeredOwnershipForColorKeyAfterClickThroughDrop()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("ColorKeyAfterCTDrop");

      Assert.True(controller.SetWindowClickThrough(true, form.Handle));
      Assert.True(NativeMethods.SetLayeredWindowAttributes(form.Handle, 0x00FF00FF, 0, NativeMethods.LWA_COLORKEY));

      var style = GetExStyle(form.Handle);
      NativeMethods.SetWindowLong(form.Handle, NativeMethods.GWL_EXSTYLE, style & ~NativeMethods.WS_EX_TRANSPARENT);
      controller.RefreshTrackedWindows(refreshBorders: false);

      Assert.True(NativeMethods.SetLayeredWindowAttributes(form.Handle, 0, 200, NativeMethods.LWA_ALPHA));
      Assert.True(controller.SetWindowTrans(255, form.Handle));
      Assert.NotEqual(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_LAYERED);
    });
  }

  [Fact]
  public void RefreshTrackedWindows_ClearsOrphanedTransparentWhenLayeredRemovedExternally()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("LayeredStripped");

      Assert.True(controller.SetWindowClickThrough(true, form.Handle));
      var style = GetExStyle(form.Handle);
      NativeMethods.SetWindowLong(form.Handle, NativeMethods.GWL_EXSTYLE, style & ~NativeMethods.WS_EX_LAYERED);

      controller.RefreshTrackedWindows(refreshBorders: false);

      Assert.Null(controller.GetTrackedClickThroughWindow());
      Assert.Equal(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_TRANSPARENT);
      Assert.Equal(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_TOPMOST);
    });
  }

  [Fact]
  public void GetTrackedClickThroughWindow_ReturnsNullWhenEmptyAndSkipsHiddenOrMinimized()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      Assert.Null(controller.GetTrackedClickThroughWindow());

      using var visible = CreateTestForm("VisibleCT");
      using var hidden = CreateTestForm("HiddenCT");
      using var minimized = CreateTestForm("MinimizedCT");

      Assert.True(controller.SetWindowClickThrough(true, visible.Handle));
      Assert.True(controller.SetWindowClickThrough(true, hidden.Handle));
      Assert.True(controller.SetWindowClickThrough(true, minimized.Handle));

      hidden.Hide();
      minimized.WindowState = FormWindowState.Minimized;

      Assert.Equal(visible.Handle, controller.GetTrackedClickThroughWindow());
    });
  }

  [Fact]
  public void RefreshTrackedWindows_ReassertsTopMostOnClickThroughAndPrunesModifiedWindows()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var clickThrough = CreateTestForm("CTRefresh");
      using var onTop = CreateTestForm("OTRefresh");

      Assert.True(controller.SetWindowClickThrough(true, clickThrough.Handle));
      Assert.True(controller.SetWindowOnTop(true, onTop.Handle));

      NativeMethods.SetWindowPos(
        clickThrough.Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
      NativeMethods.SetWindowPos(
        onTop.Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

      controller.RefreshTrackedWindows(refreshBorders: true);

      Assert.NotEqual(0, GetExStyle(clickThrough.Handle) & NativeMethods.WS_EX_TOPMOST);
      Assert.Null(controller.GetTrackedOnTopWindow());
    });
  }

  [Fact]
  public void DisableClickThrough_WhenTopMostAlreadyStrippedExternally_DoesNotPromoteToOnTop()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("CTTopMostAlreadyGone");

      Assert.True(controller.SetWindowClickThrough(true, form.Handle));
      NativeMethods.SetWindowPos(
        form.Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
      Assert.Equal(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_TOPMOST);

      Assert.True(controller.SetWindowClickThrough(false, form.Handle));

      var style = GetExStyle(form.Handle);
      Assert.Equal(0, style & NativeMethods.WS_EX_TOPMOST);
      Assert.Equal(0, style & NativeMethods.WS_EX_TRANSPARENT);
      Assert.Equal(0, style & NativeMethods.WS_EX_LAYERED);
      Assert.Null(controller.GetTrackedClickThroughWindow());
      Assert.Null(controller.GetTrackedOnTopWindow());
    });
  }

  [Fact]
  public void DisableEffects_OnUntrackedOrNullTargets_AreNoOpsReturningTrue()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var untracked = CreateTestForm("UntrackedTopMost");
      var style = GetExStyle(untracked.Handle);
      NativeMethods.SetWindowLong(untracked.Handle, NativeMethods.GWL_EXSTYLE, style | NativeMethods.WS_EX_TRANSPARENT);
      untracked.TopMost = true;

      var beforeStyle = GetExStyle(untracked.Handle);
      Assert.NotEqual(0, beforeStyle & NativeMethods.WS_EX_TOPMOST);
      Assert.NotEqual(0, beforeStyle & NativeMethods.WS_EX_TRANSPARENT);

      Assert.True(controller.SetWindowOnTop(false, null));
      Assert.True(controller.SetWindowClickThrough(false, null));
      Assert.True(controller.SetWindowOnTop(false, untracked.Handle));
      Assert.True(controller.SetWindowClickThrough(false, untracked.Handle));

      Assert.Equal(beforeStyle, GetExStyle(untracked.Handle));
    });
  }

  [Fact]
  public void ClickThrough_ReEnablingAfterExternalLayeredStrip_TransfersOwnershipForCleanup()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("CTLayeredOwnershipTransfer");
      var style = GetExStyle(form.Handle);
      NativeMethods.SetWindowLong(form.Handle, NativeMethods.GWL_EXSTYLE, style | NativeMethods.WS_EX_LAYERED);
      Assert.True(NativeMethods.SetLayeredWindowAttributes(form.Handle, 0, 200, NativeMethods.LWA_ALPHA));

      Assert.True(controller.SetWindowClickThrough(true, form.Handle));

      style = GetExStyle(form.Handle);
      NativeMethods.SetWindowLong(form.Handle, NativeMethods.GWL_EXSTYLE, style & ~NativeMethods.WS_EX_LAYERED);
      Assert.True(controller.SetWindowClickThrough(true, form.Handle));

      Assert.True(controller.SetWindowClickThrough(false, form.Handle));
      Assert.Equal(0, GetExStyle(form.Handle) & (NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOPMOST));
    });
  }

  [Fact]
  public void CombinedActions_PreservesPreExistingTopMostThroughOnTopAndClickThroughCycle()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("PreTopCycle");
      form.TopMost = true;

      Assert.True(controller.SetWindowOnTop(true, form.Handle));
      Assert.True(controller.SetWindowClickThrough(true, form.Handle));
      Assert.True(controller.SetWindowClickThrough(false, form.Handle));
      Assert.Equal(form.Handle, controller.GetTrackedOnTopWindow());
      Assert.NotEqual(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_TOPMOST);

      Assert.True(controller.SetWindowOnTop(false, form.Handle));
      Assert.Null(controller.GetTrackedOnTopWindow());
      Assert.NotEqual(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_TOPMOST);
    });
  }

  [Fact]
  public void SetWindowTrans_255_DoesNotStripColorKeyLayeredWindow()
  {
    RunOnSta(() =>
    {
      const uint key = 0x0000FFFF;
      var controller = new WindowController();
      using var form = CreateTestForm("ColorKey255");
      var style = GetExStyle(form.Handle);
      NativeMethods.SetWindowLong(form.Handle, NativeMethods.GWL_EXSTYLE, style | NativeMethods.WS_EX_LAYERED);
      Assert.True(NativeMethods.SetLayeredWindowAttributes(form.Handle, key, 0, NativeMethods.LWA_COLORKEY));

      Assert.True(controller.SetWindowTrans(255, form.Handle));

      Assert.NotEqual(0, GetExStyle(form.Handle) & NativeMethods.WS_EX_LAYERED);
      Assert.True(NativeMethods.GetLayeredWindowAttributes(form.Handle, out var actualKey, out _, out var flags));
      Assert.Equal(NativeMethods.LWA_COLORKEY, flags);
      Assert.Equal(key, actualKey);
    });
  }

  [Fact]
  public void RefreshTrackedWindows_RetainsTrackingAcrossMinimizeAndRestore()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var ctForm = CreateTestForm("CTMinimize");
      using var otForm = CreateTestForm("OTMinimize");

      Assert.True(controller.SetWindowClickThrough(true, ctForm.Handle));
      Assert.True(controller.SetWindowOnTop(true, otForm.Handle));

      ctForm.WindowState = FormWindowState.Minimized;
      otForm.WindowState = FormWindowState.Minimized;
      Application.DoEvents();

      controller.RefreshTrackedWindows(refreshBorders: true);
      Assert.Null(controller.GetTrackedClickThroughWindow());
      Assert.Null(controller.GetTrackedOnTopWindow());

      ctForm.WindowState = FormWindowState.Normal;
      otForm.WindowState = FormWindowState.Normal;
      Application.DoEvents();

      Assert.Equal(ctForm.Handle, controller.GetTrackedClickThroughWindow());
      Assert.Equal(otForm.Handle, controller.GetTrackedOnTopWindow());
    });
  }
}
