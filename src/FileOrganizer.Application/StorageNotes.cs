using System.Globalization;

namespace FileOrganizer.Application;

public static class LooseFiles
{
    /// <summary>The kind of a file by its name, or null for a shortcut, which is not a stray file.</summary>
    public static LooseFileType? TypeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".lnk" or ".url" => null,
        ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".csv" or ".ppt" or ".pptx" or ".txt" or ".rtf" or ".odt" or ".ods" or ".odp" or ".md" or ".epub" => LooseFileType.Document,
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".heic" or ".tif" or ".tiff" or ".svg" or ".raw" or ".dng" or ".cr2" or ".nef" => LooseFileType.Picture,
        ".mp4" or ".mov" or ".avi" or ".mkv" or ".wmv" or ".webm" or ".m4v" => LooseFileType.Video,
        ".mp3" or ".wav" or ".flac" or ".m4a" or ".aac" or ".ogg" or ".wma" => LooseFileType.Music,
        ".zip" or ".7z" or ".rar" or ".gz" or ".tar" or ".tgz" => LooseFileType.ZipFile,
        ".exe" or ".msi" or ".msix" or ".msixbundle" or ".appx" or ".appinstaller" => LooseFileType.Installer,
        _ => LooseFileType.Other,
    };
}

public enum NoteLevel { Important, Tidy, Info, Good }

/// <summary>One line of "What I noticed": a fact found on this PC, and what could be done about it.</summary>
public sealed record StorageNote(NoteLevel Level, string Title, string Text);

/// <summary>Writes the notes from what was found. Every number in a note was read from this PC.</summary>
public static class StorageNotes
{
    public const int LooseFilesWorthMentioning = 20;
    public const int FullPercent = 85;
    private const long Gigabyte = 1L << 30;

    public static IReadOnlyList<StorageNote> From(IReadOnlyList<PcDrive> drives, IReadOnlyList<UserFolder> folders,
        IEnumerable<StorageSnapshot> snapshots, Func<long, string> size, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        string Count(int count, string one, string many) => $"{count.ToString("N0", culture)} {(count == 1 ? one : many)}";
        var notes = new List<StorageNote>();

        foreach (var drive in drives.Where(drive => drive.Health is DriveHealth.Warning or DriveHealth.Failing))
            notes.Add(new(NoteLevel.Important, $"Drive {drive.Letter} may be failing", "Windows reports a problem with this disk. Copy anything you need from it to another drive soon."));

        foreach (var drive in drives.Where(drive => drive.PercentFull >= FullPercent))
        {
            var roomier = drives.Where(other => other != drive && other.PercentFull < FullPercent && other.FreeBytes > drive.FreeBytes)
                .OrderByDescending(other => other.FreeBytes).FirstOrDefault();
            notes.Add(new(NoteLevel.Important, $"Drive {drive.Letter} is almost full",
                $"{size(drive.FreeBytes)} is left." + (roomier is null ? "" : $" Drive {roomier.Letter} has {size(roomier.FreeBytes)} free, so big folders could move there.")));
        }

        foreach (var snapshot in snapshots.Where(snapshot => snapshot.Finished))
        {
            var letter = snapshot.Root.TrimEnd('\\').TrimEnd(':');
            var sleep = snapshot.Parts.Where(part => part.Group == StorageGroup.SleepAndMemory && part.Name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase)).Sum(part => part.Bytes);
            if (sleep >= 4 * Gigabyte)
                notes.Add(new(NoteLevel.Tidy, $"The sleep file takes {size(sleep)} on drive {letter}",
                    "Windows needs it only for Hibernate and Fast Startup. If you use neither, turning Hibernate off gives the space back."));
            var temporary = snapshot.Parts.Where(part => part.Group == StorageGroup.AppData && part.Path.EndsWith(@"\AppData\Local\Temp", StringComparison.OrdinalIgnoreCase)).Sum(part => part.Bytes);
            if (temporary >= 2 * Gigabyte)
                notes.Add(new(NoteLevel.Tidy, $"Temporary files take {size(temporary)} on drive {letter}",
                    "Programs leave these behind. Windows can clear old ones: Settings, System, Storage, Temporary files."));
            var bin = snapshot.Parts.Where(part => part.Group == StorageGroup.RecycleBin).Sum(part => part.Bytes);
            if (bin >= Gigabyte)
                notes.Add(new(NoteLevel.Tidy, $"The Recycle Bin on drive {letter} holds {size(bin)}", "You get that space back when you empty it. Check first that nothing in it is still needed."));
        }

        var desktops = folders.Where(folder => folder.Kind == UserFolderKind.Desktop && folder.LooseCount > 0).ToArray();
        if (desktops.Length > 1)
            notes.Add(new(NoteLevel.Tidy, desktops.Length == 2 ? "You have two Desktops" : $"You have {desktops.Length.ToString(culture)} Desktops",
                string.Join(", ", desktops.Select(folder => $"{Count(folder.LooseCount, "file", "files")} {(folder.InOneDrive ? "in OneDrive" : "on this PC")}")) + ". Windows shows only one of them."));

        foreach (var folder in folders.Where(folder => folder.LooseCount >= LooseFilesWorthMentioning && (folder.Kind != UserFolderKind.Desktop || desktops.Length < 2)).OrderByDescending(folder => folder.LooseCount))
        {
            var kinds = folder.Loose.Where(pair => pair.Key != LooseFileType.Other && pair.Value > 0).OrderByDescending(pair => pair.Value).Take(3)
                .Select(pair => Count(pair.Value, One(pair.Key), Many(pair.Key))).ToList();
            var named = folder.Loose.Where(pair => pair.Key != LooseFileType.Other).OrderByDescending(pair => pair.Value).Take(3).Sum(pair => pair.Value);
            if (folder.LooseCount - named is > 0 and var more) kinds.Add(kinds.Count == 0 ? Count(more, "file", "files") : more.ToString("N0", culture) + " more");
            notes.Add(new(NoteLevel.Tidy, $"{folder.Kind}{(folder.InOneDrive ? " in OneDrive" : "")} has {Count(folder.LooseCount, "loose file", "loose files")}",
                "Not in any subfolder: " + string.Join(", ", kinds) + "."));
        }

        var online = snapshots.Sum(snapshot => snapshot.OnlineOnlyBytes);
        if (online >= Gigabyte)
            notes.Add(new(NoteLevel.Info, $"{size(online)} is only online", "OneDrive shows these files, but they are not stored on this PC. You need internet to open them."));

        if (notes.Count == 0 && snapshots.Any(snapshot => snapshot.Finished))
            notes.Add(new(NoteLevel.Good, "Nothing stands out", "Your drives have room, and no piles of loose files were found."));
        return notes;
    }

    private static string One(LooseFileType type) => type switch { LooseFileType.ZipFile => "zip file", LooseFileType.Music => "music file", _ => type.ToString().ToLowerInvariant() };

    private static string Many(LooseFileType type) => One(type) + "s";
}
