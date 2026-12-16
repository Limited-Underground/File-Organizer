using System.Globalization;
using FileOrganizer.Application;

namespace FileOrganizer.Desktop;

/// <summary>
/// Text shown in list rows and the matching names read by screen readers. Both come from here so
/// the spoken name always says what the row shows, instead of the row's internal record text.
/// </summary>
internal static class AccessibleText
{
    public static string InventorySize(IndexedInventoryRow row, IFormatProvider? culture = null) =>
        row.Kind == InventoryEntryKind.Directory ? "—" :
        !row.HasSize ? "Unknown" :
        row.Length.ToString("N0", culture ?? CultureInfo.CurrentCulture) + " B";

    public static string InventoryModified(IndexedInventoryRow row) =>
        row.HasUsableMetadata ? row.ModifiedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "Unknown";

    public static string InventoryStatus(IndexedInventoryRow row) =>
        row.ErrorCode is not null ? "Unreadable (" + row.ErrorCode + ")" : row.Kind switch
        {
            InventoryEntryKind.Directory => "Indexed folder",
            InventoryEntryKind.ExcludedReparse => "Link excluded",
            _ => "Indexed file",
        };

    public static string InventoryRowName(IndexedInventoryRow row, IFormatProvider? culture = null)
    {
        var parts = new List<string> { row.RelativePath, InventoryStatus(row) };
        if (row.Kind != InventoryEntryKind.Directory)
            parts.Add(row.HasSize ? InventorySize(row, culture) : "size unknown");
        parts.Add(row.HasUsableMetadata ? "modified " + InventoryModified(row) + " UTC" : "modified unknown");
        return string.Join(", ", parts);
    }

    public static string PaneEntryType(PaneEntry entry) =>
        entry.IsReparsePoint ? "Link" : entry.IsDirectory ? "Folder" : "File";

    public static string PaneEntryDetails(PaneEntry entry, IFormatProvider? culture = null)
    {
        var size = entry.Length is long bytes ? $" · {bytes.ToString("N0", culture ?? CultureInfo.CurrentCulture)} B" : string.Empty;
        var modified = entry.ModifiedUtc is DateTimeOffset time
            ? $" · {time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC" : string.Empty;
        return PaneEntryType(entry) + size + modified;
    }

    public static string PaneEntryName(PaneEntry entry, IFormatProvider? culture = null)
    {
        var parts = new List<string> { entry.Name, PaneEntryType(entry) };
        if (entry.Length is long bytes) parts.Add(bytes.ToString("N0", culture ?? CultureInfo.CurrentCulture) + " B");
        if (entry.ModifiedUtc is DateTimeOffset time)
            parts.Add("modified " + time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC");
        return string.Join(", ", parts);
    }
}
