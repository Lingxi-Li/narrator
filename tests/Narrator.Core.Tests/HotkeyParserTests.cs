using Narrator.Core.Hotkey;
using Xunit;

namespace Narrator.Core.Tests;

public sealed class HotkeyParserTests
{
    [Theory]
    [InlineData("Ctrl+Shift+;", HotkeyModifiers.Control | HotkeyModifiers.Shift, 0xBAu)]
    [InlineData("control + shift + semicolon", HotkeyModifiers.Control | HotkeyModifiers.Shift, 0xBAu)]
    [InlineData("Alt+F9", HotkeyModifiers.Alt, 0x78u)]
    [InlineData("Win+Shift+A", HotkeyModifiers.Win | HotkeyModifiers.Shift, (uint)'A')]
    [InlineData("Ctrl+Shift++", HotkeyModifiers.Control | HotkeyModifiers.Shift, 0xBBu)]
    [InlineData("Ctrl+Alt+/", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0xBFu)]
    [InlineData("Ctrl+Alt+Space", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x20u)]
    [InlineData("Ctrl+0", HotkeyModifiers.Control, (uint)'0')]
    [InlineData("F13", HotkeyModifiers.None, 0x7Cu)]
    [InlineData("f24", HotkeyModifiers.None, 0x87u)]
    [InlineData("F1", HotkeyModifiers.None, 0x70u)]
    [InlineData("Pause", HotkeyModifiers.None, 0x13u)]
    [InlineData("ScrollLock", HotkeyModifiers.None, 0x91u)]
    [InlineData("scroll", HotkeyModifiers.None, 0x91u)]
    [InlineData("Ctrl+ScrollLock", HotkeyModifiers.Control, 0x91u)]
    public void TryParse_ValidChords_Succeeds(string input, HotkeyModifiers expectedModifiers, uint expectedVk)
    {
        bool ok = HotkeyParser.TryParse(input, out HotkeyChord chord, out string? error);

        Assert.True(ok, error);
        Assert.Null(error);
        Assert.Equal(expectedModifiers, chord.Modifiers);
        Assert.Equal(expectedModifiers | HotkeyModifiers.NoRepeat, chord.RegistrationModifiers);
        Assert.Equal(expectedVk, chord.VirtualKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("A")]
    [InlineData(";")]
    [InlineData("Space")]
    [InlineData("Enter")]
    [InlineData("Ctrl")]
    [InlineData("Ctrl+Control+A")]
    [InlineData("Ctrl+A+B")]
    [InlineData("Ctrl+")]
    [InlineData("Ctrl+UnknownKey")]
    [InlineData("+++")]
    public void TryParse_InvalidChords_Fails(string input)
    {
        bool ok = HotkeyParser.TryParse(input, out _, out string? error);

        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
