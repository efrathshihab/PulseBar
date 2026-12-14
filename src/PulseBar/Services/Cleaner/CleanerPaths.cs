using System.IO;
using System.Runtime.InteropServices;

namespace PulseBar.Services.Cleaner;

/// <summary>
/// Every folder the cleaner reasons about, resolved once. Production code uses
/// <see cref="FromEnvironment"/>; tests build one that points into a temp sandbox, so a test can
/// never reach real AppData. Nothing here is hardcoded: no drive letter and no user name.
/// </summary>
/// <remarks>All values are full paths without a trailing separator (except a drive root).</remarks>
public sealed record CleanerPaths
{
    public required string UserProfile { get; init; }

    /// <summary>%LOCALAPPDATA%</summary>
    public required string LocalAppData { get; init; }

    /// <summary>%APPDATA%</summary>
    public required string RoamingAppData { get; init; }

    /// <summary>%TEMP%</summary>
    public required string Temp { get; init; }

    /// <summary>Parent of all user profiles (normally ...\Users).</summary>
    public required string UsersRoot { get; init; }

    /// <summary>%WINDIR%</summary>
    public required string WinDir { get; init; }

    /// <summary>%ProgramData%</summary>
    public required string ProgramData { get; init; }

    public required string ProgramFiles { get; init; }

    public required string ProgramFilesX86 { get; init; }

    /// <summary>Root of the Windows drive (pagefile.sys, System Volume Information...).</summary>
    public required string SystemDriveRoot { get; init; }

    public string? Downloads { get; init; }

    public string? Documents { get; init; }

    public string? Desktop { get; init; }

    public string? Pictures { get; init; }

    public string? Videos { get; init; }

    public string? Music { get; init; }

    /// <summary>OneDrive folders from %OneDrive%, %OneDriveConsumer% and %OneDriveCommercial%.</summary>
    public IReadOnlyList<string> OneDriveRoots { get; init; } = [];

    /// <summary>PulseBar's own data (settings, clipboard, logs): always protected.</summary>
    public string PulseBarData => Path.Combine(LocalAppData, "PulseBar");

    /// <summary>The user's known folders that are never cleaned (Downloads only has the partial-download rule).</summary>
    public IEnumerable<string> KnownUserFolders()
    {
        foreach (string? folder in new[] { Documents, Desktop, Pictures, Videos, Music, Downloads })
        {
            if (!string.IsNullOrEmpty(folder))
            {
                yield return folder;
            }
        }
    }

    /// <summary>
    /// Resolves the current user's folders. Throws <see cref="InvalidOperationException"/> if an
    /// essential one is missing (the cleaner then shows N/A instead of guessing).
    /// </summary>
    public static CleanerPaths FromEnvironment()
    {
        string profile = Required(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "user profile");
        string local = Required(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LOCALAPPDATA");
        string roaming = Required(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "APPDATA");
        string temp = Required(Environment.GetEnvironmentVariable("TEMP") ?? Path.GetTempPath(), "TEMP");
        string winDir = Required(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "WINDIR");
        string programData = Required(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ProgramData");
        string programFiles = Required(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Program Files");
        string programFilesX86 = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)) ?? programFiles;
        string systemRoot = Required(Path.GetPathRoot(winDir), "system drive");
        string usersRoot = Required(Path.GetDirectoryName(profile), "users folder");

        var oneDrive = new List<string>();
        foreach (string name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            if (Normalize(Environment.GetEnvironmentVariable(name)) is { } path &&
                !oneDrive.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                oneDrive.Add(path);
            }
        }

        return new CleanerPaths
        {
            UserProfile = profile,
            LocalAppData = local,
            RoamingAppData = roaming,
            Temp = temp,
            UsersRoot = usersRoot,
            WinDir = winDir,
            ProgramData = programData,
            ProgramFiles = programFiles,
            ProgramFilesX86 = programFilesX86,
            SystemDriveRoot = systemRoot,
            Downloads = Normalize(KnownFolder(DownloadsFolderId)),
            Documents = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            Desktop = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            Pictures = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            Videos = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)),
            Music = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)),
            OneDriveRoots = oneDrive,
        };
    }

    /// <summary>
    /// Full path, 8.3 short names expanded (TEMP is often C:\Users\JOHNSM~1\...), no trailing
    /// separator. Null if empty, relative or unusable.
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            string full = Path.GetFullPath(path);
            if (LongPath.Expand(full) is { } expanded)
            {
                full = expanded;
            }

            return TrimSeparator(full);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Removes a trailing separator, except from a drive root ("C:\").</summary>
    public static string TrimSeparator(string path)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(path);
        return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + Path.DirectorySeparatorChar : trimmed;
    }

    private static string Required(string? path, string what) =>
        Normalize(path) ?? throw new InvalidOperationException($"Could not resolve the {what} folder.");

    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    /// <summary>SHGetKnownFolderPath: the real path even if the folder was moved.</summary>
    private static string? KnownFolder(Guid id)
    {
        IntPtr pathPtr = IntPtr.Zero;
        try
        {
            int hr = SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out pathPtr);
            return hr == 0 ? Marshal.PtrToStringUni(pathPtr) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pathPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pathPtr);
            }
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
}

/// <summary>Expands 8.3 short names (PROGRA~1) with GetLongPathNameW.</summary>
internal static class LongPath
{
    /// <summary>The long form of an existing path, or null if it cannot be expanded.</summary>
    public static string? Expand(string fullPath)
    {
        try
        {
            var buffer = new char[512];
            for (int attempt = 0; attempt < 2; attempt++)
            {
                uint length = GetLongPathNameW(fullPath, buffer, (uint)buffer.Length);
                if (length == 0)
                {
                    return null;
                }

                if (length < buffer.Length)
                {
                    return new string(buffer, 0, (int)length);
                }

                buffer = new char[length + 1];
            }
        }
        catch
        {
            // Fall through: cannot expand
        }

        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string lpszShortPath, [Out] char[] lpszLongPath, uint cchBuffer);
}
