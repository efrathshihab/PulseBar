using System.IO;
using System.IO.Pipes;
using PulseBar.Models;
using PulseBar.Services.Cleaner;
using Xunit;

namespace PulseBar.Tests.Cleaner;

/// <summary>The elevated system clean, run in-process against a sandbox (never elevated, never on real Windows folders).</summary>
public class SystemCleanTests
{
    private const string Guid1 = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private static readonly TimeSpan Week = TimeSpan.FromDays(8);

    // ---------------- Arguments ----------------

    public static TheoryData<string[]> ValidArgs => new()
    {
        new[] { "--clean-system", "--pipe", Guid1 },
        new[] { "--clean-system", "--dry-run", "--pipe", Guid1 },
        new[] { "--pipe", Guid1, "--clean-system", "--dry-run" },
        new[] { "--dry-run", "--pipe", Guid1.ToUpperInvariant(), "--clean-system" },
    };

    [Theory]
    [MemberData(nameof(ValidArgs))]
    public void Args_Valid_AreAccepted(string[] args)
    {
        Assert.True(SystemCleanArgs.TryParse(args, out var request, out string error), error);
        Assert.Equal(Guid.Parse(Guid1), request!.PipeId);
        Assert.Equal(args.Contains("--dry-run"), request.DryRun);
        Assert.Equal($"PulseBar-clean-{Guid1}", request.PipeName);
    }

    public static TheoryData<string[]> InvalidArgs => new()
    {
        Array.Empty<string>(),
        new[] { "--clean-system" },
        new[] { "--clean-system", "--dry-run" },
        new[] { "--clean-system", "--pipe" },
        new[] { "--clean-system", "--pipe", "--dry-run" },
        new[] { "--clean-system", "--pipe", "not-a-guid" },
        new[] { "--clean-system", "--pipe", "00000000-0000-0000-0000-000000000000" },
        new[] { "--clean-system", "--pipe", "{" + Guid1 + "}" },
        new[] { "--clean-system", "--pipe", "(" + Guid1 + ")" },
        new[] { "--clean-system", "--pipe", Guid1.Replace("-", "") },
        new[] { "--clean-system", "--pipe", Guid1 + "x" },
        new[] { "--clean-system", "--pipe", " " + Guid1 },
        new[] { "--clean-system", "--pipe", Guid1[..^1] + "g" },
        new[] { "--clean-system", "--pipe", @"..\..\pipe\other" },
        new[] { "--clean-system", "--pipe=" + Guid1 },
        new[] { "--clean-system", "--pipe", Guid1, "--pipe", Guid1 },
        new[] { "--clean-system", "--clean-system", "--pipe", Guid1 },
        new[] { "--clean-system", "--dry-run", "--dry-run", "--pipe", Guid1 },
        new[] { "--clean-system", "--dry-run=false", "--pipe", Guid1 },
        new[] { "--CLEAN-SYSTEM", "--pipe", Guid1 },
        new[] { "--clean-system", "--DRY-RUN", "--pipe", Guid1 },
        new[] { "--clean-system", "--pipe", Guid1, @"C:\Users\alice" },
        new[] { "--clean-system", "--pipe", Guid1, "--include-memory-dump" },
        new[] { "--clean-system", "--path", @"C:\Windows\Temp", "--pipe", Guid1 },
        new[] { "--clean-system", @"C:\Windows\Temp", "--pipe", Guid1 },
        new[] { "--clean-system", "", "--pipe", Guid1 },
        new[] { "/clean-system", "--pipe", Guid1 },
    };

    [Theory]
    [MemberData(nameof(InvalidArgs))]
    public void Args_AnythingElse_IsRejected(string[] args)
    {
        Assert.False(SystemCleanArgs.TryParse(args, out var request, out string error));
        Assert.Null(request);
        Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData("--clean-system", true)]
    [InlineData("--CLEAN-system", true)]
    [InlineData("--startup", false)]
    public void Args_AnySpellingOfTheMode_RunsHeadless(string arg, bool expected) =>
        Assert.Equal(expected, SystemCleanArgs.IsInvocation([arg]));

    [Fact]
    public void Args_RejectedFromTheCommandLine_DoNothing()
    {
        var log = new List<string>();
        int code = SystemCleanRunner.RunFromCommandLine(["--clean-system", "--pipe", "bad"], log.Add);

        Assert.Equal(SystemCleanRunner.ExitBadArguments, code);
        Assert.Contains(log, l => l.Contains("rejected"));
    }

