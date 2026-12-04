using System.Runtime.InteropServices;
using Narrator.Core.Diagnostics;
using Narrator.Core.Playback;

namespace Narrator.App.Clipboard;

public sealed class WinFormsClipboardReader : IClipboardReader
{
    private const int MaxAttempts = 5;
    private const int RetryDelayMs = 15;
    private readonly IAppLogger _logger;

    public WinFormsClipboardReader(IAppLogger logger)
    {
        _logger = logger;
    }

    public string? TryReadText()
    {
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                string? text = null;
                if (System.Windows.Forms.Clipboard.ContainsText(TextDataFormat.UnicodeText))
                {
                    text = System.Windows.Forms.Clipboard.GetText(TextDataFormat.UnicodeText);
                }
                else if (System.Windows.Forms.Clipboard.ContainsText(TextDataFormat.Text))
                {
                    text = System.Windows.Forms.Clipboard.GetText(TextDataFormat.Text);
                }

                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
            catch (ExternalException ex) when (attempt < MaxAttempts)
            {
                _logger.Warn($"Clipboard busy on attempt {attempt}/{MaxAttempts} (0x{ex.ErrorCode:X8}); retrying.");
                Thread.Sleep(RetryDelayMs);
            }
            catch (ExternalException ex)
            {
                _logger.Warn($"Clipboard remained unavailable after {MaxAttempts} attempts (0x{ex.ErrorCode:X8}).");
                return null;
            }
            catch (Exception ex)
            {
                _logger.Error("Failed to read clipboard text.", ex);
                return null;
            }
        }

        return null;
    }
}
