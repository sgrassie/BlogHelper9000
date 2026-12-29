using BlogHelper9000.Core.Services;

namespace BlogHelper9000.Tests.Services;

public class SystemProcessRunnerTests
{
    /// <summary>
    /// Runs `git --version` against the real git binary (guaranteed present on dev/CI) to prove
    /// SystemProcessRunner's Process plumbing (start, redirect, exit code) works end to end.
    /// Everything else in GitDeployStateServiceTests uses the recording fake — this must
    /// never touch the working directory's own git repo.
    /// </summary>
    [Fact]
    public void Run_Should_Execute_Real_Process_And_Capture_Output()
    {
        var sut = new SystemProcessRunner();

        var result = sut.Run("git", ["--version"], workingDirectory: Path.GetTempPath());

        result.ExitCode.Should().Be(0);
        result.TimedOut.Should().BeFalse();
        result.StandardOutput.Should().NotBeNullOrWhiteSpace();
        result.StandardOutput.Should().Contain("git version");
    }

    [Fact]
    public void Run_Should_Preserve_Utf8_And_Line_Breaks_In_Nul_Terminated_Output()
    {
        var sut = new SystemProcessRunner();

        var result = sut.Run(
            "sh",
            ["-c", "printf '?? _drafts/caf\\303\\251\\rfirst\\nsecond.md\\000'"],
            workingDirectory: Path.GetTempPath());

        result.ExitCode.Should().Be(0);
        result.StandardOutput.Should().Be("?? _drafts/café\rfirst\nsecond.md\0");
    }

    /// <summary>
    /// Exercise the timeout while the child is still writing. The runner must finish
    /// reading redirected output and return a timeout result even if the kill and reads race.
    /// </summary>
    [Fact]
    public void Run_Should_Report_TimedOut_Cleanly_When_Process_Is_Still_Producing_Output_At_Kill_Time()
    {
        var sut = new SystemProcessRunner();

        var result = sut.Run(
            "sh",
            ["-c", "for i in $(seq 1 200); do echo line-$i; sleep 0.02; done"],
            workingDirectory: Path.GetTempPath(),
            timeoutMs: 100);

        result.TimedOut.Should().BeTrue();
        result.ExitCode.Should().Be(-1);
    }
}
