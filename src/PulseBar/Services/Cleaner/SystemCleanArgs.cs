namespace PulseBar.Services.Cleaner;

/// <summary>What the elevated system clean was asked to do: only a dry-run flag and the pipe to report to.</summary>
public sealed record SystemCleanRequest(bool DryRun, Guid PipeId)
{
    public string PipeName => SystemCleanArgs.PipeName(PipeId);
}

/// <summary>
/// The command line of the elevated system clean: <c>--clean-system [--dry-run] --pipe &lt;guid&gt;</c>.
/// It never takes a path: all targets are hardcoded. Anything else is rejected.
/// </summary>
public static class SystemCleanArgs
{
    public const string ModeArg = "--clean-system";
    public const string DryRunArg = "--dry-run";
    public const string PipeArg = "--pipe";

    /// <summary>
    /// Whether the app was started for the system clean. Matches any spelling of the mode flag,
    /// so a wrong-case or malformed call is rejected headless instead of starting the tray app.
    /// </summary>
    public static bool IsInvocation(string[] args) =>
        args.Any(a => a.Trim().Equals(ModeArg, StringComparison.OrdinalIgnoreCase));

    public static string PipeName(Guid id) => $"PulseBar-clean-{id:D}";

    /// <summary>The arguments the app passes to the elevated process.</summary>
    public static string Build(bool dryRun, Guid pipeId) =>
        $"{ModeArg}{(dryRun ? " " + DryRunArg : "")} {PipeArg} {pipeId:D}";

    /// <summary>
    /// Accepts exactly: <see cref="ModeArg"/> once, <see cref="PipeArg"/> once followed by a GUID in the
    /// 8-4-4-4-12 form (not empty), and <see cref="DryRunArg"/> at most once. Flags are lowercase and
    /// exact; any other, repeated or extra argument fails.
    /// </summary>
    public static bool TryParse(string[] args, out SystemCleanRequest? request, out string error)
    {
        request = null;
        bool mode = false;
        bool dryRun = false;
        Guid? pipe = null;

        if (args.Length is < 3 or > 4)
        {
            error = "Expected --clean-system [--dry-run] --pipe <guid>.";
            return false;
        }

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case ModeArg when !mode:
                    mode = true;
                    break;

                case DryRunArg when !dryRun:
                    dryRun = true;
                    break;

                case PipeArg when pipe is null:
                    if (i + 1 >= args.Length || !TryParsePipeId(args[i + 1], out Guid id))
                    {
                        error = "--pipe needs a GUID like 0f8fad5b-d9cb-469f-a165-70867728950e.";
                        return false;
                    }

                    pipe = id;
                    i++;
                    break;

                default:
                    error = $"Unknown or repeated argument: \"{Shorten(arg)}\".";
                    return false;
            }
        }

        if (!mode || pipe is null)
        {
            error = "Expected --clean-system [--dry-run] --pipe <guid>.";
            return false;
        }

        request = new SystemCleanRequest(dryRun, pipe.Value);
        error = "";
        return true;
    }

    /// <summary>Exactly 36 characters, hex digits and hyphens in the 8-4-4-4-12 form, not all zeros.</summary>
    internal static bool TryParsePipeId(string text, out Guid id)
    {
        id = Guid.Empty;
        if (text.Length != 36 || text.Any(c => !(char.IsAsciiHexDigit(c) || c == '-')))
        {
            return false;
        }

        return Guid.TryParseExact(text, "D", out id) && id != Guid.Empty;
    }

    private static string Shorten(string text) => text.Length <= 40 ? text : text[..40] + "…";
}
