using System.Globalization;
using FileOrganizer.Application;
using FileOrganizer.Desktop;
using Xunit;

namespace FileOrganizer.Tests;

public sealed class AccessibleTextTests
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly DateTime Modified = new(2026, 1, 12, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void InventoryFileRowIsNamedAfterWhatItShows()
    {
        var row = new IndexedInventoryRow("Family/birthday-01.jpg", InventoryEntryKind.File, 1787648, Modified, null);
        Assert.Equal("Family/birthday-01.jpg, Indexed file, 1,787,648 B, modified 2026-01-12 12:00:00 UTC",
            AccessibleText.InventoryRowName(row, Invariant));
        Assert.Equal("1,787,648 B", AccessibleText.InventorySize(row, Invariant));
        Assert.Equal("2026-01-12 12:00:00", AccessibleText.InventoryModified(row));
    }

    [Fact]
    public void InventoryFolderRowLeavesOutSize()
    {
        var row = new IndexedInventoryRow("Family", InventoryEntryKind.Directory, 0, Modified, null);
        Assert.Equal("Family, Indexed folder, modified 2026-01-12 12:00:00 UTC", AccessibleText.InventoryRowName(row, Invariant));
        Assert.Equal("—", AccessibleText.InventorySize(row, Invariant));
    }

    [Fact]
    public void InventoryUnreadableAndLinkRowsSayTheirMetadataIsUnknown()
    {
        var unreadable = new IndexedInventoryRow("Family/locked.zip", InventoryEntryKind.File, 0, Modified, "filesystem.access_denied");
        Assert.Equal("Family/locked.zip, Unreadable (filesystem.access_denied), size unknown, modified unknown",
            AccessibleText.InventoryRowName(unreadable, Invariant));
        var link = new IndexedInventoryRow("Shortcut", InventoryEntryKind.ExcludedReparse, 0, Modified, null);
        Assert.Equal("Shortcut, Link excluded, size unknown, modified unknown", AccessibleText.InventoryRowName(link, Invariant));
        Assert.Equal("Unknown", AccessibleText.InventorySize(link, Invariant));
        Assert.Equal("Unknown", AccessibleText.InventoryModified(link));
    }

    [Fact]
    public void PaneRowsAreNamedAfterTheEntryNotTheRecord()
    {
        var file = new PaneEntry("alpha.txt", false, false, 300, new DateTimeOffset(Modified));
        Assert.Equal("alpha.txt, File, 300 B, modified 2026-01-12 12:00:00 UTC", AccessibleText.PaneEntryName(file, Invariant));
        Assert.Equal("File · 300 B · 2026-01-12 12:00:00 UTC", AccessibleText.PaneEntryDetails(file, Invariant));
        var folder = new PaneEntry("Nested", true, false, null, new DateTimeOffset(Modified));
        Assert.Equal("Nested, Folder, modified 2026-01-12 12:00:00 UTC", AccessibleText.PaneEntryName(folder, Invariant));
        var link = new PaneEntry("Link to Right", true, true, null, null);
        Assert.Equal("Link to Right, Link", AccessibleText.PaneEntryName(link, Invariant));
        Assert.Equal("Link", AccessibleText.PaneEntryDetails(link, Invariant));
        Assert.DoesNotContain("PaneEntry", AccessibleText.PaneEntryName(file, Invariant), StringComparison.Ordinal);
    }

    [Fact]
    public void PaneTimesAreShownInUtcWhateverTheOffset()
    {
        var local = new DateTimeOffset(2026, 1, 12, 7, 0, 0, TimeSpan.FromHours(-5));
        var entry = new PaneEntry("a.txt", false, false, 1, local);
        Assert.Equal("a.txt, File, 1 B, modified 2026-01-12 12:00:00 UTC", AccessibleText.PaneEntryName(entry, Invariant));
    }
}
