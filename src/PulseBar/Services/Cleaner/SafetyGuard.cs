using System.IO;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner;

/// <summary>Result of <see cref="SafetyGuard.Check"/>.</summary>
public readonly record struct GuardVerdict(bool Allowed, SkipReason Reason, string? Detail)
{
    public static GuardVerdict Ok => new(true, default, null);

    public static GuardVerdict Deny(SkipReason reason, string detail) => new(false, reason, detail);
}

/// <summary>
/// The Windows version of NexaBar's protect.rs. Every path the cleaner adds or deletes goes
/// through <see cref="Check"/>, at scan time and again right before the delete (TOCTOU).
/// </summary>
/// <remarks>
/// Order of checks, all fail-closed:
/// 1. Normalize: full local path only; rejects .., \\?\ and \\.\, UNC, alternate data streams,
///    trailing dots/spaces and 8.3 names that cannot be expanded.
/// 2. Allowlist first: the path must be strictly inside an allowlisted cache root (never the root
///    itself), compared case-insensitively against the root plus a trailing separator.
/// 3. Denylist: a second net (credentials, AI tool data, SDKs, browser user data, OneDrive, user
///    folders, Windows and Program Files...).
/// 4. File system: the item must exist, must not be a link or cloud placeholder, and no folder
///    between a trusted anchor (TEMP, LOCALAPPDATA, APPDATA, profile, WINDIR, ProgramData) and the
///    item may be a link either.
/// </remarks>
public sealed class SafetyGuard
{
    /// <summary>Single path segments that are protected anywhere (case-insensitive).</summary>
    private static readonly HashSet<string> DeniedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Credentials and keys
        ".ssh", ".aws", ".azure", ".gnupg", ".kube", ".docker", ".git-credentials", ".npmrc", ".gitconfig",

        // AI tool data (.cursor\extensions keeps only its .obsolete handling, see ObsoleteExemptionEnd)
        ".claude", ".codex", ".gemini", ".copilot", ".antigravity", ".antigravity-ide", ".grokbot", ".cursor",
        ".ollama", ".lmstudio",

        // Dev environments and SDKs
        ".android", ".conda", "ms-playwright", "Cypress", "pnpm-store", ".pnpm-store",

        // Browser user data
        "Cookies", "Network", "Login Data", "Web Data", "History", "Bookmarks", "Preferences", "Secure Preferences",
        "Local State", "Sessions", "Local Storage", "Session Storage", "IndexedDB", "databases", "Extensions",
        "Local Extension Settings", "Sync Extension Settings", "Managed Extension Settings", "Extension State",
        "Extension Rules", "Extension Scripts",

        // Opened Outlook attachments inside INetCache
        "Content.Outlook",

        // OneDrive (also the OneDrive app in LOCALAPPDATA\Microsoft\OneDrive)
        "OneDrive",

