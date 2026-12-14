using System.IO;

namespace PulseBar.Services.Cleaner;

/// <summary>
/// The allowlist in one place. SafetyGuard builds its allow rules from these lists and the
/// collectors scan them, so a collector can never add a target the guard doesn't know.
/// </summary>
public static class CleanTargets
{
    /// <summary>%TEMP% entries must be untouched this long (everything inside them too).</summary>
    public static readonly TimeSpan TempMinAge = TimeSpan.FromHours(24);

    /// <summary>A GPU shader cache is cleaned only if nothing in it changed for this long.</summary>
    public static readonly TimeSpan GpuQuietPeriod = TimeSpan.FromHours(24);

    /// <summary>Partial downloads must be older than this.</summary>
    public static readonly TimeSpan PartialDownloadMinAge = TimeSpan.FromDays(1);

    /// <summary>Every system target (elevated mode) must be older than this.</summary>
    public static readonly TimeSpan SystemMinAge = TimeSpan.FromDays(7);

    /// <summary>A Chromium browser's User Data folder; skipped while any of its processes run.</summary>
    public sealed record BrowserSpec(string Name, string[] Processes, string[] RootFromLocalAppData)
    {
        public string Root(CleanerPaths paths) => Path.Combine([paths.LocalAppData, .. RootFromLocalAppData]);
    }

    public static readonly BrowserSpec[] ChromiumBrowsers =
    [
        new("Chrome", ["chrome"], ["Google", "Chrome", "User Data"]),
        new("Edge", ["msedge"], ["Microsoft", "Edge", "User Data"]),
        new("Brave", ["brave"], ["BraveSoftware", "Brave-Browser", "User Data"]),
        new("Vivaldi", ["vivaldi"], ["Vivaldi", "User Data"]),
        new("Opera", ["opera"], ["Opera Software", "Opera Stable"]),
        new("Opera GX", ["opera"], ["Opera Software", "Opera GX Stable"]),
    ];

    /// <summary>Cache leaves inside each profile folder (Default, Profile *, Guest Profile).</summary>
    public static readonly string[] ChromiumProfileLeaves =
    [
        "Cache", "Code Cache", "GPUCache", "DawnCache", "GraphiteDawnCache", "GrShaderCache", "ShaderCache",
        "Application Cache",
    ];

    /// <summary>
    /// Offline data of installed web apps (PWAs), inside each profile folder. Optional and off by
    /// default: after cleaning, those apps need to go online once.
    /// </summary>
    public static readonly string[] ChromiumOptionalProfileLeaves = [@"Service Worker\CacheStorage"];

    /// <summary>Cache leaves directly in User Data.</summary>
    public static readonly string[] ChromiumRootLeaves =
    [
        "ShaderCache", "GrShaderCache", "GraphiteDawnCache", "component_crx_cache", @"Crashpad\reports",
    ];

    /// <summary>On-device AI model in User Data: re-downloaded by the browser, so optional and off by default.</summary>
    public const string ChromiumOptionalModel = "OptGuideOnDeviceModel";

    /// <summary>Chromium's ProcessSingleton keeps this file open (delete-on-close) while the browser or app runs.</summary>
    public const string ChromiumLockFile = "lockfile";

