using System;
using System.Windows.Forms;
using Xunit;

namespace WindowHandler.Tests;

public sealed partial class WindowControllerTests
{
  [Fact]
  public void SnapWindow_NonResizableMovesWithoutResizing()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("FixedSize");
      form.FormBorderStyle = FormBorderStyle.FixedSingle;
      form.MaximizeBox = false;
      var originalSize = form.Size;
      var wa = Screen.FromHandle(form.Handle).WorkingArea;

      Assert.True(controller.SnapWindow(form.Handle, 0.5, 0.5, 0.5, 0.5));
      Assert.Equal(originalSize, form.Size);

      var frame = GetExtendedFrameRect(form.Handle);
      var expectedCenterX = wa.Left + (wa.Width / 2);
      var expectedCenterY = wa.Top + (wa.Height / 2);
      Assert.InRange(frame.Left + (frame.Width / 2), expectedCenterX - 2, expectedCenterX + 2);
      Assert.InRange(frame.Top + (frame.Height / 2), expectedCenterY - 2, expectedCenterY + 2);

      Assert.True(controller.ToggleMaximizeWindow(form.Handle));
      Assert.False(NativeMethods.IsZoomed(form.Handle));
    });
  }

  [Fact]
  public void SnapWindow_ResizableAppliesRatiosAndBottomRightAlignment()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("ResizableSnap");
      var wa = Screen.FromHandle(form.Handle).WorkingArea;

      Assert.True(controller.SnapWindow(form.Handle, 0.5, 0.5, 1.0, 1.0));

      var frame = GetExtendedFrameRect(form.Handle);
      Assert.InRange(frame.Width, (wa.Width / 2) - 2, (wa.Width / 2) + 2);
      Assert.InRange(frame.Height, (wa.Height / 2) - 2, (wa.Height / 2) + 2);
      Assert.InRange(frame.Right, wa.Right - 2, wa.Right + 2);
      Assert.InRange(frame.Bottom, wa.Bottom - 2, wa.Bottom + 2);
    });
  }

  [Fact]
  public void SnapWindow_RestoresMaximizedAndMinimizedWindowsNonBlocking()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();

      using (var maxForm = CreateTestForm("RestoreFromMax"))
      {
        maxForm.WindowState = FormWindowState.Maximized;
        Application.DoEvents();
        Assert.True(NativeMethods.IsZoomed(maxForm.Handle));

        var wa = Screen.FromHandle(maxForm.Handle).WorkingArea;
        Assert.True(controller.SnapWindow(maxForm.Handle, 0.5, 0.5, 0.0, 0.0));

        WaitUntil(() =>
        {
          controller.PollPendingOperations();
          return !NativeMethods.IsZoomed(maxForm.Handle) &&
                 Math.Abs(GetExtendedFrameRect(maxForm.Handle).Width - (wa.Width / 2)) <= 2;
        });

        var frame = GetExtendedFrameRect(maxForm.Handle);
        Assert.InRange(frame.Left, wa.Left - 2, wa.Left + 2);
        Assert.InRange(frame.Top, wa.Top - 2, wa.Top + 2);
      }

      using (var minForm = CreateTestForm("RestoreFromMin"))
      {
        minForm.WindowState = FormWindowState.Minimized;
        Application.DoEvents();
        Assert.True(NativeMethods.IsIconic(minForm.Handle));

        Assert.True(controller.SnapWindow(minForm.Handle, 0.5, 0.5, 0.5, 0.5));

        WaitUntil(() =>
        {
          controller.PollPendingOperations();
          return !NativeMethods.IsIconic(minForm.Handle);
        });

        Assert.False(NativeMethods.IsIconic(minForm.Handle));
      }
    });
  }

  [Fact]
  public void SnapHoldWindow_WithExplicitHandleSnapsImmediately()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("ExplicitSnapHold");
      var wa = Screen.FromHandle(form.Handle).WorkingArea;

      Assert.True(controller.SnapHoldWindow(form.Handle, 0x65, 0.5, 0.5, 0.5, 0.5));

      var frame = GetExtendedFrameRect(form.Handle);
      Assert.InRange(frame.Width, (wa.Width / 2) - 2, (wa.Width / 2) + 2);
      Assert.InRange(frame.Height, (wa.Height / 2) - 2, (wa.Height / 2) + 2);
    });
  }

  [Fact]
  public void ToggleMaximizeWindow_MaximizesAndRestoresMaximizableWindow()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("ToggleMax");
      Assert.False(NativeMethods.IsZoomed(form.Handle));

      Assert.True(controller.ToggleMaximizeWindow(form.Handle));
      WaitUntil(() => NativeMethods.IsZoomed(form.Handle));

      Assert.True(controller.ToggleMaximizeWindow(form.Handle));
      WaitUntil(() => !NativeMethods.IsZoomed(form.Handle));
    });
  }

  [Fact]
  public void ToggleMaximizeWindow_CancelsPendingRestoreSnap()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("CancelPendingRestore");
      form.WindowState = FormWindowState.Maximized;
      Application.DoEvents();
      Assert.True(NativeMethods.IsZoomed(form.Handle));

      var wa = Screen.FromHandle(form.Handle).WorkingArea;
      Assert.True(controller.SnapWindow(form.Handle, 0.5, 0.5, 0.0, 0.0));
      Assert.True(controller.HasPendingWindowTransition(form.Handle));
      Assert.True(controller.ToggleMaximizeWindow(form.Handle));

      WaitUntil(() =>
      {
        controller.PollPendingOperations();
        return !NativeMethods.IsZoomed(form.Handle) && !controller.HasPendingWindowTransition(form.Handle);
      });

      Assert.NotEqual(wa.Width / 2, GetExtendedFrameRect(form.Handle).Width);
    });
  }

  [Fact]
  public void PendingTransitionId_AndFailedRestore_TrackLifecycle()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("TransitionLifecycle");
      var pid = WindowController.GetWindowProcessId(form.Handle);

      Assert.Equal(0, controller.GetPendingTransitionId(form.Handle));
      Assert.False(controller.TryConsumeFailedRestore(form.Handle, pid));

      Assert.True(controller.ToggleMaximizeWindow(form.Handle));
      var firstId = controller.GetPendingTransitionId(form.Handle);
      Assert.True(firstId > 0);
      Assert.True(controller.HasPendingWindowTransition(form.Handle));

      WaitUntil(() =>
      {
        controller.PollPendingOperations();
        return NativeMethods.IsZoomed(form.Handle) && (controller.GetPendingTransitionId(form.Handle) == 0);
      });

      Assert.False(controller.HasPendingWindowTransition(form.Handle));
      Assert.True(controller.SnapWindow(form.Handle, 0.5, 0.5, 0.5, 0.5));
      var secondId = controller.GetPendingTransitionId(form.Handle);
      Assert.True(secondId > firstId);
      WaitUntil(() =>
      {
        controller.PollPendingOperations();
        return controller.GetPendingTransitionId(form.Handle) == 0;
      });

      Assert.False(controller.TryConsumeFailedRestore(form.Handle, pid));
    });
  }

  [Fact]
  public void CancelPendingWindowTransitions_ClearsPendingRestoreAndStateTransitions()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();

      using (var maxForm = CreateTestForm("CancelTransitions"))
      {
        maxForm.WindowState = FormWindowState.Maximized;
        Application.DoEvents();

        Assert.True(controller.SnapWindow(maxForm.Handle, 0.5, 0.5, 0.5, 0.5));
        controller.CancelPendingWindowTransitions(maxForm.Handle);

        Assert.False(controller.HasPendingWindowTransition(maxForm.Handle));
        Assert.Equal(0, controller.GetPendingTransitionId(maxForm.Handle));
      }

      using (var normalForm = CreateTestForm("CancelStateTransition"))
      {
        Assert.True(controller.ToggleMaximizeWindow(normalForm.Handle));
        Assert.True(controller.HasPendingWindowTransition(normalForm.Handle));

        controller.CancelPendingWindowTransitions(normalForm.Handle);

        Assert.False(controller.HasPendingWindowTransition(normalForm.Handle));
        Assert.Equal(0, controller.GetPendingTransitionId(normalForm.Handle));
      }
    });
  }

  [Fact]
  public void PollPendingOperations_PausesRestoreSnapWhileWindowIsCloaked()
  {
    // DWMWA_CLOAK (13) sets cloaking state, distinct from read-only DWMWA_CLOAKED (14).
    const int dwmwaCloak = 13;
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("CloakedRestore");
      form.WindowState = FormWindowState.Maximized;
      Application.DoEvents();
      Assert.True(NativeMethods.IsZoomed(form.Handle));

      var pid = WindowController.GetWindowProcessId(form.Handle);
      Assert.True(controller.SnapWindow(form.Handle, 0.5, 0.5, 0.5, 0.5));
      var transitionId = controller.GetPendingTransitionId(form.Handle);
      Assert.True(transitionId != 0, "Expected SnapWindow on a maximized form to queue an async restore-snap.");

      uint cloak = 1;
      Assert.Equal(0, NativeMethods.DwmSetWindowAttribute(form.Handle, dwmwaCloak, ref cloak, sizeof(uint)));

      try
      {
        WaitAndPoll(controller, 1150);
        Assert.True(controller.HasPendingRestoreSnap(form.Handle));
        Assert.False(controller.TryConsumeFailedRestore(form.Handle, pid, transitionId));
      }
      finally
      {
        cloak = 0;
        NativeMethods.DwmSetWindowAttribute(form.Handle, dwmwaCloak, ref cloak, sizeof(uint));
      }

      WaitUntil(() =>
      {
        controller.PollPendingOperations();
        return !controller.HasPendingRestoreSnap(form.Handle);
      });
      Assert.False(controller.TryConsumeFailedRestore(form.Handle, pid, transitionId));
    });

    static void WaitAndPoll(WindowController ctrl, int durationMs)
    {
      var start = Environment.TickCount64;
      while ((Environment.TickCount64 - start) < durationMs)
      {
        ctrl.PollPendingOperations();
        System.Threading.Thread.Sleep(25);
      }
    }
  }

  [Fact]
  public void SnapWindow_WithNullRatios_CentersResizableWindowWithoutResizing()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("CenterNoResize");
      var originalFrame = GetExtendedFrameRect(form.Handle);
      var wa = Screen.FromHandle(form.Handle).WorkingArea;

      Assert.True(controller.SnapWindow(form.Handle, null, null, 0.5, 0.5));

      var frame = GetExtendedFrameRect(form.Handle);
      Assert.Equal(originalFrame.Width, frame.Width);
      Assert.Equal(originalFrame.Height, frame.Height);
      Assert.InRange(frame.Left + (frame.Width / 2), wa.Left + (wa.Width / 2) - 2, wa.Left + (wa.Width / 2) + 2);
      Assert.InRange(frame.Top + (frame.Height / 2), wa.Top + (wa.Height / 2) - 2, wa.Top + (wa.Height / 2) + 2);
    });
  }

  [Fact]
  public void SnapWindow_SuppressRestoreSnap_SkipsRestoringMinimizedWindow()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController { SuppressRestoreSnap = true };
      using var form = CreateTestForm("SuppressMin");
      form.WindowState = FormWindowState.Minimized;
      Application.DoEvents();
      Assert.True(NativeMethods.IsIconic(form.Handle));

      Assert.True(controller.SnapWindow(form.Handle, 0.5, 0.5, 0.5, 0.5));
      Assert.False(controller.HasPendingRestoreSnap(form.Handle));
      Assert.True(NativeMethods.IsIconic(form.Handle));
    });
  }

  [Fact]
  public void PollPendingOperations_PausesStateTransitionWhileWindowIsCloaked()
  {
    // DWMWA_CLOAK (13) sets cloaking state, distinct from read-only DWMWA_CLOAKED (14).
    const int dwmwaCloak = 13;
    RunOnSta(() =>
    {
      var controller = new WindowController();
      using var form = CreateTestForm("CloakedTransition");

      Assert.True(controller.ToggleMaximizeWindow(form.Handle));
      Assert.True(controller.HasPendingWindowTransition(form.Handle));

      uint cloak = 1;
      Assert.Equal(0, NativeMethods.DwmSetWindowAttribute(form.Handle, dwmwaCloak, ref cloak, sizeof(uint)));
      try
      {
        var start = Environment.TickCount64;
        while ((Environment.TickCount64 - start) < 1150)
        {
          controller.PollPendingOperations();
          System.Threading.Thread.Sleep(25);
        }

        Assert.True(controller.HasPendingWindowTransition(form.Handle));
      }
      finally
      {
        cloak = 0;
        NativeMethods.DwmSetWindowAttribute(form.Handle, dwmwaCloak, ref cloak, sizeof(uint));
      }

      WaitUntil(() =>
      {
        controller.PollPendingOperations();
        return NativeMethods.IsZoomed(form.Handle) && !controller.HasPendingWindowTransition(form.Handle);
      });
    });
  }


  [Fact]
  public void PollPendingOperations_PrunesPendingRestoreSnapWhenWindowIsDestroyedWithoutMarkingFailed()
  {
    RunOnSta(() =>
    {
      var controller = new WindowController();
      nint deadHandle;
      uint pid;
      using (var form = CreateTestForm("DestroyedDuringRestore"))
      {
        form.WindowState = FormWindowState.Maximized;
        Application.DoEvents();
        deadHandle = form.Handle;
        pid = WindowController.GetWindowProcessId(deadHandle);

        Assert.True(controller.SnapWindow(deadHandle, 0.5, 0.5, 0.5, 0.5));
        Assert.True(controller.HasPendingRestoreSnap(deadHandle));
      }

      controller.PollPendingOperations();

      Assert.False(controller.HasPendingRestoreSnap(deadHandle));
      Assert.False(controller.TryConsumeFailedRestore(deadHandle, pid));
    });
  }
}
