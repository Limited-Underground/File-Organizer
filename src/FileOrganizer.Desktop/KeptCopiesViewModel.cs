using System.ComponentModel;
using System.Globalization;

namespace FileOrganizer.Desktop;

/// <summary>
/// The Kept copies page: lists the older copies File Organizer has kept, and puts one back where it
/// came from. Nothing here removes or overwrites a file.
/// </summary>
internal sealed class KeptCopiesViewModel(IKeptCopySource source, IKeptCopyRestorer? restorer = null) : INotifyPropertyChanged
{
    private IReadOnlyList<KeptCopy> copies = [];
    private bool isLoading;
    private bool isRestoring;
    private string summary = string.Empty;
    private string message = string.Empty;
    private bool messageIsProblem;

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<KeptCopy> Copies => copies;
    public bool IsLoading => isLoading;
    public bool IsRestoring => isRestoring;

    public bool CanRestore(KeptCopy? copy) => restorer is not null && copy?.OriginalPath is not null && !isRestoring && !isLoading;

    public async Task RestoreAsync(KeptCopy copy, CancellationToken token = default)
    {
        if (!CanRestore(copy)) return;
        isRestoring = true;
        Say($"Putting {copy.Name} back…", problem: false);
        Changed(nameof(IsRestoring));
        try
        {
            var result = await restorer!.RestoreAsync(copy, new Progress<FileTransferProgress>(update =>
            {
                if (update.Waiting) Say($"Waiting for another copy or backup to finish before putting {copy.Name} back…", problem: false);
            }), token);
            Say(DescribeRestore(copy, result), problem: result.Problems.Count > 0 || result.Stopped);
        }
        catch (OperationCanceledException) { Say("Stopped. Nothing was put back.", problem: true); }
        catch (Exception ex)
        {
            Say($"{copy.Name} could not be put back ({ex.GetType().Name}). The kept copy was not changed.", problem: true);
        }
        finally
        {
            isRestoring = false;
            Changed(nameof(IsRestoring));
        }
    }

    internal static string DescribeRestore(KeptCopy copy, FileTransferResult result)
    {
        if (result.Done > 0)
            return $"{copy.Name} is back at {copy.OriginalPath}, checked against the kept copy. The kept copy is still here.";
        if (result.Conflicts.Count > 0)
            return $"A file named {copy.Name} is already at {Path.GetDirectoryName(copy.OriginalPath)}, so nothing was overwritten. " +
                "It waits on the Transfers page: choose Skip, Keep both or Replace (Replace keeps the current file as a kept copy).";
        if (result.Stopped) return "Stopped. Nothing was put back.";
        return result.Problems.Count > 0 ? $"{copy.Name} was not put back: {string.Join(" ", result.Problems)}" : $"{copy.Name} was not put back.";
    }
    public string Summary => summary;
    public string Message => message;
    public bool MessageIsProblem => messageIsProblem;

    public async Task RefreshAsync(CancellationToken token = default)
    {
        if (isLoading) return;
        isLoading = true;
        summary = "Looking for kept copies…";
        Changed(nameof(IsLoading), nameof(Summary));
        try
        {
            var scan = await source.ScanAsync(token);
            copies = scan.Copies;
            summary = Describe(scan);
            var notes = scan.Problems.ToList();
            if (scan.Truncated) notes.Insert(0, $"Only the first {KeptCopyScanner.MaximumCopies.ToString("N0", CultureInfo.CurrentCulture)} kept copies are listed.");
            Say(string.Join(" ", notes), problem: notes.Count > 0);
        }
        catch (OperationCanceledException) { summary = string.Empty; }
        catch (Exception ex)
        {
            summary = string.Empty;
            Say($"The kept copies could not be listed ({ex.GetType().Name}). Nothing was changed.", problem: true);
        }
        finally
        {
            isLoading = false;
            Changed(nameof(Copies), nameof(IsLoading), nameof(Summary));
        }
    }

    internal static string Describe(KeptCopyScan scan, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        if (scan.Copies.Count == 0)
            return "No kept copies. When File Organizer moves a file or replaces a backup copy, the earlier file is kept and listed here.";
        var bytes = scan.Copies.Sum(copy => copy.Bytes);
        var places = scan.Copies.Select(copy => copy.RetentionFolder).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return $"{scan.Copies.Count.ToString("N0", culture)} kept {(scan.Copies.Count == 1 ? "copy" : "copies")}, " +
            $"{BackupReport.Size(bytes, culture)} in all, in {places.ToString("N0", culture)} {(places == 1 ? "folder" : "folders")}.";
    }

    /// <summary>The second line of a row, for example "Moved · from C:\Work\plan.md · kept 17 Dec 2026 11:20 · 1.2 MB".</summary>
    internal static string Details(KeptCopy copy, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var why = copy.Reason == KeptReason.Moved ? "Original of a move" : "Replaced by a newer copy";
        var from = copy.OriginalPath is null ? "original location not recorded" : "from " + copy.OriginalPath;
        return $"{why} · {from} · kept {copy.KeptUtc.ToLocalTime().ToString("g", culture)} · {BackupReport.Size(copy.Bytes, culture)}";
    }

    private void Say(string text, bool problem)
    {
        message = text;
        messageIsProblem = problem;
        Changed(nameof(Message), nameof(MessageIsProblem));
    }

    private void Changed(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
