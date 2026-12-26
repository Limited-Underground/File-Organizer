using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace FileOrganizer.Engines;

public enum RecycleOutcome
{
    /// <summary>Windows confirmed the file is in the Recycle Bin.</summary>
    Recycled,
    /// <summary>The drive has no Recycle Bin, or it is set to delete at once. The file was left alone.</summary>
    NoRecycleBin,
    /// <summary>The file does not fit, or would push older files out of the bin for good. It was left alone.</summary>
    NotEnoughRoom,
    /// <summary>The file is still where it was.</summary>
    Failed,
    /// <summary>The file is gone, but Windows did not confirm that it is in the Recycle Bin.</summary>
    Unconfirmed,
}

public sealed record RecycleResult(RecycleOutcome Outcome, string? RecycledPath = null);

public interface IRecycleBin
{
    /// <summary>Moves one file to the Recycle Bin, or leaves it alone. Call from an STA thread.</summary>
    RecycleResult Recycle(string path);
}

/// <summary>
/// Moves files to the Windows Recycle Bin and never deletes one permanently (D-341). Windows deletes for
/// good, without asking, when a drive has no Recycle Bin, when the bin is switched off, when a file is
/// larger than the bin, and it drops the oldest files when the bin overflows. All of these are refused.
/// One instance serves one clean-up: how full each bin is, is read once and then counted.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RecycleBin : IRecycleBin
{
    private const uint NoUi = 0x4 | 0x10 | 0x200 | 0x400; // silent, no confirmation, no mkdir question, no error box
    private const uint AllowUndo = 0x40;
    private const uint EarlyFailure = 0x00100000;
    private const uint RecycleOnDelete = 0x00080000;
    private const uint RecycleFlags = NoUi | AllowUndo | EarlyFailure | RecycleOnDelete;
    private readonly Dictionary<string, long?> room = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, long?> readRoom;
    private readonly uint flags;

    public RecycleBin() : this(Room, RecycleFlags) { }

    /// <summary>For tests: a bin of a given size, or a delete that Windows would make permanent.</summary>
    internal RecycleBin(Func<string, long?> readRoom, uint flags = RecycleFlags) => (this.readRoom, this.flags) = (readRoom, flags);

    internal const uint PermanentFlags = NoUi | EarlyFailure;

    public RecycleResult Recycle(string path)
    {
        path = LocalFileScope.NormalizePath(path);
        var root = Path.GetPathRoot(path)!;
        LocalFileScope.CheckNoLinks(root, path[..path.LastIndexOf(Path.DirectorySeparatorChar)], includeLast: true);
        // Hold every folder on the way in place, so the path cannot be led elsewhere meanwhile.
        using var parents = new PinnedDirectories();
        parents.Pin(root, Path.GetDirectoryName(path)!);
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return new(RecycleOutcome.Failed);

        if (!room.TryGetValue(root, out var free)) room[root] = free = readRoom(root);
        if (free is null) return new(RecycleOutcome.NoRecycleBin);
        if (file.Length > free) return new(RecycleOutcome.NotEnoughRoom);

        var length = file.Length;
        var sink = new DeleteSink();
        Delete(path, sink, flags);
        file.Refresh();
        if (file.Exists) return new(sink.Refused ? RecycleOutcome.NoRecycleBin : RecycleOutcome.Failed);
        room[root] = free - length;
        return sink.RecycledPath is null ? new(RecycleOutcome.Unconfirmed) : new(RecycleOutcome.Recycled, sink.RecycledPath);
    }

    /// <summary>Bytes that still fit, or null when files on this drive cannot be recycled.</summary>
    private static long? Room(string root)
    {
        // USB sticks and memory cards have no Recycle Bin.
        var drive = new DriveInfo(root);
        if (drive.DriveType != DriveType.Fixed || Policy("NoRecycleFiles") is > 0) return null;
        var volume = new char[64];
        if (!GetVolumeNameForVolumeMountPointW(root, volume, (uint)volume.Length)) return null;
        var name = new string(volume).TrimEnd('\0');
        var id = name[name.IndexOf('{')..(name.IndexOf('}') + 1)];
        using var settings = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + id);
        var info = new BinInfo { Size = (uint)Marshal.SizeOf<BinInfo>() };
        if (SHQueryRecycleBinW(root, ref info) != 0) return null;
        return Room(settings?.GetValue("NukeOnDelete") as int?, settings?.GetValue("MaxCapacity") as int?, Policy("RecycleBinSize"), drive.TotalSize, info.Bytes);
    }

    /// <summary>A Windows policy value for the bin; the smallest one when both the PC and the user have it.</summary>
    private static int? Policy(string name)
    {
        const string key = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        using var pc = Registry.LocalMachine.OpenSubKey(key);
        using var user = Registry.CurrentUser.OpenSubKey(key);
        var values = new[] { pc?.GetValue(name) as int?, user?.GetValue(name) as int? };
        // Any "never use the bin" wins; for the size limit the smaller percentage does.
        return name == "NoRecycleFiles" ? values.Max() : values.Min();
    }

    /// <summary>The bin's own setting is in MB; without one, assume a cautious 4% of the drive. A policy can cap it lower.</summary>
    internal static long? Room(int? deleteAtOnce, int? capacityMegabytes, int? policyPercent, long driveBytes, long usedBytes)
    {
        if (deleteAtOnce is { } off && off != 0) return null;
        var capacity = capacityMegabytes is { } set ? (uint)set * 1024L * 1024L : driveBytes / 25;
        if (policyPercent is { } percent) capacity = Math.Min(capacity, driveBytes / 100 * Math.Clamp(percent, 0, 100));
        return Math.Max(0, capacity - usedBytes);
    }

    private static void Delete(string path, DeleteSink sink, uint flags)
    {
        var shellItem = typeof(IShellItem).GUID;
        if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref shellItem, out var item) != 0) return;
        var operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"), throwOnError: true)!)!;
        try
        {
            // A failure at any step leaves the file; the caller looks at the disk and the sink, not at these codes.
            if (operation.SetOperationFlags(flags) != 0) return;
            if (operation.DeleteItem(item, sink) != 0) return;
            _ = operation.PerformOperations();
        }
        finally
        {
            Marshal.FinalReleaseComObject(operation);
            Marshal.FinalReleaseComObject(item);
        }
    }

    /// <summary>Stops the delete when Windows would not recycle, and records where the file went.</summary>
    [ComVisible(true)]
    private sealed class DeleteSink : IFileOperationProgressSink
    {
        private const uint RecycleIfPossible = 0x80;
        private const int Abort = unchecked((int)0x80004004);

        public bool Refused { get; private set; }
        public string? RecycledPath { get; private set; }

        public int PreDeleteItem(uint flags, IShellItem item)
        {
            if ((flags & RecycleIfPossible) != 0) return 0;
            Refused = true;
            return Abort;
        }

        public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? recycled)
        {
            if (result >= 0 && recycled is not null && recycled.GetDisplayName(0x80058000, out var name) == 0) RecycledPath = name;
            return 0;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, IShellItem item, string? name) => 0;
        public int PostRenameItem(uint flags, IShellItem item, string? name, int result, IShellItem? created) => 0;
        public int PreMoveItem(uint flags, IShellItem item, IShellItem folder, string? name) => 0;
        public int PostMoveItem(uint flags, IShellItem item, IShellItem folder, string? name, int result, IShellItem? created) => 0;
        public int PreCopyItem(uint flags, IShellItem item, IShellItem folder, string? name) => 0;
        public int PostCopyItem(uint flags, IShellItem item, IShellItem folder, string? name, int result, IShellItem? created) => 0;
        public int PreNewItem(uint flags, IShellItem folder, string? name) => 0;
        public int PostNewItem(uint flags, IShellItem folder, string? name, string? template, uint attributes, int result, IShellItem? created) => 0;
        public int UpdateProgress(uint total, uint done) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BinInfo
    {
        public uint Size;
        public long Bytes;
        public long Items;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHQueryRecycleBinW(string root, ref BinInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid id, out IShellItem item);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, [Out] char[] name, uint length);
}

[ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItem
{
    [PreserveSig] int BindToHandler(IntPtr context, ref Guid handler, ref Guid id, out IntPtr result);
    [PreserveSig] int GetParent(out IShellItem parent);
    [PreserveSig] int GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    [PreserveSig] int GetAttributes(uint mask, out uint attributes);
    [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
}

// The methods must stay in the order Windows declares them, used or not.
[ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperation
{
    [PreserveSig] int Advise(IFileOperationProgressSink sink, out uint cookie);
    [PreserveSig] int Unadvise(uint cookie);
    [PreserveSig] int SetOperationFlags(uint flags);
    [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
    [PreserveSig] int SetProgressDialog(IntPtr dialog);
    [PreserveSig] int SetProperties(IntPtr properties);
    [PreserveSig] int SetOwnerWindow(IntPtr window);
    [PreserveSig] int ApplyPropertiesToItem(IShellItem item);
    [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
    [PreserveSig] int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink? sink);
    [PreserveSig] int RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
    [PreserveSig] int MoveItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
    [PreserveSig] int MoveItems(IntPtr items, IShellItem folder);
    [PreserveSig] int CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
    [PreserveSig] int CopyItems(IntPtr items, IShellItem folder);
    [PreserveSig] int DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
    [PreserveSig] int DeleteItems(IntPtr items);
    [PreserveSig] int NewItem(IShellItem folder, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string? template, IFileOperationProgressSink? sink);
    [PreserveSig] int PerformOperations();
    [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
}

[ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int result);
    [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? name);
    [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);
    [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
    [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);
    [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
    [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);
    [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
    [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? recycled);
    [PreserveSig] int PreNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
    [PreserveSig] int PostNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int result, IShellItem? created);
    [PreserveSig] int UpdateProgress(uint total, uint done);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}
