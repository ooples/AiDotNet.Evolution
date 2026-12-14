// Migrated from ooples/AiDotNet 9cd7d5d6c366a483874024650d02901f69a1829c:src/ProgramSynthesis/Execution/ProcessProgramExecutionEngine.cs
// Original license retained in src/AiDotNet.Evolution.Programs/AIDOTNET-LICENSE.txt.
using System.Globalization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using AiDotNet.Evolution.Programs;

namespace AiDotNet.Evolution.Programs;

/// <summary>Runs a candidate program in a child process with output, concurrency and wall-clock controls.</summary>
/// <remarks>
/// <para>
/// This is the execution boundary the core library ships: it needs no container runtime, no network, and no extra
/// package, only an interpreter or compiler already present on the machine and named by
/// <see cref="ProgramSandboxOptions.Interpreters"/>. Each execution writes exactly one source file into a fresh
/// workspace directory, launches the configured command with <c>UseShellExecute</c> off and all three standard
/// streams redirected, and deletes the workspace afterwards — including after a timeout, a kill, or a crash.
/// </para>
/// <para>
/// The child inherits a pinned <c>PATH</c> and a scrubbed environment rather than the host's environment variables.
/// Use trusted absolute executable paths; these controls do not prevent executable replacement or access to
/// credentials stored in files or services. Standard output and standard error are
/// drained concurrently into fixed-size buffers, so a program that prints without stopping is truncated and
/// reported as truncated instead of exhausting host memory, and it never blocks on a full pipe. A wall-clock limit
/// cancels the run and kills the whole process tree — <c>Kill(entireProcessTree)</c> where the framework offers it,
/// with a <c>taskkill /T /F</c> fallback on Windows. Process-tree termination is best effort and is not containment
/// of arbitrary detached or reparented descendants. Memory and CPU-time limits are enforced through a Windows job
/// object, or on Linux by measuring the tree through <c>/proc</c> with <c>ulimit</c> backstops; a tree past either
/// limit is terminated and reported as <see cref="ProgramExecuteErrorCode.MemoryLimitExceeded"/> or
/// <see cref="ProgramExecuteErrorCode.CpuTimeLimitExceeded"/>. Creation, assignment or shell-limit failure does not
/// fail the run closed.
/// <see cref="CanEnforceMemoryLimit"/> reports platform capability, not per-execution enforcement. A
/// semaphore bounds how many executions run at once, and the wall-clock limit starts only after that semaphore is
/// acquired, so a queued candidate is never charged for time it spent waiting.
/// </para>
/// <para><b>Security boundary:</b> This runner does not restrict filesystem access, networking, operating-system
/// identity or system calls. It must itself run inside an independently provisioned least-privilege OS/container
/// boundary for hostile candidates. Do not expose secrets, sealed test answers or unrelated runs to that boundary.
/// A working directory, scrubbed environment and separate process do not provide those protections.</para>
/// <para>
/// Ordinary failure is never an exception. A program that will not compile, exits non-zero, times out, prints too
/// much, or names a language with no configured interpreter comes back as a <see cref="ProgramExecuteResponse"/>
/// carrying the matching <see cref="ProgramExecuteErrorCode"/>, because in an evolution run these outcomes are the
/// common case and must simply score badly. A request that sets
/// <see cref="ProgramExecuteRequest.CompileOnly"/> for a language with no separate compile command is refused
/// outright rather than executed, since running code that the caller asked only to type-check is precisely the
/// mistake this class exists to prevent.
/// </para>
/// <para><b>For Beginners:</b> When a language model writes a program, the only way to find out whether it works is
/// to run it — and that is exactly the dangerous part, because nobody reviewed the code. This class runs it the
/// in a separate process, in a throwaway folder, with a stopwatch, attempted memory limits, and a limit on how
/// much it may print, and with your environment variables hidden from it. If the program hangs, it and everything
/// it started are targeted for termination. If it misbehaves, you get a result object describing what went wrong.
/// Untrusted code additionally needs filesystem/network isolation configured outside this runner.</para>
/// </remarks>
public sealed class ProcessProgramExecutionEngine : IProgramExecutionEngine, IProgramExecutionTelemetrySource, IDisposable
{
    private const int DrainTimeoutMilliseconds = 2000;

    // The budget for the SAME drain once the tree has been killed. The pumps are then waiting on pipe handles held
    // by processes that no longer exist, or by a descendant the kill could not reach, and the output snapshots are
    // already complete and lock-protected - so all this wait can still collect is output from a process we just
    // terminated. Two seconds of it is dead time an evolutionary search pays on every timed-out candidate, and it
    // also put the sandbox's worst-case return at the limit plus two seconds, which is outside the limit plus one
    // second that the D6 hung-candidate contract asserts.
    private const int KilledDrainTimeoutMilliseconds = 250;
    private const int TaskKillTimeoutMilliseconds = 5000;

    private static readonly bool WindowsHost = DetectWindowsHost();
    private static readonly bool LinuxHost = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
    // The watch polls fast while a run is young and backs off only after that: each poll walks the tree through /proc,
    // and a long run with a wide tree should not pay that fifty times a second. The fast phase is what catches a burst:
    // a candidate that allocates quickly crosses the memory limit and then dies at the shell's address-space backstop
    // within a few hundred milliseconds, and a watch already backing off there misses the crossing entirely.
    private static readonly TimeSpan ResourcePollInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan FastResourcePollingPeriod = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaximumResourcePollInterval = TimeSpan.FromMilliseconds(200);
    // 128 + SIGXCPU: the kernel's CPU-time backstop ended the process.
    private const int ExitCodeCpuLimitSignal = 152;

