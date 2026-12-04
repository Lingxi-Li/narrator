using Narrator.App.Hotkey;
using Narrator.Core.Hotkey;
using Xunit;

namespace Narrator.App.Tests;

public sealed class GlobalHotkeyWindowTests
{
    [Fact]
    public void Register_DuplicateConflictAndRecovery_WorksWithWin32RegisterHotKey()
    {
        Exception? threadException = null;

        var thread = new Thread(() =>
        {
            try
            {
                // Use an obscure key chord (Ctrl+Alt+Shift+F24) to avoid colliding with user shortcuts.
                Assert.True(HotkeyParser.TryParse("Ctrl+Alt+Shift+F24", out HotkeyChord chord, out string? error), error);

                using var first = new GlobalHotkeyWindow();
                using var second = new GlobalHotkeyWindow();

                Assert.True(first.Register(chord, out int err1), $"Initial registration failed with Win32 error {err1}.");
                Assert.True(first.IsRegistered);
                Assert.Equal(chord, first.CurrentChord);

                // Second window attempting to register the same chord must fail cleanly.
                Assert.False(second.Register(chord, out int err2));
                Assert.NotEqual(0, err2);
                Assert.False(second.IsRegistered);

                // After first unregisters, second can register successfully.
                first.Unregister();
                Assert.False(first.IsRegistered);

                Assert.True(second.Register(chord, out int err3), $"Recovery registration failed with Win32 error {err3}.");
                Assert.True(second.IsRegistered);
            }
            catch (Exception ex)
            {
                threadException = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(10));

        Assert.Null(threadException);
    }
}
