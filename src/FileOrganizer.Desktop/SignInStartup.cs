using System.Runtime.Versioning;
using System.Text.Json;
using FileOrganizer.Application;
using Microsoft.Win32;

namespace FileOrganizer.Desktop;

/// <summary>The one per-user "start at sign-in" entry File Organizer owns. Never needs admin rights.</summary>
internal interface IStartupRegistration
{
    string? Current();
    void Set(string command);
    void Remove();
}

/// <summary>
/// The value "File Organizer (Limited Underground)" under HKCU\Software\Microsoft\Windows\CurrentVersion\Run,
/// so Windows starts the helper when this user signs in (D-329). Only that one value is read or written.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsStartupRegistration(string keyPath = WindowsStartupRegistration.RunKey) : IStartupRegistration
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "File Organizer (Limited Underground)";

    public string? Current()
    {
        using var key = Registry.CurrentUser.OpenSubKey(keyPath);
        return key?.GetValue(ValueName) as string;
    }

    public void Set(string command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
        key.SetValue(ValueName, command, RegistryValueKind.String);
    }

    public void Remove()
    {
        using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

/// <summary>The owner's choice, saved in the profile. Starting at sign-in is on unless turned off.</summary>
internal sealed class SignInPreference(AppDataPaths paths)
{
    private sealed record Saved(bool StartAtSignIn);

    private string File => Path.Combine(paths.RootDirectory, "sign-in.json");

    public bool Load()
    {
        try
        {
            if (!System.IO.File.Exists(File) || new FileInfo(File).Length > 4096) return true;
            return JsonSerializer.Deserialize<Saved>(System.IO.File.ReadAllText(File))?.StartAtSignIn ?? true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return true; }
    }

    public void Save(bool startAtSignIn)
    {
        Directory.CreateDirectory(paths.RootDirectory);
        var temp = File + ".tmp";
        System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(new Saved(startAtSignIn)));
        System.IO.File.Move(temp, File, overwrite: true);
    }
}

internal static class SignInStartup
{
    public const string ExeName = "FileOrganizer.Desktop.exe";

    /// <summary>True when some job starts by itself: on a schedule or when its drive is plugged in.</summary>
    public static bool HasAutomaticJobs(IEnumerable<BackupJob> jobs) =>
        jobs.Any(job => job.Drive is not null || job.Schedule is { Frequency: not BackupFrequency.Manual });

    /// <summary>The command Windows runs at sign-in, or null when this process is not the app's own exe.</summary>
    public static string? CommandFor(string? processPath) =>
        processPath is not null && Path.IsPathFullyQualified(processPath) &&
        Path.GetFileName(processPath).Equals(ExeName, StringComparison.OrdinalIgnoreCase)
            ? $"\"{processPath}\" {LaunchOptions.BackgroundSwitch}"
            : null;

    /// <summary>
    /// Keeps the sign-in entry in step: present and pointing at this exe while the owner wants it and a job
    /// starts by itself; removed otherwise. When this process is not the app's exe (for example under
    /// dotnet run), an existing entry is left alone. Returns whether an entry is in place afterwards.
    /// </summary>
    public static bool Sync(IStartupRegistration registration, bool wanted, IEnumerable<BackupJob> jobs, string? processPath)
    {
        var current = registration.Current();
        if (!wanted || !HasAutomaticJobs(jobs))
        {
            if (current is not null) registration.Remove();
            return false;
        }
        var command = CommandFor(processPath);
        if (command is null) return current is not null;
        if (!command.Equals(current, StringComparison.Ordinal)) registration.Set(command);
        return true;
    }
}