    [Fact]
    public void Args_Built_ParseBack()
    {
        var id = Guid.NewGuid();
        string[] args = SystemCleanArgs.Build(dryRun: true, id).Split(' ');

        Assert.True(SystemCleanArgs.TryParse(args, out var request, out _));
        Assert.Equal(id, request!.PipeId);
        Assert.True(request.DryRun);
    }

    // ---------------- Protocol ----------------

    [Fact]
    public void Protocol_RoundTrips()
    {
        Assert.True(SystemCleanProtocol.TryParse(SystemCleanProtocol.Item(@"C:\Windows\Temp\a.log", 123), out var item));
        Assert.Equal((SystemCleanLineKind.Item, @"C:\Windows\Temp\a.log", 123UL), (item.Kind, item.Label, item.Bytes));

        Assert.True(SystemCleanProtocol.TryParse(SystemCleanProtocol.Skip(SkipReason.InUse, @"C:\Windows\Temp\b"), out var skip));
        Assert.Equal((SystemCleanLineKind.Skip, SkipReason.InUse, @"C:\Windows\Temp\b"), (skip.Kind, skip.Reason, skip.Label));

        Assert.True(SystemCleanProtocol.TryParse(SystemCleanProtocol.Summary(456, 7), out var summary));
        Assert.Equal((SystemCleanLineKind.Summary, 456UL, 7), (summary.Kind, summary.Bytes, summary.Count));
    }

