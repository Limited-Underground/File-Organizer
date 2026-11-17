namespace FileOrganizer.Application;

public enum PaneSortColumn
{
    Name,
    Size,
    ModifiedTime
}

public readonly record struct PaneSort(PaneSortColumn Column, bool Descending);

public sealed class DualPaneState(string leftLocation, string rightLocation)
{
    public PaneState Left { get; } = new(leftLocation);
    public PaneState Right { get; } = new(rightLocation);
}

/// <summary>In-memory navigation state for one pane. Paths are handled lexically.</summary>
public sealed class PaneState
{
    private readonly List<string> history;
    private int currentIndex;

    public PaneState(string initialLocation)
    {
        history = [NormalizeLocation(initialLocation)];
    }

    public string Location => history[currentIndex];
    public bool CanGoBack => currentIndex > 0;
    public bool CanGoForward => currentIndex + 1 < history.Count;
    public string? PreviousLocation => CanGoBack ? history[currentIndex - 1] : null;
    public string? NextLocation => CanGoForward ? history[currentIndex + 1] : null;
    public PaneSort Sort { get; set; } = new(PaneSortColumn.Name, Descending: false);
    public IReadOnlyList<string> Selection { get; private set; } = [];

    public void SetSelection(IReadOnlyList<string> selectedItems)
    {
        ArgumentNullException.ThrowIfNull(selectedItems);
        Selection = Array.AsReadOnly(selectedItems.ToArray());
    }

    public bool NavigateTo(string location)
    {
        var target = NormalizeLocation(location);
        // A spelling change may identify a different directory under case-sensitive rules.
        if (StringComparer.Ordinal.Equals(Location, target))
            return false;

        if (CanGoForward)
            history.RemoveRange(currentIndex + 1, history.Count - currentIndex - 1);

        history.Add(target);
        return MoveTo(currentIndex + 1);
    }

    public bool GoToParent() =>
        Path.GetDirectoryName(Location) is { } parent && NavigateTo(parent);

    public bool GoBack() => CanGoBack && MoveTo(currentIndex - 1);

    public bool GoForward() => CanGoForward && MoveTo(currentIndex + 1);

    private bool MoveTo(int index)
    {
        currentIndex = index;
        Selection = [];
        return true;
    }

    public static string NormalizeLocation(string location)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (!Path.IsPathFullyQualified(location))
            throw new ArgumentException("A fully qualified directory path is required.", nameof(location));

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
    }
}