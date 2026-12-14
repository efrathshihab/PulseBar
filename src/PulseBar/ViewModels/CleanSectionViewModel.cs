using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PulseBar.Models;
using PulseBar.Utilities;

namespace PulseBar.ViewModels;

/// <summary>One of the biggest items of a section, as the preview lists it.</summary>
public sealed record CleanItemRow(string Name, string Path, string SizeText);

/// <summary>A section of the cleaner preview: a checkbox, its size, notes and top items.</summary>
public sealed partial class CleanSectionViewModel : ObservableObject
{
    public const int TopItemCount = 10;

    private readonly Action _selectionChanged;
    private readonly bool _ready;

    public CleanSectionViewModel(CleanSection section, Action selectionChanged)
    {
        Section = section;
        _selectionChanged = selectionChanged;

        // An empty section can't be chosen; optional groups start unchecked
        HasItems = section.ItemCount > 0;
        IsSelected = HasItems && section.SelectedByDefault;

        SizeText = HasItems ? ByteFormatter.Format(section.TotalBytes) : "Nothing to clean";
        CountText = HasItems ? Plural(section.ItemCount, "item") : "";
        TopItems = section.Candidates
            .OrderByDescending(c => c.Bytes)
            .Take(TopItemCount)
            .Select(c => new CleanItemRow(c.DisplayName, c.Path, ByteFormatter.Format(c.Bytes)))
            .ToList();
        int more = section.ItemCount - TopItems.Count;
        MoreText = more > 0 ? $"… and {more.ToString("N0", CultureInfo.CurrentCulture)} more" : "";
        NotesText = string.Join(Environment.NewLine, section.Notes);
        SkippedText = SkipText(section.SkipCounts, "Skipped");
        _ready = true;
    }

    public CleanSection Section { get; }

    public string Id => Section.Id;

    public string Title => Section.Title;

    public bool IsOptional => Section.IsOptional;

    public bool HasItems { get; }

    public string SizeText { get; }

    public string CountText { get; }

    public IReadOnlyList<CleanItemRow> TopItems { get; }

    /// <summary>"… and N more", or empty.</summary>
    public string MoreText { get; }

    public string NotesText { get; }

    /// <summary>e.g. "Skipped: 3 in use, 12 too recent", or empty.</summary>
    public string SkippedText { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        if (value && !HasItems)
        {
            IsSelected = false;
            return;
        }

        if (_ready)
        {
            _selectionChanged();
        }
    }

    internal static string Plural(int count, string noun) =>
        $"{count.ToString("N0", CultureInfo.CurrentCulture)} {noun}{(count == 1 ? "" : "s")}";

    /// <summary>A short, readable list of skip counts, e.g. "Skipped: 3 in use, 1 link".</summary>
    internal static string SkipText(IReadOnlyDictionary<SkipReason, int> counts, string prefix)
    {
        var parts = counts
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Select(kv => $"{kv.Value.ToString("N0", CultureInfo.CurrentCulture)} {ReasonText(kv.Key, kv.Value)}")
            .ToList();
        return parts.Count == 0 ? "" : $"{prefix}: {string.Join(", ", parts)}";
    }

    private static string ReasonText(SkipReason reason, int count) => reason switch
    {
        SkipReason.NotAllowlisted => "not on the allowlist",
        SkipReason.Protected => "protected",
        SkipReason.Link => count == 1 ? "link" : "links",
        SkipReason.CloudPlaceholder => "cloud-only",
        SkipReason.InUse => "in use",
        SkipReason.TooRecent => "too recent",
        SkipReason.UnsafePath => "unsafe path",
        SkipReason.Inaccessible => "unreadable or gone",
        SkipReason.TooDeep => "too deep",
        SkipReason.AppRunning => "app running",
        _ => reason.ToString(),
    };
}