    // 128 + SIGKILL(9): the shell's report of a process the out-of-memory killer took.
    private const int ExitCodeOutOfMemoryKill = 137;

    // How each supported runtime reports a mapping the address-space backstop denied. Ordinal, and
    // read only from standard error on a non-zero exit.
    private static readonly string[] AllocationFailureSignatures =
    {
        "MemoryError",            // Python
        "OutOfMemoryException",   // .NET
        "std::bad_alloc",         // C++
        "bad_alloc",              // C++ without the namespace
        "Cannot allocate memory", // libc, surfaced by Rust and Go runtimes
        "memory allocation of",   // Rust's abort message
        "out of memory",          // Node and several runtimes, lowercase
    };
    private const int ExitCodeQuotaExceeded = unchecked((int)0xC0000044); // STATUS_QUOTA_EXCEEDED
    // How long to wait after exit for a job to report it has no process left, which flushes its limit notifications.
    // A cap, not an expected wait: the job is terminated before it is read, so its final notification follows teardown.
    private static readonly TimeSpan JobNotificationGrace = TimeSpan.FromSeconds(10);
    private const string PosixShellPath = "/bin/sh";

    private readonly ProgramSandboxOptions _options;
    private readonly ProgramSandboxLimitOptions _limits;
    private readonly SemaphoreSlim _concurrency;
    private int _queuedExecutions, _activeExecutions;

    /// <inheritdoc/>
    public int QueuedExecutionCount => Volatile.Read(ref _queuedExecutions);
    /// <inheritdoc/>
    public int ActiveExecutionCount => Volatile.Read(ref _activeExecutions);
    private readonly string _pinnedPath;
    private readonly string _workspaceRoot;
    // Linux only: the per-execution child subreaper that keeps double-forked descendants in the measured tree.
    private readonly Lazy<SandboxGuardian?> _guardian;
    private bool _disposed;
    private readonly object _lifecycle = new();
    private int _leases;

    /// <inheritdoc/>
    public string Id => "process-program-execution";
    /// <inheritdoc/>
    public string VersionHash { get; }

