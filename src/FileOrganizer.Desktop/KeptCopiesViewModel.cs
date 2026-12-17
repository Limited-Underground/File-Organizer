using System.ComponentModel;
using System.Globalization;

namespace FileOrganizer.Desktop;

/// <summary>The Kept copies page: a read-only list of the older copies File Organizer has kept.</summary>
internal sealed class KeptCopiesViewModel(IKeptCopySource source) : INotifyPropertyChanged
{
    private IReadOnlyList<KeptCopy> copies = [];
    private bool isLoading;
    private string summary = string.Empty;
    private string message = string.Empty;
    private bool messageIsProblem;

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<KeptCopy> Copies => copies;
    public bool IsLoading => isLoading;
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
