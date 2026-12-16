using Xunit;

namespace FileOrganizer.Tests;

/// <summary>A deliberately failing check for a pipeline test. This file must never be merged.</summary>
public sealed class PilotFailingCheckTests
{
    [Fact]
    public void FailsOnPurpose() => Assert.Fail("Pilot test: fails on purpose");
}