    /// <summary>Initializes an engine bound to a validated copy of the supplied sandbox options.</summary>
    /// <param name="options">The sandbox mode, resource limits, and per-language commands to use.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    /// The options are invalid, or <see cref="ProgramSandboxOptions.Mode"/> is not
    /// <see cref="ProgramSandboxMode.OutOfProcessWorker"/>. This engine implements only the out-of-process boundary;
    /// selecting another mode and then using this engine anyway would quietly contradict the configuration. Also
    /// thrown when <see cref="ProgramSandboxOptions.AllowUnsandboxedExecution"/> is not set, because this boundary
    /// leaves the candidate the host's filesystem, network and system calls.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">A configured limit is impossible.</exception>
    public ProcessProgramExecutionEngine(ProgramSandboxOptions options)
    {
        ProgramGuard.NotNull(options);
        options.Validate();
        if (options.Mode != ProgramSandboxMode.OutOfProcessWorker)
        {
            throw new ArgumentException(
                $"ProcessProgramExecutionEngine implements {ProgramSandboxMode.OutOfProcessWorker} only, but the options select {options.Mode}.",
                nameof(options));
        }

        // A separate process bounds time and output, not what the candidate can touch on this machine, so Validate
        // above has already refused this mode unless AllowUnsandboxedExecution accepts that.
        _options = options.Clone();
        _limits = _options.Limits;
        _concurrency = new SemaphoreSlim(_limits.MaxConcurrentExecutions, _limits.MaxConcurrentExecutions);
        _pinnedPath = BuildPinnedPath();
        string? configuredWorkingDirectory = _options.WorkingDirectory;
        if (configuredWorkingDirectory is null)
        {
            _workspaceRoot = Path.Combine(Path.GetTempPath(), "aidotnet-program-sandbox");
        }
        else
        {
            _workspaceRoot = Path.GetFullPath(configuredWorkingDirectory);
        }

        _guardian = new Lazy<SandboxGuardian?>(
            () => LinuxHost && File.Exists(PosixShellPath) ? SandboxGuardian.TryPrepare(_workspaceRoot, PosixShellPath) : null,
            LazyThreadSafetyMode.ExecutionAndPublication);
        VersionHash = EvolutionHash.Combine(new[]
        {
            "process-program-execution-v1-owned-request-complete-output",
            _workspaceRoot, _pinnedPath, _options.RuntimeVersion,
            // No provisioned runtime identity means no cross-instance cache/replay reuse.
            _options.RuntimeVersion == "local-runtime-unversioned" ? Guid.NewGuid().ToString("N") : "versioned",
            System.Text.Json.JsonSerializer.Serialize(_limits),
            System.Text.Json.JsonSerializer.Serialize(_options.Interpreters.OrderBy(pair => pair.Key)
                .Select(pair => new { pair.Key, pair.Value.Executable, pair.Value.RunArgumentTemplate, pair.Value.CompileArgumentTemplate })),
            // A declared module search path changes what a candidate can import, so it changes what a result means.
            System.Text.Json.JsonSerializer.Serialize(_options.DeclaredEnvironment
                .OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new { pair.Key, pair.Value }))
        });
    }

    /// <summary>Gets whether this platform has a memory-limit mechanism that the runner can attempt to use.</summary>
    /// <remarks>
    /// <c>true</c> on Windows, where a job object applies the cap, and on any system carrying a POSIX shell at
    /// <c>/bin/sh</c>, where <c>ulimit -v</c> does. When this is <c>false</c> the wall-clock limit and the output
    /// caps still apply, but memory is not bounded; the property exists so a caller can say so rather than assume a
    /// protection that is not there. A true value does not prove successful job creation, assignment or shell-limit
    /// application for any particular execution, and the response does not currently attest that enforcement.
    /// </remarks>
    public bool CanEnforceMemoryLimit => WindowsHost || File.Exists(PosixShellPath);

    /// <summary>Gets the sandbox options this engine was constructed with.</summary>
    /// <returns>An independent copy, so inspecting the configuration cannot change a running engine.</returns>
    public ProgramSandboxOptions GetOptions() => _options.Clone();

    /// <inheritdoc/>
    public async Task<ProgramExecuteResponse> ExecuteAsync(
        ProgramExecuteRequest request,
        CancellationToken cancellationToken = default)
    {
        ProgramGuard.NotNull(request);
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _leases++;
        }

        try
        {
            // Own all mutable request data before queuing; later edits cannot bypass validation.
            var snapshot = new ProgramExecuteRequest
            {
                Language = request.Language,
                SourceCode = request.SourceCode,
                StdIn = request.StdIn,
                CompileOnly = request.CompileOnly,
                AllowedLanguages = request.AllowedLanguages?.ToList() ?? new(),
                PreferredLanguage = request.PreferredLanguage,
                AllowUndetectedLanguageFallback = request.AllowUndetectedLanguageFallback
            };
            return await ExecuteCoreAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycle)
            {
                _leases--;
                if (_disposed && _leases == 0) ReleaseResources();
            }
        }
    }

    private async Task<ProgramExecuteResponse> ExecuteCoreAsync(
        ProgramExecuteRequest request, CancellationToken cancellationToken)
    {

        string source = request.SourceCode ?? string.Empty;
        if (string.IsNullOrWhiteSpace(source))
        {
            return Rejected(request.Language, ProgramExecuteErrorCode.SourceCodeRequired, "SourceCode is required.");
        }

        if (source.Length > _limits.MaxSourceCodeChars)
        {
            return Rejected(request.Language, ProgramExecuteErrorCode.SourceCodeTooLarge,
                $"SourceCode exceeds the configured limit of {_limits.MaxSourceCodeChars} characters.");
        }

        if (request.StdIn is not null && request.StdIn.Length > _limits.MaxStdInChars)
        {
            return Rejected(request.Language, ProgramExecuteErrorCode.StdInTooLarge,
                $"StdIn exceeds the configured limit of {_limits.MaxStdInChars} characters.");
        }

        ProgramExecuteResponse? rejection = ResolveLanguage(request, source, out ProgramLanguage language);
        if (rejection is not null) return rejection;

        if (!_options.TryGetInterpreter(language, out ProgramInterpreterSpecification? specification) ||
            specification is null)
        {
            return Rejected(language, ProgramExecuteErrorCode.InvalidRequest,
                $"No interpreter is configured for {language}. Add one to ProgramSandboxOptions.Interpreters.");
        }

        string? template = request.CompileOnly
            ? specification.CompileArgumentTemplate
            : specification.RunArgumentTemplate;
        if (request.CompileOnly && string.IsNullOrWhiteSpace(template))
        {
            return Rejected(language, ProgramExecuteErrorCode.InvalidRequest,
                $"CompileOnly was requested but no compile-only command is configured for {language}. " +
                "The program was not executed.");
        }

        Interlocked.Increment(ref _queuedExecutions);
        try
        {
            await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Rejected(language, ProgramExecuteErrorCode.TimeoutOrCanceled, "Execution was canceled while queued.");
        }
        finally { Interlocked.Decrement(ref _queuedExecutions); }

        Interlocked.Increment(ref _activeExecutions);
        try
        {
            return await RunAsync(
                    language,
                    specification,
                    template ?? specification.RunArgumentTemplate,
                    source,
                    request.StdIn,
                    request.CompileOnly,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activeExecutions);
            _concurrency.Release();
        }
    }

    /// <inheritdoc/>
    public bool TryExecute(
        ProgramLanguage language,
        string sourceCode,
        string input,
        out string output,
        out string? errorMessage,
        CancellationToken cancellationToken = default)
    {
        output = string.Empty;
        errorMessage = null;

        var request = new ProgramExecuteRequest
        {
            Language = language,
            SourceCode = sourceCode ?? string.Empty,
            StdIn = input ?? string.Empty
        };

        ProgramExecuteResponse response;
        try
        {
            // Run the asynchronous path on the thread pool rather than blocking on it directly: a caller holding a
            // synchronization context (a UI or a legacy ASP.NET request) would otherwise deadlock when the awaited
            // continuation tried to resume on the very thread this call is blocking.
            response = Task.Run(() => ExecuteAsync(request, cancellationToken), cancellationToken)
                .GetAwaiter()
                .GetResult();
        }
        catch (OperationCanceledException)
        {
            errorMessage = "Execution was canceled.";
            return false;
        }
        catch (ObjectDisposedException exception)
        {
            errorMessage = exception.Message;
            return false;
        }

        if (response.Success && !response.StdOutTruncated)
        {
            output = response.StdOut;
            return true;
        }

        errorMessage = response.Error ?? "Captured output was incomplete or truncated.";
        return false;
    }

    /// <summary>Refuses new work; admitted calls retain their permits until they finish or cancel.</summary>
    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
            if (_leases == 0) ReleaseResources();
        }
    }

    // Called under _lifecycle once disposed and no admitted execution remains: an execution still running may be about to
    // launch through the guardian, so its directory goes with the last lease, not with Dispose.
    private void ReleaseResources()
    {
        _concurrency.Dispose();
        if (_guardian.IsValueCreated) _guardian.Value?.Delete();
    }

    private async Task<ProgramExecuteResponse> RunAsync(
        ProgramLanguage language,
        ProgramInterpreterSpecification specification,
        string template,
        string source,
        string? stdIn,
        bool compileOnly,
        CancellationToken cancellationToken)
    {
        string? workspace = null;
        try
        {
            workspace = CreateWorkspace();
            string sourcePath = Path.Combine(workspace, GetSourceFileName(language));
            await File.WriteAllTextAsync(sourcePath, source, cancellationToken).ConfigureAwait(false);

            var startInfo = new ProcessStartInfo
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workspace,
                StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            };

            ConfigureCommand(startInfo, specification, template, sourcePath, workspace);
            ScrubEnvironment(startInfo, workspace);

            return await LaunchAsync(startInfo, language, stdIn, compileOnly, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Rejected(language, ProgramExecuteErrorCode.TimeoutOrCanceled, "Execution was canceled.");
        }
        catch (IOException exception)
        {
            return Rejected(language, ProgramExecuteErrorCode.ExecutionFailed,
                "The sandbox workspace could not be prepared: " + exception.GetType().Name + ".");
        }
        catch (UnauthorizedAccessException exception)
        {
            return Rejected(language, ProgramExecuteErrorCode.ExecutionFailed,
                "The sandbox workspace could not be prepared: " + exception.GetType().Name + ".");
        }
        finally
        {
            if (workspace is not null) TryDeleteDirectory(workspace);
        }
    }

    private async Task<ProgramExecuteResponse> LaunchAsync(
        ProcessStartInfo startInfo,
        ProgramLanguage language,
        string? stdIn,
        bool compileOnly,
        CancellationToken cancellationToken)
    {
        // Measured on the configured clock, so a test can fire the limit at a chosen moment.
        using var deadline = new CancellationTokenSource(_limits.GetTimeLimit(), _options.TimeProvider);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        using WindowsJobObject? job = WindowsJobObject.TryCreate(_limits.GetMemoryLimitBytes(), _limits.GetCpuTimeLimit());
        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start())
            {
                return Rejected(language, ProgramExecuteErrorCode.ExecutionFailed,
                    $"The interpreter '{startInfo.FileName}' could not be started.");
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return Rejected(language, ProgramExecuteErrorCode.ExecutionFailed,
                $"The interpreter '{startInfo.FileName}' was not found or could not be started.");
        }
        catch (InvalidOperationException)
        {
            return Rejected(language, ProgramExecuteErrorCode.ExecutionFailed,
                $"The interpreter '{startInfo.FileName}' could not be started.");
        }
        catch (PlatformNotSupportedException)
        {
            return Rejected(language, ProgramExecuteErrorCode.ExecutionFailed,
                "Starting a sandboxed process is not supported on this platform.");
        }

        int processId = TryGetProcessId(process);
        TryAssignToJob(job, process);

        var stdOutReader = new BoundedOutputReader(_limits.MaxStdOutChars);
        var stdErrReader = new BoundedOutputReader(_limits.MaxStdErrChars);
        Task stdOutTask = stdOutReader.PumpAsync(process.StandardOutput, timeoutSource.Token);
        Task stdErrTask = stdErrReader.PumpAsync(process.StandardError, timeoutSource.Token);
        Task stdInTask = WriteStandardInputAsync(process, stdIn);

        Task<bool> exitTask = WaitForExitAsync(process, timeoutSource.Token);
        bool watched = job?.ReportsViolations == true || LinuxHost;
        ProgramExecuteErrorCode? violation = null;
        TimeSpan poll = ResourcePollInterval;
        var watchClock = Stopwatch.StartNew();
        while (watched && !exitTask.IsCompleted)
        {
            violation = ReadViolation(job, processId);
            if (violation is not null) break;
            await Task.WhenAny(exitTask, Task.Delay(poll)).ConfigureAwait(false);
            if (watchClock.Elapsed >= FastResourcePollingPeriod && poll < MaximumResourcePollInterval)
                poll = TimeSpan.FromTicks(Math.Min(poll.Ticks * 2, MaximumResourcePollInterval.Ticks));
        }

        if (violation is not null)
        {
            TryKillProcessTree(process, processId, job);
            await DrainAsync(stdOutTask, stdErrTask, stdInTask, KilledDrainTimeoutMilliseconds).ConfigureAwait(false);
            return ResourceExceeded(language, compileOnly, violation.Value, -1, stdOutReader, stdErrReader);
        }

        bool exited = await exitTask.ConfigureAwait(false);
        if (!exited)
        {
            TryKillProcessTree(process, processId, job);
            await DrainAsync(stdOutTask, stdErrTask, stdInTask, KilledDrainTimeoutMilliseconds).ConfigureAwait(false);

            (string Text, bool Truncated) timedOutStdOut = stdOutReader.Snapshot();
            (string Text, bool Truncated) timedOutStdErr = stdErrReader.Snapshot();
            bool canceledByCaller = cancellationToken.IsCancellationRequested;

            return new ProgramExecuteResponse
            {
                Success = false,
                Language = language,
                CompilationAttempted = compileOnly,
                CompilationSucceeded = compileOnly ? false : null,
                ExitCode = -1,
                StdOut = timedOutStdOut.Text,
                StdErr = timedOutStdErr.Text,
                StdOutTruncated = timedOutStdOut.Truncated,
                StdErrTruncated = timedOutStdErr.Truncated,
                Error = canceledByCaller
                    ? "Execution was canceled."
                    : $"Execution exceeded the {_limits.TimeLimitSeconds.ToString(CultureInfo.InvariantCulture)} second limit and the process tree was terminated.",
                ErrorCode = ProgramExecuteErrorCode.TimeoutOrCanceled
            };
        }

        await DrainAsync(stdOutTask, stdErrTask, stdInTask).ConfigureAwait(false);

        (string Text, bool Truncated) capturedOut = stdOutReader.Snapshot();
        (string Text, bool Truncated) capturedErr = stdErrReader.Snapshot();
        int exitCode = TryGetExitCode(process);

        // A limit can also end the process on its own: the job refuses a commit or the kernel's CPU backstop fires.
        ProgramExecuteErrorCode? afterExit = job?.ReadViolationAfterExit(JobNotificationGrace)
            ?? (LinuxHost && exitCode == ExitCodeCpuLimitSignal ? ProgramExecuteErrorCode.CpuTimeLimitExceeded : (ProgramExecuteErrorCode?)null)
            // The job ends a process past its CPU-time limit with STATUS_QUOTA_EXCEEDED. Its port notification can arrive
            // after the exit is observed (seen on GitHub's Windows runners), so the exit status settles it on its own.
            ?? (job is not null && exitCode == ExitCodeQuotaExceeded ? ProgramExecuteErrorCode.CpuTimeLimitExceeded : (ProgramExecuteErrorCode?)null)
            // And the address-space backstop can deny a mapping outright, which the resident-memory
            // sampler can never see.
            ?? MemoryBackstopViolation(exitCode, capturedErr.Text);
        if (afterExit is not null)
        {
            return ResourceExceeded(language, compileOnly, afterExit.Value, exitCode, stdOutReader, stdErrReader);
        }

        bool success = exitCode == 0;

        return new ProgramExecuteResponse
        {
            Success = success,
            Language = language,
            CompilationAttempted = compileOnly,
            CompilationSucceeded = compileOnly ? success : null,
            ExitCode = exitCode,
            StdOut = capturedOut.Text,
            StdErr = capturedErr.Text,
            StdOutTruncated = capturedOut.Truncated,
            StdErrTruncated = capturedErr.Truncated,
            Error = success
                ? null
                : compileOnly
                    ? $"Compilation failed with exit code {exitCode.ToString(CultureInfo.InvariantCulture)}."
                    : $"Execution failed with exit code {exitCode.ToString(CultureInfo.InvariantCulture)}.",
            ErrorCode = success
                ? null
                : compileOnly
                    ? ProgramExecuteErrorCode.CompilationFailed
                    : ProgramExecuteErrorCode.ExecutionFailed
        };
    }

    // Shared with ContainerExecutionEngine, so a generic request resolves to the same language whichever engine runs it.
    internal static ProgramExecuteResponse? ResolveLanguage(
        ProgramExecuteRequest request,
        string source,
        out ProgramLanguage language)
    {
        var allowed = new List<ProgramLanguage>();
        if (request.AllowedLanguages is not null)
        {
            foreach (ProgramLanguage candidate in request.AllowedLanguages)
            {
                if (candidate != ProgramLanguage.Generic &&
                    Enum.IsDefined(typeof(ProgramLanguage), candidate) &&
                    !allowed.Contains(candidate))
                {
                    allowed.Add(candidate);
                }
            }
        }

        language = request.Language;
        if (request.AllowedLanguages is { Count: > 0 } &&
            request.AllowedLanguages.Any(value => value == ProgramLanguage.Generic || !Enum.IsDefined(value)))
        {
            return Rejected(language, ProgramExecuteErrorCode.InvalidRequest,
                "AllowedLanguages must contain only concrete, defined languages.");
        }
        if (!Enum.IsDefined(typeof(ProgramLanguage), language))
        {
            language = ProgramLanguage.Generic;
            return Rejected(ProgramLanguage.Generic, ProgramExecuteErrorCode.InvalidRequest,
                "Language is not a defined ProgramLanguage value.");
        }

        if (language == ProgramLanguage.Generic)
        {
            if (ProgramLanguageDetector.TryDetect(source, out ProgramLanguage detected) &&
                (allowed.Count == 0 || allowed.Contains(detected)))
            {
                language = detected;
            }
            else if (request.PreferredLanguage.HasValue &&
                     request.PreferredLanguage.Value != ProgramLanguage.Generic &&
                     Enum.IsDefined(typeof(ProgramLanguage), request.PreferredLanguage.Value))
            {
                language = request.PreferredLanguage.Value;
            }
            else if (request.AllowUndetectedLanguageFallback && allowed.Count > 0)
            {
                language = allowed[0];
            }
        }

        if (language == ProgramLanguage.Generic)
        {
            return Rejected(ProgramLanguage.Generic, ProgramExecuteErrorCode.LanguageNotDetected,
                "The program language could not be detected; set Language or PreferredLanguage explicitly.");
        }

        if (language == ProgramLanguage.SQL)
        {
            return Rejected(ProgramLanguage.SQL, ProgramExecuteErrorCode.SqlNotSupported,
                "SQL is executed through a SQL sandbox, not through a program interpreter.");
        }

        if (allowed.Count > 0 && !allowed.Contains(language))
        {
            return Rejected(language, ProgramExecuteErrorCode.InvalidRequest,
                $"{language} is not present in AllowedLanguages.");
        }

        return null;
    }

    private void ConfigureCommand(
        ProcessStartInfo startInfo,
        ProgramInterpreterSpecification specification,
        string template,
        string sourcePath,
        string workspace)
    {
#if NET5_0_OR_GREATER
        if (!WindowsHost && File.Exists(PosixShellPath))
        {
            string script = BuildPosixScript(specification, template, sourcePath, workspace);
            if (_guardian.Value is { } guardian)
            {
                // The guardian sits outside the shell's ulimits (a .NET runtime under ulimit -v would not start) and
                // outside the measured usage; everything the script starts is below it, detached or not.
                startInfo.FileName = guardian.Host;
                startInfo.ArgumentList.Add("exec");
                startInfo.ArgumentList.Add(guardian.AssemblyPath);
                startInfo.ArgumentList.Add(PosixShellPath);
            }
            else
            {
                startInfo.FileName = PosixShellPath;
            }

            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(script);
            return;
        }
#endif

        startInfo.FileName = specification.Executable;
        startInfo.Arguments = ProgramInterpreterSpecification.Expand(
            template, sourcePath, workspace, quoteWithDoubleQuotes: true);
    }

