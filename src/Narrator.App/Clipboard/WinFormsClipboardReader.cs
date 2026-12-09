using System.Runtime.InteropServices;
using Narrator.Core.Diagnostics;
using Narrator.Core.Playback;

namespace Narrator.App.Clipboard;

public sealed class WinFormsClipboardReader : IClipboardReader, IUnexpectedExceptionSource
{
    private const int MaxAttempts = 5;
    private const int RetryDelayMs = 15;
    private readonly IAppLogger _logger;
    private readonly Func<string?> _readClipboardText;
    private readonly int _retryDelayMs;

    public WinFormsClipboardReader(IAppLogger logger)
        : this(logger, ReadFromWinFormsClipboard, RetryDelayMs)
    {
    }

    internal WinFormsClipboardReader(
        IAppLogger logger,
        Func<string?> readClipboardText,
        int retryDelayMs = RetryDelayMs)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _readClipboardText = readClipboardText ?? throw new ArgumentNullException(nameof(readClipboardText));
        _retryDelayMs = retryDelayMs;
    }

    public event Action<string, Exception>? UnexpectedExceptionOccurred;

    public string? TryReadText()
    {
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                string? text = _readClipboardText();
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
            catch (ExternalException ex) when (attempt < MaxAttempts)
            {
                _logger.Warn($"Clipboard busy on attempt {attempt}/{MaxAttempts} (0x{ex.ErrorCode:X8}); retrying.");
                if (_retryDelayMs > 0)
                {
                    Thread.Sleep(_retryDelayMs);
                }
            }
            catch (ExternalException ex)
            {
                _logger.Warn($"Clipboard remained unavailable after {MaxAttempts} attempts (0x{ex.ErrorCode:X8}).");
                return null;
            }
            catch (Exception ex)
            {
                const string message = "Failed to read clipboard text.";
                try
                {
                    _logger.Error(message, ex);
                }
                catch
                {
                    // Logging failure must never prevent reporting an unexpected fault.
                }

                UnexpectedExceptionOccurred?.Invoke(message, ex);
                return null;
            }
        }

        return null;
    }

    private static string? ReadFromWinFormsClipboard()
    {
        if (System.Windows.Forms.Clipboard.ContainsText(TextDataFormat.UnicodeText))
        {
            return System.Windows.Forms.Clipboard.GetText(TextDataFormat.UnicodeText);
        }

        if (System.Windows.Forms.Clipboard.ContainsText(TextDataFormat.Text))
        {
            return System.Windows.Forms.Clipboard.GetText(TextDataFormat.Text);
        }

        return null;
    }
}
