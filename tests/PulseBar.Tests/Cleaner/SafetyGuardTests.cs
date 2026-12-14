using System.IO;
using PulseBar.Models;
using PulseBar.Services.Cleaner;
using Xunit;

namespace PulseBar.Tests.Cleaner;

/// <summary>SafetyGuard against a sandbox layout; nothing here reads or changes the real profile.</summary>
public class SafetyGuardTests
{
    // ---------------------------------------------------------------- allowlist and normalization

    [Fact]
    public void SiblingWithSamePrefix_IsNotInsideRoot()
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.User);
        string temp2File = box.File(box.Paths.Temp + "2\\x.tmp");
        string tempFile = box.File(box.Temp("x.tmp"));

        Assert.False(SafetyGuard.IsStrictlyInside(temp2File, box.Paths.Temp));
        Assert.False(guard.IsAllowlisted(temp2File));
        Assert.Equal(SkipReason.NotAllowlisted, guard.Check(temp2File).Reason);
        Assert.True(guard.Check(tempFile).Allowed);
    }

    [Fact]
    public void RootItself_IsRejected()
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.User);

        Assert.False(guard.IsAllowlisted(box.Paths.Temp));
        Assert.False(guard.IsAllowlisted(box.Paths.Temp + "\\"));
        Assert.False(guard.Check(box.Paths.Temp).Allowed);
        Assert.False(guard.IsAllowlisted(box.Local(@"D3DSCache")));
        Assert.False(guard.IsAllowlisted(box.Local(@"Google\Chrome\User Data\Default\Cache")));
    }

    [Fact]
    public void ComparisonIgnoresCase()
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.User);
        box.File(box.Temp("Mixed.tmp"));

        Assert.True(guard.Check(box.Paths.Temp.ToUpperInvariant() + "\\MIXED.TMP").Allowed);
    }

    [Theory]
    [InlineData(@"{temp}\..\Temp2\x.tmp")]
    [InlineData(@"{temp}\a\..\b.tmp")]
    [InlineData(@"{temp}\.\x.tmp")]
    [InlineData(@"\\?\{temp}\x.tmp")]
    [InlineData(@"\\.\{temp}\x.tmp")]
    [InlineData(@"\\server\share\x.tmp")]
    [InlineData(@"//server/share/x.tmp")]
    [InlineData(@"{temp}\x.tmp:hidden")]
    [InlineData(@"{temp}\x.tmp::$DATA")]
    [InlineData(@"{temp}\NOSUCH~1\x.tmp")]
    [InlineData(@"{temp}\x.tmp.")]
    [InlineData(@"{temp}\x.tmp ")]
    [InlineData(@"{temp}\*.tmp")]
    [InlineData(@"Temp\x.tmp")]
    [InlineData(@"C:x.tmp")]
    [InlineData("")]
    public void UnsafePathForms_AreRejected(string template)
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.User);
        box.File(box.Temp("x.tmp"));
        string path = template.Replace("{temp}", box.Paths.Temp);

        var verdict = guard.Check(path);

        Assert.False(verdict.Allowed);
        Assert.Equal(SkipReason.UnsafePath, verdict.Reason);
        Assert.True(guard.IsProtected(path)); // Unnormalizable counts as protected
    }

    [Fact]
    public void UnsafeTempRoot_IsDroppedWithWarning()
    {
        using var box = new CleanerSandbox(p => p with { Temp = p.UserProfile });
        var guard = new SafetyGuard(box.Paths, CleanScope.User);
        string file = box.File(Path.Combine(box.Profile, "notes.txt"));

        Assert.NotEmpty(guard.Warnings);
        Assert.False(guard.IsUsableRoot(box.Paths.Temp, out _));
        Assert.False(guard.Check(file).Allowed);
    }

    [Fact]
    public void PathThroughJunction_IsRejected()
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.User);
        string outside = box.File(box.At(@"outside\keep.txt"));
        string link = box.Junction(box.Temp("linked"), Path.GetDirectoryName(outside)!);

        Assert.Equal(SkipReason.Link, guard.Check(link).Reason);
        Assert.Equal(SkipReason.Link, guard.Check(Path.Combine(link, "keep.txt")).Reason);
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void CloudPlaceholder_IsRejected()
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.User);
        string file = box.File(box.Temp("cloud.txt"));
        File.SetAttributes(file, FileAttributes.Offline);

        Assert.Equal(SkipReason.CloudPlaceholder, guard.Check(file).Reason);
    }

    // ---------------------------------------------------------------- denylist

    [Theory]
    // Credentials and keys
    [InlineData(@"Users\alice\.ssh\id_ed25519")]
    [InlineData(@"Users\alice\.aws\credentials")]
    [InlineData(@"Users\alice\.azure\msal_token_cache.json")]
    [InlineData(@"Users\alice\.gnupg\pubring.kbx")]
    [InlineData(@"Users\alice\.kube\config")]
    [InlineData(@"Users\alice\.docker\config.json")]
    [InlineData(@"Users\alice\.config\gh\hosts.yml")]
    [InlineData(@"Users\alice\.git-credentials")]
    [InlineData(@"Users\alice\.npmrc")]
    [InlineData(@"Users\alice\.gitconfig")]
    // AI tool data
    [InlineData(@"Users\alice\.claude\settings.json")]
    [InlineData(@"Users\alice\.codex\auth.json")]
    [InlineData(@"Users\alice\.gemini\settings.json")]
    [InlineData(@"Users\alice\.copilot\config.json")]
    [InlineData(@"Users\alice\.antigravity\state")]
    [InlineData(@"Users\alice\.antigravity-ide\state")]
    [InlineData(@"Users\alice\.grokbot\state")]
    [InlineData(@"Users\alice\.cursor\mcp.json")]
    [InlineData(@"Users\alice\.cursor\extensions\not.listed-1.0.0\package.json")]
    [InlineData(@"Users\alice\.ollama\models\blobs\x")]
    [InlineData(@"Users\alice\.lmstudio\models\x.gguf")]
    [InlineData(@"Users\alice\.cache\huggingface\hub\x")]
    [InlineData(@"Users\alice\.cache\torch\hub\x")]
    [InlineData(@"Users\alice\.cache\lm-studio\x")]
    // Dev environments and SDKs
    [InlineData(@"Users\alice\.android\avd\x.ini")]
    [InlineData(@"Users\alice\AppData\Local\Android\Sdk\platform-tools\adb.exe")]
    [InlineData(@"Users\alice\.nuget\packages\newtonsoft.json\13.0.3\x.nupkg")]
    [InlineData(@"Users\alice\.gradle\wrapper\dists\gradle-8.5\x.zip")]
    [InlineData(@"Users\alice\.rustup\toolchains\stable\bin\cargo.exe")]
    [InlineData(@"Users\alice\.conda\environments.txt")]
    [InlineData(@"Users\alice\miniconda3\envs\x\python.exe")]
    [InlineData(@"Users\alice\anaconda3\python.exe")]
    [InlineData(@"Users\alice\AppData\Local\pnpm\store\v3\files\x")]
    [InlineData(@"Users\alice\AppData\Local\ms-playwright\chromium-1105\x")]
    [InlineData(@"Users\alice\.cache\puppeteer\chrome\x")]
    [InlineData(@"Users\alice\AppData\Local\Cypress\Cache\x")]
    [InlineData(@"Users\alice\AppData\Local\Docker\wsl\data\ext4.vhdx")]
    [InlineData(@"Users\alice\AppData\Local\wsl\x")]
    [InlineData(@"Users\alice\AppData\Local\Packages\CanonicalGroupLimited.Ubuntu_79rhkp1fndgsc\LocalState\ext4.vhdx")]
    [InlineData(@"Users\alice\AppData\Local\Packages\CanonicalGroupLimited.Ubuntu_79rhkp1fndgsc\TempState\x")]
    [InlineData(@"Users\alice\AppData\Local\Temp\vm-disk.vhdx")]
    // Windows user data
    [InlineData(@"Users\alice\AppData\Local\Programs\SomeApp\app.exe")]
    [InlineData(@"Users\alice\AppData\Local\Microsoft\WindowsApps\python.exe")]
    [InlineData(@"Users\alice\AppData\Local\Microsoft\Windows\Fonts\x.ttf")]
    [InlineData(@"Users\alice\AppData\Roaming\Microsoft\Credentials\x")]
    [InlineData(@"Users\alice\AppData\Local\Microsoft\Credentials\x")]
    [InlineData(@"Users\alice\AppData\Roaming\Microsoft\Protect\S-1-5-21\x")]
    [InlineData(@"Users\alice\AppData\Local\Microsoft\Vault\x")]
    [InlineData(@"Users\alice\AppData\Roaming\Microsoft\Crypto\Keys\x")]
    [InlineData(@"Users\alice\AppData\Local\Microsoft\Windows\Explorer\thumbcache_256.db")]
    [InlineData(@"Users\alice\AppData\Local\PulseBar\settings.json")]
    [InlineData(@"Users\alice\AppData\Local\Microsoft\Windows\INetCache\Content.Outlook\ABCD1234\invoice.pdf")]
    // Browser user data
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Network\Cookies")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Cookies")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Login Data")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Login Data-journal")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Web Data")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\History")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Bookmarks")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Preferences")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Secure Preferences")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Local State")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Sessions\Session_1")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Local Storage\leveldb\x.ldb")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Session Storage\x.ldb")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\IndexedDB\x\y")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\databases\x")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Extensions\abc\1.0\manifest.json")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Local Extension Settings\abc\x")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Sync Extension Settings\abc\x")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Managed Extension Settings\abc\x")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Extension State\x")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Extension Rules\x")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Extension Scripts\x")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Service Worker\ScriptCache\x")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Service Worker\Database\x")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Cache\Cache_Data\History")]
    [InlineData(@"Users\alice\AppData\Roaming\Mozilla\Firefox\Profiles\abc.default\places.sqlite")]
    [InlineData(@"Users\alice\AppData\Roaming\Mozilla\Firefox\Profiles\abc.default\cache2\x")]
    // OneDrive
    [InlineData(@"Users\alice\OneDrive\Documents\x.docx")]
    [InlineData(@"Users\alice\OneDrive - Contoso\x.xlsx")]
    [InlineData(@"Users\alice\AppData\Local\Microsoft\OneDrive\logs\x")]
    // User folders
    [InlineData(@"Users\alice\Documents\x.docx")]
    [InlineData(@"Users\alice\Desktop\x.lnk")]
    [InlineData(@"Users\alice\Pictures\x.jpg")]
    [InlineData(@"Users\alice\Videos\x.mp4")]
    [InlineData(@"Users\alice\Music\x.mp3")]
    [InlineData(@"Users\alice\Downloads\setup.exe")]
    [InlineData(@"Users\alice\Downloads\sub\file.crdownload")]
    [InlineData(@"Users\alice\Downloads")]
    // Anchors themselves
    [InlineData(@"Users\alice")]
    [InlineData(@"Users\alice\AppData\Local")]
    [InlineData(@"Users\alice\AppData\Roaming")]
    [InlineData(@"Users")]
    // System level
    [InlineData(@"Windows\System32\kernel32.dll")]
    [InlineData(@"Windows\SysWOW64\x.dll")]
    [InlineData(@"Windows\WinSxS\x\y.dll")]
    [InlineData(@"Windows\Installer\x.msi")]
    [InlineData(@"Windows\Prefetch\X.EXE-1234.pf")]
    [InlineData(@"Windows\Fonts\arial.ttf")]
    [InlineData(@"Windows\assembly\x")]
    [InlineData(@"Windows\servicing\x")]
    [InlineData(@"Windows\SoftwareDistribution\Download\x")]
    [InlineData(@"Windows\explorer.exe")]
    [InlineData(@"Windows\Temp\x.log")] // User scope never touches Windows
    [InlineData(@"Windows")]
    [InlineData(@"Program Files\App\app.exe")]
    [InlineData(@"Program Files (x86)\App\app.exe")]
    [InlineData(@"ProgramData\App\x")]
    [InlineData(@"ProgramData\Package Cache\x\setup.exe")]
    [InlineData(@"ProgramData\Microsoft\Windows\WER\ReportArchive\x")]
    [InlineData(@"pagefile.sys")]
    [InlineData(@"hiberfil.sys")]
    [InlineData(@"swapfile.sys")]
    [InlineData(@"System Volume Information\x")]
    [InlineData(@"$Recycle.Bin\S-1-5-21\x")]
    [InlineData(@"Windows.old\Windows\x")]
    public void DenylistEntry_IsProtected(string relative)
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.User);

        Assert.True(guard.IsProtected(box.At(relative)), relative);
        Assert.False(guard.Check(box.At(relative)).Allowed, relative);
    }

    [Theory]
    [InlineData(@"Windows\System32\kernel32.dll")]
    [InlineData(@"Windows\explorer.exe")]
    [InlineData(@"Windows\Prefetch\X.EXE-1234.pf")]
    [InlineData(@"Windows\SoftwareDistribution\Download\x")]
    [InlineData(@"Windows\Installer\x.msi")]
    [InlineData(@"Windows")]
    [InlineData(@"Program Files\App\app.exe")]
    [InlineData(@"ProgramData\App\x")]
    [InlineData(@"ProgramData\Package Cache\x\setup.exe")]
    [InlineData(@"ProgramData\Microsoft\Windows\WER")]
    [InlineData(@"pagefile.sys")]
    [InlineData(@"Windows.old\x")]
    [InlineData(@"$Recycle.Bin\x")]
    // The elevated process never touches any user profile
    [InlineData(@"Users\alice\AppData\Local\Temp\x.tmp")]
    [InlineData(@"Users\alice\AppData\Local\CrashDumps\x.dmp")]
    [InlineData(@"Users\bob\AppData\Local\Temp\x.tmp")]
    public void SystemScope_ProtectsEverythingButItsTargets(string relative)
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.System);

        Assert.True(guard.IsProtected(box.At(relative)), relative);
    }

    [Fact]
    public void DriveRoot_IsProtected()
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.User);

        Assert.True(guard.IsProtected(Path.GetPathRoot(box.Root)!));
        Assert.True(guard.IsProtected(box.Root)); // The sandbox's "system drive root"
    }

    [Theory]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Cache\Cache_Data\f_000001")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Profile 1\Code Cache\js\x")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Service Worker\CacheStorage\abc\x")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\ShaderCache\x")]
    [InlineData(@"Users\alice\AppData\Local\Microsoft\Edge\User Data\Default\GPUCache\x")]
    [InlineData(@"Users\alice\AppData\Local\Temp\foo.tmp")]
    [InlineData(@"Users\alice\AppData\Local\D3DSCache\abc\x")]
    [InlineData(@"Users\alice\AppData\Local\NVIDIA\DXCache\x")]
    [InlineData(@"Users\alice\AppData\Local\CrashDumps\app.exe.1234.dmp")]
    [InlineData(@"Users\alice\AppData\Local\Microsoft\Windows\INetCache\IE\x")]
    [InlineData(@"Users\alice\AppData\Local\Packages\Microsoft.WindowsStore_8wekyb3d8bbwe\TempState\x")]
    [InlineData(@"Users\alice\AppData\Local\Packages\Microsoft.WindowsStore_8wekyb3d8bbwe\AC\INetCache\x")]
    [InlineData(@"Users\alice\AppData\Local\Mozilla\Firefox\Profiles\abc.default\cache2\entries\x")]
    [InlineData(@"Users\alice\AppData\Local\npm-cache\_cacache\content-v2\x")]
    [InlineData(@"Users\alice\AppData\Local\NuGet\v3-cache\x")]
    [InlineData(@"Users\alice\AppData\Roaming\Slack\Cache\Cache_Data\x")]
    [InlineData(@"Users\alice\AppData\Roaming\Code\CachedExtensionVSIXs\x")]
    [InlineData(@"Users\alice\.cargo\registry\cache\x.crate")]
    [InlineData(@"Users\alice\.gradle\caches\modules-2\x")]
    [InlineData(@"Users\alice\Downloads\file.crdownload")]
    public void NormalCachePath_IsNotProtected(string relative)
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.User);

        Assert.False(guard.IsProtected(box.At(relative)), relative);
    }

    [Theory]
    [InlineData(@"Windows\Temp\x.log")]
    [InlineData(@"Windows\Minidump\x.dmp")]
    [InlineData(@"Windows\LiveKernelReports\WATCHDOG\x.dmp")]
    [InlineData(@"Windows\MEMORY.DMP")]
    [InlineData(@"ProgramData\Microsoft\Windows\WER\ReportArchive\x\Report.wer")]
    [InlineData(@"ProgramData\Microsoft\Windows\WER\ReportQueue\x\Report.wer")]
    public void SystemTargets_AreNotProtectedInSystemScope(string relative)
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.System);

        Assert.False(guard.IsProtected(box.At(relative)), relative);
        Assert.True(guard.IsAllowlisted(box.At(relative)), relative);
    }

    [Theory]
    [InlineData(@"Windows\Minidump\notes.txt")]
    [InlineData(@"Windows\LiveKernelReports\WATCHDOG\x.txt")]
    [InlineData(@"Windows\LiveKernelReports\WATCHDOG")]
    [InlineData(@"Windows\notepad.exe")]
    [InlineData(@"Windows\Temp")]
    public void SystemScope_AllowsOnlyItsExactTargets(string relative)
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.System);

        Assert.False(guard.IsAllowlisted(box.At(relative)), relative);
    }

    [Theory]
    [InlineData(@"Users\alice\AppData\Local\Packages\Contoso.App_abc\LocalCache\Local\x")]
    [InlineData(@"Users\alice\AppData\Local\Packages\Contoso.App_abc\LocalState\x")]
    [InlineData(@"Users\alice\AppData\Local\Packages\Contoso.App_abc\RoamingState\x")]
    [InlineData(@"Users\alice\AppData\Local\Packages\Contoso.App_abc\Settings\settings.dat")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\NotAProfile\Cache\x")]
    [InlineData(@"Users\alice\AppData\Local\Google\Chrome\User Data\Default\Cache")]
    [InlineData(@"Users\alice\AppData\Roaming\PlainApp\Cache\x")] // No Chromium marker
    [InlineData(@"Users\alice\AppData\Local\Microsoft\Teams\Cache\x")] // Microsoft is excluded
    [InlineData(@"Users\alice\Downloads\movie.mkv")]
    [InlineData(@"Users\alice\.vscode\extensions\not.listed-1.0.0\x")]
    public void NonTargets_AreNotAllowlisted(string relative)
    {
        using var box = new CleanerSandbox();
        var guard = new SafetyGuard(box.Paths, CleanScope.User);

        Assert.False(guard.IsAllowlisted(box.At(relative)), relative);
    }
}
