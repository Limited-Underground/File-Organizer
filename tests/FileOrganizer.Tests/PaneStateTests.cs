using FileOrganizer.Application;
using Xunit;

namespace FileOrganizer.Tests;

public sealed class PaneStateTests
{
    private static readonly string Root = Path.GetPathRoot(Path.GetTempPath())!;
    private static string Location(string name) => Path.Combine(Root, "pane-state", name);

    [Fact]
    public void LeftNavigationDoesNotChangeRightLocationSelectionSortOrHistory()
    {
        var panes = new DualPaneState(Location("left"), Location("right"));
        panes.Right.NavigateTo(Location("right-child"));
        panes.Right.SetSelection(["chosen.txt"]);
        panes.Right.Sort = new PaneSort(PaneSortColumn.Size, Descending: true);
        panes.Left.SetSelection(["old.txt"]);

        Assert.True(panes.Left.NavigateTo(Location("left-child")));
        Assert.Empty(panes.Left.Selection);
        Assert.True(panes.Left.GoBack());
        Assert.Equal(Location("left"), panes.Left.Location);
        Assert.True(panes.Left.CanGoForward);
        Assert.Equal(new PaneSort(PaneSortColumn.Name, Descending: false), panes.Left.Sort);

        Assert.Equal(Location("right-child"), panes.Right.Location);
        Assert.Equal(new[] { "chosen.txt" }, panes.Right.Selection);
        Assert.Equal(new PaneSort(PaneSortColumn.Size, Descending: true), panes.Right.Sort);
        Assert.True(panes.Right.CanGoBack);
        Assert.False(panes.Right.CanGoForward);
    }

    [Fact]
    public void NewNavigationAfterBackDropsOnlyThatPanesForwardHistory()
    {
        var panes = new DualPaneState(Location("left"), Location("right"));
        panes.Left.NavigateTo(Location("left-old"));
        panes.Right.NavigateTo(Location("right-next"));
        panes.Left.GoBack();
        panes.Right.GoBack();

        Assert.True(panes.Left.NavigateTo(Location("left-new")));

        Assert.False(panes.Left.CanGoForward);
        Assert.False(panes.Left.GoForward());
        Assert.True(panes.Right.GoForward());
        Assert.Equal(Location("right-next"), panes.Right.Location);
        Assert.True(panes.Left.GoBack());
        Assert.Equal(Location("left"), panes.Left.Location);
        Assert.True(panes.Left.GoForward());
        Assert.Equal(Location("left-new"), panes.Left.Location);
    }

    [Fact]
    public void ParentNavigationIsReversibleAndStopsAtRoot()
    {
        var panes = new DualPaneState(Location("left"), Root);
        panes.Left.SetSelection(["left.txt"]);
        panes.Right.SetSelection(["right.txt"]);

        Assert.False(panes.Right.GoToParent());
        Assert.False(panes.Right.GoBack());
        Assert.Equal(new[] { "right.txt" }, panes.Right.Selection);

        Assert.True(panes.Left.GoToParent());
        Assert.Equal(Path.GetDirectoryName(Location("left")), panes.Left.Location);
        Assert.Empty(panes.Left.Selection);
        Assert.True(panes.Left.GoBack());
        Assert.Equal(Location("left"), panes.Left.Location);
    }

    [Fact]
    public void EquivalentAndInvalidLocationsDoNotChangeSelectionOrForwardHistory()
    {
        var pane = new DualPaneState(Location("left"), Location("right")).Left;
        pane.NavigateTo(Location("next"));
        pane.GoBack();
        pane.SetSelection(["retained.txt"]);

        Assert.False(pane.NavigateTo(Path.Combine(Location("left"), ".")));
        Assert.Throws<ArgumentException>(() => { pane.NavigateTo("relative"); });
        Assert.Equal(Location("left"), pane.Location);
        Assert.Equal(new[] { "retained.txt" }, pane.Selection);
        Assert.True(pane.GoForward());
        Assert.Empty(pane.Selection);
    }

    [Fact]
    public void SelectionIsCopiedAndOwnedByTheReceivingPane()
    {
        var panes = new DualPaneState(Location("same"), Location("same"));
        string[] selected = ["one.txt", "two.txt"];
        panes.Left.SetSelection(selected);
        panes.Right.SetSelection(selected);
        selected[0] = "external.txt";
        panes.Right.SetSelection(["right.txt"]);

        Assert.Equal(new[] { "one.txt", "two.txt" }, panes.Left.Selection);
        Assert.Equal(new[] { "right.txt" }, panes.Right.Selection);
        Assert.Equal(Location("same"), panes.Right.Location);
    }
}