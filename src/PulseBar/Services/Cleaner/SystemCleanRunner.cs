using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner;

/// <summary>
/// The elevated, headless side of the system clean (<c>PulseBar.exe --clean-system ...</c>), started by
/// <see cref="SystemCleanClient"/> through UAC. Its only inputs are the dry-run flag and the pipe ID;
/// every target is hardcoded in <see cref="Collectors.SystemCollector"/>. It never touches anything
/// under a user profile, never cleans MEMORY.DMP, and reports each delete or skip over the pipe.
/// No pipe, no clean: if it can't connect, or the pipe breaks, it stops. When the app sends CANCEL
/// it stops between files and still sends SUMMARY, so every deleted file is reported.
/// </summary>
public static class SystemCleanRunner
{
    public const int ExitOk = 0;
    public const int ExitFailed = 1;
    public const int ExitBadArguments = 2;
    public const int ExitNotElevated = 3;
    public const int ExitNoPipe = 4;
    public const int ExitPipeClosed = 5;
    public const int ExitCancelled = 6;

    /// <summary>The section that is never cleaned here: MEMORY.DMP stays until there is a way to opt in.</summary>
    public const string MemoryDumpSectionId = "system-memory-dump";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly IReadOnlySet<string> Nothing = new HashSet<string>();

    /// <summary>Entry from App.OnStartup. Returns the process exit code.</summary>
    public static int RunFromCommandLine(string[] args, Action<string> log)
    {
        if (!SystemCleanArgs.TryParse(args, out var request, out string error) || request is null)
        {
            log($"System clean: arguments rejected | {error}");
            return ExitBadArguments;
        }

        if (!StartupManager.IsElevated)
        {
            log("System clean: not running as administrator; nothing done");
            return ExitNotElevated;
        }

        NamedPipeClientStream pipe;
        try
        {
            // Identification only: PulseBar's non-elevated side can see who connected but can't act as this admin process
            // Two-way (CANCEL comes back) and overlapped, so a waiting read never blocks a write
            pipe = new NamedPipeClientStream(".", request.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            pipe.Connect(ConnectTimeout);
        }
        catch (Exception ex)
        {
            log($"System clean: couldn't connect to PulseBar; nothing done | {ex.GetType().Name}: {ex.Message}");
            return ExitNoPipe;
        }

        using (pipe)
        {
            try
            {
                Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch
            {
                // Normal priority is fine too
            }

            CleanerPaths paths;
            try
            {
                paths = CleanerPaths.FromEnvironment();
            }
            catch (Exception ex)
            {
                log($"System clean: folders unavailable; nothing done | {ex.Message}");
                return ExitFailed;
            }

            return RunOverPipe(pipe, paths, request.DryRun, log);
        }
    }

    /// <summary>
    /// Runs over a connected two-way pipe: results go out, and a CANCEL line (or the app closing
    /// its end) coming in stops the run between files.
    /// </summary>
    public static int RunOverPipe(Stream pipe, CleanerPaths paths, bool dryRun, Action<string>? log = null, Func<DateTime>? utcNow = null)
    {
        using var cancel = new CancellationTokenSource();

        // Ends when the app sends CANCEL or closes its end (after SUMMARY); it is not waited for
        _ = Task.Run(() => ListenForCancelAsync(pipe, cancel));
        var writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 4096, leaveOpen: true)
        {
            NewLine = "\n",
        };

        int code = Run(paths, writer, dryRun, log, utcNow, cancel.Token);
        try
        {
            writer.Dispose();
        }
        catch
        {
            // The app has already gone
        }

        return code;
    }

    private static async Task ListenForCancelAsync(Stream pipe, CancellationTokenSource cancel)
    {
        try
        {
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 256, leaveOpen: true);
            for (int lines = 0; lines < 1000; lines++)
            {
                string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null || line == SystemCleanProtocol.Cancel)
                {
                    break;
                }
            }
        }
        catch
        {
            // A broken pipe means the app is gone: stop as well
        }

