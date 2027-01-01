using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using Xunit;

namespace WindowHandler.Tests;

public sealed partial class WindowControllerTests
{
  [Fact]
  public void MetadataHelpers_HandleZeroAndRealWindowHandles()
  {
    RunOnSta(() =>
    {
      Assert.Equal(string.Empty, WindowController.GetWindowTitle(nint.Zero));
      Assert.Equal(string.Empty, WindowController.GetWindowClass(nint.Zero));

      using var form = CreateTestForm("WindowHandler Test Title");
      Assert.Equal("WindowHandler Test Title", WindowController.GetWindowTitle(form.Handle));
      Assert.NotEmpty(WindowController.GetWindowClass(form.Handle));

      form.Text = string.Empty;
      Assert.Equal(string.Empty, WindowController.GetWindowTitle(form.Handle));
    });
  }

  [Fact]
  public void InvalidTargets_ReturnFalseAcrossActions()
  {
    RunOnSta(() =>
    {
      nint deadHandle;
      using (var dead = CreateTestForm("InvalidTarget"))
      {
        deadHandle = dead.Handle;
      }

      var controller = new WindowController();

      Assert.False(controller.SetWindowTrans(128, deadHandle));
      Assert.False(controller.SnapWindow(deadHandle, 0.5, 0.5, 0.5, 0.5));
      Assert.False(controller.ToggleMaximizeWindow(deadHandle));
      Assert.False(controller.SetWindowOnTop(true, deadHandle));
      Assert.False(controller.SetWindowClickThrough(true, deadHandle));
    });
  }

  [Fact]
  public void WindowIdentity_TracksOwningProcessId()
  {
    RunOnSta(() =>
    {
      Assert.Equal(0u, WindowController.GetWindowProcessId(nint.Zero));
      Assert.False(WindowController.IsSameWindow(nint.Zero, 0));

      using var form = CreateTestForm("Identity");
      var pid = WindowController.GetWindowProcessId(form.Handle);
      Assert.Equal((uint)Environment.ProcessId, pid);
      Assert.True(WindowController.IsSameWindow(form.Handle, pid));
      Assert.False(WindowController.IsSameWindow(form.Handle, pid + 1));
    });
  }

  [Fact]
  public void IsOccludingWindow_IgnoresUntitledToolAndZeroAlphaLayeredOverlays()
  {
    RunOnSta(() =>
    {
      using var normal = CreateTestForm("NormalWindow");
      Assert.True(WindowController.IsOccludingWindow(normal.Handle));

      using var titledTool = CreateTestForm("ToolPalette");
      titledTool.FormBorderStyle = FormBorderStyle.FixedToolWindow;
      Assert.True(WindowController.IsOccludingWindow(titledTool.Handle));

      using var untitledTool = CreateTestForm(string.Empty);
      untitledTool.FormBorderStyle = FormBorderStyle.FixedToolWindow;
      Assert.False(WindowController.IsOccludingWindow(untitledTool.Handle));

      using var invisible = CreateTestForm("ZeroAlphaOverlay");
      var style = GetExStyle(invisible.Handle);
      NativeMethods.SetWindowLong(invisible.Handle, NativeMethods.GWL_EXSTYLE, style | NativeMethods.WS_EX_LAYERED);
      Assert.True(NativeMethods.SetLayeredWindowAttributes(invisible.Handle, 0, 0, NativeMethods.LWA_ALPHA));
      Assert.False(WindowController.IsOccludingWindow(invisible.Handle));

      Assert.True(NativeMethods.SetLayeredWindowAttributes(invisible.Handle, 0, 128, NativeMethods.LWA_ALPHA));
      Assert.True(WindowController.IsOccludingWindow(invisible.Handle));
    });
  }

  [Fact]
  public void CleanWindowMap_WithPidSelector_RemovesDeadAndMismatchedPidEntries()
  {
    RunOnSta(() =>
    {
      using var liveMatch = CreateTestForm("LiveMatch");
      using var liveMismatch = CreateTestForm("LiveMismatch");
      nint deadHandle;
      using (var dead = CreateTestForm("Dead"))
      {
        deadHandle = dead.Handle;
      }

      var pid = WindowController.GetWindowProcessId(liveMatch.Handle);
      Dictionary<nint, uint> map = new()
      {
        [liveMatch.Handle] = pid,
        [liveMismatch.Handle] = pid + 1,
        [deadHandle] = pid
      };

      WindowController.CleanWindowMap(map, static p => p);

      Assert.Single(map);
      Assert.True(map.ContainsKey(liveMatch.Handle));
      Assert.False(map.ContainsKey(liveMismatch.Handle));
      Assert.False(map.ContainsKey(deadHandle));
    });
  }

