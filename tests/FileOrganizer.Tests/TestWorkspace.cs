namespace FileOrganizer.Tests;

/// <summary>Leaves task-owned test fixtures for review; never touches real user profiles.</summary>
internal sealed class TestWorkspace
{
    public TestWorkspace() : this(null) { }

    /// <summary>Reopens an existing workspace of this run by its 32-hex name, for a child process.
    /// The name is not a path: the root is always derived from the checkout and evidence task.</summary>
    public static TestWorkspace Open(string name)
    {
        if (!Guid.TryParseExact(name, "N", out var id) || id == Guid.Empty)
            throw new InvalidOperationException("Invalid test workspace name.");
        var workspace = new TestWorkspace(name);
        if (!Directory.Exists(workspace.Root)) throw new InvalidOperationException("Test workspace is missing.");
        return workspace;
    }

    private TestWorkspace(string? existing)
    {
        var configuredRoot = Environment.GetEnvironmentVariable("FILE_ORGANIZER_TEST_ROOT");
        var repositoryRoot = configuredRoot is null ? FindRepositoryRoot() : Path.GetFullPath(configuredRoot);
        if (!File.Exists(Path.Combine(repositoryRoot, "docs", "ARCHITECTURE.md")) ||
            !File.Exists(Path.Combine(repositoryRoot, "tests", "FileOrganizer.Tests", "FileOrganizer.Tests.csproj")))
        {
            throw new InvalidOperationException("Test root must identify the File Organizer checkout.");
        }

        var task = Environment.GetEnvironmentVariable("FILE_ORGANIZER_EVIDENCE_TASK") ?? "FO-003-fixtures-20261029";
        if (task is not ("FO-003-fixtures-20261029" or "FO-005-indexing-20261029" or "FO-005-recovery-20261029" or "FO-005-streaming-20261029" or "FO-012-indexed-ui-20261029" or "FO-012-search-20261029" or "FO-012-filters-20261101" or "FO-007-operation-journal-20261118")) throw new InvalidOperationException("Unsupported test evidence task.");
        Name = existing ?? Guid.NewGuid().ToString("N");
        Root = Path.Combine(repositoryRoot, "artifacts", task, "test-data", Name);
        RejectReparseAncestors(Root);
        if (existing is null) Directory.CreateDirectory(Root);
    }

    public string Root { get; }
    public string Name { get; }

    private static void RejectReparseAncestors(string path)
    {
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
        {
            if (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidOperationException("Test fixtures cannot traverse reparse points.");
            }
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "tests", "FileOrganizer.Tests", "FileOrganizer.Tests.csproj")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Set FILE_ORGANIZER_TEST_ROOT to the File Organizer checkout.");
    }
}
