using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PulseBar.Services.Cleaner;

/// <summary>
/// VS Code / Cursor extension folders the editor has replaced. A folder is removable only if ALL hold:
/// 1. extensions\.obsolete (JSON like {"publisher.ext-1.2.3": true}) lists it as true,
/// 2. a newer version of the same extension ID (publisher.name) is installed in the same folder
///    (present, not obsolete, and registered in extensions.json),
/// 3. extensions\extensions.json does not reference the folder itself.
/// Anything that can't be verified (unknown name format, missing or unreadable files) is kept.
/// </summary>
public static partial class ObsoleteExtensions
{
    public const string FileName = ".obsolete";

    public const string ManifestFileName = "extensions.json";

    /// <summary>A larger file is not a real .obsolete / extensions.json; it is ignored (cannot verify).</summary>
    private const long MaxFileBytes = 8 * 1024 * 1024;

    /// <summary>"publisher.name-1.2.3" with an optional target platform ("-win32-x64").</summary>
    [GeneratedRegex(
        @"^(?<id>[A-Za-z0-9][A-Za-z0-9_-]*\.[A-Za-z0-9][A-Za-z0-9_.-]*?)-(?<version>\d+\.\d+\.\d+)" +
        @"(?:-(?<platform>win32-x64|win32-arm64|win32-ia32|linux-x64|linux-arm64|linux-armhf|alpine-x64|alpine-arm64|darwin-x64|darwin-arm64|web|universal))?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex FolderNamePattern();

    /// <summary>Folder names marked true. Anything malformed yields an empty list, never an exception.</summary>
    public static IReadOnlyList<string> Parse(string json)
    {
        var names = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return names;
            }

            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.True && IsPlainFolderName(property.Name))
                {
                    names.Add(property.Name);
                }
            }
        }
        catch (JsonException)
        {
            names.Clear();
        }

        return names;
    }

    /// <summary>
    /// Folder names referenced by extensions.json (its "relativeLocation", or the last part of
    /// "location"), or null if the file is not a JSON array (cannot verify).
    /// </summary>
    public static HashSet<string>? ParseManifest(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (entry.TryGetProperty("relativeLocation", out var relative) && relative.ValueKind == JsonValueKind.String)
                {
                    AddLastSegment(names, relative.GetString());
                }

                if (entry.TryGetProperty("location", out var location))
                {
                    if (location.ValueKind == JsonValueKind.String)
                    {
                        AddLastSegment(names, location.GetString());
                    }
                    else if (location.ValueKind == JsonValueKind.Object)
                    {
                        foreach (string key in new[] { "fsPath", "path" })
                        {
                            if (location.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                            {
                                AddLastSegment(names, value.GetString());
                            }
                        }
                    }
                }
            }

            return names;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AddLastSegment(HashSet<string> names, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string last = path.TrimEnd('/', '\\').Split('/', '\\').Last();
        if (last.Length > 0)
        {
            names.Add(Uri.UnescapeDataString(last));
        }
    }

    /// <summary>
    /// A single folder name and nothing else: no \ or /, no "..", no ":" (drive or stream), no
    /// wildcard or invalid character, no trailing dot or space (Windows would strip it).
    /// </summary>
    public static bool IsPlainFolderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255)
        {
            return false;
        }

        if (name.Contains('\\') || name.Contains('/') || name.Contains("..", StringComparison.Ordinal) ||
            name.Contains(':') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        return name != "." && !name.EndsWith('.') && !name.EndsWith(' ') && !name.StartsWith(' ');
    }

    /// <summary>Splits "publisher.name-1.2.3[-platform]" into its extension ID and version.</summary>
    public static bool TryParseFolderName(string name, out string id, out Version version)
    {
        id = string.Empty;
        version = new Version();
        var match = FolderNamePattern().Match(name);
        if (!match.Success || !Version.TryParse(match.Groups["version"].Value, out var parsed))
        {
            return false;
        }

        id = match.Groups["id"].Value;
        version = parsed;
        return true;
    }

    /// <summary>Names listed in extensionsRoot\.obsolete; empty if missing, too large or unreadable.</summary>
    public static IReadOnlyList<string> ReadFrom(string extensionsRoot) =>
        ReadSmallFile(Path.Combine(extensionsRoot, FileName)) is { } json ? Parse(json) : [];

    /// <summary>Reads .obsolete, extensions.json and the folder list once.</summary>
    public static Snapshot Inspect(string extensionsRoot)
    {
        var folders = new List<string>();
        foreach (var entry in CleanFs.ListChildren(extensionsRoot))
        {
            if (entry is DirectoryInfo && !CleanFs.IsLink(entry.Attributes) && !CleanFs.IsCloudPlaceholder(entry.Attributes))
            {
                folders.Add(entry.Name);
            }
        }

        string? manifest = ReadSmallFile(Path.Combine(extensionsRoot, ManifestFileName));
        return new Snapshot(
            new HashSet<string>(ReadFrom(extensionsRoot), StringComparer.OrdinalIgnoreCase),
            manifest is null ? null : ParseManifest(manifest),
            folders);
    }

    private static string? ReadSmallFile(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaxFileBytes ||
                (file.Attributes & (FileAttributes.ReparsePoint | CleanFs.CloudAttributes)) != 0)
            {
                return null;
            }

            return File.ReadAllText(file.FullName);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>One reading of an extensions folder.</summary>
    /// <param name="Obsolete">Names .obsolete lists as true.</param>
    /// <param name="Referenced">Folder names extensions.json references; null = missing or unreadable.</param>
    /// <param name="Folders">Real sub-folders (no links).</param>
    public sealed record Snapshot(IReadOnlySet<string> Obsolete, IReadOnlySet<string>? Referenced, IReadOnlyList<string> Folders)
    {
        /// <summary>True only if every rule holds; otherwise false with the reason it is kept.</summary>
        public bool Verify(string folderName, out string reason)
        {
            reason = string.Empty;
            if (!IsPlainFolderName(folderName) || !Obsolete.Contains(folderName))
            {
                reason = "not listed as obsolete";
                return false;
            }

            if (!TryParseFolderName(folderName, out string id, out var version))
            {
                reason = "unrecognized folder name";
                return false;
            }

            if (Referenced is null)
            {
                reason = "extensions.json missing or unreadable";
                return false;
            }

            if (Referenced.Contains(folderName))
            {
                reason = "still referenced in extensions.json";
                return false;
            }

            foreach (string other in Folders)
            {
                if (TryParseFolderName(other, out string otherId, out var otherVersion) &&
                    otherId.Equals(id, StringComparison.OrdinalIgnoreCase) &&
                    otherVersion > version &&
                    !Obsolete.Contains(other) &&
                    Referenced.Contains(other))
                {
                    return true;
                }
            }

            reason = "no newer installed version";
            return false;
        }
    }
}