  [Fact]
  public void TitleHelpers_HandleEmptyShortLongAndMismatchedTitles()
  {
    RunOnSta(() =>
    {
      Assert.True(WindowController.IsWindowTitleEqual(nint.Zero, string.Empty));
      Assert.False(WindowController.IsWindowTitleEqual(nint.Zero, "NonEmpty"));

      using var form = CreateTestForm("ShortTitle");
      Assert.True(WindowController.IsWindowTitleEqual(form.Handle, "ShortTitle"));
      Assert.False(WindowController.IsWindowTitleEqual(form.Handle, "ShortTitlE"));
      Assert.False(WindowController.IsWindowTitleEqual(form.Handle, "Short"));

      var longTitle = new string('L', 300) + "End";
      form.Text = longTitle;
      Assert.Equal(longTitle, WindowController.GetWindowTitle(form.Handle));
      Assert.True(WindowController.IsWindowTitleEqual(form.Handle, longTitle));
      Assert.False(WindowController.IsWindowTitleEqual(form.Handle, new string('L', 300) + "Xnd"));

      form.Text = string.Empty;
      Assert.True(WindowController.IsWindowTitleEqual(form.Handle, string.Empty));
      Assert.False(WindowController.IsWindowTitleEqual(form.Handle, " "));

      const string unicodeTitle = "Café 日本語 😀";
      form.Text = unicodeTitle;
      Assert.Equal(unicodeTitle, WindowController.GetWindowTitle(form.Handle));
      Assert.True(WindowController.IsWindowTitleEqual(form.Handle, unicodeTitle));
      Assert.False(WindowController.IsWindowTitleEqual(form.Handle, "Café 日本語 😃"));
    });
  }

  [Fact]
  public void NativeMethods_GetMonitorInfoReturnsValidWorkAreaForRealWindow()
  {
    RunOnSta(() =>
    {
      using var form = CreateTestForm("MonitorInfo");
      var monitor = NativeMethods.MonitorFromWindow(form.Handle, NativeMethods.MONITOR_DEFAULTTONEAREST);
      Assert.NotEqual(nint.Zero, monitor);

      MONITORINFO info = new() { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
      Assert.True(NativeMethods.GetMonitorInfo(monitor, ref info));
      Assert.True(info.rcWork.Width > 0);
      Assert.True(info.rcWork.Height > 0);
      Assert.True(info.rcMonitor.Width >= info.rcWork.Width);
      Assert.True(info.rcMonitor.Height >= info.rcWork.Height);
    });
  }

  [Fact]
  public void GetRootWindow_ResolvesChildControlToTopLevelForm()
  {
    RunOnSta(() =>
    {
      Assert.Equal(nint.Zero, WindowController.GetRootWindow(nint.Zero));

      using var form = CreateTestForm("RootForm");
      using var child = new Button { Text = "Child" };
      form.Controls.Add(child);
      child.CreateControl();

      Assert.Equal(form.Handle, WindowController.GetRootWindow(form.Handle));
      Assert.Equal(form.Handle, WindowController.GetRootWindow(child.Handle));
    });
  }

  private static RECT GetExtendedFrameRect(nint hWnd)
  {
    if (NativeMethods.DwmGetWindowAttribute(
          hWnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS, out RECT frame, System.Runtime.InteropServices.Marshal.SizeOf<RECT>()) == 0)
      return frame;

    Assert.True(NativeMethods.GetWindowRect(hWnd, out var rect));
    return rect;
  }

  private static void WaitUntil(Func<bool> condition, int timeoutMs = 2000)
  {
    var start = Environment.TickCount64;
    while (!condition())
    {
      Assert.True((Environment.TickCount64 - start) < timeoutMs, "Timed out waiting for window state transition.");
      Application.DoEvents();
      Thread.Sleep(10);
    }
  }

  private static Form CreateTestForm(string title, bool topMost = false)
  {
    // Place the form in the quadrant opposite the cursor so hit-testing tests do not match the user's pointer.
    var cursor = Cursor.Position;
    var wa = Screen.FromPoint(cursor).WorkingArea;
    var x = cursor.X > (wa.Left + (wa.Width / 2)) ? wa.Left + 20 : Math.Max(wa.Left, wa.Right - 260);
    var y = cursor.Y > (wa.Top + (wa.Height / 2)) ? wa.Top + 20 : Math.Max(wa.Top, wa.Bottom - 200);

    var form = new Form
    {
      Text = title,
      StartPosition = FormStartPosition.Manual,
      Location = new Point(x, y),
      Size = new Size(220, 140),
      ShowInTaskbar = false,
      TopMost = topMost
    };
    form.Show();
    Application.DoEvents();
    return form;
  }

  private static int GetExStyle(nint hWnd)
  {
    return NativeMethods.GetWindowLong(hWnd, NativeMethods.GWL_EXSTYLE);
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
