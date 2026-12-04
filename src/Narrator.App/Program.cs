using Narrator.App.Diagnostics;

namespace Narrator.App;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\Narrator_SingleInstance_Mutex";

    [STAThread]
    private static void Main()
    {
        using var singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            return;
        }

        try
        {
            ApplicationConfiguration.Initialize();
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());

            string baseDir = AppContext.BaseDirectory;
            string configPath = Path.Combine(baseDir, "config.json");
            string logPath = Path.Combine(baseDir, "narrator.log");
            var logger = new FileAppLogger(logPath);

            using var context = new NarratorApplicationContext(configPath, logger);
            Application.Run(context);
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
        }
    }
}
