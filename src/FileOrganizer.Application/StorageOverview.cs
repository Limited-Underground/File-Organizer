namespace FileOrganizer.Application;

public enum DriveKind { Unknown, Ssd, Spinning }

public enum DriveHealth { Unknown, Healthy, Warning, Failing }

/// <summary>A local drive that is ready: its size, free space and what Windows says about the disk behind it.</summary>
public sealed record PcDrive(string Root, string Label, long TotalBytes, long FreeBytes, DriveKind Kind, DriveHealth Health, bool IsSystem)
{
    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);
    public int PercentFull => TotalBytes <= 0 ? 0 : (int)Math.Round(100.0 * UsedBytes / TotalBytes);
    /// <summary>"C" for C:\.</summary>
    public string Letter => Root.TrimEnd('\\').TrimEnd(':');
}

public interface IPcDriveSource
{
    IReadOnlyList<PcDrive> Current();
}

public enum StorageGroup { Windows, Programs, AppData, Personal, SleepAndMemory, RecycleBin, Folder, LooseFiles }

/// <summary>One measured folder (or the loose files of one) inside a group. <paramref name="Bytes"/> is space on this PC.</summary>
public sealed record StoragePart(StorageGroup Group, string GroupName, string Name, string Path, long Bytes, long Files);

/// <summary>What a look through a drive has found so far. Online-only files take no space here and are counted apart.</summary>
public sealed record StorageSnapshot(string Root, IReadOnlyList<StoragePart> Parts, long OnlineOnlyBytes, long OnlineOnlyFiles, long FoldersNotRead, bool Finished);

/// <summary>Looks through a drive by names, sizes and attributes only. Never opens, changes or downloads a file.</summary>
public interface IStorageScanner
{
    StorageSnapshot Scan(string root, bool isSystem, Action<StorageSnapshot>? progress, CancellationToken token);
}

public enum UserFolderKind { Downloads, Desktop, Documents, Pictures }

/// <summary>The files that lie directly in a personal folder, not in any subfolder, counted by type. Shortcuts are left out.</summary>
public sealed record UserFolder(UserFolderKind Kind, string Path, bool InOneDrive, IReadOnlyDictionary<LooseFileType, int> Loose)
{
    public int LooseCount => Loose.Values.Sum();
}

public enum LooseFileType { Document, Picture, Video, Music, ZipFile, Installer, Other }

public interface IUserFolderSource
{
    IReadOnlyList<UserFolder> Current();
}

public enum BlockKind { Group, NotMeasured, Free }

/// <summary>One block of the "what fills this drive" map.</summary>
public sealed record StorageBlock(string Name, BlockKind Kind, StorageGroup? Group, long Bytes, IReadOnlyList<StoragePart> Parts)
{
    /// <summary>Tells blocks apart even when a folder has the same name as a group, such as C:\Programs.</summary>
    public string Key => $"{Kind}/{Group}/{Name}";
}

/// <summary>Turns a snapshot into the few named blocks of the map. The blocks add up to the drive's size, give or take one percent.</summary>
public static class StorageMap
{
    public const int MaximumFolders = 5;

