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

    /// <summary>Renames without replacing and returns only after the change is flushed.</summary>
    public static void MoveNoReplace(string from, string to)
    {
        if (MoveFileExW(from, to, MoveFileWriteThrough)) return;
        var error = Marshal.GetLastWin32Error();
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

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existingFileName, string newFileName, uint flags);
}

internal sealed class FileAlreadyExistsException() : IOException("The target name is already in use.");
