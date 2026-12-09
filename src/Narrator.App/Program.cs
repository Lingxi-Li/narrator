using Narrator.App.Diagnostics;

namespace Narrator.App;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\Narrator_SingleInstance_Mutex";

    [STAThread]
    private static void Main()
    {
        string? executablePath = Environment.ProcessPath;
        string baseDir = AppContext.BaseDirectory;
        bool restartRequested = false;

        var singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            singleInstanceMutex.Dispose();
            return;
        }

        FileAppLogger? logger = null;

        try
        {
            ApplicationConfiguration.Initialize();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());

            string configPath = Path.Combine(baseDir, "config.json");
            string logPath = Path.Combine(baseDir, "narrator.log");
            logger = new FileAppLogger(logPath);

            using var context = new NarratorApplicationContext(configPath, logger);

            ThreadExceptionEventHandler uiExceptionHandler = (_, args) =>
            {
                const string message = "Unhandled UI thread exception.";
                logger.Error(message, args.Exception);
                context.ReportFatalException(message, args.Exception);
            };

            UnhandledExceptionEventHandler domainExceptionHandler = (_, args) =>
            {
                if (args.ExceptionObject is Exception ex)
                {
                    const string message = "Unhandled AppDomain exception.";
                    logger.Error(message, ex);

                    // Only non-terminating AppDomain notifications can transition to interactive lockdown;
                    // terminating exceptions end the process once this callback returns.
                    if (!args.IsTerminating)
                    {
                        context.ReportFatalException(message, ex);
                    }
                }
            };

            Application.ThreadException += uiExceptionHandler;
            AppDomain.CurrentDomain.UnhandledException += domainExceptionHandler;

            try
            {
                Application.Run(context);
            }
            finally
            {
                Application.ThreadException -= uiExceptionHandler;
                AppDomain.CurrentDomain.UnhandledException -= domainExceptionHandler;
                restartRequested = context.RestartRequested;
            }
        }
        finally
        {
            try
            {
                singleInstanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Ignore if ownership was already released.
            }

            singleInstanceMutex.Dispose();
        }

        // Launch the replacement process only after the single-instance mutex is fully released and closed.
        if (restartRequested)
        {
            if (!ProcessRestartLauncher.TryLaunch(executablePath, baseDir, out int win32Error))
            {
                logger?.Error($"Failed to restart Narrator ('{executablePath ?? "<null>"}', Win32 error {win32Error}).");
            }
        }
    }
}
