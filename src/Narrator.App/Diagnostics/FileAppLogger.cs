using System.Text;
using Narrator.Core.Diagnostics;

namespace Narrator.App.Diagnostics;

public sealed class FileAppLogger : IAppLogger
{
    private const long MaxLogBytes = 1024 * 1024;
    private readonly string _logPath;
    private readonly string _rotatedLogPath;
    private readonly object _lock = new();

    public FileAppLogger(string logFilePath)
    {
        _logPath = logFilePath;
        _rotatedLogPath = logFilePath + ".1";
    }

    public void Info(string message) => Write("INFO", message, null);

    public void Warn(string message) => Write("WARN", message, null);

    public void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private void Write(string level, string message, Exception? exception)
    {
        string line;
        try
        {
            string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            var sb = new StringBuilder();
            sb.Append('[').Append(timestamp).Append("] [").Append(level).Append("] ").AppendLine(message);

            if (exception is not null)
            {
                string exceptionText;
                try
                {
                    exceptionText = exception.ToString();
                }
                catch
                {
                    exceptionText = $"{exception.GetType().Name}: {exception.Message}";
                }

                sb.AppendLine(exceptionText);
            }

            line = sb.ToString();
        }
        catch
        {
            // Logging must never throw or disrupt fault reporting in the tray application.
            return;
        }

        lock (_lock)
        {
            try
            {
                RotateIfNeeded();
                File.AppendAllText(_logPath, line, Encoding.UTF8);
            }
            catch
            {
                // Logging must never crash the tray application.
            }
        }
    }

    private void RotateIfNeeded()
    {
        var info = new FileInfo(_logPath);
        if (!info.Exists || info.Length < MaxLogBytes)
        {
            return;
        }

        File.Move(_logPath, _rotatedLogPath, overwrite: true);
    }
}
