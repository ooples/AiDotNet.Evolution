using System.Diagnostics;
using AiDotNet.Evolution.Programs;
using Xunit;

namespace AiDotNet.Evolution.CSharp.Tests.Execution;

/// <summary>
/// Reading a job's violations after exit waits for its no-active-process notification. A job no process joined never
/// posts one, so the read must not wait out its bound for it.
/// </summary>
public sealed class WindowsJobObjectTests
{
    // The failure these guard against is running out the whole bound; half of it separates that from slow teardown under load.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public void A_job_no_process_joined_is_read_without_waiting_out_the_bound()
    {
        if (!OperatingSystem.IsWindows()) return;
        using WindowsJobObject? job = WindowsJobObject.TryCreate(128L * 1024 * 1024, TimeSpan.FromSeconds(10));
        Assert.NotNull(job);

        var clock = Stopwatch.StartNew();
        Assert.Null(job!.ReadViolationAfterExit(Bound));
        Assert.True(clock.Elapsed < Bound / 2, $"the read waited {clock.Elapsed.TotalSeconds:F1} s for a notification that never comes");
    }

    [Fact]
    public void A_job_whose_process_exited_is_read_once_it_reports_no_active_process()
    {
        if (!OperatingSystem.IsWindows()) return;
        using WindowsJobObject? job = WindowsJobObject.TryCreate(128L * 1024 * 1024, TimeSpan.FromSeconds(10));
        Assert.NotNull(job);
        // The child blocks reading its standard input, so it cannot exit before it has joined the job; a timed child
        // could exit first on a stalled test thread, and an exited process cannot be assigned.
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c set /p line=")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        })!;
        Assert.True(job!.TryAssign(process.Handle));
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(30_000));

        var clock = Stopwatch.StartNew();
        Assert.Null(job.ReadViolationAfterExit(Bound));
        Assert.True(clock.Elapsed < Bound / 2, $"the read took {clock.Elapsed.TotalSeconds:F1} s after the process exited");
    }
}