#if NET5_0_OR_GREATER
    private string BuildPosixScript(
        ProgramInterpreterSpecification specification,
        string template,
        string sourcePath,
        string workspace)
    {
        var script = new StringBuilder(PosixLimitPrefix(_limits.GetMemoryLimitBytes(), GetCpuTimeLimitSeconds()));
        script.Append("exec ")
            .Append(ProgramInterpreterSpecification.QuoteForPosixShell(specification.Executable))
            .Append(' ')
            .Append(ProgramInterpreterSpecification.Expand(template, sourcePath, workspace, quoteWithDoubleQuotes: false));
        return script.ToString();
    }

    /// <summary>The shell's resource backstops, written ahead of the interpreter's <c>exec</c>.</summary>
    /// <remarks>
    /// <para>
    /// Backstops only: the engine measures the tree's resident memory and CPU time and terminates it at the limit. The
    /// address-space cap sits at twice the limit so an interpreter's reservations do not trip it first.
    /// </para>
    /// <para>
    /// The CPU limit is split. A plain <c>ulimit -t</c> sets the soft and hard limits together, and when they are equal
    /// the kernel skips SIGXCPU and sends SIGKILL, whose exit status (137) is the out-of-memory killer's; a CPU overrun
    /// the sampler missed was then reported as a memory violation. The soft limit raises SIGXCPU (152) instead, and
    /// the hard limit one second later still ends a candidate that ignores it. The soft limit is set first, because a
    /// hard limit below the current soft one is refused.
    /// </para>
    /// <para>
    /// A shell whose ulimit cannot set the requested resource must not abort the script, so every limit is written
    /// defensively: the wall-clock limit and the tree kill remain the backstop either way.
    /// </para>
    /// </remarks>
    internal static string PosixLimitPrefix(long memoryLimitBytes, int cpuSoftSeconds)
    {
        var script = new StringBuilder();
        long kilobytes = memoryLimitBytes / 1024L * 2L;
        if (kilobytes > 0)
        {
            script.Append("ulimit -v ").Append(kilobytes.ToString(CultureInfo.InvariantCulture))
                .Append(" 2>/dev/null || true; ");
        }

        int cpuHardSeconds = cpuSoftSeconds == int.MaxValue ? int.MaxValue : cpuSoftSeconds + 1;
        script.Append("ulimit -S -t ").Append(cpuSoftSeconds.ToString(CultureInfo.InvariantCulture))
            .Append(" 2>/dev/null || true; ");
        script.Append("ulimit -H -t ").Append(cpuHardSeconds.ToString(CultureInfo.InvariantCulture))
            .Append(" 2>/dev/null || true; ");
        return script.ToString();
    }

    private int GetCpuTimeLimitSeconds() =>
        (int)Math.Min(Math.Ceiling(_limits.GetCpuTimeLimit().TotalSeconds) + 1.0, int.MaxValue);