        // Never touched on any drive
        "$Recycle.Bin", "System Volume Information",
    };

    /// <summary>Browser databases whose SQLite journal ("History-journal") is protected too.</summary>
    private static readonly HashSet<string> JournaledNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cookies", "Login Data", "Web Data", "History", "Bookmarks",
    };

    /// <summary>Single segments matched by prefix and suffix (case-insensitive).</summary>
    private static readonly (string Prefix, string Suffix)[] DeniedGlobs =
    [
        ("thumbcache_", ".db"),
        ("", ".vhdx"),
        ("", ".avhdx"),
        ("", ".vhd"),
        ("CanonicalGroupLimited", ""), // WSL distributions in Packages
        ("miniconda", ""),
        ("anaconda", ""),
        ("miniforge", ""),
        ("mambaforge", ""),
        ("OneDrive - ", ""),
    ];

    /// <summary>Consecutive segments protected anywhere, keyed by their first segment.</summary>
    private static readonly Dictionary<string, string[][]> DeniedSequences = BuildSequences(
    [
        [".config", "gh"],
        [".cache", "huggingface"],
        [".cache", "torch"],
        [".cache", "lm-studio"],
        [".cache", "puppeteer"],
        ["Android", "Sdk"],
        [".nuget", "packages"],
        [".gradle", "wrapper"],
        [".rustup", "toolchains"],
        ["pnpm", "store"],
        ["Service Worker", "ScriptCache"],
        ["Service Worker", "Database"],
        ["Microsoft", "WindowsApps"],
        ["Microsoft", "Windows", "Fonts"],
        ["Microsoft", "Credentials"],
        ["Microsoft", "Protect"],
        ["Microsoft", "Vault"],
        ["Microsoft", "Crypto"],
    ]);

    private static readonly Func<string, bool> AnyPlainName = ObsoleteExtensions.IsPlainFolderName;

    private readonly List<AllowRule> _rules = [];
    private readonly List<DenyPrefix> _denyPrefixes = [];
    private readonly List<string> _exactProtected = [];
    private readonly List<string> _anchors;
    private readonly List<string> _warnings = [];
    private readonly HashSet<string> _droppedRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _profileSegments;
    private readonly IReadOnlyList<CleanTargets.EditorSpec> _editors;

    private readonly Lock _obsoleteGate = new();
    private readonly Dictionary<string, (DateTime ReadAt, ObsoleteExtensions.Snapshot Snapshot)> _obsoleteCache =
        new(StringComparer.OrdinalIgnoreCase);

    public SafetyGuard(CleanerPaths paths, CleanScope scope)
    {
        Paths = paths;
        Scope = scope;
        _profileSegments = SegmentsOf(paths.UserProfile).Length;
        _editors = CleanTargets.Editors(paths);

        BuildDenylist();

        // Trusted anchors for the link walk, deepest first
        _anchors = new[] { paths.Temp, paths.Downloads, paths.LocalAppData, paths.RoamingAppData, paths.UserProfile, paths.WinDir, paths.ProgramData }
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(p => p!)
            .OrderByDescending(p => p.Length)
            .ToList();

        if (scope == CleanScope.User)
        {
            BuildUserRules();
        }
        else
        {
            BuildSystemRules();
        }
    }

    public CleanerPaths Paths { get; }

    public CleanScope Scope { get; }

    /// <summary>Allowlisted roots that were dropped because they point somewhere unsafe.</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    // ---------------------------------------------------------------- public checks

    /// <summary>
    /// The full check. Allowed only if the path is strictly inside an allowlisted root, not
    /// protected, exists, and neither it nor any folder above it (up to a trusted anchor) is a link.
    /// </summary>
    public GuardVerdict Check(string path)
    {
        if (!TryNormalize(path, out string full, out string? problem))
        {
            return GuardVerdict.Deny(SkipReason.UnsafePath, problem ?? "unsafe path");
        }

        if (MatchRule(full) is not { } rule)
        {
            return GuardVerdict.Deny(SkipReason.NotAllowlisted, "not inside an allowlisted cache folder");
        }

        if (IsProtectedNormalized(full))
        {
            return GuardVerdict.Deny(SkipReason.Protected, "protected path");
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(full); // The link itself, never its target
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return GuardVerdict.Deny(SkipReason.Inaccessible, "no longer exists");
        }
        catch (Exception ex)
        {
            return GuardVerdict.Deny(SkipReason.Inaccessible, ex.GetType().Name);
        }

        if (CleanFs.IsLink(attributes))
        {
            return GuardVerdict.Deny(SkipReason.Link, "junction, symlink or mount point");
        }

        if (CleanFs.IsCloudPlaceholder(attributes))
        {
            return GuardVerdict.Deny(SkipReason.CloudPlaceholder, "cloud placeholder");
        }

        if (rule.FilesOnly && (attributes & FileAttributes.Directory) != 0)
        {
            return GuardVerdict.Deny(SkipReason.NotAllowlisted, "only files are allowed here");
        }

        if (PathGoesThroughLink(full) is { } link)
        {
            return GuardVerdict.Deny(SkipReason.Link, $"path goes through a link: {link}");
        }

        return GuardVerdict.Ok;
    }

    /// <summary>The allowlist alone (no denylist, no file-system checks).</summary>
    public bool IsAllowlisted(string path) =>
        TryNormalize(path, out string full, out _) && MatchRule(full) is not null;

    /// <summary>The denylist alone. A path that cannot be normalized counts as protected.</summary>
    public bool IsProtected(string path) =>
        !TryNormalize(path, out string full, out _) || IsProtectedNormalized(full);

    /// <summary>
    /// Whether a fixed cache root can be used: not a drive root, not protected, and not equal to
    /// or above the profile, AppData, Windows, Program Files, ProgramData, OneDrive or a user folder.
    /// </summary>
    public bool IsUsableRoot(string root, out string? problem)
    {
        if (!TryNormalize(root, out string full, out problem))
        {
            return false;
        }

        if (_droppedRoots.Contains(full))
        {
            problem = "points to an unsafe location";
            return false;
        }

        return IsSafeRoot(full, out problem);
    }

    // ---------------------------------------------------------------- normalization

    /// <summary>
    /// Full local path with no trailing separator, or false with the reason. Rejects device and UNC
    /// paths (\\?\, \\.\, \\server), relative paths, "..", ".", alternate data streams (a second ":"),
    /// wildcards and invalid characters, trailing dots/spaces, and 8.3 names that cannot be expanded.
    /// </summary>
    public static bool TryNormalize(string? input, out string full, out string? problem)
    {
        full = string.Empty;
        problem = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            problem = "empty path";
            return false;
        }

        if (input.Length >= 2 && IsSeparator(input[0]) && IsSeparator(input[1]))
        {
            problem = @"device or network path (\\?\, \\.\ or UNC)";
            return false;
        }

        foreach (char c in input)
        {
            if (c < 32 || c is '"' or '<' or '>' or '|' or '*' or '?')
            {
                problem = "invalid character";
                return false;
            }
        }

        if (input.Length < 3 || !char.IsAsciiLetter(input[0]) || input[1] != ':' || !IsSeparator(input[2]))
        {
            problem = "not a full local path";
            return false;
        }

        if (input.IndexOf(':', 2) >= 0)
        {
            problem = "alternate data stream";
            return false;
        }

        string[] rawSegments = input.Split('\\', '/');
        for (int i = 1; i < rawSegments.Length; i++)
        {
            string segment = rawSegments[i];
            if (segment == "..")
            {
                problem = "parent traversal (..)";
                return false;
            }

            if (segment == ".")
            {
                problem = "relative segment (.)";
                return false;
            }

            if (segment.Length > 0 && (segment.EndsWith('.') || segment.EndsWith(' ')))
            {
                problem = "trailing dot or space";
                return false;
            }
        }

        string normalized;
        try
        {
            normalized = CleanerPaths.TrimSeparator(Path.GetFullPath(input));
        }
        catch
        {
            problem = "cannot normalize";
            return false;
        }

        if (normalized.StartsWith(@"\\", StringComparison.Ordinal) || SegmentsOf(normalized).Contains(".."))
        {
            problem = "parent traversal (..)";
            return false;
        }

        if (HasShortNameSegment(normalized))
        {
            if (LongPath.Expand(normalized) is not { } expanded ||
                !TryNormalizeExpanded(expanded, out normalized))
            {
                problem = "8.3 short name that cannot be expanded";
                return false;
            }
        }

        full = normalized;
        return true;
    }

    /// <summary>True if path is inside root, compared against root + "\" so Temp2 is never inside Temp.</summary>
    public static bool IsStrictlyInside(string path, string root)
    {
        string prefix = root.EndsWith('\\') ? root : root + "\\";
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsInsideOrEqual(string path, string root) =>
        string.Equals(CleanerPaths.TrimSeparator(path), CleanerPaths.TrimSeparator(root), StringComparison.OrdinalIgnoreCase) ||
        IsStrictlyInside(path, root);

    /// <summary>Chromium-based only if it has Code Cache, GPUCache or a Local State file.</summary>
    public static bool HasChromiumMarker(string appDir)
    {
        try
        {
            return CleanTargets.ElectronMarkerDirs.Any(d => CleanFs.IsPlainDirectory(Path.Combine(appDir, d))) ||
                   File.Exists(Path.Combine(appDir, CleanTargets.ElectronMarkerFile));
        }
        catch
        {
            return false;
        }
    }

    private static bool TryNormalizeExpanded(string expanded, out string normalized)
    {
        normalized = CleanerPaths.TrimSeparator(expanded);
        return normalized.Length >= 3 && normalized[1] == ':' && !SegmentsOf(normalized).Contains("..");
    }

    /// <summary>A segment like PROGRA~1: "~" followed by a digit.</summary>
    private static bool HasShortNameSegment(string path)
    {
        for (int i = 0; i < path.Length - 1; i++)
        {
            if (path[i] == '~' && char.IsAsciiDigit(path[i + 1]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSeparator(char c) => c is '\\' or '/';

    private static string[] SegmentsOf(string path) =>
        path.Split('\\', StringSplitOptions.RemoveEmptyEntries);

    // ---------------------------------------------------------------- allowlist

    private sealed class AllowRule
    {
        public required string Base { get; init; }

        /// <summary>Segments under Base that make up the cache root (empty: Base is the cache root).</summary>
        public Func<string, bool>[] Pattern { get; init; } = [];

        /// <summary>Checks Base\{first segment} (the Electron "is this Chromium-based" marker).</summary>
        public Func<string, bool>? AppDirFilter { get; init; }

        /// <summary>Checks (cache root, item name): the first segment after the cache root.</summary>
        public Func<string, string, bool>? ItemFilter { get; init; }

        /// <summary>Checks the last segment (file name rules such as *.dmp).</summary>
        public Func<string, bool>? LeafFilter { get; init; }

        /// <summary>Most segments allowed after the cache root (1 = direct children only).</summary>
        public int? MaxItemDepth { get; init; }

        public bool FilesOnly { get; init; }

        /// <summary>Base is a well-known folder made safe by Pattern/filters, so it skips the root check.</summary>
        public bool TrustedBase { get; init; }
    }

    private AllowRule? MatchRule(string full)
    {
        foreach (var rule in _rules)
        {
            if (!IsStrictlyInside(full, rule.Base))
            {
                continue;
            }

            string[] rest = SegmentsOf(full[rule.Base.TrimEnd('\\').Length..]);
            int patternLength = rule.Pattern.Length;

            // Strictly inside the cache root: at least one segment after it
            if (rest.Length <= patternLength)
            {
                continue;
            }

            bool matches = true;
            for (int i = 0; i < patternLength && matches; i++)
            {
                matches = rule.Pattern[i](rest[i]);
            }

            if (!matches)
            {
                continue;
            }

            if (rule.MaxItemDepth is { } max && rest.Length - patternLength > max)
            {
                continue;
            }

            if (rule.LeafFilter is { } leaf && !leaf(rest[^1]))
            {
                continue;
            }

            string cacheRoot = patternLength == 0
                ? rule.Base
                : Path.Combine(rule.Base, string.Join('\\', rest, 0, patternLength));
            if (rule.ItemFilter is { } item && !item(cacheRoot, rest[patternLength]))
            {
                continue;
            }

            if (rule.AppDirFilter is { } appDir && (patternLength == 0 || !appDir(Path.Combine(rule.Base, rest[0]))))
            {
                continue;
            }

            return rule;
        }

        return null;
    }

    private void AddRule(AllowRule rule)
    {
        if (CleanerPaths.Normalize(rule.Base) is not { } normalized)
        {
            return;
        }

        var resolved = new AllowRule
        {
            Base = normalized,
            Pattern = rule.Pattern,
            AppDirFilter = rule.AppDirFilter,
            ItemFilter = rule.ItemFilter,
            LeafFilter = rule.LeafFilter,
            MaxItemDepth = rule.MaxItemDepth,
            FilesOnly = rule.FilesOnly,
            TrustedBase = rule.TrustedBase,
        };

        // A fixed cache root (e.g. %TEMP%) must not be a drive root, the profile, Windows...
        if (!resolved.TrustedBase && resolved.Pattern.Length == 0 && !IsSafeRoot(normalized, out string? problem))
        {
            if (_droppedRoots.Add(normalized))
            {
                _warnings.Add($"Skipped {normalized}: {problem}");
            }

            return;
        }

        _rules.Add(resolved);
    }

    private static Func<string, bool> Literal(string name) =>
        segment => segment.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static Func<string, bool>[] Literals(string relative) =>
        relative.Split('\\').Select(Literal).ToArray();

    private static bool IsCleanableStorePackage(string name) =>
        ObsoleteExtensions.IsPlainFolderName(name) && !CleanTargets.IsShellPackage(name);

    private static bool IsElectronAppName(string name) =>
        ObsoleteExtensions.IsPlainFolderName(name) && !CleanTargets.ElectronExcludedDirs.Contains(name);

    private void BuildUserRules()
    {
        var p = Paths;

        AddRule(new AllowRule { Base = p.Temp });

        foreach (var (_, root) in CleanTargets.UserCacheRoots(p))
        {
            AddRule(new AllowRule { Base = root });
        }

        AddRule(new AllowRule { Base = CleanTargets.InternetCache(p) });

        foreach (var (_, root) in CleanTargets.GpuCaches(p))
        {
            AddRule(new AllowRule { Base = root });
        }

        foreach (var browser in CleanTargets.ChromiumBrowsers)
        {
            string root = browser.Root(p);
            foreach (string leaf in CleanTargets.ChromiumProfileLeaves.Concat(CleanTargets.ChromiumOptionalProfileLeaves))
            {
                AddRule(new AllowRule
                {
                    Base = root,
                    Pattern = [CleanTargets.IsChromiumProfileName, .. Literals(leaf)],
                    TrustedBase = true,
                });
            }

            foreach (string leaf in CleanTargets.ChromiumRootLeaves.Append(CleanTargets.ChromiumOptionalModel))
            {
                AddRule(new AllowRule { Base = root, Pattern = Literals(leaf), TrustedBase = true });
            }
        }

        foreach (string leaf in CleanTargets.FirefoxLeaves)
        {
            AddRule(new AllowRule
            {
                Base = CleanTargets.FirefoxProfilesRoot(p),
                Pattern = [AnyPlainName, Literal(leaf)],
                TrustedBase = true,
            });
        }

        // Electron/Chromium desktop apps: top-level folders of APPDATA and LOCALAPPDATA only
        foreach (string appBase in new[] { p.RoamingAppData, p.LocalAppData })
        {
            foreach (string leaf in CleanTargets.ElectronLeaves)
            {
                AddRule(new AllowRule
                {
                    Base = appBase,
                    Pattern = [IsElectronAppName, .. Literals(leaf)],
                    AppDirFilter = HasChromiumMarker,
                    TrustedBase = true,
                });
            }
        }

        foreach (string leaf in CleanTargets.StoreAppLeaves)
        {
            AddRule(new AllowRule
            {
                Base = CleanTargets.PackagesRoot(p),
                Pattern = [IsCleanableStorePackage, .. Literals(leaf)],
                TrustedBase = true,
            });
        }

        foreach (var cache in CleanTargets.DevCaches(p))
        {
            AddRule(new AllowRule { Base = cache.Path });
        }

        foreach (string leaf in CleanTargets.VsCodeLeaves)
        {
            AddRule(new AllowRule { Base = CleanTargets.VsCodeRoot(p), Pattern = Literals(leaf), TrustedBase = true });
        }

        // Obsolete editor extensions: only a folder that passes every ObsoleteExtensions rule right now
        foreach (var editor in _editors)
        {
            AddRule(new AllowRule
            {
                Base = editor.ExtensionsRoot,
                ItemFilter = IsListedObsolete,
                TrustedBase = true,
            });
        }

        // Partial downloads: files directly in Downloads only
        if (p.Downloads is { } downloads)
        {
            AddRule(new AllowRule
            {
                Base = downloads,
                MaxItemDepth = 1,
                FilesOnly = true,
                LeafFilter = CleanTargets.IsPartialDownloadName,
                TrustedBase = true,
            });
        }
    }

    private void BuildSystemRules()
    {
        var p = Paths;

        AddRule(new AllowRule { Base = CleanTargets.SystemTemp(p), TrustedBase = true });

        foreach (string root in CleanTargets.SystemErrorReports(p))
        {
            AddRule(new AllowRule { Base = root, TrustedBase = true });
        }

        AddRule(new AllowRule
        {
            Base = CleanTargets.Minidumps(p),
            MaxItemDepth = 1,
            FilesOnly = true,
            LeafFilter = CleanTargets.IsDumpFileName,
            TrustedBase = true,
        });

        AddRule(new AllowRule
        {
            Base = CleanTargets.LiveKernelReports(p),
            MaxItemDepth = CleanTargets.LiveKernelReportsMaxDepth,
            FilesOnly = true,
            LeafFilter = CleanTargets.IsDumpFileName,
            TrustedBase = true,
        });

        string memoryDumpName = Path.GetFileName(CleanTargets.MemoryDump(p));
        AddRule(new AllowRule
        {
            Base = p.WinDir,
            MaxItemDepth = 1,
            FilesOnly = true,
            ItemFilter = (_, name) => name.Equals(memoryDumpName, StringComparison.OrdinalIgnoreCase),
            TrustedBase = true,
        });
    }

    /// <summary>
    /// The full obsolete-extension check (listed, newer version installed, not referenced). The
    /// folder is re-read at most every 5 seconds, so one extension's files don't re-read it per file.
    /// </summary>
    private bool IsListedObsolete(string extensionsRoot, string name)
    {
        if (!ObsoleteExtensions.IsPlainFolderName(name))
        {
            return false;
        }

        ObsoleteExtensions.Snapshot snapshot;
        lock (_obsoleteGate)
        {
            if (!_obsoleteCache.TryGetValue(extensionsRoot, out var cached) ||
                DateTime.UtcNow - cached.ReadAt > TimeSpan.FromSeconds(5))
            {
                cached = (DateTime.UtcNow, ObsoleteExtensions.Inspect(extensionsRoot));
                _obsoleteCache[extensionsRoot] = cached;
            }

            snapshot = cached.Snapshot;
        }

        return snapshot.Verify(name, out _);
    }

    // ---------------------------------------------------------------- denylist

    private sealed record DenyPrefix(string Path, IReadOnlyList<string> Exceptions);

    private void DenyUnder(string? path, params string[] exceptions)
    {
        if (CleanerPaths.Normalize(path) is { } normalized)
        {
            _denyPrefixes.Add(new DenyPrefix(normalized, exceptions.Select(e => CleanerPaths.Normalize(e) ?? e).ToList()));
        }
    }

    private void BuildDenylist()
    {
        var p = Paths;

        // The anchors themselves can never be a candidate
        foreach (string? exact in new[] { p.UserProfile, p.LocalAppData, p.RoamingAppData, p.UsersRoot, p.Temp, p.ProgramData, p.WinDir, p.SystemDriveRoot })
        {
            if (CleanerPaths.Normalize(exact) is { } normalized)
            {
                _exactProtected.Add(normalized);
            }
        }

        // User level
        DenyUnder(Path.Combine(p.LocalAppData, "Programs"));
        DenyUnder(Path.Combine(p.LocalAppData, "Docker"));
        DenyUnder(Path.Combine(p.LocalAppData, "wsl"));
        DenyUnder(Path.Combine(p.RoamingAppData, "Mozilla"));
        DenyUnder(p.PulseBarData);
        foreach (string oneDrive in p.OneDriveRoots)
        {
            DenyUnder(oneDrive);
        }

        // System level, both scopes
        foreach (string file in new[] { "pagefile.sys", "hiberfil.sys", "swapfile.sys" })
        {
            DenyUnder(Path.Combine(p.SystemDriveRoot, file));
        }

        DenyUnder(Path.Combine(p.SystemDriveRoot, "Windows.old"));
        DenyUnder(p.ProgramFiles);
        DenyUnder(p.ProgramFilesX86);
        DenyUnder(Path.Combine(p.ProgramData, "Package Cache"));
        foreach (string sub in new[] { "System32", "SysWOW64", "WinSxS", "Installer", "Prefetch", "Fonts", "assembly", "servicing", "SoftwareDistribution" })
        {
            DenyUnder(Path.Combine(p.WinDir, sub));
        }

        if (Scope == CleanScope.User)
        {
            // The normal app never touches Windows or ProgramData, even their allowlisted parts
            DenyUnder(p.WinDir);
            DenyUnder(p.ProgramData);
        }
        else
        {
            // Elevated: Windows and ProgramData only at the exact allowlisted subpaths...
            DenyUnder(p.WinDir,
                CleanTargets.SystemTemp(p),
                CleanTargets.Minidumps(p),
                CleanTargets.LiveKernelReports(p),
                CleanTargets.MemoryDump(p));
            DenyUnder(p.ProgramData, [.. CleanTargets.SystemErrorReports(p)]);

            // ...and never anything in any user profile (UAC may be approved by another admin account)
            DenyUnder(p.UsersRoot);
            DenyUnder(p.UserProfile);
        }
    }

    /// <param name="includeAnchors">False only for the root check: %TEMP% may be a cache root, never a candidate.</param>
    private bool IsProtectedNormalized(string full, bool includeAnchors = true)
    {
        if (Path.GetPathRoot(full) is { } driveRoot &&
            string.Equals(CleanerPaths.TrimSeparator(driveRoot), full, StringComparison.OrdinalIgnoreCase))
        {
            return true; // The drive root itself
        }

        foreach (string exact in _exactProtected)
        {
            if (includeAnchors && string.Equals(exact, full, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var deny in _denyPrefixes)
        {
            if (IsInsideOrEqual(full, deny.Path) && !deny.Exceptions.Any(e => IsInsideOrEqual(full, e)))
            {
                return true;
            }
        }

        foreach (string folder in Paths.KnownUserFolders())
        {
            if (!IsInsideOrEqual(full, folder))
            {
                continue;
            }

            // Downloads: only a partial-download file directly inside it is not protected
            bool partialDownload = Paths.Downloads is { } downloads &&
                string.Equals(folder, downloads, StringComparison.OrdinalIgnoreCase) &&
                IsStrictlyInside(full, downloads) &&
                SegmentsOf(full).Length == SegmentsOf(downloads).Length + 1 &&
                CleanTargets.IsPartialDownloadName(Path.GetFileName(full));
            if (!partialDownload)
            {
                return true;
            }
        }

        return MatchesDeniedSegments(full);
    }

    private bool MatchesDeniedSegments(string full)
    {
        string[] segments = SegmentsOf(full);

        // Inside the profile, match only below it, so a user name can never trigger a rule
        int start = IsStrictlyInside(full, Paths.UserProfile) ? _profileSegments : 1;
        int exemptBefore = ObsoleteExemptionEnd(full);

        for (int i = Math.Max(start, exemptBefore); i < segments.Length; i++)
        {
            string segment = segments[i];
            if (DeniedNames.Contains(segment))
            {
                return true;
            }

            if (segment.EndsWith("-journal", StringComparison.OrdinalIgnoreCase) &&
                JournaledNames.Contains(segment[..^"-journal".Length]))
            {
                return true;
            }

            foreach (var (prefix, suffix) in DeniedGlobs)
            {
                if (segment.Length >= prefix.Length + suffix.Length &&
                    segment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    segment.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (DeniedSequences.TryGetValue(segment, out var sequences))
            {
                foreach (string[] sequence in sequences)
                {
                    if (i + sequence.Length > segments.Length)
                    {
                        continue;
                    }

                    bool all = true;
                    for (int j = 1; j < sequence.Length && all; j++)
                    {
                        all = segments[i + j].Equals(sequence[j], StringComparison.OrdinalIgnoreCase);
                    }

                    if (all)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// For a path inside a listed obsolete extension (".vscode\extensions\&lt;name&gt;" or
    /// ".cursor\extensions\&lt;name&gt;"), the index of the first segment below that folder: the
    /// ".cursor" and "extensions" names before it don't count. Everything inside is still checked.
    /// Returns 0 otherwise.
    /// </summary>
    private int ObsoleteExemptionEnd(string full)
    {
        foreach (var editor in _editors)
        {
            string root = editor.ExtensionsRoot;
            if (!IsStrictlyInside(full, root))
            {
                continue;
            }

            int rootSegments = SegmentsOf(root).Length;
            string name = SegmentsOf(full)[rootSegments];
            if (IsListedObsolete(root, name))
            {
                return rootSegments + 1;
            }
        }

        return 0;
    }

    private static Dictionary<string, string[][]> BuildSequences(string[][] sequences) =>
        sequences
            .GroupBy(s => s[0], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- roots and links

    private bool IsSafeRoot(string full, out string? problem)
    {
        problem = null;
        if (IsProtectedNormalized(full, includeAnchors: false))
        {
            problem = "protected location";
            return false;
        }

        var anchors = new List<string?>
        {
            Paths.UserProfile, Paths.LocalAppData, Paths.RoamingAppData, Paths.UsersRoot, Paths.WinDir,
            Paths.ProgramData, Paths.ProgramFiles, Paths.ProgramFilesX86, Paths.PulseBarData,
        };
        anchors.AddRange(Paths.KnownUserFolders());
        anchors.AddRange(Paths.OneDriveRoots);

        foreach (string? anchor in anchors)
        {
            // The root may not be one of these folders or any folder above one
            if (!string.IsNullOrEmpty(anchor) && IsInsideOrEqual(anchor, full))
            {
                problem = $"contains {anchor}";
                return false;
            }
        }

        return true;
    }

    /// <summary>The first folder between the deepest trusted anchor and the item that is a link, or null.</summary>
    private string? PathGoesThroughLink(string full)
    {
        string? anchor = _anchors.FirstOrDefault(a => IsStrictlyInside(full, a));
        if (anchor is null)
        {
            return full; // Not under any known folder: treat as unsafe
        }

        string? dir = Path.GetDirectoryName(full);
        while (dir is not null && IsStrictlyInside(dir, anchor))
        {
            try
            {
                var attributes = File.GetAttributes(dir);
                if (CleanFs.IsLink(attributes) || CleanFs.IsCloudPlaceholder(attributes))
                {
                    return dir;
                }
            }
            catch
            {
                return dir; // Can't verify: fail closed
            }

            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }
}
