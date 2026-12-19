using FileOrganizer.Application;
using FileOrganizer.Desktop;
using Microsoft.Win32;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>FO-014 part 1: start at sign-in (D-329), one copy per profile, keep running with the window closed (D-020).</summary>
public sealed class BackgroundHelperTests
{
    private const string Exe = @"C:\Apps\File Organizer\FileOrganizer.Desktop.exe";
    private static readonly BackupJob Manual = new("Manual", [new("Work", @"C:\Work")], @"D:\Backup");
    private static readonly BackupJob Daily = Manual with { Name = "Daily", Schedule = new(BackupFrequency.Daily, new TimeOnly(2, 0)) };
    private static readonly BackupJob Usb = Manual with { Name = "USB", Drive = new("1A2B3C4D", "Backup", "") };

    private sealed class FakeRegistration(string? value = null) : IStartupRegistration
    {
        public string? Value { get; private set; } = value;
        public int Writes { get; private set; }
        public string? Current() => Value;
        public void Set(string command) { Value = command; Writes++; }
        public void Remove() { Value = null; Writes++; }
    }

    [Fact]
    public void BackgroundSwitchParsesAloneOnly()
    {
        var options = LaunchOptions.Parse(["--background"]);
        Assert.True(options.Background);
        Assert.False(options.SmokeTest);
        Assert.Null(options.DataRoot);
        Assert.False(LaunchOptions.Parse([]).Background);
        Assert.Throws<ArgumentException>(() => LaunchOptions.Parse(["--background", "--stay-open"]));
    }

    [Fact]
    public void OnlyScheduledOrDriveJobsStartByThemselves()
    {
        Assert.False(SignInStartup.HasAutomaticJobs([]));
        Assert.False(SignInStartup.HasAutomaticJobs([Manual, Manual with { Schedule = new(BackupFrequency.Manual) }]));
        Assert.True(SignInStartup.HasAutomaticJobs([Manual, Daily]));
        Assert.True(SignInStartup.HasAutomaticJobs([Usb]));
    }

    [Fact]
    public void SignInCommandIsTheQuotedAppExeWithBackgroundSwitch()
    {
        Assert.Equal($"\"{Exe}\" --background", SignInStartup.CommandFor(Exe));
        Assert.Null(SignInStartup.CommandFor(@"C:\Program Files\dotnet\dotnet.exe"));
        Assert.Null(SignInStartup.CommandFor("FileOrganizer.Desktop.exe"));
        Assert.Null(SignInStartup.CommandFor(null));
    }

    [Fact]
    public void SyncRegistersWhenWantedAndAJobStartsByItself()
    {
        var registration = new FakeRegistration();
        Assert.True(SignInStartup.Sync(registration, wanted: true, [Manual, Daily], Exe));
        Assert.Equal($"\"{Exe}\" --background", registration.Value);
        // Already in step: nothing is written again.
        Assert.True(SignInStartup.Sync(registration, wanted: true, [Usb], Exe));
        Assert.Equal(1, registration.Writes);
    }

    [Fact]
    public void SyncPointsAnOldEntryAtThisExe()
    {
        var registration = new FakeRegistration("\"C:\\Old\\FileOrganizer.Desktop.exe\" --background");
        Assert.True(SignInStartup.Sync(registration, wanted: true, [Daily], Exe));
        Assert.Equal($"\"{Exe}\" --background", registration.Value);
    }

    [Fact]
    public void SyncRemovesTheEntryWhenTurnedOffOrNothingStartsByItself()
    {
        var off = new FakeRegistration($"\"{Exe}\" --background");
        Assert.False(SignInStartup.Sync(off, wanted: false, [Daily], Exe));
        Assert.Null(off.Value);
        var manualOnly = new FakeRegistration($"\"{Exe}\" --background");
        Assert.False(SignInStartup.Sync(manualOnly, wanted: true, [Manual], Exe));
        Assert.Null(manualOnly.Value);
        var none = new FakeRegistration();
        Assert.False(SignInStartup.Sync(none, wanted: false, [], Exe));
        Assert.Equal(0, none.Writes);
    }

    [Fact]
    public void SyncLeavesAnEntryAloneWhenNotRunFromTheAppExe()
    {
        var existing = new FakeRegistration($"\"{Exe}\" --background");
        Assert.True(SignInStartup.Sync(existing, wanted: true, [Daily], @"C:\Program Files\dotnet\dotnet.exe"));
        Assert.Equal(0, existing.Writes);
        var empty = new FakeRegistration();
        Assert.False(SignInStartup.Sync(empty, wanted: true, [Daily], null));
        Assert.Null(empty.Value);
    }

    [Fact]
    public void SignInPreferenceIsOnUntilTurnedOffAndSurvivesABadFile()
    {
        var paths = new AppDataPaths(Path.Combine(new TestWorkspace().Root, "profile"));
        var preference = new SignInPreference(paths);
        Assert.True(preference.Load());
        preference.Save(false);
        Assert.False(new SignInPreference(paths).Load());
        preference.Save(true);
        Assert.True(preference.Load());
        File.WriteAllText(Path.Combine(paths.RootDirectory, "sign-in.json"), "{not json");
        Assert.True(preference.Load());
    }

    [Fact]
    public void PipeNameDependsOnTheProfileButDoesNotRevealIt()
    {
        var a = SingleInstance.PipeName(@"C:\Users\Someone\AppData\Local\FileOrganizer");
        Assert.Equal(a, SingleInstance.PipeName(@"c:\users\someone\appdata\local\fileorganizer"));
        Assert.NotEqual(a, SingleInstance.PipeName(@"D:\Other"));
        Assert.DoesNotContain("Someone", a, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("LimitedUnderground.FileOrganizer.", a, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecondLaunchAsksTheRunningCopyToShowItsWindow()
    {
        if (!OperatingSystem.IsWindows()) return;
        var pipe = "LimitedUnderground.FileOrganizer.Test." + Guid.NewGuid().ToString("N");
        Assert.False(SingleInstance.TryShowRunning(pipe, TimeSpan.FromMilliseconds(200)));
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        await using (SingleInstance.Listen(pipe, () => { if (Interlocked.Increment(ref count) == 2) shown.TrySetResult(); }))
        {
            Assert.True(SingleInstance.TryShowRunning(pipe, TimeSpan.FromSeconds(5)));
            Assert.True(SingleInstance.TryShowRunning(pipe, TimeSpan.FromSeconds(5)));
            await shown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(2, count);
        Assert.False(SingleInstance.TryShowRunning(pipe, TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public void WindowsRegistrationWritesOnlyItsOwnValue()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A throwaway key, never the real Run key.
        var keyPath = @"Software\LimitedUnderground-FileOrganizer-Tests\" + Guid.NewGuid().ToString("N");
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(keyPath)) key.SetValue("Other", "keep");
            var registration = new WindowsStartupRegistration(keyPath);
            Assert.Null(registration.Current());
            registration.Set("\"C:\\A\\FileOrganizer.Desktop.exe\" --background");
            Assert.Equal("\"C:\\A\\FileOrganizer.Desktop.exe\" --background", registration.Current());
            registration.Remove();
            registration.Remove();
            Assert.Null(registration.Current());
            using var check = Registry.CurrentUser.OpenSubKey(keyPath);
            Assert.Equal("keep", check!.GetValue("Other"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\LimitedUnderground-FileOrganizer-Tests", throwOnMissingSubKey: false);
        }
    }
}
