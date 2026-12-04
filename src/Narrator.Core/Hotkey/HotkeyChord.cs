namespace Narrator.Core.Hotkey;

public readonly record struct HotkeyChord(HotkeyModifiers Modifiers, uint VirtualKey, string DisplayText)
{
    public HotkeyModifiers RegistrationModifiers => Modifiers | HotkeyModifiers.NoRepeat;
}
