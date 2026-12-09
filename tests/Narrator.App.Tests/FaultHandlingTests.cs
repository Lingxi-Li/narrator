using System.Runtime.InteropServices;
using Narrator.App.Clipboard;
using Narrator.App.Diagnostics;
using Narrator.App.UI;
using Narrator.Core.Diagnostics;
using Xunit;

namespace Narrator.App.Tests;

public sealed class FaultHandlingTests
{
    private const uint CreateNoWindow = 0x08000000;

    [Fact]
    public void WinFormsClipboardReader_ExternalExceptionBusy_RetriesWithoutReportingUnexpectedFault()
    {
        int attempts = 0;
        int faultCount = 0;

        var reader = new WinFormsClipboardReader(
            NullAppLogger.Instance,
            () =>
            {
                attempts++;
                throw new ExternalException("Clipboard locked by another process.");
            },
            retryDelayMs: 0);
        reader.UnexpectedExceptionOccurred += (_, _) => faultCount++;

        string? text = reader.TryReadText();

        Assert.Null(text);
        Assert.Equal(5, attempts);
        Assert.Equal(0, faultCount);
    }

    [Fact]
    public void WinFormsClipboardReader_UnexpectedFileNotFoundException_ReportsFaultImmediatelyWithoutRetrying()
    {
        int attempts = 0;
        string? faultContext = null;
        Exception? faultException = null;
        var missingRuntimeDll = new FileNotFoundException(
            "Could not load file or assembly 'System.Reflection.Metadata'.",
            "System.Reflection.Metadata, Version=10.0.0.0");

        var reader = new WinFormsClipboardReader(
            NullAppLogger.Instance,
            () =>
            {
                attempts++;
                throw missingRuntimeDll;
            },
            retryDelayMs: 0);
        reader.UnexpectedExceptionOccurred += (ctx, ex) =>
        {
            faultContext = ctx;
            faultException = ex;
        };

        string? text = reader.TryReadText();

        Assert.Null(text);
        Assert.Equal(1, attempts);
        Assert.Equal("Failed to read clipboard text.", faultContext);
        Assert.Same(missingRuntimeDll, faultException);
    }

    [Fact]
    public void ProcessRestartLauncher_RejectsMissingOrInvalidPaths_AndLaunchesValidExecutable()
    {
        Assert.False(ProcessRestartLauncher.TryLaunch(null, null, CreateNoWindow, out int errNull));
        Assert.Equal(87, errNull);

        Assert.False(ProcessRestartLauncher.TryLaunch("   ", null, CreateNoWindow, out int errEmpty));
        Assert.Equal(87, errEmpty);

        string nonExistent = Path.Combine(Path.GetTempPath(), $"narrator-missing-{Guid.NewGuid():N}.exe");
        Assert.False(ProcessRestartLauncher.TryLaunch(nonExistent, Path.GetTempPath(), CreateNoWindow, out int errMissing));
        Assert.Equal(2, errMissing);

        Assert.Equal(
            "\"C:\\Program Files\\Narrator\\Narrator.exe\"",
            ProcessRestartLauncher.BuildQuotedCommandLine(@"C:\Program Files\Narrator\Narrator.exe"));

        string benignExe = Path.Combine(Environment.SystemDirectory, "hostname.exe");
        Assert.True(File.Exists(benignExe), $"Expected system executable at '{benignExe}'.");

        bool launched = ProcessRestartLauncher.TryLaunch(benignExe, Environment.SystemDirectory, CreateNoWindow, out int launchErr);
        Assert.True(launched, $"CreateProcessW failed with Win32 error {launchErr}.");
        Assert.Equal(0, launchErr);
    }

    [Fact]
    public void ExceptionWithThrowingToString_DoesNotBreakFileAppLoggerOrPreventClipboardFaultLockdown()
    {
        string logPath = Path.Combine(Path.GetTempPath(), $"narrator-fault-log-{Guid.NewGuid():N}.log");
        try
        {
            var logger = new FileAppLogger(logPath);
            var throwingEx = new ThrowingToStringException("Broken runtime formatting");
            Exception? observedFault = null;

            var reader = new WinFormsClipboardReader(
                logger,
                () => throw throwingEx,
                retryDelayMs: 0);
            reader.UnexpectedExceptionOccurred += (_, ex) => observedFault = ex;

            string? text = reader.TryReadText();

            Assert.Null(text);
            Assert.Same(throwingEx, observedFault);
            Assert.True(File.Exists(logPath));
            string logText = File.ReadAllText(logPath);
            Assert.Contains("ThrowingToStringException", logText, StringComparison.Ordinal);
            Assert.Contains("Broken runtime formatting", logText, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(logPath))
            {
                File.Delete(logPath);
            }
        }
    }

    [Fact]
    public void FaultDialog_PreservesLongExceptionDetailsWithoutTruncation()
    {
        string tailMarker = "END_OF_LONG_STACK_TRACE_MARKER";
        string longDetails = new string('X', 3500) + "\n" + tailMarker;
        var fault = new AppFaultInfo(
            "Failed to read clipboard text.",
            "FileNotFoundException",
            "Missing assembly.",
            longDetails,
            DateTime.UtcNow);

        TaskDialogPage page = FaultDialog.BuildTaskDialogPage(fault, out _, out _);
        Assert.NotNull(page.Expander);
        Assert.Equal(longDetails, page.Expander!.Text);

        string fallback = FaultDialog.BuildFallbackMessage(fault);
        Assert.Contains(longDetails, fallback, StringComparison.Ordinal);
        Assert.Contains(tailMarker, fallback, StringComparison.Ordinal);
        Assert.Contains("narrator.log", fallback, StringComparison.Ordinal);
    }

    private sealed class ThrowingToStringException(string message) : Exception(message)
    {
        public override string ToString() => throw new FileNotFoundException("Simulated missing assembly during ToString().");
    }
}