#endif

    private void ScrubEnvironment(ProcessStartInfo startInfo, string workspace)
    {
        // Start from nothing so no API key, token, or connection string held by the host is visible to code the
        // host did not write, then add back only what a child process genuinely needs to start.
        startInfo.Environment.Clear();
        startInfo.Environment["PATH"] = _pinnedPath;

        if (WindowsHost)
        {
            AddIfPresent(startInfo, "SystemRoot", Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            AddIfPresent(startInfo, "windir", Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            AddIfPresent(startInfo, "ComSpec",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"));
            startInfo.Environment["PATHEXT"] = ".COM;.EXE;.BAT;.CMD";
            startInfo.Environment["TEMP"] = workspace;
            startInfo.Environment["TMP"] = workspace;
        }
        else
        {
            startInfo.Environment["HOME"] = workspace;
            startInfo.Environment["TMPDIR"] = workspace;
            startInfo.Environment["LANG"] = "C.UTF-8";
        }

        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";

        // Last, and only the caller's own written-down values: ProgramSandboxOptions.Validate refuses any name set
        // above, so this adds to the environment the child sees without being able to replace the boundary itself.
        foreach (KeyValuePair<string, string> declared in _options.DeclaredEnvironment)
        {
            startInfo.Environment[declared.Key] = declared.Value;
        }
    }

    private static void AddIfPresent(ProcessStartInfo startInfo, string name, string? value)
    {
        if (value is null || value.Trim().Length == 0) return;
        startInfo.Environment[name] = value;
    }

    private string CreateWorkspace()
    {
        string directory = Path.Combine(_workspaceRoot, Guid.NewGuid().ToString("N"));
#if NET7_0_OR_GREATER
        // Written as an inline platform check rather than through the cached flag so the platform-compatibility
        // analyzer can see that the Unix-only overload is unreachable on Windows.
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return directory;
        }
#endif
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string GetSourceFileName(ProgramLanguage language) => language switch
    {
        // A Java compiler requires the file name to match the public class, and the C# scripting host prefers a
        // conventional entry-point file name, so those two are named rather than derived.
        ProgramLanguage.Java => "Main.java",
        ProgramLanguage.CSharp => "Program.cs",
        _ => "program" + ProgramLanguageDetector.GetFileExtension(language)
    };

    private static async Task WriteStandardInputAsync(Process process, string? stdIn)
    {
        try
        {
            if (!string.IsNullOrEmpty(stdIn))
            {
                await process.StandardInput.WriteAsync(stdIn).ConfigureAwait(false);
                await process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // The child exited before reading its input.
        }
        catch (ObjectDisposedException)
        {
            // The child was killed and the pipe was torn down.
        }
        catch (InvalidOperationException)
        {
            // The stream was closed concurrently with the write.
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // Closing a broken pipe is not an error worth reporting.
            }
            catch (ObjectDisposedException)
            {
                // Already torn down.
            }
        }
    }

    private static async Task DrainAsync(
        Task stdOutTask, Task stdErrTask, Task stdInTask, int timeoutMilliseconds = DrainTimeoutMilliseconds)
    {
        Task all = Task.WhenAll(stdOutTask, stdErrTask, stdInTask);
        Task completed = await Task.WhenAny(all, Task.Delay(timeoutMilliseconds)).ConfigureAwait(false);
        if (!ReferenceEquals(completed, all))
        {
            // A descendant kept an inherited pipe handle open past the kill. The snapshots are lock-protected, so
            // reading them now is safe; abandoning the pumps costs nothing because the workspace is deleted next.
            return;
        }

        try
        {
            await all.ConfigureAwait(false);
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            // Every pump already swallows its own stream faults; this guards the aggregate.
        }
    }

    private ProgramExecuteErrorCode? ReadViolation(WindowsJobObject? job, int processId)
    {
        if (job?.ReadViolation() is { } reported) return reported;
        // Under the guardian the root is the guardian itself; its own runtime is not the candidate's usage.
        bool guarded = _guardian.IsValueCreated && _guardian.Value is not null;
        if (!LinuxHost || LinuxProcessTree.Measure(processId, includeRoot: !guarded) is not { } usage) return null;
        if (usage.ResidentBytes > _limits.GetMemoryLimitBytes()) return ProgramExecuteErrorCode.MemoryLimitExceeded;
        return usage.CpuTime >= _limits.GetCpuTimeLimit() ? ProgramExecuteErrorCode.CpuTimeLimitExceeded : null;
    }

    /// <summary>
    /// Classifies a non-zero exit that the address-space backstop caused as the memory violation it
    /// is, rather than as a generic execution failure.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ReadViolation"/> compares the tree's resident memory against the limit, which can
    /// never see this case: the <c>ulimit -v</c> backstop sits at twice the limit and denies the
    /// mapping outright, so a candidate asking for far more than the limit dies with its resident
    /// memory still under it. The sampler is not racing - it is watching a number that never moves.
    /// </para>
    /// <para>
    /// A denied mapping leaves no signal of its own beyond the child's report, so this reads the
    /// child's standard error, and only on a non-zero exit with a memory limit configured. Standard
    /// output is deliberately not read: a candidate that prints the word on success, or to its own
    /// output on failure, must not be reported as having exhausted memory. A kill by signal 9 is
    /// included because the kernel's out-of-memory killer leaves exactly that and nothing else.
    /// </para>
    /// </remarks>
    private ProgramExecuteErrorCode? MemoryBackstopViolation(int exitCode, string standardError)
    {
        if (!LinuxHost || exitCode == 0 || _limits.GetMemoryLimitBytes() <= 0) return null;
        if (exitCode == ExitCodeOutOfMemoryKill) return ProgramExecuteErrorCode.MemoryLimitExceeded;
        if (string.IsNullOrEmpty(standardError)) return null;

        foreach (string signature in AllocationFailureSignatures)
        {
            if (standardError.Contains(signature, StringComparison.Ordinal))
                return ProgramExecuteErrorCode.MemoryLimitExceeded;
        }

        return null;
    }

    private ProgramExecuteResponse ResourceExceeded(
        ProgramLanguage language,
        bool compileOnly,
        ProgramExecuteErrorCode violation,
        int exitCode,
        BoundedOutputReader stdOutReader,
        BoundedOutputReader stdErrReader)
    {
        (string Text, bool Truncated) capturedOut = stdOutReader.Snapshot();
        (string Text, bool Truncated) capturedErr = stdErrReader.Snapshot();
        return new ProgramExecuteResponse
        {
            Success = false,
            Language = language,
            CompilationAttempted = compileOnly,
            CompilationSucceeded = compileOnly ? false : null,
            ExitCode = exitCode,
            StdOut = capturedOut.Text,
            StdErr = capturedErr.Text,
            StdOutTruncated = capturedOut.Truncated,
            StdErrTruncated = capturedErr.Truncated,
            Error = violation == ProgramExecuteErrorCode.MemoryLimitExceeded
                ? $"Execution exceeded the {_limits.MemoryLimitMb.ToString(CultureInfo.InvariantCulture)} MB memory limit and the process tree was terminated."
                : $"Execution exceeded the {_limits.GetCpuTimeLimit().TotalSeconds.ToString(CultureInfo.InvariantCulture)} second CPU-time limit and the process tree was terminated.",
            ErrorCode = violation
        };
    }

    private static async Task<bool> WaitForExitAsync(Process process, CancellationToken cancellationToken)
    {
#if NET5_0_OR_GREATER
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
#else
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnExited(object? sender, EventArgs args) => completion.TrySetResult(true);

        process.EnableRaisingEvents = true;
        process.Exited += OnExited;
        try
        {
            if (process.HasExited)
            {
                return true;
            }

            using (cancellationToken.Register(() => completion.TrySetResult(false)))
            {
                return await completion.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            process.Exited -= OnExited;
        }
#endif
    }

    private static void TryKillProcessTree(Process process, int processId, WindowsJobObject? job)
    {
        // On Windows the job holds the whole tree, including descendants that detached into their own process group, so
        // terminating it is immediate and complete. A Framework Kill() would end only the candidate, and taskkill /T run
        // after it can no longer find the children of a parent that is already gone.
        job?.TryTerminate();
        bool killedTree = false;
        try
        {
            if (process.HasExited)
            {
                killedTree = true;
            }
            else
            {
#if NET5_0_OR_GREATER
                process.Kill(entireProcessTree: true);
                killedTree = true;
#else
                // .NET Framework can only terminate the process itself; taskkill below removes its descendants.
                process.Kill();
#endif
            }
        }
        catch (InvalidOperationException)
        {
            killedTree = true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Access denied or the process died mid-kill; fall through to the taskkill fallback.
        }
        catch (NotSupportedException)
        {
            // Remote process handles cannot be killed; fall through.
        }
        catch (AggregateException)
        {
            // Kill(entireProcessTree) reports per-child failures this way; fall through.
        }

        if (killedTree || !WindowsHost || processId <= 0)
        {
            return;
        }

        TryTaskKill(processId);
    }

    private static void TryTaskKill(int processId)
    {
        try
        {
            string taskKill = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "taskkill.exe");
            if (!File.Exists(taskKill))
            {
                return;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = taskKill,
                Arguments = "/PID " + processId.ToString(CultureInfo.InvariantCulture) + " /T /F",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using Process? killer = Process.Start(startInfo);
            if (killer is null)
            {
                return;
            }

            killer.StandardOutput.ReadToEnd();
            killer.StandardError.ReadToEnd();
            killer.WaitForExit(TaskKillTimeoutMilliseconds);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // taskkill is unavailable; the primary kill was the best effort possible.
        }
        catch (InvalidOperationException)
        {
            // The helper process could not be started or observed.
        }
        catch (IOException)
        {
            // Reading the helper's output failed; the kill itself may still have succeeded.
        }
    }

    private static int TryGetProcessId(Process process)
    {
        try
        {
            return process.Id;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }

    private static int TryGetExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }

    private static void TryAssignToJob(WindowsJobObject? job, Process process)
    {
        if (job is null)
        {
            return;
        }

        try
        {
            job.TryAssign(process.Handle);
        }
        catch (InvalidOperationException)
        {
            // The process exited before it could join the job; the memory cap is moot.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The handle could not be opened; the wall-clock limit remains the effective bound.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!Directory.Exists(path))
                {
                    return;
                }

                Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException)
            {
                // A killed child may still hold the workspace as its working directory for a moment on Windows.
            }
            catch (UnauthorizedAccessException)
            {
                // Same as above: the handle is released as the process finishes dying.
            }

            Thread.Sleep(50);
        }
    }

    private static string BuildPinnedPath()
    {
        if (WindowsHost)
        {
            string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string wbem = string.IsNullOrWhiteSpace(system) ? string.Empty : Path.Combine(system, "wbem");
            var segments = new List<string>();
            foreach (string segment in new[] { system, windows, wbem })
            {
                if (!string.IsNullOrWhiteSpace(segment) &&
                    !segments.Contains(segment, StringComparer.OrdinalIgnoreCase))
                {
                    segments.Add(segment);
                }
            }

            return string.Join(";", segments);
        }

        return "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
    }

    private static ProgramExecuteResponse Rejected(
        ProgramLanguage language,
        ProgramExecuteErrorCode errorCode,
        string error) => new()
        {
            Success = false,
            Language = language,
            ExitCode = -1,
            Error = error,
            ErrorCode = errorCode
        };

    private static bool DetectWindowsHost()
    {
#if NET5_0_OR_GREATER
        return OperatingSystem.IsWindows();
#else
        return Environment.OSVersion.Platform == PlatformID.Win32NT;
#endif
    }
}
