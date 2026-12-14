using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PulseBar.Services.Cleaner;

/// <summary>Which apps are running, so their caches are skipped (never killed).</summary>
public static class RunningApps
{
    /// <summary>Lowercase process names of this session's visible processes. Never throws.</summary>
    public static HashSet<string> Snapshot()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return names;
        }

        foreach (var process in processes)
        {
            try
            {
                names.Add(process.ProcessName.ToLowerInvariant());
            }
            catch
            {
                // Exited meanwhile
            }
            finally
            {
                process.Dispose();
            }
        }

        return names;
    }

    /// <summary>
    /// Package family names of running packaged (Store) apps, e.g.
    /// "Microsoft.WindowsCalculator_8wekyb3d8bbwe": the same as the app's folder name in
    /// %LOCALAPPDATA%\Packages. A process that can't be queried is left out. Never throws.
    /// </summary>
    public static HashSet<string> PackageFamilySnapshot()
    {
        var families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return families;
        }

        foreach (var process in processes)
        {
            try
            {
                if (PackageFamilyOf(process.Id) is { } family)
                {
                    families.Add(family);
                }
            }
            catch
            {
                // Exited or not accessible
            }
            finally
            {
                process.Dispose();
            }
        }

        return families;
    }

    private static string? PackageFamilyOf(int processId)
    {
        const uint ProcessQueryLimitedInformation = 0x1000;
        const int ErrorInsufficientBuffer = 122;

        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle.IsInvalid)
        {
            return null;
        }

        uint length = 0;
        if (GetPackageFamilyName(handle, ref length, null) != ErrorInsufficientBuffer || length == 0 || length > 1024)
        {
            return null; // Not a packaged process (APPMODEL_ERROR_NO_PACKAGE) or unexpected
        }

        var buffer = new char[length];
        return GetPackageFamilyName(handle, ref length, buffer) == 0 && length > 0
            ? new string(buffer, 0, (int)length - 1)
            : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFamilyName(SafeProcessHandle hProcess, ref uint packageFamilyNameLength, [Out] char[]? packageFamilyName);

    /// <summary>Any of these exact process names (without .exe) is running.</summary>
    public static bool IsAnyRunning(IReadOnlySet<string> running, IEnumerable<string> processNames) =>
        processNames.Any(running.Contains);

    /// <summary>
    /// NexaBar's dir_belongs_to_running_app: the folder name equals a process name, or (4+ chars)
    /// is contained in one. "Slack" matches slack.exe.
    /// </summary>
    public static bool DirBelongsToRunningApp(string dirName, IReadOnlySet<string> running)
    {
        string lower = dirName.ToLowerInvariant();
        return running.Any(name => name == lower || (lower.Length >= 4 && name.Contains(lower, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Chromium's ProcessSingleton keeps "lockfile" open with delete-on-close while the browser or
    /// Electron app runs, so the file existing means it is running. Only checks existence; never opens it.
    /// </summary>
    public static bool HasChromiumLock(string userDataDir)
    {
        try
        {
            return File.Exists(Path.Combine(userDataDir, CleanTargets.ChromiumLockFile));
        }
        catch
        {
            return true; // Fail closed
        }
    }
}
