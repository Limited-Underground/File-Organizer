using FileOrganizer.Application;
using FileOrganizer.Desktop;
using Xunit;

namespace FileOrganizer.Tests;

public sealed class PaneViewModelTests
{
    private static string Location(string name) => Path.GetFullPath(Path.Combine(Path.GetTempPath(), "pane-model", name));
    private static PaneEntry FileRow(string name, long size) => new(name, false, false, size, null);
    private static PaneEntry FolderRow(string name, bool link = false) => new(name, true, link, null, null);

    [Fact]
    public async Task TwoPanesKeepIndependentLocationsRowsSelectionsSortAndHistory()
    {
        var state = new DualPaneState(Location("left"), Location("right"));
        var calls = new List<string>();
        Task<IReadOnlyList<PaneEntry>> Read(string path, CancellationToken _)
        {
            calls.Add(path);
            return Task.FromResult<IReadOnlyList<PaneEntry>>([FileRow("b.txt", 5), FileRow("a.txt", 20)]);
        }

        var left = new PaneViewModel(state.Left, Read);
        var right = new PaneViewModel(state.Right, Read);
        Assert.Empty(calls);
        Assert.False(left.HasListing);
        await right.NavigateAsync(right.Location);
        right.SetSelection(["a.txt"]);
        right.SetSort(new(PaneSortColumn.Size, Descending: false));
        await left.NavigateAsync(Location("new"));

        Assert.Equal(Location("new"), left.Location);
        Assert.True(left.CanGoBack);
        Assert.Equal(Location("right"), right.Location);
        Assert.False(right.CanGoBack);
        Assert.Equal(new[] { "a.txt" }, right.Selection);
        Assert.Equal(new[] { "b.txt", "a.txt" }, right.Rows.Select(row => row.Name));
        Assert.Equal(new[] { "a.txt", "b.txt" }, left.Rows.Select(row => row.Name));
        Assert.Equal(new[] { Location("right"), Location("new") }, calls);
    }

    [Fact]
    public async Task FailedNavigationKeepsCurrentListingSelectionAndForwardHistory()
    {
        var state = new PaneState(Location("start"));
        var model = new PaneViewModel(state, (path, _) =>
        {
            if (path == Location("missing")) throw new DirectoryNotFoundException();
            return Task.FromResult<IReadOnlyList<PaneEntry>>([FileRow("selected.txt", 1)]);
        });
        await model.NavigateAsync(Location("next"));
        await model.BackAsync();
        model.SetSelection(["selected.txt"]);
        await model.NavigateAsync(Location("missing"));

        Assert.Contains("not found", model.Error);
        Assert.Equal(Location("start"), model.Location);
        Assert.Equal(new[] { "selected.txt" }, model.Selection);
        Assert.Single(model.Rows);
        Assert.True(model.CanGoForward);
        await model.ForwardAsync();
        Assert.Equal(Location("next"), model.Location);
        Assert.Empty(model.Selection);
        Assert.Null(model.Error);
    }

    [Fact]
    public async Task AccessFailureWhileGoingBackDoesNotConsumeHistory()
    {
        var denyStart = true;
        var model = new PaneViewModel(new PaneState(Location("start")), (path, _) =>
        {
            if (denyStart && path == Location("start")) throw new UnauthorizedAccessException();
            return Task.FromResult<IReadOnlyList<PaneEntry>>([]);
        });
        await model.NavigateAsync(Location("next"));
        await model.BackAsync();
        Assert.Contains("denied", model.Error);
        Assert.Equal(Location("next"), model.Location);
        Assert.True(model.CanGoBack);
        denyStart = false;
        await model.BackAsync();
        Assert.Equal(Location("start"), model.Location);
        Assert.True(model.CanGoForward);
    }

