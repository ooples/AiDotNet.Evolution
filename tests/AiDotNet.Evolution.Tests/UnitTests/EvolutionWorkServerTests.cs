using System.Globalization;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using AiDotNet.Evolution;
using Xunit;

namespace AiDotNet.Evolution.Tests;

/// <summary>V1-61 (#174): the coordinator served to remote workers over TLS with a pinned certificate and a token.</summary>
public sealed class EvolutionWorkServerTests : IDisposable
{
    private const string Token = "worker-token-0123456789";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "evolution-work-server-" + Guid.NewGuid().ToString("N"));
    private readonly X509Certificate2 _certificate = SelfSigned();
    private readonly DurableEvolutionWorkCoordinator _coordinator;
    private readonly EvolutionWorkProtocol _owner;
    private readonly List<EvolutionWorkServerEvent> _events = new();
    private readonly EvolutionWorkServer _server;

    public EvolutionWorkServerTests()
    {
        _coordinator = new DurableEvolutionWorkCoordinator(_directory, "run", "compat", EvolutionResources.Of("cost", 100));
        _owner = new EvolutionWorkProtocol(_coordinator);
        _server = new EvolutionWorkServer(_coordinator, _certificate, Token, new EvolutionWorkServerOptions
        {
            BindAddress = "127.0.0.1",
            // These tests assert what the server does with a token, not how fast TLS completes. On .NET Framework the first
            // handshake opens the PFX key's persisted CAPI container, which took 0.6 s inside the assembly and past the
            // 10 s default with the whole solution running, so the timeout fired and the refusal was never recorded.
            // HandshakeTimeout_closes_a_connection_that_never_starts_tls covers the timeout on a server of its own.
            HandshakeTimeout = TimeSpan.FromMinutes(2),
            OnEvent = e => { lock (_events) _events.Add(e); }
        });
        _server.Start();
    }

    [Fact]
    public async Task A_remote_worker_claims_and_commits_work_the_owner_enqueued()
    {
        Owner("enqueue", "job", Job(1));
        using EvolutionWorkRemoteClient worker = await Connect();

        JsonObject claimed = await Send(worker, "claim", "worker", Worker("remote-1"));
        Assert.True(claimed["available"]!.GetValue<bool>());
        JsonObject lease = claimed["lease"]!.AsObject();
        JsonObject commit = await Send(worker, "commit", "identity", lease["identity"]!.DeepClone(), "workerId", "remote-1",
            "payload", "49", "provenance", "remote-square-v1", "outcome", "completed", "actual", new JsonObject { ["cost"] = "1" });
        Assert.Equal("accepted", commit["disposition"]!.GetValue<string>());

        JsonObject result = Owner("result", "evaluationId", "1", "attempt", 1);
        Assert.Equal("49", result["result"]!["payload"]!.GetValue<string>());
    }

    [Fact]
    public async Task Owner_operations_are_refused_to_remote_workers()
    {
        using EvolutionWorkRemoteClient worker = await Connect();
        foreach (string op in new[] { "enqueue", "cancel", "result", "open", "close" })
        {
            JsonObject reply = JsonNode.Parse(await worker.SendAsync(Request(op).ToJsonString()))!.AsObject();
            Assert.False(reply["ok"]!.GetValue<bool>(), op);
            Assert.Contains("Remote workers may only", reply["error"]!.GetValue<string>(), StringComparison.Ordinal);
        }

        // Control: the same connection still serves a worker operation.
        Assert.True((await Send(worker, "status")).ContainsKey("settled"));
        lock (_events) Assert.Equal(5, _events.Count(e => e.Kind == EvolutionWorkServerEventKind.OperationRefused));
    }

    [Fact]
    public async Task A_wrong_token_is_refused_and_the_right_one_is_not()
    {
        // ConnectAsync itself reports the refusal, as documented: the server closes the connection instead of
        // acknowledging the token. A clean close reads as refusal, a reset as an I/O failure.
        Exception refused = await Assert.ThrowsAnyAsync<Exception>(() => EvolutionWorkRemoteClient.ConnectAsync(
            "127.0.0.1", _server.LocalEndPoint.Port, _server.CertificateFingerprint, "not-the-worker-token-at-all"));
        Assert.True(refused is AuthenticationException or IOException, refused.GetType().Name);

        using EvolutionWorkRemoteClient worker = await Connect();
        Assert.True((await Send(worker, "status")).ContainsKey("settled"));
        lock (_events) Assert.Contains(_events, e => e.Kind == EvolutionWorkServerEventKind.AuthenticationRefused);
    }

    [Fact]
    public async Task A_certificate_that_does_not_match_the_pin_is_refused()
    {
        using X509Certificate2 other = SelfSigned(other: true);
        await Assert.ThrowsAsync<AuthenticationException>(() => EvolutionWorkRemoteClient.ConnectAsync(
            "127.0.0.1", _server.LocalEndPoint.Port, EvolutionWorkServer.ComputeFingerprint(other), Token));

        using EvolutionWorkRemoteClient pinned = await Connect();
        Assert.True((await Send(pinned, "status")).ContainsKey("settled"));
    }

    [Fact]
    public async Task Two_workers_on_separate_connections_share_the_queue_without_double_claims()
    {
        for (int id = 1; id <= 6; id++) Owner("enqueue", "job", Job(id));
        using EvolutionWorkRemoteClient first = await Connect();
        using EvolutionWorkRemoteClient second = await Connect();

        var claimed = new List<string>();
        foreach ((EvolutionWorkRemoteClient worker, string id) in new[] { (first, "a"), (second, "b"), (first, "a"), (second, "b"), (first, "a"), (second, "b") })
        {
            JsonObject worker0 = Worker(id);
            worker0["maximumConcurrentWork"] = 3;
            JsonObject reply = await Send(worker, "claim", "worker", worker0);
            claimed.Add(reply["lease"]!["identity"]!["evaluationId"]!.GetValue<string>());
        }

        Assert.Equal(6, claimed.Distinct().Count());
    }

    // A server of its own, so a test can set the options under test without disturbing the shared one.
    private EvolutionWorkServer Serve(EvolutionWorkServerOptions options)
    {
        options.BindAddress = "127.0.0.1";
        var server = new EvolutionWorkServer(_coordinator, _certificate, Token, options);
        server.Start();
        return server;
    }

    /// <summary>
    /// Waits for the server to record <paramref name="kind"/>, then asserts it did.
    /// </summary>
    /// <remarks>
    /// The server's callback runs on its own thread, so an event caused by a client-visible failure
    /// can arrive after the client has already observed that failure. Polling makes the assertion
    /// about whether the event happens rather than about which thread got there first, and the
    /// failure message lists what was recorded instead so a real regression is still legible.
    /// </remarks>
    private static async Task WaitForEventAsync(
        List<EvolutionWorkServerEvent> events, EvolutionWorkServerEventKind kind)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (events)
            {
                if (events.Any(e => e.Kind == kind)) return;
            }

            await Task.Delay(25);
        }

        string observed;
        lock (events)
        {
            observed = string.Join(", ", events.Select(e => e.Kind.ToString()));
        }

        Assert.Fail($"the server never recorded {kind} within 10 s; it recorded: {observed}");
    }

    private static Task<EvolutionWorkRemoteClient> ConnectTo(EvolutionWorkServer server) =>
        EvolutionWorkRemoteClient.ConnectAsync("127.0.0.1", server.LocalEndPoint.Port, server.CertificateFingerprint, Token);

    [Fact]
    public void Port_binds_the_port_asked_for()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int free = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using EvolutionWorkServer server = Serve(new EvolutionWorkServerOptions { Port = free });
        Assert.Equal(free, server.LocalEndPoint.Port);
    }

    [Fact]
    public async Task MaximumConnections_refuses_a_connection_past_the_limit()
    {
        var events = new List<EvolutionWorkServerEvent>();
        using EvolutionWorkServer server = Serve(new EvolutionWorkServerOptions
        {
            MaximumConnections = 1,
            OnEvent = e => { lock (events) events.Add(e); }
        });
        using EvolutionWorkRemoteClient first = await ConnectTo(server);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using EvolutionWorkRemoteClient second = await ConnectTo(server);
            await second.SendAsync(Request("status").ToJsonString());
        });
        // The client throws as soon as the server drops its connection, but the server records the
        // refusal on its own thread, so asserting here immediately is a race: CI observed only
        // Listening, Accepted and Authenticated and failed with "Filter not matched in collection".
        await WaitForEventAsync(events, EvolutionWorkServerEventKind.ConnectionLimitReached);
        // The connection within the limit is unaffected.
        JsonObject reply = Assert.IsType<JsonObject>(JsonNode.Parse(await first.SendAsync(Request("status").ToJsonString())));
        Assert.True(reply["ok"]?.GetValue<bool>());
    }

    [Fact]
    public async Task HandshakeTimeout_closes_a_connection_that_never_starts_tls()
    {
        var events = new List<EvolutionWorkServerEvent>();
        using EvolutionWorkServer server = Serve(new EvolutionWorkServerOptions
        {
            HandshakeTimeout = TimeSpan.FromMilliseconds(300),
            OnEvent = e => { lock (events) events.Add(e); }
        });
        using var silent = new System.Net.Sockets.TcpClient();
        await silent.ConnectAsync(IPAddress.Loopback, server.LocalEndPoint.Port);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // A read returns 0 once the server closes the socket; it would otherwise wait until the test times out.
        silent.ReceiveTimeout = 20_000;
        int read = silent.GetStream().Read(new byte[16], 0, 16);
        Assert.Equal(0, read);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "the silent connection stayed open: " + clock.Elapsed);
        // The server dropped it, by its own timeout: the abandoned TLS handshake fails and the connection is closed.
        bool closed = SpinWait.SpinUntil(() => { lock (events) return events.Any(e => e.Kind == EvolutionWorkServerEventKind.Closed); }, TimeSpan.FromSeconds(5));
        Assert.True(closed, "the server never closed the silent connection");
        lock (events)
            Assert.Contains(events, e => e.Kind is EvolutionWorkServerEventKind.Faulted or EvolutionWorkServerEventKind.AuthenticationRefused);
    }

    [Fact]
    public async Task IdleTimeout_closes_an_authenticated_connection_that_goes_quiet()
    {
        var events = new List<EvolutionWorkServerEvent>();
        var idle = TimeSpan.FromMilliseconds(300);
        // The idle timer runs on a fake clock. On the real one a 300 ms timeout could fire between connecting and the
        // first request on a loaded runner, so the request that proves the connection works was refused instead.
        var clock = new TimerCountingClock(idle);
        using EvolutionWorkServer server = Serve(new EvolutionWorkServerOptions
        {
            IdleTimeout = idle,
            TimeProvider = clock,
            OnEvent = e => { lock (events) events.Add(e); }
        });
        using EvolutionWorkRemoteClient worker = await ConnectTo(server);
        JsonObject first = Assert.IsType<JsonObject>(JsonNode.Parse(await worker.SendAsync(Request("status").ToJsonString())));
        Assert.True(first["ok"]?.GetValue<bool>());

        // On this one connection the server arms timers of the idle duration in a fixed order: the first read's, the
        // reply's write, then the next read's, which it arms after sending the reply, at a moment the reply does not tell
        // us. Wait, in real time, until that third timer exists, so the advance below cannot land before it. Then stay
        // quiet and move the clock by exactly one idle timeout. Every server timer runs on this clock, so the close can
        // only come from the idle timer; one that never fires fails at 30 s.
        const int NextReadTimer = 3;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (clock.TimersArmed < NextReadTimer && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(NextReadTimer, clock.TimersArmed);
        lock (events) Assert.DoesNotContain(events, e => e.Kind == EvolutionWorkServerEventKind.Closed);

        clock.Advance(idle);
        bool closed = false;
        while (!closed && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
            lock (events) closed = events.Any(e => e.Kind == EvolutionWorkServerEventKind.Closed);
        }

        Assert.True(closed, "the server did not close the quiet connection one idle timeout after its last read began");
        await Assert.ThrowsAnyAsync<Exception>(() => worker.SendAsync(Request("status").ToJsonString()));
    }

    // A fake clock that counts the timers armed for one duration, so a test can wait for the server to arm one.
    private sealed class TimerCountingClock(TimeSpan watched) : Microsoft.Extensions.Time.Testing.FakeTimeProvider
    {
        private int _armed;
        public int TimersArmed => Volatile.Read(ref _armed);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ITimer timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == watched) Interlocked.Increment(ref _armed);
            return timer;
        }
    }

    private Task<EvolutionWorkRemoteClient> Connect() =>
        EvolutionWorkRemoteClient.ConnectAsync("127.0.0.1", _server.LocalEndPoint.Port, _server.CertificateFingerprint, Token);

    private static async Task<JsonObject> Send(EvolutionWorkRemoteClient client, string op, params object[] fields)
    {
        JsonObject reply = JsonNode.Parse(await client.SendAsync(Request(op, fields).ToJsonString()))!.AsObject();
        Assert.True(reply["ok"]!.GetValue<bool>(), reply.ToJsonString());
        return reply;
    }

    private JsonObject Owner(string op, params object[] fields)
    {
        JsonObject reply = JsonNode.Parse(_owner.ProcessJson(Request(op, fields).ToJsonString()))!.AsObject();
        Assert.True(reply["ok"]!.GetValue<bool>(), reply.ToJsonString());
        return reply;
    }

    private static JsonObject Job(int id) => new()
    {
        ["evaluationId"] = id.ToString(CultureInfo.InvariantCulture),
        ["attempt"] = 1,
        ["canonicalGenomeId"] = "integer:" + id.ToString(CultureInfo.InvariantCulture),
        ["payload"] = id.ToString(CultureInfo.InvariantCulture),
        ["estimated"] = new JsonObject { ["cost"] = "1" },
        ["maximum"] = new JsonObject { ["cost"] = "5" }
    };

    private static JsonObject Worker(string id) => new() { ["workerId"] = id, ["compatibilityHash"] = "compat" };

    private static JsonObject Request(string op, params object[] fields)
    {
        var request = new JsonObject { ["id"] = 7, ["protocol"] = 1, ["op"] = op };
        for (int i = 0; i < fields.Length; i += 2)
            request[(string)fields[i]] = fields[i + 1] switch
            {
                JsonNode node => node.DeepClone(),
                string text => JsonValue.Create(text),
                int value => JsonValue.Create(value),
                _ => throw new InvalidOperationException()
            };
        return request;
    }

    // SChannel will not serve an ephemeral key, so the certificate is round-tripped through PFX to persist it.
    // .NET Framework 4.7.1 cannot create a certificate (no CertificateRequest), so it loads a committed test-only one
    // (EvolutionWorkServerTestCertificates); that is what lets its TLS path - the #else branches - run at all.
    private static X509Certificate2 SelfSigned(bool other = false)
    {
#if NET5_0_OR_GREATER
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest(other ? "CN=evolution-work-test-other" : "CN=evolution-work-test", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
#if NET9_0_OR_GREATER
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
#else
        return new X509Certificate2(ephemeral.Export(X509ContentType.Pfx));
#endif
#else
        return new X509Certificate2(Convert.FromBase64String(
            other ? EvolutionWorkServerTestCertificates.Other : EvolutionWorkServerTestCertificates.Server));
#endif
    }

    public void Dispose()
    {
        _server.Dispose();
        _owner.Dispose();
        _coordinator.Dispose();
        _certificate.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }
}