    [Fact]
    public void Protocol_LabelsCantBreakTheFormat()
    {
        string line = SystemCleanProtocol.Item("a|b\nITEM:x|99", 5);

        Assert.DoesNotContain('\n', line);
        Assert.True(SystemCleanProtocol.TryParse(line, out var item));
        Assert.Equal(5UL, item.Bytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ITEM:")]
    [InlineData("ITEM:path")]
    [InlineData("ITEM:path|")]
    [InlineData("ITEM:|5")]
    [InlineData("ITEM:path|-5")]
    [InlineData("ITEM:path|5.0")]
    [InlineData("ITEM:path| 5")]
    [InlineData("ITEM:path|99999999999999999999999")]
    [InlineData("SKIP:path")]
    [InlineData("SKIP:NoSuchReason|path")]
    [InlineData("SKIP:3|path")]
    [InlineData("SKIP:InUse|")]
    [InlineData("SUMMARY:5")]
    [InlineData("SUMMARY:5|6|7")]
    [InlineData("SUMMARY:5|99999999999")]
    [InlineData("item:path|5")]
    [InlineData("DELETE:C:\\Windows")]
    public void Protocol_MalformedLines_AreIgnored(string line) =>
        Assert.False(SystemCleanProtocol.TryParse(line, out _));

    [Fact]
    public void Protocol_OverlongLines_AreIgnored() =>
        Assert.False(SystemCleanProtocol.TryParse("ITEM:" + new string('a', SystemCleanProtocol.MaxLineLength) + "|5", out _));

    // ---------------- Runner (in-process, sandbox) ----------------

    private sealed class SystemLayout
    {
        public SystemLayout(CleanerSandbox box)
        {
            string win = box.Paths.WinDir;
            OldTemp = box.File(Path.Combine(win, @"Temp\old.log"), 100, Week);
            NewTemp = box.File(Path.Combine(win, @"Temp\new.log"), 100, TimeSpan.FromDays(3));
            Dump = box.File(Path.Combine(win, @"Minidump\121524-1.dmp"), 200, Week);
            NotDump = box.File(Path.Combine(win, @"Minidump\notes.txt"), 100, Week);
            Kernel = box.File(Path.Combine(win, @"LiveKernelReports\WATCHDOG\w.dmp"), 300, Week);
            Memory = box.File(Path.Combine(win, "MEMORY.DMP"), 1000, Week);
            Wer = box.Dir(box.At(@"ProgramData\Microsoft\Windows\WER\ReportArchive\AppCrash_x"));
            box.File(Path.Combine(Wer, "Report.wer"), 50, Week);
            CleanerSandbox.AgeTree(Wer, Week);
            UserTemp = box.File(box.Temp("user.tmp"), 100, Week);
            UserDump = box.File(box.Local(@"CrashDumps\app.dmp"), 100, Week);
        }

        public string OldTemp { get; }
        public string NewTemp { get; }
        public string Dump { get; }
        public string NotDump { get; }
        public string Kernel { get; }
        public string Memory { get; }
        public string Wer { get; }
        public string UserTemp { get; }
        public string UserDump { get; }
    }

    private static List<SystemCleanLine> Lines(string output) =>
        output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => SystemCleanProtocol.TryParse(l, out var line) ? line : throw new InvalidDataException(l))
            .ToList();

    [Fact]
    public void Runner_DryRun_DeletesNothing_AndReportsTheTargets()
    {
        using var box = new CleanerSandbox();
        var layout = new SystemLayout(box);
        int before = Directory.EnumerateFiles(box.Root, "*", SearchOption.AllDirectories).Count();
        var output = new StringWriter();

        int code = SystemCleanRunner.Run(box.Paths, output, dryRun: true, cancel: TestContext.Current.CancellationToken);

        Assert.Equal(SystemCleanRunner.ExitOk, code);
        Assert.Equal(before, Directory.EnumerateFiles(box.Root, "*", SearchOption.AllDirectories).Count());
        var lines = Lines(output.ToString());
        var items = lines.Where(l => l.Kind == SystemCleanLineKind.Item).Select(l => l.Label).ToList();
        Assert.Equal(new[] { layout.OldTemp, layout.Wer, layout.Dump, layout.Kernel }.Order(), items.Order());
        var summary = lines[^1];
        Assert.Equal(SystemCleanLineKind.Summary, summary.Kind);
        Assert.Equal(4, summary.Count);
        Assert.Equal(650UL, summary.Bytes);
    }

    [Fact]
    public void Runner_Clean_DeletesOnlyOldSystemTargets()
    {
        using var box = new CleanerSandbox();
        var layout = new SystemLayout(box);
        var output = new StringWriter();

        int code = SystemCleanRunner.Run(box.Paths, output, dryRun: false, cancel: TestContext.Current.CancellationToken);

        Assert.Equal(SystemCleanRunner.ExitOk, code);
        Assert.False(File.Exists(layout.OldTemp));
        Assert.False(File.Exists(layout.Dump));
        Assert.False(File.Exists(layout.Kernel));
        Assert.False(Directory.Exists(layout.Wer));

        // Kept: too recent, not a dump, MEMORY.DMP, and everything of the user
        Assert.True(File.Exists(layout.NewTemp));
        Assert.True(File.Exists(layout.NotDump));
        Assert.True(File.Exists(layout.Memory));
        Assert.True(File.Exists(layout.UserTemp));
        Assert.True(File.Exists(layout.UserDump));
        Assert.True(Directory.Exists(Path.Combine(box.Paths.WinDir, "Temp")));
        Assert.True(Directory.Exists(Path.Combine(box.Paths.WinDir, "LiveKernelReports", "WATCHDOG")));

        var lines = Lines(output.ToString());
        Assert.Equal(4, lines.Count(l => l.Kind == SystemCleanLineKind.Item));
        Assert.Equal(new SystemCleanLine(SystemCleanLineKind.Summary, "", 650, Count: 4), lines[^1]);
    }

    [Fact]
    public void Runner_JunctionIntoAUserProfile_IsNotFollowed()
    {
        using var box = new CleanerSandbox();
        string secret = box.File(Path.Combine(box.Profile, @"Documents\taxes.pdf"), 100, Week);
        string temp = Path.Combine(box.Paths.WinDir, "Temp");
        string link = box.Junction(Path.Combine(temp, "profile"), box.Profile);
        string tree = Path.Combine(temp, "tree");
        box.File(Path.Combine(tree, "own.tmp"), 10, Week);
        string innerLink = box.Junction(Path.Combine(tree, "inner"), box.Profile);
        CleanerSandbox.AgeTree(tree, Week);

        var output = new StringWriter();
        SystemCleanRunner.Run(box.Paths, output, dryRun: false, cancel: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(secret));
        Assert.True(Directory.Exists(link));
        Assert.True(Directory.Exists(innerLink));
        Assert.False(File.Exists(Path.Combine(tree, "own.tmp")));
        Assert.Contains(Lines(output.ToString()), l => l.Kind == SystemCleanLineKind.Skip && l.Reason == SkipReason.Link);
    }

    [Fact]
    public void Runner_TargetsUnderAProfile_AreNeverCleaned()
    {
        // A tampered layout where Windows sits inside the Users folder: the guard and the runner's own check refuse it
        using var box = new CleanerSandbox(p => p with { WinDir = Path.Combine(p.UsersRoot, "alice", "Windows") });
        string file = box.File(Path.Combine(box.Paths.WinDir, @"Temp\old.log"), 100, Week);

        var output = new StringWriter();
        SystemCleanRunner.Run(box.Paths, output, dryRun: false, cancel: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(file));
        Assert.DoesNotContain(Lines(output.ToString()), l => l.Kind == SystemCleanLineKind.Item);
        Assert.True(SystemCleanRunner.IsUnderProfile(box.Paths, file));
    }

    [Fact]
    public void Runner_StopsWhenThePipeCloses()
    {
        using var box = new CleanerSandbox();
        string temp = Path.Combine(box.Paths.WinDir, "Temp");
        var files = Enumerable.Range(0, 5).Select(i => box.File(Path.Combine(temp, $"f{i}.log"), 10, Week)).ToList();

        // The app closes its end after the first line
        var output = new ClosingWriter(linesBeforeClose: 1);
        int code = SystemCleanRunner.Run(box.Paths, output, dryRun: false, cancel: TestContext.Current.CancellationToken);

        // One file was reported; the next was already gone when its report failed; nothing after that
        Assert.Equal(SystemCleanRunner.ExitPipeClosed, code);
        Assert.Equal(3, files.Count(File.Exists));
    }

    [Fact]
    public void Runner_LockedFile_IsSkipped()
    {
        using var box = new CleanerSandbox();
        string temp = Path.Combine(box.Paths.WinDir, "Temp");
        string locked = box.File(Path.Combine(temp, "locked.log"), 10, Week);
        string other = box.File(Path.Combine(temp, "other.log"), 10, Week);

        var output = new StringWriter();
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            SystemCleanRunner.Run(box.Paths, output, dryRun: false, cancel: TestContext.Current.CancellationToken);
        }

        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(other));
        Assert.Contains(Lines(output.ToString()), l => l.Kind == SystemCleanLineKind.Skip && l.Reason == SkipReason.InUse);
    }

    // ---------------- Cancel: every deleted file is reported ----------------

    [Fact]
    public void Runner_CancelBetweenFiles_ReportsEveryDeletedFile()
    {
        using var box = new CleanerSandbox();
        string temp = Path.Combine(box.Paths.WinDir, "Temp");
        var files = Enumerable.Range(0, 10).Select(i => box.File(Path.Combine(temp, $"f{i}.log"), 10, Week)).ToList();
        using var cancel = new CancellationTokenSource();
        var output = new CancellingWriter(cancel, afterItems: 3);

        int code = SystemCleanRunner.Run(box.Paths, output, dryRun: false, cancel: cancel.Token);

        var lines = Lines(output.ToString());
        Assert.Equal(SystemCleanRunner.ExitCancelled, code);
        Assert.Equal(3, files.Count(f => !File.Exists(f)));
        Assert.Equal(3, lines.Count(l => l.Kind == SystemCleanLineKind.Item));
        Assert.Equal(SystemCleanLineKind.Summary, lines[^1].Kind);
        Assert.Equal(3, lines[^1].Count);
    }

    [Fact]
    public void Runner_CancelInsideAFolder_ReportsEveryDeletedFile()
    {
        using var box = new CleanerSandbox();
        string dir = Path.Combine(box.Paths.WinDir, "Temp", "big");
        var files = Enumerable.Range(0, 10).Select(i => box.File(Path.Combine(dir, $"f{i}.log"), 10)).ToList();
        CleanerSandbox.AgeTree(dir, Week);
        using var cancel = new CancellationTokenSource();
        var output = new CancellingWriter(cancel, afterItems: 3);

        int code = SystemCleanRunner.Run(box.Paths, output, dryRun: false, cancel: cancel.Token);

        var lines = Lines(output.ToString());
        Assert.Equal(SystemCleanRunner.ExitCancelled, code);
        Assert.Equal(3, files.Count(f => !File.Exists(f)));
        Assert.Equal(3, lines.Count(l => l.Kind == SystemCleanLineKind.Item));
        Assert.Equal(new SystemCleanLine(SystemCleanLineKind.Summary, "", 30, Count: 3), lines[^1]);
    }

    [Fact]
    public async Task Pipe_CancelMidClean_LogMatchesTheFilesDeleted()
    {
        using var box = new CleanerSandbox();
        string temp = Path.Combine(box.Paths.WinDir, "Temp");
        var files = Enumerable.Range(0, 1000).Select(i => box.File(Path.Combine(temp, $"f{i:D4}.log"), 10)).ToList();
        foreach (string file in files)
        {
            CleanerSandbox.SetAge(file, Week);
        }

        string name = $"PulseBar-clean-test-{Guid.NewGuid():D}";
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        // The "admin process": the real runner on its own thread, over a real pipe
        int code = -1;
        var admin = new Thread(() =>
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            client.Connect(5000);
            code = SystemCleanRunner.RunOverPipe(client, box.Paths, dryRun: false);
        });
        admin.Start();
        await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);

        // The app presses Cancel as soon as the first deleted file arrives
        var result = new SystemCleanResult();
        using var cancel = new CancellationTokenSource();
        string logPath;
        using (var log = CleanAuditLog.Create(box.At("logs"), DateTime.Now))
        {
            logPath = log.FilePath;
            await SystemCleanClient.ExchangeAsync(server, result, new CancelOnFirstDelete(log, cancel), null, cancel.Token);
        }

        Assert.True(admin.Join(TimeSpan.FromSeconds(30)));
        int deleted = files.Count(f => !File.Exists(f));
        int logged = File.ReadLines(logPath).Count(l => l.Contains("\tDELETED\t"));

        Assert.Equal(SystemCleanRunner.ExitCancelled, code);
        Assert.True(result.Finished, "SUMMARY should arrive after CANCEL");
        Assert.Equal(deleted, logged);
        Assert.Equal(deleted, result.Items);
        Assert.InRange(deleted, 1, files.Count - 1);
    }

    /// <summary>Like the app's audit log, but presses Cancel on the first deleted file.</summary>
    private sealed class CancelOnFirstDelete(CleanAuditLog log, CancellationTokenSource cancel) : ICleanRecorder
    {
        public void Deleted(string path, ulong bytes)
        {
            log.Deleted(path, bytes);
            cancel.Cancel();
        }

        public void Skipped(string path, SkipReason reason, string? detail) => log.Skipped(path, reason, detail);
    }

    /// <summary>Requests a cancel right after the Nth ITEM line, the way a CANCEL from the app would.</summary>
    private sealed class CancellingWriter(CancellationTokenSource cancel, int afterItems) : StringWriter
    {
        private int _items;

        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value?.StartsWith("ITEM:", StringComparison.Ordinal) == true && ++_items == afterItems)
            {
                cancel.Cancel();
            }
        }
    }

    // ---------------- App side: reading the stream ----------------

    [Fact]
    public async Task Reader_CountsItems_LogsThem_AndIgnoresJunk()
    {
        using var box = new CleanerSandbox();
        string text = string.Join('\n',
            SystemCleanProtocol.Item(@"C:\Windows\Temp\a", 100),
            "garbage",
            SystemCleanProtocol.Skip(SkipReason.InUse, @"C:\Windows\Temp\b"),
            SystemCleanProtocol.Item(@"C:\Windows\Minidump\c.dmp", 300),
            SystemCleanProtocol.Summary(400, 2),
            SystemCleanProtocol.Item(@"C:\after\summary", 999));
        var result = new SystemCleanResult();
        using var log = CleanAuditLog.Create(box.At("logs"), DateTime.Now);

        await SystemCleanClient.ReadAsync(new StringReader(text), result, log, null, TestContext.Current.CancellationToken);
        log.Dispose();

        Assert.True(result.Finished);
        Assert.Equal(400UL, result.Bytes);
        Assert.Equal(2, result.Items);
        Assert.Equal(@"C:\Windows\Minidump\c.dmp", result.TopItems[0].Path);
        Assert.Equal(1, result.SkipCounts[SkipReason.InUse]);
        string written = File.ReadAllText(log.FilePath);
        Assert.Contains("DELETED\t100\tC:\\Windows\\Temp\\a", written);
        Assert.Contains("SKIPPED\tInUse\tC:\\Windows\\Temp\\b", written);
        Assert.DoesNotContain("after", written);
    }

    [Fact]
    public async Task Reader_WithoutSummary_IsNotFinished()
    {
        var result = new SystemCleanResult();
        await SystemCleanClient.ReadAsync(new StringReader(SystemCleanProtocol.Item(@"C:\Windows\Temp\a", 1)), result, null, null,
            TestContext.Current.CancellationToken);

        Assert.False(result.Finished);
        Assert.Equal(1, result.Items);
    }

    [Fact]
    public async Task Result_KeepsTheTenBiggest()
    {
        var result = new SystemCleanResult();
        string text = string.Join('\n', Enumerable.Range(1, 25).Select(i => SystemCleanProtocol.Item($"f{i}", (ulong)(i * 7 % 26))));
        await SystemCleanClient.ReadAsync(new StringReader(text), result, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(SystemCleanResult.TopItemCount, result.TopItems.Count);
        Assert.Equal(result.TopItems.Select(i => i.Bytes).OrderDescending(), result.TopItems.Select(i => i.Bytes));
        Assert.Equal(25UL, result.TopItems[0].Bytes);
    }

    /// <summary>Behaves like a pipe whose reader went away after N lines.</summary>
    private sealed class ClosingWriter(int linesBeforeClose) : StringWriter
    {
        private int _lines;

        public override void WriteLine(string? value)
        {
            if (_lines++ >= linesBeforeClose)
            {
                throw new IOException("Pipe is broken.");
            }

            base.WriteLine(value);
        }
    }
}