    [Fact]
    public async Task CancelledReadCannotCommitAndOtherPaneCanNavigateDuringRead()
    {
        var state = new DualPaneState(Location("left"), Location("right"));
        var pending = new TaskCompletionSource<IReadOnlyList<PaneEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var left = new PaneViewModel(state.Left, (_, _) => { entered.SetResult(); return pending.Task; });
        var right = new PaneViewModel(state.Right, (_, _) => Task.FromResult<IReadOnlyList<PaneEntry>>([]));

        var navigation = left.NavigateAsync(Location("pending"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await right.NavigateAsync(Location("independent"));
        left.Cancel();
        pending.SetResult([FileRow("late.txt", 9)]);
        await navigation;

        Assert.False(left.IsLoading);
        Assert.False(left.HasListing);
        Assert.Equal(Location("left"), left.Location);
        Assert.Empty(left.Rows);
        Assert.Equal(Location("independent"), right.Location);
    }

    [Fact]
    public async Task SelectionAndSortUseCurrentRowsAndOpenOnlyRealSingleFolders()
    {
        var start = Location("start");
        var calls = new List<string>();
        var model = new PaneViewModel(new PaneState(start), (path, _) =>
        {
            calls.Add(path);
            return Task.FromResult<IReadOnlyList<PaneEntry>>(path == start
                ? [FileRow("a.txt", 2), FileRow("b.txt", 20), FolderRow("child"), FolderRow("link", true)]
                : []);
        });
        await model.NavigateAsync(start);
        model.SetSelection(["b.txt", "missing.txt"]);
        model.SetSort(new(PaneSortColumn.Size, Descending: true));
        Assert.Equal(new[] { "child", "link", "b.txt", "a.txt" }, model.Rows.Select(row => row.Name));
        Assert.Equal(new[] { "b.txt" }, model.Selection);
        await model.OpenSelectedFolderAsync();
        model.SetSelection(["link"]);
        await model.OpenSelectedFolderAsync();
        model.SetSelection(["child", "a.txt"]);
        await model.OpenSelectedFolderAsync();
        Assert.Equal(new[] { start }, calls);
        model.SetSelection(["child"]);
        await model.OpenSelectedFolderAsync();
        Assert.Equal(Path.Combine(start, "child"), model.Location);
        Assert.Empty(model.Selection);
    }

    [Fact]
    public async Task InvalidInputDoesNotReadAndParentKeepsItsOwnNavigationHistory()
    {
        var calls = new List<string>();
        var model = new PaneViewModel(new PaneState(Location("start")), (path, _) =>
        {
            calls.Add(path);
            return Task.FromResult<IReadOnlyList<PaneEntry>>([]);
        });
        await model.NavigateAsync("relative");
        Assert.NotNull(model.Error);
        Assert.Empty(calls);
        await model.ParentAsync();
        Assert.Equal(Path.GetDirectoryName(Location("start")), model.Location);
        await model.BackAsync();
        Assert.Equal(Location("start"), model.Location);
    }

    [Fact]
    public async Task DirectoryReaderReturnsOnlyImmediateMetadataAndRejectsNetworkSyntax()
    {
        var workspace = new TestWorkspace();
        var child = Directory.CreateDirectory(Path.Combine(workspace.Root, "child"));
        await File.WriteAllBytesAsync(Path.Combine(child.FullName, "nested.bin"), [1]);
        await File.WriteAllBytesAsync(Path.Combine(workspace.Root, "data.bin"), [1, 2, 3]);

        var rows = await LocalDirectoryReader.ReadAsync(workspace.Root, CancellationToken.None);
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, row => row.Name == "child" && row.IsDirectory);
        Assert.Contains(rows, row => row.Name == "data.bin" && row.Length == 3 && !row.IsDirectory);
        if (OperatingSystem.IsWindows())
        {
            await Assert.ThrowsAsync<PaneBrowseException>(() =>
                LocalDirectoryReader.ReadAsync(@"\\no-network.invalid\share", CancellationToken.None));
        }
    }
}