    public static IReadOnlyList<StorageBlock> Build(PcDrive drive, StorageSnapshot snapshot)
    {
        var groups = snapshot.Parts.GroupBy(part => (part.Group, part.GroupName))
            .Select(group => new StorageBlock(group.Key.GroupName, BlockKind.Group, group.Key.Group, group.Sum(part => part.Bytes),
                group.OrderByDescending(part => part.Bytes).ToArray()))
            .Where(block => block.Bytes > 0).ToList();

        // Windows stores many of its files under two names (hard links), so its folder can add up to more than
        // it takes. Whatever is over the drive's used space comes off Windows first.
        var over = groups.Sum(block => block.Bytes) - drive.UsedBytes;
        if (over > 0 && groups.FindIndex(block => block.Group == StorageGroup.Windows) is >= 0 and var windows)
        {
            var less = Math.Min(over, groups[windows].Bytes);
            groups[windows] = groups[windows] with { Bytes = groups[windows].Bytes - less };
            over -= less;
        }
        if (over > 0)
        {
            var scale = (double)drive.UsedBytes / (drive.UsedBytes + over);
            groups = groups.Select(block => block with { Bytes = (long)(block.Bytes * scale) }).ToList();
        }

        // Only the biggest folders get a block of their own; the small rest shares one.
        var minimum = drive.TotalBytes / 50;
        var folders = groups.Where(block => block.Group is StorageGroup.Folder or StorageGroup.LooseFiles).OrderByDescending(block => block.Bytes).ToList();
        var own = folders.Where(block => block.Group == StorageGroup.Folder && block.Bytes >= minimum).Take(MaximumFolders).ToList();
        var rest = folders.Except(own).ToList();
        var blocks = groups.Except(folders).Concat(own).ToList();
        if (rest.Count == 1) blocks.Add(rest[0]);
        else if (rest.Count > 1)
            blocks.Add(new StorageBlock("Other folders", BlockKind.Group, null, rest.Sum(block => block.Bytes),
                rest.Select(block => new StoragePart(StorageGroup.Folder, "Other folders", block.Name,
                        Path.Combine(snapshot.Root, block.Group == StorageGroup.LooseFiles ? string.Empty : block.Name), block.Bytes, block.Parts.Sum(part => part.Files)))
                    .OrderByDescending(part => part.Bytes).ToArray()));

        // A block too small to see is left out.
        blocks.RemoveAll(block => block.Bytes < drive.TotalBytes / 500);
        var missing = drive.UsedBytes - blocks.Sum(block => block.Bytes);
        if (missing > 0 && (!snapshot.Finished || missing >= drive.TotalBytes / 100))
            blocks.Add(new StorageBlock(snapshot.Finished ? "Not measured" : "Not counted yet", BlockKind.NotMeasured, null, missing, []));
        if (drive.FreeBytes > 0) blocks.Add(new StorageBlock("Free space", BlockKind.Free, null, drive.FreeBytes, []));
        return blocks.Where(block => block.Bytes > 0).OrderByDescending(block => block.Bytes).ToArray();
    }
}

public readonly record struct TreemapRect(double X, double Y, double Width, double Height);

/// <summary>Places blocks in a rectangle so each area matches its size and the shapes stay close to square.</summary>
public static class Treemap
{
    /// <param name="weights">Positive sizes, largest first.</param>
    public static IReadOnlyList<TreemapRect> Layout(IReadOnlyList<double> weights, double width, double height)
    {
        var result = new List<TreemapRect>(weights.Count);
        double x = 0, y = 0;
        var start = 0;
        while (start < weights.Count)
        {
            if (width <= 0 || height <= 0) { result.Add(new TreemapRect(x, y, 0, 0)); start++; continue; }
            var total = 0d;
            for (var i = start; i < weights.Count; i++) total += weights[i];
            var side = Math.Min(width, height);
            double best = double.MaxValue, row = 0, sum = 0;
            var count = 0;
            for (var end = start; end < weights.Count; end++)
            {
                sum += weights[end];
                var thickness = sum / total * Math.Max(width, height);
                var worst = 0d;
                for (var i = start; i <= end; i++)
                {
                    var length = weights[i] / sum * side;
                    worst = Math.Max(worst, Math.Max(thickness / length, length / thickness));
                }
                if (worst > best) break;
                (best, row, count) = (worst, sum, end - start + 1);
            }
            if (count == 0) { count = 1; row = weights[start]; }
            var across = row / total * Math.Max(width, height);
            var offset = 0d;
            for (var i = start; i < start + count; i++)
            {
                var length = weights[i] / row * side;
                result.Add(width >= height ? new TreemapRect(x, y + offset, across, length) : new TreemapRect(x + offset, y, length, across));
                offset += length;
            }
            if (width >= height) { x += across; width -= across; }
            else { y += across; height -= across; }
            start += count;
        }
        return result;
    }
}
