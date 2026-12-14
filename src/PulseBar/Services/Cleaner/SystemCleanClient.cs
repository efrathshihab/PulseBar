using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PulseBar.Models;
using PulseBar.Utilities;

namespace PulseBar.Services.Cleaner;

public enum SystemCleanOutcome
{
    Completed,

    /// <summary>The user said No to UAC: only the user-level clean is available.</summary>
    UacDeclined,

    Cancelled,
    Failed,
}

public sealed record SystemCleanItem(string Path, ulong Bytes);

/// <summary>What the elevated system clean did (or, in a dry run, would do).</summary>
public sealed class SystemCleanResult
{
    public const int TopItemCount = 10;

    private readonly Dictionary<SkipReason, int> _skipCounts = [];
    private readonly List<SystemCleanItem> _top = [];

    public bool DryRun { get; init; }

    public SystemCleanOutcome Outcome { get; internal set; }

    /// <summary>Why it failed, in plain words; empty otherwise.</summary>
    public string Message { get; internal set; } = "";

    /// <summary>Bytes deleted (dry run: would be deleted), from the ITEM lines.</summary>
    public ulong Bytes { get; private set; }

    public int Items { get; private set; }

    /// <summary>Whether the run reached its SUMMARY line, i.e. finished.</summary>
    public bool Finished { get; internal set; }

    public IReadOnlyList<SystemCleanItem> TopItems => _top;

    public IReadOnlyDictionary<SkipReason, int> SkipCounts => _skipCounts;

    public ulong? FreeBytesBefore { get; internal set; }

    public ulong? FreeBytesAfter { get; internal set; }

    public string? LogPath { get; internal set; }

    public int? ExitCode { get; internal set; }

    internal void AddItem(string path, ulong bytes)
    {
        Bytes += bytes;
        Items++;
        if (_top.Count < TopItemCount || bytes > _top[^1].Bytes)
        {
            int index = _top.FindIndex(i => i.Bytes < bytes);
            _top.Insert(index < 0 ? _top.Count : index, new SystemCleanItem(path, bytes));
            if (_top.Count > TopItemCount)
            {
                _top.RemoveAt(_top.Count - 1);
            }
        }
    }

    internal void AddSkip(SkipReason reason) => _skipCounts[reason] = _skipCounts.GetValueOrDefault(reason) + 1;
}

/// <summary>
/// Runs the system clean in an elevated copy of PulseBar (UAC prompt) and reads its results from a
/// named pipe this side creates. Only the pipe ID and the dry-run flag are passed; the pipe accepts
/// only the process that was started, and the audit log is written here, in this user's log folder.
/// </summary>
public sealed class SystemCleanClient
{
    public const string UacDeclinedMessage = "Administrator access skipped: user-level clean only";

    private const int ErrorCancelled = 1223;
    private const int MaxLines = 2_000_000;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>After CANCEL, how long the admin process gets to send SUMMARY before the pipe is closed.</summary>
    private static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(30);

    private readonly string _exePath;
    private readonly string _auditLogDirectory;
    private readonly Action<string> _log;

    public SystemCleanClient(string exePath, string auditLogDirectory, Action<string>? log = null)
    {
        _exePath = exePath;
        _auditLogDirectory = auditLogDirectory;
        _log = log ?? Log.Info;
    }

