using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Engines;

namespace FileOrganizer.Desktop;

/// <summary>
/// Keeps the original "last changed" time on copies and moves from the Files and Transfers pages.
/// The time is read before the queue runs and set once an item finishes.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class TransferTimes
{
    public static Dictionary<Guid, DateTime> Read(IEnumerable<TransferItem> items)
    {
        var times = new Dictionary<Guid, DateTime>();
        foreach (var item in items)
        {
            try
            {
                var info = new FileInfo(item.Request.SourceKey);
                if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0) times[item.Id] = info.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return times;
    }

    /// <summary>Returns the number of finished items whose time could not be set.</summary>
    public static int Apply(LocalFileScope scope, IEnumerable<TransferItem> finished, IReadOnlyDictionary<Guid, DateTime> before)
    {
        var failed = 0;
        foreach (var item in finished)
        {
            if (item.State != TransferState.Completed || !before.TryGetValue(item.Id, out var time)) continue;
            if (!StillTheSame(item, time)) continue;
            // A finished file of another size was replaced by something else meanwhile: leave it alone.
            try { FileTimes.SetLastWrite(scope, item.FinalDestinationKey ?? item.Request.DestinationKey, time, item.Plan?.ExpectedSource.Length); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { failed++; }
        }
        return failed;
    }

    // The copied content must be the one that had this time. A move records the time of the file it
    // checked; a copy's source is still there, so its time must not have changed during the run.
    private static bool StillTheSame(TransferItem item, DateTime time)
    {
        if (item.Request.Mode == OperationMode.Move)
            return item.Plan?.ExpectedSource.Version?.LastWriteUtcTicks == time.Ticks;
        try { return File.GetLastWriteTimeUtc(item.Request.SourceKey) == time; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }
}
