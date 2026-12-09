using System.Runtime.InteropServices;
using Narrator.App.Hotkey;

namespace Narrator.App.Diagnostics;

internal static class ProcessRestartLauncher
{
    public static bool TryLaunch(string? executablePath, string? workingDirectory, out int win32Error)
        => TryLaunch(executablePath, workingDirectory, creationFlags: 0, out win32Error);

    internal static unsafe bool TryLaunch(
        string? executablePath,
        string? workingDirectory,
        uint creationFlags,
        out int win32Error)
    {
        win32Error = 0;

        if (string.IsNullOrWhiteSpace(executablePath))
        {
            win32Error = 87; // ERROR_INVALID_PARAMETER
            return false;
        }

        string normalizedExePath = executablePath.Trim();
        if (!File.Exists(normalizedExePath))
        {
            win32Error = 2; // ERROR_FILE_NOT_FOUND
            return false;
        }

        string? normalizedWorkingDir = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : Path.GetDirectoryName(normalizedExePath);

        string commandLine = BuildQuotedCommandLine(normalizedExePath);
        char[] commandLineBuffer = new char[commandLine.Length + 1];
        commandLine.CopyTo(0, commandLineBuffer, 0, commandLine.Length);
        commandLineBuffer[commandLine.Length] = '\0';

        var startupInfo = new NativeMethods.StartupInfo
        {
            Cb = (uint)Marshal.SizeOf<NativeMethods.StartupInfo>(),
        };

        fixed (char* cmdLinePtr = commandLineBuffer)
        {
            // Invoke CreateProcessW directly rather than System.Diagnostics.Process.Start
            // so restart succeeds with zero extra managed assembly loads even if the shared
            // .NET runtime directory was removed by an in-place upgrade while running.
            bool started = NativeMethods.CreateProcess(
                normalizedExePath,
                cmdLinePtr,
                IntPtr.Zero,
                IntPtr.Zero,
                bInheritHandles: false,
                dwCreationFlags: creationFlags,
                IntPtr.Zero,
                normalizedWorkingDir,
                ref startupInfo,
                out NativeMethods.ProcessInformation processInfo);

            if (!started)
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            if (processInfo.Thread != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(processInfo.Thread);
            }

            if (processInfo.Process != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(processInfo.Process);
            }

            return true;
        }
    }

    internal static string BuildQuotedCommandLine(string executablePath)
    {
        return $"\"{executablePath}\"";
    }
}