    public async Task<SystemCleanResult> RunAsync(bool dryRun, IProgress<string>? progress = null, CancellationToken token = default)
    {
        var result = new SystemCleanResult { DryRun = dryRun, FreeBytesBefore = CleanerService.GetSystemDriveFreeBytes() };

        // A real clean writes its log first: no log, no clean
        CleanAuditLog? audit = null;
        if (!dryRun)
        {
            try
            {
                audit = CleanAuditLog.Create(_auditLogDirectory, DateTime.Now);
                result.LogPath = audit.FilePath;
                audit.Line("PulseBar system clean (administrator) started. Targets: Windows Temp, system error reports, " +
                           "Minidump and LiveKernelReports dumps, all older than 7 days. MEMORY.DMP is not cleaned.");
                audit.Line($"Free space before: {result.FreeBytesBefore?.ToString() ?? "N/A"} bytes");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail(result, $"Couldn't create the clean log, so nothing was deleted: {ex.Message}");
            }
        }

        using (audit)
        {
            await RunCoreAsync(result, audit, progress, token).ConfigureAwait(false);

            result.FreeBytesAfter = CleanerService.GetSystemDriveFreeBytes();
            if (audit is not null)
            {
                string skips = string.Join(", ", result.SkipCounts.Select(kv => $"{kv.Key} {kv.Value}"));
                audit.Line($"{result.Outcome}{(result.Message.Length > 0 ? $" ({result.Message})" : "")}: " +
                           $"freed {result.Bytes} bytes in {result.Items} files; skipped: {(skips.Length > 0 ? skips : "none")}");
                audit.Line($"Free space after: {result.FreeBytesAfter?.ToString() ?? "N/A"} bytes");
            }
        }

        _log($"Cleaner: system {(dryRun ? "dry run" : "clean")} {result.Outcome}" +
             $"{(result.Message.Length > 0 ? $" ({result.Message})" : "")}, {result.Items} items, {ByteFormatter.Format(result.Bytes)}");
        return result;
    }

