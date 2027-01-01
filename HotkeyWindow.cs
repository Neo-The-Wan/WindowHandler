using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace WindowHandler;

internal readonly record struct HotkeyBinding(
  uint Modifiers,
  uint VirtualKey,
  string Label,
  string HandlerName,
  Func<nint?, bool> Action);

/// <summary>Message-only window (<c>HWND_MESSAGE</c>) that receives global <c>WM_HOTKEY</c> messages without creating visible UI.</summary>
internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
  private static readonly nint HwndMessage = new(-3);
  private readonly Action<int> _onHotkey;
  private readonly List<int> _registeredIds = [];

  public HotkeyWindow(Action<int> onHotkey)
  {
    _onHotkey = onHotkey;
    CreateHandle(new CreateParams { Parent = HwndMessage });
  }

  /// <summary>Idempotently unregisters all registered hotkeys and destroys the underlying message-only handle.</summary>
  public void Dispose()
  {
    if (Handle == nint.Zero) return;

    foreach (var id in _registeredIds) NativeMethods.UnregisterHotKey(Handle, id);

    _registeredIds.Clear();
    DestroyHandle();
  }

  /// <summary>Registers a global hotkey and tracks its ID for cleanup; returns <see langword="false"/> if disposed or rejected by Win32.</summary>
  public bool Register(int id, uint modifiers, uint vk)
  {
    if (Handle == nint.Zero) return false;
    if (!NativeMethods.RegisterHotKey(Handle, id, modifiers, vk)) return false;

    if (!_registeredIds.Contains(id)) _registeredIds.Add(id);
    return true;
  }

  protected override void WndProc(ref Message m)
  {
    if (m.Msg == NativeMethods.WM_HOTKEY)
    {
      _onHotkey(m.WParam.ToInt32());
      return;
    }

    base.WndProc(ref m);
  }
}
