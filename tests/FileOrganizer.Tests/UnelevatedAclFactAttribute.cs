using System.Security.Principal;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>
/// Conservative discovery-time skip for tests that deny the current user access to a fixture directory.
/// An elevated (administrator) process, such as a hosted CI runner, can still list a directory whose ACL
/// denies the user, so the denial these tests rely on does not happen there. No privilege or setting is changed.
/// </summary>
public sealed class UnelevatedAclFactAttribute : FactAttribute
{
    public UnelevatedAclFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows ACL denial test requires Windows; denied-directory coverage not exercised.";
            return;
        }

        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            Skip = "Running elevated: an administrator can still list a directory whose ACL denies the user; denied-directory coverage not exercised (it runs in ordinary unelevated test runs).";
    }
}
