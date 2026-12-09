using Narrator.App.Hotkey;
using Narrator.Core.Diagnostics;

namespace Narrator.App.UI;

internal enum FaultDialogAction
{
    Cancel = 0,
    Exit = 1,
    Restart = 2,
}

internal static class FaultDialog
{
    internal static TaskDialogPage BuildTaskDialogPage(
        AppFaultInfo fault,
        out TaskDialogButton restartButton,
        out TaskDialogButton exitButton)
    {
        ArgumentNullException.ThrowIfNull(fault);

        restartButton = new TaskDialogButton("Restart");
        exitButton = new TaskDialogButton("Exit");
        TaskDialogButton cancelButton = TaskDialogButton.Cancel;

        return new TaskDialogPage
        {
            Caption = "Narrator - Unexpected Error",
            Heading = $"Narrator encountered an unexpected error ({fault.ExceptionTypeName})",
            Text =
                $"{fault.Context}\n\n"
                + $"{fault.Message}\n\n"
                + "Playback and configuration reload have been disabled. Restart Narrator to recover.",
            Icon = TaskDialogIcon.Error,
            AllowCancel = true,
            DefaultButton = restartButton,
            Buttons = new TaskDialogButtonCollection
            {
                restartButton,
                exitButton,
                cancelButton,
            },
            Expander = new TaskDialogExpander
            {
                Text = fault.Details,
                CollapsedButtonText = "Show exception details",
                ExpandedButtonText = "Hide exception details",
                Expanded = false,
            },
        };
    }

    internal static string BuildFallbackMessage(AppFaultInfo fault)
    {
        ArgumentNullException.ThrowIfNull(fault);

        return
            $"Narrator encountered an unexpected error ({fault.ExceptionTypeName}).\n\n"
            + $"{fault.Context}\n{fault.Message}\n\n"
            + $"{fault.Details}\n\n"
            + "Full details are also recorded in narrator.log.\n"
            + "Yes = Restart Narrator\nNo = Exit Narrator\nCancel = Keep dialog closed";
    }

    public static FaultDialogAction Show(AppFaultInfo fault)
    {
        ArgumentNullException.ThrowIfNull(fault);

        try
        {
            TaskDialogPage page = BuildTaskDialogPage(fault, out TaskDialogButton restartButton, out TaskDialogButton exitButton);
            TaskDialogButton clicked = TaskDialog.ShowDialog(page);
            if (ReferenceEquals(clicked, restartButton))
            {
                return FaultDialogAction.Restart;
            }

            if (ReferenceEquals(clicked, exitButton))
            {
                return FaultDialogAction.Exit;
            }

            return FaultDialogAction.Cancel;
        }
        catch
        {
            // Fall back to native Win32 MessageBoxW if TaskDialog cannot load (e.g., damaged runtime).
            string fallbackText = BuildFallbackMessage(fault);

            int result = NativeMethods.MessageBox(
                IntPtr.Zero,
                fallbackText,
                "Narrator - Unexpected Error",
                NativeMethods.MbYesNoCancel | NativeMethods.MbIconError | NativeMethods.MbSetForeground);

            return result switch
            {
                NativeMethods.IdYes => FaultDialogAction.Restart,
                NativeMethods.IdNo => FaultDialogAction.Exit,
                _ => FaultDialogAction.Cancel,
            };
        }
    }
}
