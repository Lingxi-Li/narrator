using System.Runtime.InteropServices;
using Narrator.Core.Hotkey;

namespace Narrator.App.Hotkey;

public sealed class GlobalHotkeyWindow : NativeWindow, IGlobalHotkey
{
    private const int HotkeyId = 0x4E41;
    private bool _disposed;

    public GlobalHotkeyWindow()
    {
        CreateHandle(new CreateParams
        {
            Caption = "NarratorHotkeyMessageWindow",
            Parent = NativeMethods.HwndMessage,
        });
    }

    public event EventHandler? HotkeyPressed;

    public bool IsRegistered { get; private set; }

    public HotkeyChord? CurrentChord { get; private set; }

    public bool Register(HotkeyChord chord, out int win32Error)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        win32Error = 0;

        if (IsRegistered)
        {
            Unregister();
        }

        bool registered = NativeMethods.RegisterHotKey(
            Handle,
            HotkeyId,
            (uint)chord.RegistrationModifiers,
            chord.VirtualKey);

        if (!registered)
        {
            win32Error = Marshal.GetLastWin32Error();
            IsRegistered = false;
            CurrentChord = null;
            return false;
        }

        IsRegistered = true;
        CurrentChord = chord;
        return true;
    }

    public void Unregister()
    {
        if (!IsRegistered || Handle == IntPtr.Zero)
        {
            IsRegistered = false;
            CurrentChord = null;
            return;
        }

        NativeMethods.UnregisterHotKey(Handle, HotkeyId);
        IsRegistered = false;
        CurrentChord = null;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WmHotKey && m.WParam.ToInt32() == HotkeyId)
        {
            HotkeyPressed?.Invoke(this, EventArgs.Empty);
            return;
        }

        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Unregister();

        if (Handle != IntPtr.Zero)
        {
            DestroyHandle();
        }
    }
}
