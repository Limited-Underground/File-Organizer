using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FileOrganizer.Application;
using Microsoft.Win32.SafeHandles;

namespace FileOrganizer.Engines;

/// <summary>Local drives with their size and free space, whether each is an SSD, and the health Windows reports. No admin rights needed.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPcDriveSource : IPcDriveSource
{
    public IReadOnlyList<PcDrive> Current()
    {
        var system = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        Dictionary<uint, (DriveKind Kind, DriveHealth Health)>? disks = null;
        var drives = new List<PcDrive>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) continue;
                var root = drive.RootDirectory.FullName;
                var (kind, number) = Ask(root);
                var health = DriveHealth.Unknown;
                if (number is { } disk && (disks ??= DisksInTime()).TryGetValue(disk, out var known))
                {
                    health = known.Health;
                    if (known.Kind != DriveKind.Unknown) kind = known.Kind;
                }
                drives.Add(new PcDrive(root, drive.VolumeLabel, drive.TotalSize, drive.TotalFreeSpace, kind, health,
                    root.Equals(system, StringComparison.OrdinalIgnoreCase)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return drives.OrderByDescending(drive => drive.IsSystem).ThenBy(drive => drive.Root, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Asks the drive itself, with a handle that can neither read nor write.</summary>
    private static (DriveKind Kind, uint? Disk) Ask(string root)
    {
        using var handle = CreateFileW(@"\\.\" + root.TrimEnd('\\'), 0, 3, 0, 3, 0, 0);
        if (handle.IsInvalid) return (DriveKind.Unknown, null);
        uint? number = null;
        var device = new byte[12];
        if (DeviceIoControl(handle, 0x2D1080, null, 0, device, device.Length, out _, 0)) number = BitConverter.ToUInt32(device, 4);
        var query = new byte[12];
        query[0] = 7; // StorageDeviceSeekPenaltyProperty: only a spinning disk has to move its head.
        var answer = new byte[12];
        var kind = DeviceIoControl(handle, 0x2D1400, query, query.Length, answer, answer.Length, out var got, 0) && got >= 9
            ? answer[8] == 0 ? DriveKind.Ssd : DriveKind.Spinning
            : DriveKind.Unknown;
        return (kind, number);
    }

    /// <summary>The storage service can stall. The drives are shown without their health then.</summary>
    private static Dictionary<uint, (DriveKind, DriveHealth)> DisksInTime()
    {
        var asked = Task.Run(Disks);
        return asked.Wait(TimeSpan.FromSeconds(5)) ? asked.Result : [];
    }

    /// <summary>What Windows' own storage service says about each physical disk. Empty when it does not answer.</summary>
    private static Dictionary<uint, (DriveKind, DriveHealth)> Disks()
    {
        var disks = new Dictionary<uint, (DriveKind, DriveHealth)>();
        try
        {
            if (Type.GetTypeFromProgID("WbemScripting.SWbemLocator") is not { } type || Activator.CreateInstance(type) is not { } locator) return disks;
            var service = Call(locator, "ConnectServer", ".", @"root\Microsoft\Windows\Storage")!;
            var found = (System.Collections.IEnumerable)Call(service, "ExecQuery", "SELECT DeviceId, HealthStatus, MediaType FROM MSFT_PhysicalDisk")!;
            foreach (var disk in found)
            {
                var properties = Get(disk, "Properties_")!;
                if (!uint.TryParse(Convert.ToString(Value(properties, "DeviceId"), CultureInfo.InvariantCulture), out var id)) continue;
                disks[id] = (
                    Number(Value(properties, "MediaType")) switch { 3 => DriveKind.Spinning, 4 => DriveKind.Ssd, _ => DriveKind.Unknown },
                    Number(Value(properties, "HealthStatus")) switch { 0 => DriveHealth.Healthy, 1 => DriveHealth.Warning, 2 => DriveHealth.Failing, _ => DriveHealth.Unknown });
            }
        }
        catch (Exception ex) when (ex is COMException or TargetInvocationException or InvalidCastException or MissingMemberException or UnauthorizedAccessException or NullReferenceException) { }
        return disks;

        static object? Value(object properties, string name) => Get(Call(properties, "Item", name)!, "Value");
        static int Number(object? value) => value is null ? -1 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        static object? Call(object target, string name, params object[] args) =>
            target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args, CultureInfo.InvariantCulture);
        static object? Get(object target, string name) =>
            target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null, CultureInfo.InvariantCulture);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);
}

/// <summary>Downloads, Desktop, Documents and Pictures, including a second one when OneDrive took the first over.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsUserFolderSource : IUserFolderSource
{
    public IReadOnlyList<UserFolder> Current()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var oneDrive = Environment.GetEnvironmentVariable("OneDrive");
        return Read(profile, oneDrive,
        [
            (UserFolderKind.Downloads, Downloads() ?? Path.Combine(profile, "Downloads")),
            (UserFolderKind.Desktop, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            (UserFolderKind.Documents, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            (UserFolderKind.Pictures, Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
        ]);
    }

    private const int RecallOnOpen = 0x40000;
    private static readonly EnumerationOptions Everything = new() { IgnoreInaccessible = true, AttributesToSkip = 0 };

    internal static IReadOnlyList<UserFolder> Read(string profile, string? oneDrive, IEnumerable<(UserFolderKind Kind, string Path)> current)
    {
        var folders = new List<UserFolder>();
        foreach (var (kind, path) in current)
        {
            var places = new List<string> { path, Path.Combine(profile, kind.ToString()) };
            if (!string.IsNullOrEmpty(oneDrive)) places.Add(Path.Combine(oneDrive, kind.ToString()));
            foreach (var place in places.Where(place => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(place)) is { Length: > 0 }).Select(Path.TrimEndingDirectorySeparator).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    // Found through its parent, because only a listing says that OneDrive has not fetched the
                    // folder's own listing yet. Looking inside such a folder would make OneDrive go online.
                    var folder = new DirectoryInfo(Path.GetDirectoryName(place)!).EnumerateDirectories(Path.GetFileName(place), Everything).FirstOrDefault();
                    if (folder is null || ((int)folder.Attributes & RecallOnOpen) != 0 || folder.LinkTarget is not null) continue;
                    var loose = new Dictionary<LooseFileType, int>();
                    foreach (var file in folder.EnumerateFiles("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System }))
                        if (LooseFiles.TypeOf(file.Name) is { } type) loose[type] = loose.GetValueOrDefault(type) + 1;
                    folders.Add(new UserFolder(kind, place, !string.IsNullOrEmpty(oneDrive) &&
                        place.StartsWith(Path.TrimEndingDirectorySeparator(oneDrive) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), loose));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return folders;
    }

    private static string? Downloads()
    {
        if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, 0, out var path) != 0) { Marshal.FreeCoTaskMem(path); return null; }
        try { return Marshal.PtrToStringUni(path); }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
}
