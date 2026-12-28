using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FileOrganizer.Application;
using Microsoft.Win32.SafeHandles;

namespace FileOrganizer.Engines;

/// <summary>
/// Adds up what fills a drive from folder listings alone: names, sizes and attributes. It never opens a file,
/// never follows a link to another place and never makes OneDrive download anything.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsStorageScanner(int workers = 0) : IStorageScanner
{
    private const uint Folder = 0x10, Sparse = 0x200, Reparse = 0x400, Compressed = 0x800,
        Offline = 0x1000, RecallOnOpen = 0x40000, RecallOnDataAccess = 0x400000;

    private readonly int workerCount = workers > 0 ? workers : Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    private enum Step { Measure, Root, Users, Profile }

    private sealed class Part(StorageGroup group, string groupName, string name, string path)
    {
        public long Bytes, Files;
        public StoragePart Snapshot() => new(group, groupName, name, path, Interlocked.Read(ref Bytes), Interlocked.Read(ref Files));
        public StorageGroup Group => group;
        public string GroupName => groupName;
    }

    /// <param name="Split">How many levels down each folder still becomes a part of its own.</param>
    private sealed record Work(string Path, Step Step, Part? Part, int Split);

    private sealed class Run(string root, bool isSystem)
    {
        public readonly string Root = root;
        public readonly bool IsSystem = isSystem;
        public readonly BlockingCollection<Work> Queue = new(new ConcurrentStack<Work>());
        public readonly ConcurrentQueue<Part> Parts = new();
        public long Pending, OnlineBytes, OnlineFiles, NotRead;
        public StorageSnapshot Snapshot(bool finished) => new(Root, Parts.Select(part => part.Snapshot()).ToArray(),
            Interlocked.Read(ref OnlineBytes), Interlocked.Read(ref OnlineFiles), Interlocked.Read(ref NotRead), finished);

        public void Add(Work work)
        {
            Interlocked.Increment(ref Pending);
            Queue.Add(work);
        }

        public Part NewPart(StorageGroup group, string groupName, string name, string path)
        {
            var part = new Part(group, groupName, name, path);
            Parts.Enqueue(part);
            return part;
        }
    }

    public StorageSnapshot Scan(string root, bool isSystem, Action<StorageSnapshot>? progress, CancellationToken token)
    {
        var run = new Run(Path.GetFullPath(root), isSystem);
        run.Add(new Work(run.Root, Step.Root, null, 0));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Exception? failure = null;
        var threads = Enumerable.Range(0, workerCount).Select(index => new Thread(() =>
        {
            try
            {
                foreach (var work in run.Queue.GetConsumingEnumerable(stop.Token))
                {
                    Visit(run, work, stop.Token);
                    if (Interlocked.Decrement(ref run.Pending) == 0) run.Queue.CompleteAdding();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref failure, ex, null);
                stop.Cancel();
            }
        })
        { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Storage look " + index }).ToArray();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads)
            while (!thread.Join(500))
                if (!stop.IsCancellationRequested) progress?.Invoke(run.Snapshot(false));
        run.Queue.Dispose();
        token.ThrowIfCancellationRequested();
        if (failure is not null) throw new IOException("The drive could not be looked through.", failure);
        return run.Snapshot(true);
    }

    private static void Visit(Run run, Work work, CancellationToken token)
    {
        var part = work.Part;
        long bytes = 0, files = 0;
        foreach (var entry in List(run, work.Path))
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(work.Path, entry.Name);
            if ((entry.Attributes & Folder) != 0)
            {
                // Links and mounted drives lead elsewhere and would be counted twice. A OneDrive folder is fine,
                // unless its contents were never listed on this PC: opening that one would ask OneDrive for them.
                if (((entry.Attributes & Reparse) != 0 && !IsCloud(entry.Tag)) || (entry.Attributes & RecallOnOpen) != 0)
                {
                    if ((entry.Attributes & RecallOnOpen) != 0) Interlocked.Increment(ref run.NotRead);
                    continue;
                }
                run.Add(Next(run, work, entry.Name, path));
                continue;
            }
            if ((entry.Attributes & (Offline | RecallOnOpen | RecallOnDataAccess)) != 0)
            {
                Interlocked.Add(ref run.OnlineBytes, entry.Size);
                Interlocked.Increment(ref run.OnlineFiles);
                continue;
            }
            var size = (entry.Attributes & (Sparse | Compressed)) != 0 ? OnDisk(path, entry.Size) : entry.Size;
            if (work.Step == Step.Root)
            {
                var sleep = run.IsSystem && entry.Name.ToLowerInvariant() is "hiberfil.sys" or "pagefile.sys" or "swapfile.sys";
                var own = sleep
                    ? run.NewPart(StorageGroup.SleepAndMemory, "Sleep and memory files", entry.Name, path)
                    : part ??= run.NewPart(StorageGroup.LooseFiles, "Files not in a folder", "Files not in a folder", work.Path);
                Interlocked.Add(ref own.Bytes, size);
                Interlocked.Increment(ref own.Files);
                continue;
            }
            bytes += size;
            files++;
        }
        if (files == 0) return;
        part ??= run.NewPart(StorageGroup.AppData, "App data", work.Step == Step.Profile ? "Windows settings" : "Other files", work.Path);
        Interlocked.Add(ref part.Bytes, bytes);
        Interlocked.Add(ref part.Files, files);
    }

    private static Work Next(Run run, Work parent, string name, string path)
    {
        switch (parent.Step)
        {
            case Step.Root:
                if (name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase))
                    return new Work(path, Step.Measure, run.NewPart(StorageGroup.RecycleBin, "Recycle Bin", "Recycle Bin", path), 0);
                if (run.IsSystem)
                    switch (name.ToLowerInvariant())
                    {
                        case "users": return new Work(path, Step.Users, null, 0);
                        case "windows" or "windows.old" or "recovery" or "$winreagent" or "$windows.~bt" or "$windows.~ws" or "system volume information":
                            return Split(StorageGroup.Windows, "Windows", 1);
                        case "program files" or "program files (x86)" or "programdata":
                            return Split(StorageGroup.Programs, "Programs", 1);
                    }
                return Split(StorageGroup.Folder, name, 1);
            case Step.Users:
                return new Work(path, Step.Profile, null, 0);
            case Step.Profile:
                if (name.Equals("AppData", StringComparison.OrdinalIgnoreCase)) return Split(StorageGroup.AppData, "App data", 2);
                return name.StartsWith('.')
                    ? new Work(path, Step.Measure, run.NewPart(StorageGroup.AppData, "App data", name, path), 0)
                    : new Work(path, Step.Measure, run.NewPart(StorageGroup.Personal, "Your own files", name, path), 0);
            default:
                return parent.Split > 0
                    ? new Work(path, Step.Measure, run.NewPart(parent.Part!.Group, parent.Part.GroupName, name, path), parent.Split - 1)
                    : new Work(path, Step.Measure, parent.Part, 0);
        }

        Work Split(StorageGroup group, string groupName, int levels) =>
            new(path, Step.Measure, run.NewPart(group, groupName, "Files directly in " + name, path), levels);
    }

    /// <summary>OneDrive and other cloud folders. The provider's own number sits in the middle bits of the tag.</summary>
    private static bool IsCloud(uint tag) => (tag & 0xFFFF0FFF) == 0x9000001A;

    private static long OnDisk(string path, long listed)
    {
        var low = GetCompressedFileSizeW(Extended(path), out var high);
        if (low == uint.MaxValue && Marshal.GetLastPInvokeError() != 0) return listed;
        return Math.Min(listed, ((long)high << 32) | low);
    }

    private readonly record struct Entry(string Name, uint Attributes, uint Tag, long Size);

    private static IEnumerable<Entry> List(Run run, string folder)
    {
        using var find = FindFirstFileExW(Extended(Path.Combine(folder, "*")), 1, out var data, 0, 0, 2);
        if (find.IsInvalid)
        {
            Interlocked.Increment(ref run.NotRead);
            yield break;
        }
        do
        {
            if (data.Name is not ("." or ".."))
                yield return new Entry(data.Name, data.Attributes, data.Reserved0, ((long)data.SizeHigh << 32) | data.SizeLow);
        }
        while (FindNextFileW(find, out data));
        // A drive pulled out half way ends the listing early: count the folder as not read.
        if (Marshal.GetLastPInvokeError() != 18) Interlocked.Increment(ref run.NotRead);
    }

    private static string Extended(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    private sealed class FindHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => FindClose(handle);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)] // The three times are 4-byte aligned in Windows.
    private struct FindData
    {
        public uint Attributes;
        public long Created, Accessed, Written;
        public uint SizeHigh, SizeLow, Reserved0, Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern FindHandle FindFirstFileExW(string name, int level, out FindData data, int search, nint filter, int flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextFileW(FindHandle find, out FindData data);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(nint find);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetCompressedFileSizeW(string name, out uint high);
}
