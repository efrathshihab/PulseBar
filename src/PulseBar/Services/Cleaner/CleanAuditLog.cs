using System.Globalization;
using System.IO;
using System.Text;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner;

/// <summary>
/// One clean's audit log: %LOCALAPPDATA%\PulseBar\logs\clean-YYYYMMDD-HHmmss.log. Every deleted path
/// with its size, and every skip with its reason. Used by one thread at a time (the clean thread).
/// </summary>
public sealed class CleanAuditLog : ICleanRecorder, IDisposable
{
    private readonly StreamWriter _writer;
    private int _sinceFlush;

    private CleanAuditLog(string path, StreamWriter writer)
    {
        FilePath = path;
        _writer = writer;
    }

    public string FilePath { get; }

    /// <summary>
    /// Creates a new log file in <paramref name="directory"/>. Throws if it can't: a clean never
    /// runs without its log.
    /// </summary>
    public static CleanAuditLog Create(string directory, DateTime localNow)
    {
        Directory.CreateDirectory(directory);
        string stamp = localNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (int attempt = 1; attempt < 100; attempt++)
        {
            string name = attempt == 1 ? $"clean-{stamp}.log" : $"clean-{stamp}-{attempt}.log";
            string path = Path.Combine(directory, name);
            try
            {
                var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                return new CleanAuditLog(path, new StreamWriter(stream, new UTF8Encoding(false)));
            }
            catch (IOException) when (File.Exists(path))
            {
                // Same second: try the next name
            }
        }

        throw new IOException("Could not create a clean log file.");
    }

    public void Line(string text) => Write($"{Now()}\t{text}");

    public void Deleted(string path, ulong bytes) => Write($"{Now()}\tDELETED\t{bytes}\t{path}");

    public void Skipped(string path, SkipReason reason, string? detail) =>
        Write($"{Now()}\tSKIPPED\t{reason}\t{path}{(string.IsNullOrEmpty(detail) ? "" : $"\t({detail})")}");

    public void Dispose()
    {
        try
        {
            _writer.Flush();
            _writer.Dispose();
        }
        catch
        {
            // Nothing more can be done
        }
    }

    private void Write(string line)
    {
        _writer.WriteLine(line);

        // Flush now and then, so the log is useful even if PulseBar is killed mid-clean
        if (++_sinceFlush >= 200)
        {
            _writer.Flush();
            _sinceFlush = 0;
        }
    }

    private static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
