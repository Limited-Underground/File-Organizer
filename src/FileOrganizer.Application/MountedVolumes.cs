namespace FileOrganizer.Application;

/// <summary>A readable volume: its root (for example E:\), volume serial number (8 hex digits) and label.</summary>
public sealed record MountedVolume(string Root, string Serial, string Label);

/// <summary>The volumes that are mounted and readable right now. A locked encrypted drive is not listed.</summary>
public interface IVolumeSource
{
    IReadOnlyList<MountedVolume> Current();
}

public static class MountedVolumes
{
    /// <summary>The volume whose root contains <paramref name="path"/>, or null.</summary>
    public static MountedVolume? Containing(IEnumerable<MountedVolume> volumes, string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        return volumes
            .Where(volume => full.StartsWith(Root(volume.Root), StringComparison.OrdinalIgnoreCase) ||
                Path.TrimEndingDirectorySeparator(full).Equals(Path.TrimEndingDirectorySeparator(volume.Root), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(volume => volume.Root.Length)
            .FirstOrDefault();
    }

    /// <summary>A registered drive for a backup folder: the volume's identity plus the folder relative to its root.</summary>
    public static BackupDrive DriveFor(MountedVolume volume, string destination)
    {
        var relative = Path.GetRelativePath(Root(volume.Root), Path.GetFullPath(destination));
        return new BackupDrive(volume.Serial.ToUpperInvariant(), volume.Label, relative == "." ? string.Empty : relative);
    }

    private static string Root(string root) => Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
}
