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
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public void A_job_no_process_joined_is_read_without_waiting_out_the_bound()
    {
        if (!OperatingSystem.IsWindows()) return;
        using WindowsJobObject? job = WindowsJobObject.TryCreate(128L * 1024 * 1024, TimeSpan.FromSeconds(10));
        Assert.NotNull(job);

        var clock = Stopwatch.StartNew();
        Assert.Null(job!.ReadViolationAfterExit(Bound));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"the read waited {clock.Elapsed.TotalSeconds:F1} s for a notification that never comes");
    }

    [Fact]
    public void A_job_whose_process_exited_is_read_once_it_reports_no_active_process()
    {
        if (!OperatingSystem.IsWindows()) return;
        using WindowsJobObject? job = WindowsJobObject.TryCreate(128L * 1024 * 1024, TimeSpan.FromSeconds(10));
        Assert.NotNull(job);
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 2 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        Assert.True(job!.TryAssign(process.Handle));
        Assert.True(process.WaitForExit(30_000));

        var clock = Stopwatch.StartNew();
        Assert.Null(job.ReadViolationAfterExit(Bound));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"the read took {clock.Elapsed.TotalSeconds:F1} s after the process exited");
    }
}
