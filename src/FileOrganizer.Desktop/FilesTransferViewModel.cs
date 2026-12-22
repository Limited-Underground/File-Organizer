using System.ComponentModel;
using System.Globalization;
using FileOrganizer.Application;

namespace FileOrganizer.Desktop;

/// <summary>
/// Copy and move on the Files page: the files selected in one pane go to the folder shown in the other
/// pane, one transfer at a time. Both panes are read again afterwards. Closing the window stops a
/// transfer after the current file and waits for it.
/// </summary>
internal sealed class FilesTransferViewModel(IFileTransferService service) : INotifyPropertyChanged, IAsyncDisposable
{
    private CancellationTokenSource? stop;
    private Task running = Task.CompletedTask;
    private bool isRunning;
    private bool disposed;
    private string message = string.Empty;
    private bool messageIsProblem;
    private string progressText = string.Empty;
    private double? progressFraction;
    private IReadOnlyList<string> details = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsRunning => isRunning;
    public string Message => message;
    public bool MessageIsProblem => messageIsProblem;
    public string ProgressText => progressText;
    public double? ProgressFraction => progressFraction;

    /// <summary>File names that need attention after the last transfer: conflicts and problems.</summary>
    public IReadOnlyList<string> Details => details;

    /// <summary>True when the files selected in <paramref name="from"/> can go to the folder in <paramref name="to"/>.</summary>
    public bool CanTransfer(PaneViewModel from, PaneViewModel to) =>
        !disposed && !isRunning && from.HasListing && to.HasListing && !from.IsLoading && !to.IsLoading &&
        from.Selection.Count > 0 && !string.Equals(Path.TrimEndingDirectorySeparator(from.Location),
            Path.TrimEndingDirectorySeparator(to.Location), StringComparison.OrdinalIgnoreCase);

    public Task TransferAsync(OperationMode mode, PaneViewModel from, PaneViewModel to)
    {
        if (!CanTransfer(from, to)) return Task.CompletedTask;
        var request = new FileTransferRequest(mode, from.Location, from.Selection.ToArray(), to.Location);
        stop = new CancellationTokenSource();
        isRunning = true;
        details = [];
        progressText = mode == OperationMode.Copy ? "Preparing to copy…" : "Preparing to move…";
        progressFraction = null;
        Say(string.Empty);
        Changed(nameof(IsRunning), nameof(Details), nameof(ProgressText), nameof(ProgressFraction));
        running = RunAsync(request, from, to, stop.Token);
        return running;
    }

    public void Stop()
    {
        if (!isRunning) return;
        stop?.Cancel();
        progressText = "Stopping after the current part of the file…";
        Changed(nameof(ProgressText));
    }

    private async Task RunAsync(FileTransferRequest request, PaneViewModel from, PaneViewModel to, CancellationToken token)
    {
        var verb = request.Mode == OperationMode.Copy ? "Copying" : "Moving";
        var progress = new Progress<FileTransferProgress>(update =>
        {
            if (!isRunning) return;
            if (update.Waiting && update.Done == 0)
            {
                progressText = "Waiting for a running backup to finish…";
                progressFraction = null;
            }
            else
            {
                progressText = update.Total == 0 ? $"{verb}…"
                    : $"{verb} file {Math.Min(update.Done + 1, update.Total).ToString("N0", CultureInfo.CurrentCulture)} of {update.Total.ToString("N0", CultureInfo.CurrentCulture)}"
                      + (update.CurrentFile is null ? "…" : $": {update.CurrentFile}");
                progressFraction = update.Total == 0 ? null : (double)update.Done / update.Total;
            }
            Changed(nameof(ProgressText), nameof(ProgressFraction));
        });
        try
        {
            var result = await service.RunAsync(request, progress, token);
            details = [.. result.Conflicts.Select(name => $"{name}: already exists in the other folder, so it was not {(result.Mode == OperationMode.Copy ? "copied" : "moved")}."),
                .. result.Problems];
            Say(Describe(result), problem: result.Conflicts.Count + result.Problems.Count > 0);
        }
        catch (Exception ex)
        {
            Say($"The {(request.Mode == OperationMode.Copy ? "copy" : "move")} stopped because of a problem ({ex.GetType().Name}). Files already finished are checked and kept.", problem: true);
        }
        finally
        {
            isRunning = false;
            progressText = string.Empty;
            progressFraction = null;
            stop?.Dispose();
            stop = null;
            Changed(nameof(IsRunning), nameof(Details), nameof(ProgressText), nameof(ProgressFraction));
        }
        if (!disposed) await Task.WhenAll(from.RefreshAsync(), to.RefreshAsync());
    }

    internal static string Describe(FileTransferResult result)
    {
        var copy = result.Mode == OperationMode.Copy;
        var parts = new List<string>
        {
            result.Done == 0 ? (copy ? "No files were copied." : "No files were moved.")
                : $"{(copy ? "Copied" : "Moved")} {Count(result.Done)}, each checked against the original." +
                  (copy ? string.Empty : " The originals are kept in the hidden .file-organizer-retained folder."),
        };
        if (result.Stopped) parts.Add("Stopped before the rest.");
        if (result.Conflicts.Count > 0)
            parts.Add($"{Count(result.Conflicts.Count)} already {(result.Conflicts.Count == 1 ? "exists" : "exist")} in the other folder and {(result.Conflicts.Count == 1 ? "was" : "were")} left alone. Choose what to do with {(result.Conflicts.Count == 1 ? "it" : "them")} on the Transfers page.");
        if (result.Folders > 0)
            parts.Add($"That includes {result.Folders.ToString("N0", CultureInfo.CurrentCulture)} {(result.Folders == 1 ? "folder" : "folders")} and everything in {(result.Folders == 1 ? "it" : "them")}." +
                (copy ? string.Empty : " A moved folder is removed once nothing is left in it."));
        if (result.Problems.Count > 0) parts.Add($"{Count(result.Problems.Count)} had a problem; see below.");
        return string.Join(" ", parts);
    }

    private static string Count(int files) => files.ToString("N0", CultureInfo.CurrentCulture) + (files == 1 ? " file" : " files");

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        stop?.Cancel();
        try { await running; }
        catch (OperationCanceledException) { }
    }

    private void Say(string text, bool problem = false)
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
