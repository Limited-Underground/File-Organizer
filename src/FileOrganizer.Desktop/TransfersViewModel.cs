using System.ComponentModel;
using System.Globalization;
using FileOrganizer.Application;

namespace FileOrganizer.Desktop;

/// <summary>
/// The Transfers page: copies and moves from the Files page that wait for a choice (a name that already
/// exists), failed, or were paused. One action runs at a time; Pause stops it at the next chunk boundary.
/// </summary>
internal sealed class TransfersViewModel(ITransfersService service) : INotifyPropertyChanged, IAsyncDisposable
{
    private IReadOnlyList<WaitingTransfer> items = [];
    private CancellationTokenSource? stop;
    private Task running = Task.CompletedTask;
    private bool isLoading;
    private bool isRunning;
    private bool disposed;
    private string summary = string.Empty;
    private string message = string.Empty;
    private bool messageIsProblem;
    private string progressText = string.Empty;
    private double? progressFraction;

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<WaitingTransfer> Items => items;
    public bool IsLoading => isLoading;
    public bool IsRunning => isRunning;
    public string Summary => summary;
    public string Message => message;
    public bool MessageIsProblem => messageIsProblem;
    public string ProgressText => progressText;
    public double? ProgressFraction => progressFraction;

    public async Task RefreshAsync(CancellationToken token = default)
    {
        if (isLoading || isRunning || disposed) return;
        isLoading = true;
        Changed(nameof(IsLoading));
        try
        {
            items = await service.ListAsync(token);
            summary = Describe(items);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Say($"The transfers could not be listed ({ex.GetType().Name}). Nothing was changed.", problem: true); }
        finally
        {
            isLoading = false;
            Changed(nameof(Items), nameof(IsLoading), nameof(Summary));
        }
    }

    /// <summary>True when every one of <paramref name="selected"/> allows <paramref name="action"/>.</summary>
    public bool CanAct(TransferAction action, IReadOnlyList<WaitingTransfer> selected) =>
        !disposed && !isRunning && !isLoading && selected.Count > 0 && selected.All(item => action switch
        {
            TransferAction.Skip or TransferAction.KeepBoth or TransferAction.Replace => item.CanChoose,
            TransferAction.Retry => item.CanRetry,
            TransferAction.Continue => item.CanContinue,
            _ => item.CanRemove,
        });

    public Task ActAsync(TransferAction action, IReadOnlyList<WaitingTransfer> selected)
    {
        if (!CanAct(action, selected)) return Task.CompletedTask;
        stop = new CancellationTokenSource();
        isRunning = true;
        progressText = action == TransferAction.Remove ? "Removing from the list…" : "Starting…";
        progressFraction = null;
        Say(string.Empty);
        Changed(nameof(IsRunning), nameof(ProgressText), nameof(ProgressFraction));
        running = RunAsync(action, [.. selected.Select(item => item.Id)], stop.Token);
        return running;
    }

    public void Pause()
    {
        if (!isRunning) return;
        service.Pause();
        progressText = "Pausing after the current part of the file…";
        Changed(nameof(ProgressText));
    }

    private async Task RunAsync(TransferAction action, IReadOnlyList<Guid> ids, CancellationToken token)
    {
        var progress = new Progress<FileTransferProgress>(update =>
        {
            if (!isRunning) return;
            progressText = update.Waiting && update.Done == 0 ? "Waiting for a running backup or copy to finish…"
                : $"File {Math.Min(update.Done + 1, update.Total).ToString("N0", CultureInfo.CurrentCulture)} of {update.Total.ToString("N0", CultureInfo.CurrentCulture)}"
                  + (update.CurrentFile is null ? "…" : $": {update.CurrentFile}");
            progressFraction = update.Total == 0 ? null : (double)update.Done / update.Total;
            Changed(nameof(ProgressText), nameof(ProgressFraction));
        });
        try
        {
            var result = await service.ActAsync(action, ids, progress, token);
            Say(Describe(result), problem: result.Problems > 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            Say($"That stopped because of a problem ({ex.GetType().Name}). Files already finished are checked and kept.", problem: true);
        }
        catch (OperationCanceledException) { }
        finally
        {
            isRunning = false;
            progressText = string.Empty;
            progressFraction = null;
            stop?.Dispose();
            stop = null;
            Changed(nameof(IsRunning), nameof(ProgressText), nameof(ProgressFraction));
        }
        if (!disposed) await RefreshAsync();
    }

    internal static string Describe(IReadOnlyList<WaitingTransfer> items)
    {
        if (items.Count == 0) return "Nothing is waiting. Copies and moves from the Files page that need a choice, failed or were paused are listed here.";
        var conflicts = items.Count(item => item.State == TransferState.Conflict);
        var parts = new List<string> { $"{Files(items.Count)} waiting." };
        if (conflicts > 0) parts.Add($"{Files(conflicts)} already {(conflicts == 1 ? "exists" : "exist")} where {(conflicts == 1 ? "it goes" : "they go")}: choose Skip, Keep both or Replace.");
        return string.Join(" ", parts);
    }

    internal static string Describe(TransferActionResult result)
    {
        var parts = new List<string>();
        if (result.Done > 0) parts.Add($"{Files(result.Done)} done, each checked against the original.");
        if (result.Skipped > 0) parts.Add($"{Files(result.Skipped)} skipped; nothing was changed for {(result.Skipped == 1 ? "it" : "them")}.");
        if (result.Removed > 0) parts.Add($"{Files(result.Removed)} taken off the list; no file was deleted.");
        if (result.Paused) parts.Add("Paused. Select the paused files and press Continue to go on.");
        else if (result.StillWaiting > 0) parts.Add($"{Files(result.StillWaiting)} still waiting.");
        if (result.Problems > 0) parts.Add($"{Files(result.Problems)} had a problem; see the list.");
        if (result.TimesNotKept > 0) parts.Add($"The original \"last changed\" time could not be kept on {Files(result.TimesNotKept)}.");
        return parts.Count == 0 ? "Nothing changed." : string.Join(" ", parts);
    }

    /// <summary>The state in plain words, for example "Already exists in C:\Backup".</summary>
    internal static string StateText(WaitingTransfer item) => item.State switch
    {
        TransferState.Conflict => "Already exists in the destination folder",
        TransferState.Failed => "Failed" + (item.Detail is null ? string.Empty : ": " + item.Detail),
        TransferState.NeedsAttention when item.RecoveryPending => "Needs attention: an earlier replace is being restored; open File Organizer again later",
        TransferState.NeedsAttention => "Needs attention" + (item.Detail is null ? string.Empty : ": " + item.Detail),
        TransferState.Paused => "Paused",
        TransferState.Running => "Interrupted; Continue picks it up where it stopped",
        _ => "Waiting to start",
    };

    internal static string Details(WaitingTransfer item) =>
        $"{(item.Mode == OperationMode.Copy ? "Copy" : "Move")} · {StateText(item)} · from {item.FromFolder} to {item.ToFolder}";

    private static string Files(int count) => count.ToString("N0", CultureInfo.CurrentCulture) + (count == 1 ? " file" : " files");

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
