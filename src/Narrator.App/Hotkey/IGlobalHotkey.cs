using Narrator.Core.Hotkey;

namespace Narrator.App.Hotkey;

public interface IGlobalHotkey : IDisposable
{
    event EventHandler? HotkeyPressed;
    bool IsRegistered { get; }
    HotkeyChord? CurrentChord { get; }
    bool Register(HotkeyChord chord, out int win32Error, IReadOnlyList<string>? rehookWindowClasses = null);
    void Unregister();
}
