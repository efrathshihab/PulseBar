using System.IO;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner;

/// <summary>
/// File-system helpers that never follow links and never touch cloud placeholders.
/// Everything here reads only names, attributes, sizes and times (from directory listings).
/// </summary>
public static class CleanFs
{
    /// <summary>FILE_ATTRIBUTE_RECALL_ON_OPEN</summary>
    public const FileAttributes RecallOnOpen = (FileAttributes)0x40000;

    /// <summary>FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS</summary>
    public const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;

    /// <summary>OneDrive (cloud) placeholders: opening one may download it, so they are never touched.</summary>
    public const FileAttributes CloudAttributes = FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess;

    /// <summary>Deeper than this inside a candidate is not measured (NexaBar uses 24 too).</summary>
    public const int MaxDepth = 24;

    /// <summary>
    /// Shows hidden and system entries (AttributesToSkip = 0), never recurses, and skips folders
    /// it cannot read instead of throwing.
    /// </summary>
    private static readonly EnumerationOptions ListingOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    public static bool IsLink(FileAttributes attributes) => (attributes & FileAttributes.ReparsePoint) != 0;

    public static bool IsCloudPlaceholder(FileAttributes attributes) => (attributes & CloudAttributes) != 0;

    /// <summary>Newest of write and creation time. Extracted archives keep old write times but get a new creation time.</summary>
    public static DateTime NewestTimeUtc(FileSystemInfo info)
    {
        try
        {
            DateTime write = info.LastWriteTimeUtc;
            DateTime created = info.CreationTimeUtc;
            return write > created ? write : created;
        }
        catch
        {
            return DateTime.MaxValue; // Unknown age counts as "new": fail closed
        }
    }

    /// <summary>Directory entries, or nothing if the folder can't be listed. Never throws.</summary>
    public static List<FileSystemInfo> ListChildren(string directory)
    {
        var list = new List<FileSystemInfo>();
        try
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", ListingOptions))
            {
                list.Add(entry);
            }
        }
        catch
        {
            // Missing or unreadable: nothing to list
        }

        return list;
    }

    /// <summary>True if the path is an existing real directory (not a link, not a placeholder).</summary>
    public static bool IsPlainDirectory(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            return info.Exists && !IsLink(info.Attributes) && !IsCloudPlaceholder(info.Attributes);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Opens the file with FileShare.None and closes it at once: proves no other program has it
    /// open. Any failure (in use, denied, gone) returns false, so the caller skips it.
    /// </summary>
    public static bool CanOpenExclusively(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.None);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Size of a file or folder tree, NexaBar's measure_no_follow: links are never entered,
    /// placeholders never opened, protected entries never counted, and the walk stops at
    /// <see cref="MaxDepth"/>. Iterative, so a deep tree can't overflow the stack.
    /// </summary>
    public static Measurement Measure(FileSystemInfo item, SafetyGuard guard, CancellationToken token)
    {
        var result = new Measurement { NewestUtc = NewestTimeUtc(item) };

        if (item is FileInfo file)
        {
            result.Bytes = SafeLength(file);
            result.Files = 1;
            return result;
        }

        var stack = new Stack<(string Path, int Depth)>();
        stack.Push((item.FullName, 0));
        while (stack.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (dir, depth) = stack.Pop();
            foreach (var entry in ListChildren(dir))
            {
                var attributes = entry.Attributes;
                if (IsLink(attributes))
                {
                    result.Links++;
                    continue;
                }

                if (IsCloudPlaceholder(attributes))
                {
                    result.Placeholders++;
                    continue;
                }

                if (guard.IsProtected(entry.FullName))
                {
                    result.Protected++;
                    continue;
                }

                DateTime newest = NewestTimeUtc(entry);
                if (newest > result.NewestUtc)
                {
                    result.NewestUtc = newest;
                }

                if (entry is FileInfo childFile)
                {
                    result.Bytes += SafeLength(childFile);
                    result.Files++;
                }
                else if (depth + 1 >= MaxDepth)
                {
                    result.TooDeep++;
                }
                else
                {
                    stack.Push((entry.FullName, depth + 1));
                }
            }
        }

        return result;
    }

    private static ulong SafeLength(FileInfo file)
    {
        try
        {
            return (ulong)Math.Max(0, file.Length);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Result of <see cref="Measure"/>.</summary>
    public sealed class Measurement
    {
        public ulong Bytes { get; set; }

        public int Files { get; set; }

        public DateTime NewestUtc { get; set; }

        /// <summary>Links found inside and not entered.</summary>
        public int Links { get; set; }

        public int Placeholders { get; set; }

        public int Protected { get; set; }

        public int TooDeep { get; set; }

        /// <summary>Records what was left out, so the section can show it.</summary>
        public void AddSkipsTo(CleanSection section, string path)
        {
            if (Links > 0)
            {
                section.AddSkip(path, SkipReason.Link, $"{Links} link(s) inside, not followed");
            }

            if (Placeholders > 0)
            {
                section.AddSkip(path, SkipReason.CloudPlaceholder, $"{Placeholders} cloud placeholder(s) inside");
            }

            if (Protected > 0)
            {
                section.AddSkip(path, SkipReason.Protected, $"{Protected} protected entr(ies) inside");
            }

            if (TooDeep > 0)
            {
                section.AddSkip(path, SkipReason.TooDeep, $"{TooDeep} folder(s) deeper than {MaxDepth} levels");
            }
        }
    }
}