    public static bool IsChromiumProfileName(string name) =>
        name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Guest Profile", StringComparison.OrdinalIgnoreCase) ||
        (name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase) && name.Length > "Profile ".Length);

    public static readonly string[] FirefoxProcesses = ["firefox"];

    /// <summary>Inside %LOCALAPPDATA%\Mozilla\Firefox\Profiles\*. Never %APPDATA%\Mozilla.</summary>
    public static readonly string[] FirefoxLeaves = ["cache2", "startupCache", "thumbnails"];

    public static string FirefoxProfilesRoot(CleanerPaths paths) =>
        Path.Combine(paths.LocalAppData, "Mozilla", "Firefox", "Profiles");

    /// <summary>An app folder counts as Chromium/Electron only if it has one of these folders...</summary>
    public static readonly string[] ElectronMarkerDirs = ["Code Cache", "GPUCache"];

    /// <summary>...or this file. A folder that is merely named Cache is not enough.</summary>
    public const string ElectronMarkerFile = "Local State";

    public static readonly string[] ElectronLeaves =
    [
        "Cache", "Code Cache", "GPUCache", "DawnCache", "GraphiteDawnCache", "ShaderCache", "CachedData",
        @"Crashpad\reports", "logs",
    ];

    /// <summary>Top-level folders of %APPDATA% / %LOCALAPPDATA% that are never treated as Electron apps.</summary>
    public static readonly HashSet<string> ElectronExcludedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        // Browser roots (cleaned by their own rules)
        "Google", "BraveSoftware", "Vivaldi", "Opera Software", "Mozilla",
        "Microsoft", "Packages", "Programs", "PulseBar",
    };

    /// <summary>Only these, inside %LOCALAPPDATA%\Packages\*. Never LocalCache, LocalState, RoamingState or Settings.</summary>
    public static readonly string[] StoreAppLeaves = [@"AC\INetCache", @"AC\Temp", "TempState"];

    public static string PackagesRoot(CleanerPaths paths) => Path.Combine(paths.LocalAppData, "Packages");

    /// <summary>
    /// Package-name prefixes of Windows shell and system packages, never cleaned (Start menu,
    /// Settings, Search, the sign-in broker, WSL...). Matched case-insensitively.
    /// </summary>
    private static readonly string[] ShellPackagePrefixes =
    [
        "Microsoft.Windows.", // StartMenuExperienceHost, ShellExperienceHost, Search, CloudExperienceHost...
        "MicrosoftWindows.", // Client.CBS, Client.WebExperience, Client.Core...
        "Windows.", // windows.immersivecontrolpanel (Settings), Windows.PrintDialog...
        "Microsoft.AAD.BrokerPlugin",
        "Microsoft.AccountsControl",
        "Microsoft.BioEnrollment",
        "Microsoft.CredDialogHost",
        "Microsoft.ECApp",
        "Microsoft.LockApp",
        "Microsoft.Win32WebViewHost",
        "Microsoft.XboxGameCallableUI",
        "MicrosoftCorporationII.WindowsSubsystemFor", // WSL
        "CanonicalGroupLimited", // WSL distributions
        "NcsiUwpApp",
    ];

    /// <summary>
    /// A Windows shell/system package: one of the prefixes above, or a GUID-named system package
    /// (File Explorer, file picker...). "Microsoft.WindowsStore_8wekyb3d8bbwe" is not one.
    /// </summary>
    public static bool IsShellPackage(string packageFolderName)
    {
        if (ShellPackagePrefixes.Any(prefix => packageFolderName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return packageFolderName.Length >= 36 && Guid.TryParse(packageFolderName.AsSpan(0, 36), out _);
    }

    public static IReadOnlyList<(string Label, string Path)> UserCacheRoots(CleanerPaths p) =>
    [
        ("Crash dumps", Path.Combine(p.LocalAppData, "CrashDumps")),
        ("Error reports", Path.Combine(p.LocalAppData, "Microsoft", "Windows", "WER", "ReportArchive")),
        ("Error reports", Path.Combine(p.LocalAppData, "Microsoft", "Windows", "WER", "ReportQueue")),
        ("Error reports", Path.Combine(p.LocalAppData, "Microsoft", "Windows", "WER", "Temp")),
    ];

    /// <summary>Content.Outlook inside it (opened Outlook attachments) is excluded by the denylist.</summary>
    public static string InternetCache(CleanerPaths p) => Path.Combine(p.LocalAppData, "Microsoft", "Windows", "INetCache");

    public static IReadOnlyList<(string Label, string Path)> GpuCaches(CleanerPaths p) =>
    [
        ("DirectX", Path.Combine(p.LocalAppData, "D3DSCache")),
        ("NVIDIA DX", Path.Combine(p.LocalAppData, "NVIDIA", "DXCache")),
        ("NVIDIA GL", Path.Combine(p.LocalAppData, "NVIDIA", "GLCache")),
        ("NVIDIA", Path.Combine(p.LocalAppData, "NVIDIA Corporation", "NV_Cache")),
        ("AMD DX", Path.Combine(p.LocalAppData, "AMD", "DxCache")),
        ("AMD DXC", Path.Combine(p.LocalAppData, "AMD", "DxcCache")),
        ("AMD GL", Path.Combine(p.LocalAppData, "AMD", "GLCache")),
        ("AMD Vulkan", Path.Combine(p.LocalAppData, "AMD", "VkCache")),
        ("Intel", Path.Combine(p.LocalAppData, "Intel", "ShaderCache")),
    ];

    /// <summary>A developer cache, skipped while any of <see cref="BlockingProcesses"/> runs.</summary>
    public sealed record DevCache(string Label, string Path, string[] BlockingProcesses)
    {
        public DevCache(string label, string path)
            : this(label, path, [])
        {
        }
    }

    /// <summary>A running Gradle build or daemon (java.exe / javaw.exe) may be using unlocked cache files.</summary>
    public static readonly string[] GradleProcesses = ["java", "javaw", "gradle"];

    // uv's cache is intentionally not here (dropped for v1): on Windows uv hardlinks packages from
    // its cache into virtual environments, so deleting it frees far less than it measures, and
    // environments created with --link-mode symlink point into the cache and would break.
    public static IReadOnlyList<DevCache> DevCaches(CleanerPaths p) =>
    [
        new("npm", Path.Combine(p.LocalAppData, "npm-cache", "_cacache")),
        new("npm logs", Path.Combine(p.LocalAppData, "npm-cache", "_logs")),
        new("pip", Path.Combine(p.LocalAppData, "pip", "Cache")),
        new("Yarn", Path.Combine(p.LocalAppData, "Yarn", "Cache")),
        new("Go build", Path.Combine(p.LocalAppData, "go-build")),
        new("Electron", Path.Combine(p.LocalAppData, "electron", "Cache")),
        new("node-gyp", Path.Combine(p.LocalAppData, "node-gyp", "Cache")),
        new("NuGet HTTP", Path.Combine(p.LocalAppData, "NuGet", "v3-cache")),
        new("NuGet plugins", Path.Combine(p.LocalAppData, "NuGet", "plugins-cache")),
        new("Cargo", Path.Combine(p.UserProfile, ".cargo", "registry", "cache")),
        new("rustup", Path.Combine(p.UserProfile, ".rustup", "downloads")),
        new("Gradle", Path.Combine(p.UserProfile, ".gradle", "caches"), GradleProcesses),
    ];

    public static readonly string[] VsCodeProcesses = ["code"];

    /// <summary>Inside %APPDATA%\Code; all skipped while VS Code runs.</summary>
    public static readonly string[] VsCodeLeaves = ["Cache", "CachedData", "Code Cache", "GPUCache", "CachedExtensionVSIXs", "logs"];

    public static string VsCodeRoot(CleanerPaths p) => Path.Combine(p.RoamingAppData, "Code");

    /// <summary>Editors whose extensions folder has a .obsolete file listing removed extension folders.</summary>
    public sealed record EditorSpec(string Name, string[] Processes, string ExtensionsRoot);

    public static IReadOnlyList<EditorSpec> Editors(CleanerPaths p) =>
    [
        new("VS Code", VsCodeProcesses, Path.Combine(p.UserProfile, ".vscode", "extensions")),
        new("Cursor", ["cursor"], Path.Combine(p.UserProfile, ".cursor", "extensions")),
    ];

    public static readonly string[] PartialDownloadExtensions = [".crdownload", ".part", ".partial"];

    public static bool IsPartialDownloadName(string name) =>
        PartialDownloadExtensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && name.Length > ext.Length);

    // ---- System level (elevated process only) ----

    public static string SystemTemp(CleanerPaths p) => Path.Combine(p.WinDir, "Temp");

    public static IReadOnlyList<string> SystemErrorReports(CleanerPaths p) =>
    [
        Path.Combine(p.ProgramData, "Microsoft", "Windows", "WER", "ReportArchive"),
        Path.Combine(p.ProgramData, "Microsoft", "Windows", "WER", "ReportQueue"),
    ];

    /// <summary>Only *.dmp files directly inside.</summary>
    public static string Minidumps(CleanerPaths p) => Path.Combine(p.WinDir, "Minidump");

    /// <summary>Only *.dmp files, in it or its subfolders (WATCHDOG, USBXHCI...).</summary>
    public static string LiveKernelReports(CleanerPaths p) => Path.Combine(p.WinDir, "LiveKernelReports");

    /// <summary>Optional, off by default.</summary>
    public static string MemoryDump(CleanerPaths p) => Path.Combine(p.WinDir, "MEMORY.DMP");

    public const int LiveKernelReportsMaxDepth = 4;

    public static bool IsDumpFileName(string name) =>
        name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) && name.Length > 4;
}
