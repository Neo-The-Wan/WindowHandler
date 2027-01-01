using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace WindowHandler;

internal static class Program
{
  [STAThread]
  private static void Main()
  {
    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    Application.EnableVisualStyles();
    Application.SetCompatibleTextRenderingDefault(false);

    var appName = Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "WindowHandler";

    // Scoped to the current session and lowercase exe name to match the paired <ExeName>.json rules file.
    using var singleInstance = new Mutex(initiallyOwned: true, $@"Local\{appName.ToLowerInvariant()}", out var createdNew);
    if (!createdNew)
    {
      MessageBox.Show(
        $"{appName} is already running!",
        appName,
        MessageBoxButtons.OK,
        MessageBoxIcon.Warning);
      return;
    }

    try
    {
      using var context = new WindowHandlerContext(appName);
      if (context.Initialized) Application.Run(context);
    }
    finally
    {
      singleInstance.ReleaseMutex();
    }
  }
}