    private async Task RunCoreAsync(SystemCleanResult result, CleanAuditLog? audit, IProgress<string>? progress, CancellationToken token)
    {
        var pipeId = Guid.NewGuid();
        NamedPipeServerStream server;
        try
        {
            server = CreateServer(SystemCleanArgs.PipeName(pipeId));
        }
        catch (Exception ex)
        {
            Fail(result, $"Couldn't open the connection for the admin process: {ex.Message}");
            return;
        }

        using (server)
        {
            progress?.Report("Waiting for administrator access…");
            Process? process;
            try
            {
                // Blocks while the UAC prompt is open, so not on the UI thread
                var info = new ProcessStartInfo(_exePath, SystemCleanArgs.Build(result.DryRun, pipeId))
                {
                    UseShellExecute = true,
                    Verb = "runas",
                };
                process = await Task.Run(() => Process.Start(info), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                result.Outcome = SystemCleanOutcome.UacDeclined;
                result.Message = UacDeclinedMessage;
                return;
            }
            catch (Exception ex)
            {
                Fail(result, $"Couldn't start the admin process: {ex.Message}");
                return;
            }

            if (process is null)
            {
                Fail(result, "Couldn't start the admin process.");
                return;
            }

            using (process)
            {
                if (!await ConnectAsync(server, process, result, token).ConfigureAwait(false))
                {
                    return;
                }

                progress?.Report(result.DryRun ? "Checking system files…" : "Cleaning system files…");
                await ExchangeAsync(server, result, audit, progress, token).ConfigureAwait(false);
                server.Dispose();
                result.ExitCode = await WaitForExitAsync(process).ConfigureAwait(false);
            }
        }

        if (token.IsCancellationRequested)
        {
            result.Outcome = SystemCleanOutcome.Cancelled;
        }
        else if (result.Finished && result.ExitCode == SystemCleanRunner.ExitOk)
        {
            result.Outcome = SystemCleanOutcome.Completed;
        }
        else
        {
            Fail(result, ExitCodeMessage(result.ExitCode));
        }
    }

    /// <summary>
    /// Reads results from a connected two-way pipe until the admin process closes it. Cancelling
    /// <paramref name="token"/> sends CANCEL and keeps reading, so every deleted file still reaches the
    /// log; only if no SUMMARY arrives within <see cref="CancelGrace"/> is the pipe closed.
    /// </summary>
    public static async Task ExchangeAsync(Stream pipe, SystemCleanResult result, ICleanRecorder? audit,
        IProgress<string>? progress, CancellationToken token)
    {
        using var giveUp = new CancellationTokenSource();
        int cancelSent = 0;
        using var onCancel = token.Register(() =>
        {
            if (Interlocked.Exchange(ref cancelSent, 1) == 0)
            {
                giveUp.CancelAfter(CancelGrace);
                _ = SendCancelAsync(pipe);
            }
        });

        try
        {
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            await ReadAsync(reader, result, audit, progress, giveUp.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The admin process went away, or didn't answer CANCEL in time
        }
    }

    private static async Task SendCancelAsync(Stream pipe)
    {
        try
        {
            byte[] line = Encoding.UTF8.GetBytes(SystemCleanProtocol.Cancel + "\n");
            await pipe.WriteAsync(line).ConfigureAwait(false);
            await pipe.FlushAsync().ConfigureAwait(false);
        }
        catch
        {
            // Already finished or gone: the read loop ends on its own
        }
    }

    /// <summary>Reads protocol lines until the admin process closes the pipe.</summary>
    public static async Task ReadAsync(TextReader reader, SystemCleanResult result, ICleanRecorder? audit,
        IProgress<string>? progress, CancellationToken token)
    {
        for (int lines = 0; lines < MaxLines; lines++)
        {
            string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (line is null)
            {
                return;
            }

            // Lines after SUMMARY, and anything malformed, are ignored
            if (result.Finished || !SystemCleanProtocol.TryParse(line, out var message))
            {
                continue;
            }

            switch (message.Kind)
            {
                case SystemCleanLineKind.Item:
                    result.AddItem(message.Label, message.Bytes);
                    if (!result.DryRun)
                    {
                        audit?.Deleted(message.Label, message.Bytes);
                    }

                    if (result.Items % 50 == 0)
                    {
                        progress?.Report($"{(result.DryRun ? "Checking" : "Cleaning")} system files… {result.Items:N0} items");
                    }

                    break;

                case SystemCleanLineKind.Skip:
                    result.AddSkip(message.Reason);
                    audit?.Skipped(message.Label, message.Reason, "system clean");
                    break;

                case SystemCleanLineKind.Summary:
                    result.Finished = true;
                    break;
            }
        }
    }

    private async Task<bool> ConnectAsync(NamedPipeServerStream server, Process process, SystemCleanResult result, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ConnectTimeout);
        var connect = server.WaitForConnectionAsync(timeout.Token);
        var exited = process.WaitForExitAsync(timeout.Token);
        await Task.WhenAny(connect, exited).ConfigureAwait(false);

        if (connect.IsCompletedSuccessfully)
        {
            // Only the process PulseBar started may report: another program connecting first is refused
            if (GetNamedPipeClientProcessId(server.SafePipeHandle, out uint pid) && pid == (uint)process.Id)
            {
                return true;
            }

            Fail(result, "An unexpected program connected; nothing was read.");
            return false;
        }

        timeout.Cancel();
        await Task.WhenAll(Swallow(connect), Swallow(exited)).ConfigureAwait(false);

        if (token.IsCancellationRequested)
        {
            result.Outcome = SystemCleanOutcome.Cancelled;
            return false;
        }

        result.ExitCode = process.HasExited ? process.ExitCode : null;
        Fail(result, process.HasExited ? ExitCodeMessage(result.ExitCode) : "The admin process didn't respond.");
        return false;
    }

    private static async Task<int?> WaitForExitAsync(Process process)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ExitTimeout);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch
        {
            return null;
        }
    }

    private static async Task Swallow(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Timed out or cancelled
        }
    }

    /// <summary>
    /// One instance only, never joining a pipe someone else created first; this user and
    /// Administrators may connect (UAC may be approved by a different admin account).
    /// </summary>
    private static NamedPipeServerStream CreateServer(string name)
    {
        var security = new PipeSecurity();
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (identity.User is { } user)
            {
                security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            }
        }

        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
    }

    private static SystemCleanResult Fail(SystemCleanResult result, string message)
    {
        result.Outcome = SystemCleanOutcome.Failed;
        result.Message = message;
        return result;
    }

    internal static string ExitCodeMessage(int? code) => code switch
    {
        SystemCleanRunner.ExitOk => "The admin process stopped before finishing.",
        SystemCleanRunner.ExitBadArguments => "The admin process rejected its arguments.",
        SystemCleanRunner.ExitNotElevated => "The admin process didn't get administrator rights.",
        SystemCleanRunner.ExitNoPipe => "The admin process couldn't connect back to PulseBar.",
        SystemCleanRunner.ExitPipeClosed => "The admin process stopped because PulseBar stopped listening.",
        SystemCleanRunner.ExitCancelled => "Cancelled.",
        null => "The admin process didn't finish in time.",
        _ => $"The admin process failed (code {code}).",
    };

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
