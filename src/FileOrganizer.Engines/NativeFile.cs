using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FileOrganizer.Engines;

/// <summary>Windows file identity, change stamps and write-through renames.</summary>
[SupportedOSPlatform("windows")]
internal static class NativeFile
{
    private const int FileBasicInfo = 0;
    private const int FileIdInfo = 18;
    private const int FileRenameInfo = 3;
    private const uint GenericRead = 0x80000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint ListDirectory = 0x1;
    private const uint ReadAttributes = 0x80;
    private const uint WriteAttributes = 0x100;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const uint WriteThrough = 0x80000000;
    private const uint MoveFileWriteThrough = 0x8;
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;
    private const int ErrorNotSameDevice = 17;

    /// <summary>Volume serial plus 128-bit file ID, read from the open handle.</summary>
    public static string Identity(SafeFileHandle handle)
    {
        var bytes = new byte[24];
        if (!GetFileInformationByHandleEx(handle, FileIdInfo, bytes, (uint)bytes.Length))
            throw new IOException($"File identity is unavailable ({Marshal.GetLastWin32Error()}).");
        return BitConverter.ToUInt64(bytes, 0).ToString("X16", CultureInfo.InvariantCulture)
            + ":" + Convert.ToHexString(bytes.AsSpan(8, 16));
    }

    /// <summary>NTFS change time: moves with any content or metadata change, including renames.</summary>
    public static long ChangeTime(SafeFileHandle handle)
    {
        var bytes = new byte[40];
        if (!GetFileInformationByHandleEx(handle, FileBasicInfo, bytes, (uint)bytes.Length))
            throw new IOException($"File times are unavailable ({Marshal.GetLastWin32Error()}).");
        return BitConverter.ToInt64(bytes, 24);
    }

    public static SafeFileHandle PinDirectory(string path) => OpenPinned(path, ListDirectory, BackupSemantics);
    public static SafeFileHandle OpenForComparison(string path) => OpenPinned(path, GenericRead);
    public static SafeFileHandle OpenForTimestamp(string path) => OpenPinned(path, ReadAttributes | WriteAttributes);
    public static SafeFileHandle OpenForRetention(string path) => OpenPinned(path, GenericRead | DeleteAccess, WriteThrough);

    private static SafeFileHandle OpenPinned(string path, uint access, uint flags = 0)
    {
        // Open the entry itself. Deny replacement, but allow new children in a pinned directory.
        var directory = (flags & BackupSemantics) != 0;
        var handle = CreateFileW(path, access, directory ? FileShare.ReadWrite : FileShare.Read,
            IntPtr.Zero, OpenExisting, OpenReparsePoint | flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error is 2 or 3) throw new FileNotFoundException("The transfer entry is missing.");
            if (error == 5) throw new UnauthorizedAccessException("Access to the transfer entry was denied.");
            throw new IOException($"Cannot pin transfer entry ({error}).", error);
        }
        try
        {
            var kind = File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint);
            if (kind != (directory ? FileAttributes.Directory : 0))
                throw new IOException("A transfer entry changed type or became a link.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public static void MoveNoReplace(SafeFileHandle source, string to)
    {
        // FILE_RENAME_INFO begins with zero flags (no replace) and a null root for the full path.
        // The HANDLE field is pointer-aligned on both 32- and 64-bit Windows.
        var lengthOffset = 2 * IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(uint);
        var name = MemoryMarshal.AsBytes(to.AsSpan());
        var info = new byte[nameOffset + name.Length + sizeof(char)];
        BitConverter.TryWriteBytes(info.AsSpan(lengthOffset), name.Length);
        name.CopyTo(info.AsSpan(nameOffset));
        if (!SetFileInformationByHandle(source, FileRenameInfo, info, (uint)info.Length))
            ThrowRenameError(Marshal.GetLastWin32Error());
    }

    /// <summary>Renames without replacing and returns only after the change is flushed.</summary>
    public static void MoveNoReplace(string from, string to)
    {
        if (!MoveFileExW(from, to, MoveFileWriteThrough))
            ThrowRenameError(Marshal.GetLastWin32Error());
    }

    private static void ThrowRenameError(int error)
    {
        if (error is ErrorFileExists or ErrorAlreadyExists)
            throw new FileAlreadyExistsException();
        if (error == ErrorNotSameDevice)
            throw new IOException("A guarded rename must stay on one volume.");
        throw new IOException($"Rename failed ({error}).", error);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        [Out] byte[] information, uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        byte[] information, uint bufferSize);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existingFileName, string newFileName, uint flags);
}

internal sealed class FileAlreadyExistsException() : IOException("The target name is already in use.");
