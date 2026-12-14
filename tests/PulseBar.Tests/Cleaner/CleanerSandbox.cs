using System.Diagnostics;
using System.IO;
using PulseBar.Services.Cleaner;

namespace PulseBar.Tests.Cleaner;

/// <summary>
/// A fake Windows layout in a fresh temp folder: Users\alice\AppData\..., Windows, ProgramData...
/// Every CleanerPaths value points inside it, so no test can reach the real AppData.
/// </summary>
internal sealed class CleanerSandbox : IDisposable
{
    public static readonly TimeSpan Old = TimeSpan.FromDays(10);
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(30);

    private readonly List<string> _junctions = [];

    public CleanerSandbox(Func<CleanerPaths, CleanerPaths>? customize = null)
    {
        string baseDir = CleanerPaths.Normalize(Path.GetTempPath())!;
        string root = Path.Combine(baseDir, "PulseBarCleanerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Root = CleanerPaths.Normalize(root)!;

        string profile = Path.Combine(Root, "Users", "alice");
        var paths = new CleanerPaths
        {
            UserProfile = profile,
            LocalAppData = Path.Combine(profile, "AppData", "Local"),
            RoamingAppData = Path.Combine(profile, "AppData", "Roaming"),
            Temp = Path.Combine(profile, "AppData", "Local", "Temp"),
            UsersRoot = Path.Combine(Root, "Users"),
            WinDir = Path.Combine(Root, "Windows"),
            ProgramData = Path.Combine(Root, "ProgramData"),
            ProgramFiles = Path.Combine(Root, "Program Files"),
            ProgramFilesX86 = Path.Combine(Root, "Program Files (x86)"),
            SystemDriveRoot = Root,
            Downloads = Path.Combine(profile, "Downloads"),
            Documents = Path.Combine(profile, "Documents"),
            Desktop = Path.Combine(profile, "Desktop"),
            Pictures = Path.Combine(profile, "Pictures"),
            Videos = Path.Combine(profile, "Videos"),
            Music = Path.Combine(profile, "Music"),
            OneDriveRoots = [Path.Combine(profile, "OneDrive")],
        };

        foreach (string dir in new[]
                 {
                     paths.LocalAppData, paths.RoamingAppData, paths.Temp, paths.WinDir, paths.ProgramData,
                     paths.ProgramFiles, paths.ProgramFilesX86, paths.Downloads!, paths.Documents!, paths.Desktop!,
                     paths.Pictures!, paths.Videos!, paths.Music!,
                 })
        {
            Directory.CreateDirectory(dir);
        }

        Paths = customize is null ? paths : customize(paths);
    }

    public string Root { get; }

    public CleanerPaths Paths { get; }

    public string Profile => Paths.UserProfile;

    /// <summary>Path under the sandbox root, e.g. At(@"Users\alice\.ssh\id").</summary>
    public string At(string relative) => Path.Combine(Root, relative);

    public string Local(string relative) => Path.Combine(Paths.LocalAppData, relative);

    public string Roaming(string relative) => Path.Combine(Paths.RoamingAppData, relative);

    public string Temp(string relative) => Path.Combine(Paths.Temp, relative);

    /// <summary>Creates a file (and its folders) with the given size and age (write and creation time).</summary>
    public string File(string path, int bytes = 64, TimeSpan? age = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllBytes(path, new byte[bytes]);
        SetAge(path, age ?? Old);
        return path;
    }

    public string Dir(string path, TimeSpan? age = null)
    {
        Directory.CreateDirectory(path);
        SetAge(path, age ?? Old);
        return path;
    }

    /// <summary>Sets write and creation time of one file or folder to now minus age.</summary>
    public static void SetAge(string path, TimeSpan age)
    {
        DateTime time = DateTime.UtcNow - age;
        if (Directory.Exists(path))
        {
            Directory.SetCreationTimeUtc(path, time);
            Directory.SetLastWriteTimeUtc(path, time);
        }
        else
        {
            System.IO.File.SetCreationTimeUtc(path, time);
            System.IO.File.SetLastWriteTimeUtc(path, time);
        }
    }

    /// <summary>Ages a whole tree (bottom-up, never through links), so creating children doesn't leave a fresh folder time.</summary>
    public static void AgeTree(string path, TimeSpan age)
    {
        var info = new DirectoryInfo(path);
        if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var entry in info.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    if (entry is DirectoryInfo)
                    {
                        AgeTree(entry.FullName, age);
                    }
                    else
                    {
                        SetAge(entry.FullName, age);
                    }
                }
            }
        }

        if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            SetAge(path, age);
        }
    }

    /// <summary>Creates a directory junction with mklink /J (no admin needed).</summary>
    public string Junction(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(link);
        psi.ArgumentList.Add(target);

        using var process = Process.Start(psi)!;
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !Directory.Exists(link))
        {
            throw new InvalidOperationException($"mklink /J failed: {error}");
        }

        _junctions.Add(link);
        return link;
    }

    /// <summary>Every file under the sandbox (never through links) with its size.</summary>
    public SortedDictionary<string, long> Snapshot()
    {
        var files = new SortedDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(Root);
        while (stack.Count > 0)
        {
            foreach (var entry in new DirectoryInfo(stack.Pop()).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if (entry is FileInfo file)
                {
                    files[file.FullName] = file.Length;
                }
                else
                {
                    stack.Push(entry.FullName);
                }
            }
        }

        return files;
    }

    public void Dispose()
    {
        // Remove the links themselves first, so the recursive delete can never reach a target
        foreach (string junction in _junctions)
        {
            try
            {
                Directory.Delete(junction, recursive: false);
            }
            catch
            {
                // Best effort
            }
        }

        try
        {
            foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = true }))
            {
                file.Attributes = FileAttributes.Normal;
            }

            Directory.Delete(Root, recursive: true);
        }
        catch
        {
            // Leftovers in %TEMP% are harmless
        }
    }
}
