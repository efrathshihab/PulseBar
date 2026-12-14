using System.Globalization;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner;

/// <summary>Kinds of line the elevated system clean sends back.</summary>
public enum SystemCleanLineKind
{
    /// <summary><c>ITEM:label|bytes</c>: deleted (or, in a dry run, would be deleted).</summary>
    Item,

    /// <summary><c>SKIP:Reason|label</c>: left in place.</summary>
    Skip,

    /// <summary><c>SUMMARY:bytes|count</c>: the last line of a finished run.</summary>
    Summary,
}

public readonly record struct SystemCleanLine(SystemCleanLineKind Kind, string Label, ulong Bytes, SkipReason Reason = default, int Count = 0);

/// <summary>
/// The line protocol over the pipe, one UTF-8 line per message. From the admin process:
/// <c>ITEM:label|bytes</c>, <c>SKIP:Reason|label</c> and, always last, <c>SUMMARY:bytes|count</c>.
/// From the app: only <c>CANCEL</c>, after which the admin process stops between files and still
/// sends its SUMMARY. Labels are paths; Windows paths can't contain '|' or line breaks, and any that
/// slip in are replaced, so a line always parses one way.
/// </summary>
public static class SystemCleanProtocol
{
    /// <summary>The only message the app sends: stop between files, then send SUMMARY.</summary>
    public const string Cancel = "CANCEL";

    /// <summary>Longer lines are ignored by the reader.</summary>
    public const int MaxLineLength = 8192;

    private const string ItemPrefix = "ITEM:";
    private const string SkipPrefix = "SKIP:";
    private const string SummaryPrefix = "SUMMARY:";

    public static string Item(string label, ulong bytes) =>
        $"{ItemPrefix}{Clean(label)}|{bytes.ToString(CultureInfo.InvariantCulture)}";

    public static string Skip(SkipReason reason, string label) => $"{SkipPrefix}{reason}|{Clean(label)}";

    public static string Summary(ulong bytes, int count) =>
        $"{SummaryPrefix}{bytes.ToString(CultureInfo.InvariantCulture)}|{count.ToString(CultureInfo.InvariantCulture)}";

    public static bool TryParse(string? line, out SystemCleanLine result)
    {
        result = default;
        if (string.IsNullOrEmpty(line) || line.Length > MaxLineLength)
        {
            return false;
        }

        if (line.StartsWith(ItemPrefix, StringComparison.Ordinal))
        {
            // The size is after the last '|'
            string rest = line[ItemPrefix.Length..];
            int bar = rest.LastIndexOf('|');
            if (bar <= 0 || !TryParseNumber(rest[(bar + 1)..], out ulong bytes))
            {
                return false;
            }

            result = new SystemCleanLine(SystemCleanLineKind.Item, rest[..bar], bytes);
            return true;
        }

        if (line.StartsWith(SkipPrefix, StringComparison.Ordinal))
        {
            string rest = line[SkipPrefix.Length..];
            int bar = rest.IndexOf('|');
            if (bar <= 0 || bar == rest.Length - 1 ||
                !Enum.TryParse(rest[..bar], ignoreCase: false, out SkipReason reason) ||
                !Enum.IsDefined(reason) || rest[..bar].Any(char.IsDigit))
            {
                return false;
            }

            result = new SystemCleanLine(SystemCleanLineKind.Skip, rest[(bar + 1)..], 0, reason);
            return true;
        }

        if (line.StartsWith(SummaryPrefix, StringComparison.Ordinal))
        {
            string[] parts = line[SummaryPrefix.Length..].Split('|');
            if (parts.Length != 2 || !TryParseNumber(parts[0], out ulong bytes) ||
                !TryParseNumber(parts[1], out ulong count) || count > int.MaxValue)
            {
                return false;
            }

            result = new SystemCleanLine(SystemCleanLineKind.Summary, "", bytes, Count: (int)count);
            return true;
        }

        return false;
    }

    private static bool TryParseNumber(string text, out ulong value)
    {
        value = 0;
        return text.Length is > 0 and <= 20 && text.All(char.IsAsciiDigit) &&
               ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static string Clean(string label) =>
        label.Replace('|', '_').Replace('\r', '_').Replace('\n', '_');
}
