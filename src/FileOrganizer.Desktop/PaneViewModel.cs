using System.ComponentModel;
using FileOrganizer.Application;

namespace FileOrganizer.Desktop;

internal sealed class PaneViewModel(PaneState state, Func<string, CancellationToken, Task<IReadOnlyList<PaneEntry>>> read)
    : INotifyPropertyChanged
{
    private CancellationTokenSource? loadCancellation;
    private Task pending = Task.CompletedTask;
    private bool stopped;

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Location => state.Location;
    public PaneSort Sort => state.Sort;
    public IReadOnlyList<string> Selection => state.Selection;
    public IReadOnlyList<PaneEntry> Rows { get; private set; } = [];
    public bool HasListing { get; private set; }
    public bool IsLoading => loadCancellation is not null;
    public string? Error { get; private set; }
    public bool CanGoBack => CanNavigate && state.CanGoBack;
    public bool CanGoForward => CanNavigate && state.CanGoForward;
    public bool CanGoToParent => CanNavigate && Path.GetDirectoryName(Location) is not null;
    public bool CanOpenFolder => CanNavigate && SelectedFolder is not null;

    private bool CanNavigate => !stopped && !IsLoading;

    private PaneEntry? SelectedFolder => Selection.Count == 1
        ? Rows.FirstOrDefault(row => row.IsDirectory && !row.IsReparsePoint &&
            string.Equals(row.Name, Selection[0], StringComparison.Ordinal))
        : null;

    public Task NavigateAsync(string path)
    {
        if (!CanNavigate) return Task.CompletedTask;
        string location;
        try
        {
            location = PaneState.NormalizeLocation(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            Error = "Enter a valid absolute folder path.";
            NotifyChanged();
            return Task.CompletedTask;
        }

        return LoadAsync(location, () => state.NavigateTo(location));
    }

    /// <summary>Reads the current location again; history stays as it is and selection keeps names that still exist.</summary>
    public Task RefreshAsync() => LoadAsync(Location, static () => false);

    public Task BackAsync() => LoadAsync(state.PreviousLocation, state.GoBack);
    public Task ForwardAsync() => LoadAsync(state.NextLocation, state.GoForward);

    public Task ParentAsync() => Path.GetDirectoryName(Location) is { } parent
        ? NavigateAsync(parent)
        : Task.CompletedTask;

    public Task OpenSelectedFolderAsync() => SelectedFolder is { } folder
        ? NavigateAsync(Path.Combine(Location, folder.Name))
        : Task.CompletedTask;

    public void SetSelection(IReadOnlyList<string> names)
    {
        if (!CanNavigate) return;
        var selected = names.ToHashSet(StringComparer.Ordinal);
        state.SetSelection(Rows.Where(row => selected.Contains(row.Name)).Select(row => row.Name).ToArray());
        NotifyChanged();
    }

    public void SetSort(PaneSort sort)
    {
        if (!CanNavigate || state.Sort == sort) return;
        state.Sort = sort;
        Rows = SortRows(Rows, sort);
        NotifyChanged();
    }

    public void Cancel() => loadCancellation?.Cancel();

    public async Task StopAsync()
    {
        stopped = true;
        Cancel();
        await pending;
    }

    private Task LoadAsync(string? location, Func<bool> commit)
    {
        if (!CanNavigate || location is null) return Task.CompletedTask;
        var cancellation = new CancellationTokenSource();
        loadCancellation = cancellation;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = completion.Task;
        _ = CompleteLoadAsync(location, commit, cancellation, completion);
        return completion.Task;
    }

    private async Task CompleteLoadAsync(string location, Func<bool> commit, CancellationTokenSource cancellation,
        TaskCompletionSource completion)
    {
        Exception? unexpected = null;
        try
        {
            Error = null;
            NotifyChanged();
            cancellation.Token.ThrowIfCancellationRequested();
            var entries = await read(location, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();

            // Read before changing history so a failed or cancelled request leaves the pane intact.
            var sorted = SortRows(entries, state.Sort);
            if (!commit() && Selection.Count > 0)
            {
                var names = sorted.Select(row => row.Name).ToHashSet(StringComparer.Ordinal);
                state.SetSelection(Selection.Where(names.Contains).ToArray());
            }
            Rows = sorted;
            HasListing = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            if (!cancellation.IsCancellationRequested)
            {
                Error = ex switch
                {
                    PaneBrowseException browse => browse.Message,
                    DirectoryNotFoundException or FileNotFoundException => "Folder not found.",
                    UnauthorizedAccessException or System.Security.SecurityException => "Access denied. Choose another folder.",
                    ArgumentException or NotSupportedException or PathTooLongException => "Enter a valid absolute folder path.",
                    _ => "The folder could not be read. Try again or choose another folder.",
                };
            }
        }
        catch (Exception ex)
        {
            unexpected = ex;
        }
        finally
        {
            loadCancellation = null;
            cancellation.Dispose();
            try { NotifyChanged(); }
            catch (Exception ex) { unexpected ??= ex; }
            if (unexpected is null) completion.TrySetResult();
            else completion.TrySetException(unexpected);
        }
    }

    private static PaneEntry[] SortRows(IEnumerable<PaneEntry> rows, PaneSort sort)
    {
        var byKind = rows.OrderByDescending(row => row.IsDirectory);
        var ordered = sort.Column switch
        {
            PaneSortColumn.Size => sort.Descending ? byKind.ThenByDescending(row => row.Length) : byKind.ThenBy(row => row.Length),
            PaneSortColumn.ModifiedTime => sort.Descending ? byKind.ThenByDescending(row => row.ModifiedUtc) : byKind.ThenBy(row => row.ModifiedUtc),
            _ => sort.Descending ? byKind.ThenByDescending(row => row.Name, StringComparer.OrdinalIgnoreCase) : byKind,
        };
        return ordered.ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private void NotifyChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