        try
        {
            cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run has already finished
        }
    }

    /// <summary>
    /// Scans the system targets and, unless <paramref name="dryRun"/>, deletes what is safe, writing
    /// one protocol line per file to <paramref name="output"/>. A failed write stops the run.
    /// </summary>
    public static int Run(CleanerPaths paths, TextWriter output, bool dryRun, Action<string>? log = null, Func<DateTime>? utcNow = null,
        CancellationToken cancel = default)
    {
        log ??= _ => { };
        var report = new PipeRecorder(output);
        try
        {
            var service = new CleanerService(paths, () => Nothing, utcNow, _ => { }, () => Nothing);
            CleanScanResult scan;
            try
            {
                scan = service.ScanSystemAsync(token: cancel).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                report.Summary(0, 0);
                log("System clean: cancelled during the scan; nothing deleted");
                return ExitCancelled;
            }

            var sections = scan.Sections
                .Where(s => s.Scope == CleanScope.System && !s.IsOptional && s.Id != MemoryDumpSectionId)
                .ToList();

            foreach (var skip in sections.SelectMany(s => s.Skipped))
            {
                report.Skipped(skip.Path, skip.Reason, skip.Detail);
            }

            var candidates = sections.SelectMany(s => s.Candidates).ToList();
            if (dryRun)
            {
                ulong bytes = 0;
                int count = 0;
                foreach (var candidate in candidates)
                {
                    if (cancel.IsCancellationRequested)
                    {
                        break;
                    }

                    if (IsUnderProfile(paths, candidate.Path))
                    {
                        report.Skipped(candidate.Path, SkipReason.Protected, "under a user profile");
                        continue;
                    }

                    report.Deleted(candidate.Path, candidate.Bytes);
                    bytes += candidate.Bytes;
                    count++;
                }

                report.Summary(bytes, count);
                log($"System clean (dry run): {count} items, {bytes} bytes{(cancel.IsCancellationRequested ? ", cancelled" : "")}");
                return cancel.IsCancellationRequested ? ExitCancelled : ExitOk;
            }

            var guard = new SafetyGuard(paths, CleanScope.System);
            var result = new CleanRunResult();
            var deleter = new CleanDeleter(guard, report, Nothing, Nothing, (utcNow ?? (() => DateTime.UtcNow))(), result, cancel);
            bool cancelled = false;
            foreach (var candidate in candidates)
            {
                // Between files: each deleted file has already been reported
                if (cancel.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                if (IsUnderProfile(paths, candidate.Path))
                {
                    report.Skipped(candidate.Path, SkipReason.Protected, "under a user profile");
                    continue;
                }

                try
                {
                    deleter.Delete(candidate);
                }
                catch (PipeClosedException)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    // Stopped inside a folder, between two files
                    cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    // One bad item never stops the run
                    report.Skipped(candidate.Path, SkipReason.Inaccessible, ex.GetType().Name);
                }
            }

            cancelled |= cancel.IsCancellationRequested;
            report.Summary(result.FreedBytes, result.DeletedFiles);
            log($"System clean: freed {result.FreedBytes} bytes in {result.DeletedFiles} files{(cancelled ? ", cancelled" : "")}");
            return cancelled ? ExitCancelled : ExitOk;
        }
        catch (PipeClosedException)
        {
            log("System clean: PulseBar stopped listening; stopped");
            return ExitPipeClosed;
        }
        catch (Exception ex)
        {
            log($"System clean failed | {ex.GetType().Name}: {ex.Message}");
            return ExitFailed;
        }
    }

    /// <summary>A second net on top of the guard: nothing under the Users folder or this account's profile.</summary>
    public static bool IsUnderProfile(CleanerPaths paths, string path) =>
        SafetyGuard.IsInsideOrEqual(path, paths.UsersRoot) || SafetyGuard.IsInsideOrEqual(path, paths.UserProfile);

    /// <summary>The pipe stopped accepting lines: the app closed it (Cancel) or went away.</summary>
    private sealed class PipeClosedException(Exception inner) : Exception("The pipe to PulseBar is closed.", inner);

    /// <summary>Writes ITEM/SKIP/SUMMARY lines; a failed write becomes <see cref="PipeClosedException"/>.</summary>
    private sealed class PipeRecorder(TextWriter output) : ICleanRecorder
    {
        public void Deleted(string path, ulong bytes) => Write(SystemCleanProtocol.Item(path, bytes));

        public void Skipped(string path, SkipReason reason, string? detail) => Write(SystemCleanProtocol.Skip(reason, path));

        public void Summary(ulong bytes, int count) => Write(SystemCleanProtocol.Summary(bytes, count));

        private void Write(string line)
        {
            try
            {
                output.WriteLine(line);
                output.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                throw new PipeClosedException(ex);
            }
        }
    }
}
