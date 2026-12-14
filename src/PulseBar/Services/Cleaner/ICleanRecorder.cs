using PulseBar.Models;

namespace PulseBar.Services.Cleaner;

/// <summary>
/// Where <see cref="CleanDeleter"/> records each delete and skip: the audit log file, or the pipe
/// back to the app in the elevated system clean. If recording fails, it throws and the run stops.
/// </summary>
public interface ICleanRecorder
{
    void Deleted(string path, ulong bytes);

    void Skipped(string path, SkipReason reason, string? detail);
}
