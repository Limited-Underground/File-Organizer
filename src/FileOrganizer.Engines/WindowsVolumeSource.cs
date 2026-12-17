using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using FileOrganizer.Application;

namespace FileOrganizer.Engines;

/// <summary>
/// Lists the local drives that are ready, with their volume serial numbers. A BitLocker drive that is
/// still locked is not ready, so it appears only once it has been unlocked. Network drives are left out.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsVolumeSource : IVolumeSource
{
    public IReadOnlyList<MountedVolume> Current()
    {
        var volumes = new List<MountedVolume>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is DriveType.Network or DriveType.NoRootDirectory or DriveType.Unknown || !drive.IsReady) continue;
                var label = new StringBuilder(261);
                var system = new StringBuilder(261);
                if (!GetVolumeInformationW(drive.RootDirectory.FullName, label, label.Capacity, out var serial, out _, out _, system, system.Capacity))
                    continue;
                volumes.Add(new MountedVolume(drive.RootDirectory.FullName, serial.ToString("X8", CultureInfo.InvariantCulture), label.ToString()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return volumes;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string rootPathName, StringBuilder volumeNameBuffer, int volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags, StringBuilder fileSystemNameBuffer, int fileSystemNameSize);
}
