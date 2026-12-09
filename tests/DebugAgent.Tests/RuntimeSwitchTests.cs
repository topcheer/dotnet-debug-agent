using System.Net;
using DebugAgents;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DebugAgent.Tests;

// The runtime switch and its file poller are process-wide static state. A test that closes
// the gate must not overlap a host any other test creates, so this collection never runs in
// parallel with another one.
[CollectionDefinition("RuntimeSwitch", DisableParallelization = true)]
public sealed class RuntimeSwitchCollection
{
}

[Collection("RuntimeSwitch")]
public class RuntimeSwitchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "debug-agent-runtime-switch", Guid.NewGuid().ToString("N"));
    private readonly List<string> _lines = [];

    public RuntimeSwitchTests()
    {
        RuntimeSwitch.ResetForTests();
        RuntimeSwitch.LogLine = _lines.Add;
        // A not-started recorder: the hosts below start it, nothing else does.
        MetricHistory.ResetForTests(started: false);
        // Tests poll by hand; only the real-timer test runs on the production cadence.
        RuntimeSwitch.PollInterval = TimeSpan.FromHours(1);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        RuntimeSwitch.PollInterval = TimeSpan.FromSeconds(1);
        RuntimeSwitch.ResetForTests();
        RuntimeSwitch.LogLine = line => Console.Error.WriteLine(line);
        MetricHistory.Collect = MetricHistory.CollectSample;
        HttpRequestTracker.ResetForTests();
        MetricHistory.ResetForTests(MetricHistory.DefaultInterval, started: false);
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // a poller tick that is still running holds the file open on Windows
        }
    }

    // The endpoints that must all disappear when the gate closes, with the status each
    // answers while the agent is open. Chat never reaches the LLM: the empty body is rejected.
    private static readonly (HttpMethod Method, string Path, HttpStatusCode Open)[] AgentPaths =
    [
        (HttpMethod.Get, "/agent", HttpStatusCode.OK),
        (HttpMethod.Get, "/agent/api/health", HttpStatusCode.OK),
        (HttpMethod.Get, "/agent/api/tools", HttpStatusCode.OK),
        (HttpMethod.Post, "/agent/api/chat", HttpStatusCode.BadRequest),
        (HttpMethod.Post, "/agent/api/clear", HttpStatusCode.BadRequest),
        (HttpMethod.Options, "/agent/api/chat", HttpStatusCode.NoContent),
    ];

    private static async Task<AgentApp> CreateAsync(Action<AgentConfig>? mutate = null) =>
        await TestHostFactory.CreateAsync(c =>
        {
            // A long cadence: only the sample taken at host start runs, no tick races a test.
            c.MetricsIntervalSeconds = 3600;
            mutate?.Invoke(c);
        });

    private static async Task ExpectAsync(AgentApp agent, HttpMethod method, string path, HttpStatusCode want)
    {
        var response = await TestHostFactory.SendAsync(agent.Client, method, path, method == HttpMethod.Get ? null : "");
        Assert.True(response.StatusCode == want, $"{method.Method} {path} = {(int)response.StatusCode}, want {(int)want}");
    }

    private string TempFile(string content)
    {
        var file = Path.Combine(_dir, "enabled");
        File.WriteAllText(file, content);
        return file;
    }

    // ── Opt-in ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task WithoutTheOptInTheSwitchIsInertAndNothingChanges()
    {
        await using var agent = await CreateAsync();

        Assert.True(RuntimeSwitch.Enabled);
        Assert.False(RuntimeSwitch.CanToggle);

        RuntimeSwitch.Enabled = false;

        Assert.True(RuntimeSwitch.Enabled);
        Assert.False(RuntimeSwitch.CanToggle);
        foreach (var (method, path, open) in AgentPaths)
            await ExpectAsync(agent, method, path, open);
    }

    [Fact]
    public async Task OptInClosesAndOpensEveryEndpoint()
    {
        await using var agent = await CreateAsync(c => c.RuntimeToggle = true);

        Assert.True(RuntimeSwitch.CanToggle);
        foreach (var (method, path, open) in AgentPaths)
            await ExpectAsync(agent, method, path, open);

        RuntimeSwitch.Enabled = false;

        Assert.False(RuntimeSwitch.Enabled);
        foreach (var (method, path, _) in AgentPaths)
        {
            var response = await TestHostFactory.SendAsync(agent.Client, method, path, method == HttpMethod.Get ? null : "");
            Assert.True(response.StatusCode == HttpStatusCode.NotFound,
                $"{method.Method} {path} while closed = {(int)response.StatusCode}, want 404");
            // Status only: an empty body, and no CORS header betrays the agent.
            Assert.Equal("", await response.Content.ReadAsStringAsync());
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"), $"{method.Method} {path} leaks a CORS header while closed");
        }

        // Routes that are not the agent's are untouched.
        Assert.Equal(HttpStatusCode.NotFound, (await agent.Client.GetAsync("/orders")).StatusCode);

        RuntimeSwitch.Enabled = true;

        Assert.True(RuntimeSwitch.Enabled);
        foreach (var (method, path, open) in AgentPaths)
            await ExpectAsync(agent, method, path, open);
    }

    [Fact]
    public async Task TheGatePrecedesAuth()
    {
        // With a key configured an open agent answers 401 without the key; a closed one
        // answers 404, so the closed state reveals nothing about the agent.
        await using var agent = await CreateAsync(c =>
        {
            c.RuntimeToggle = true;
            c.ApiKey = TestHostFactory.Key;
        });

        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", HttpStatusCode.Unauthorized);
        await ExpectAsync(agent, HttpMethod.Options, "/agent/api/chat", HttpStatusCode.NoContent);

        RuntimeSwitch.Enabled = false;

        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", HttpStatusCode.NotFound);
        var withKey = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Get, "/agent/api/health", null,
            request => request.Headers.Add("X-API-Key", TestHostFactory.Key));
        Assert.Equal(HttpStatusCode.NotFound, withKey.StatusCode);

        RuntimeSwitch.Enabled = true;

        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task HardOffIgnoresTheSwitch()
    {
        var file = TempFile("true\n");
        await using var agent = await CreateAsync(c =>
        {
            c.Enabled = false;
            c.RuntimeToggle = true;
            c.EnabledFile = file;
        });

        foreach (var (method, path, _) in AgentPaths)
            await ExpectAsync(agent, method, path, HttpStatusCode.NotFound);

        RuntimeSwitch.Enabled = true;

        Assert.False(RuntimeSwitch.CanToggle, "a hard-off agent (Enabled=false) could be switched on from inside the process");
        Assert.True(RuntimeSwitch.Enabled, "the hard-off gate itself must stay untouched");
        Assert.False(RuntimeSwitch.IsPolling, "a hard-off agent must not poll the switch file");
        foreach (var (method, path, _) in AgentPaths)
            await ExpectAsync(agent, method, path, HttpStatusCode.NotFound);
    }

    // ── DI ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheSwitchCanBeInjected()
    {
        await using var agent = await CreateAsync(c => c.RuntimeToggle = true);
        var accessor = agent.App.Services.GetRequiredService<RuntimeSwitchAccessor>();

        Assert.True(accessor.CanToggle);
        accessor.Enabled = false;
        Assert.False(RuntimeSwitch.Enabled);
        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", HttpStatusCode.NotFound);

        accessor.Enabled = true;
        Assert.True(accessor.Enabled);
        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", HttpStatusCode.OK);
    }

    [Fact]
    public async Task TheInjectedSwitchIsInertWithoutTheOptIn()
    {
        await using var agent = await CreateAsync();
        var accessor = agent.App.Services.GetRequiredService<RuntimeSwitchAccessor>();

        Assert.False(accessor.CanToggle);
        accessor.Enabled = false;
        Assert.True(accessor.Enabled);
        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", HttpStatusCode.OK);
    }

    // ── Switch file ────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheSwitchFileIsTheSourceOfTruth()
    {
        // The file decides the initial state: the agent starts closed.
        var file = TempFile("false\n");
        await using var agent = await CreateAsync(c =>
        {
            c.RuntimeToggle = true;
            c.EnabledFile = file;
        });
        Assert.False(RuntimeSwitch.Enabled);
        Assert.True(RuntimeSwitch.CanToggle);
        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", HttpStatusCode.NotFound);

        // A changed file opens it again.
        File.WriteAllText(file, "on");
        RuntimeSwitch.PollFile();
        Assert.True(RuntimeSwitch.Enabled);
        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", HttpStatusCode.OK);

        // A programmatic change sticks while the file content stays the same.
        RuntimeSwitch.Enabled = false;
        RuntimeSwitch.PollFile();
        Assert.False(RuntimeSwitch.Enabled);
        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", HttpStatusCode.NotFound);

        // Missing, empty and unparsable files keep the last state.
        foreach (var content in new[] { "", "maybe", "  " })
        {
            File.WriteAllText(file, content);
            RuntimeSwitch.PollFile();
            Assert.True(!RuntimeSwitch.Enabled, $"switch file \"{content}\" (state was closed) opened the gate");
        }

        File.Delete(file);
        RuntimeSwitch.PollFile();
        Assert.True(!RuntimeSwitch.Enabled, "a removed switch file opened the gate");

        File.WriteAllText(file, "1");
        RuntimeSwitch.PollFile();
        Assert.True(RuntimeSwitch.Enabled, "switch file \"1\" did not open the gate");
    }

    [Fact]
    public async Task StartsOpenWithoutASwitchFile()
    {
        // The operator asked for a toggle, not for "off": no file yet means open.
        var file = Path.Combine(_dir, "enabled");
        await using var agent = await CreateAsync(c =>
        {
            c.RuntimeToggle = true;
            c.EnabledFile = file;
        });

        Assert.True(RuntimeSwitch.Enabled);
        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(" True \n", true)]
    [InlineData("1", true)]
    [InlineData("YES", true)]
    [InlineData("on", true)]
    [InlineData("Enabled", true)]
    [InlineData("False", false)]
    [InlineData("0", false)]
    [InlineData("no", false)]
    [InlineData("OFF", false)]
    [InlineData("disabled", false)]
    public async Task EveryDocumentedTokenIsAccepted(string content, bool expected)
    {
        // Start from the opposite state so the file is what flips the gate.
        var file = TempFile("false\n");
        await using var agent = await CreateAsync(c =>
        {
            c.RuntimeToggle = true;
            c.EnabledFile = file;
        });
        Assert.False(RuntimeSwitch.Enabled);

        File.WriteAllText(file, content);
        RuntimeSwitch.PollFile();

        Assert.Equal(expected, RuntimeSwitch.Enabled);
        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", expected ? HttpStatusCode.OK : HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ThePollerNoticesAFileChangeWithinThreeSeconds()
    {
        RuntimeSwitch.PollInterval = TimeSpan.FromSeconds(1); // the production cadence
        var file = Path.Combine(_dir, "enabled");
        await using var agent = await CreateAsync(c =>
        {
            c.RuntimeToggle = true;
            c.EnabledFile = file;
        });
        Assert.True(RuntimeSwitch.IsPolling, "the opt-in with a switch file must start the poller");

        File.WriteAllText(file, "off\n");
        await UntilAsync(() => !RuntimeSwitch.Enabled, "the poller did not notice the switch file within 3 s");
        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", HttpStatusCode.NotFound);

        File.WriteAllText(file, "yes\n");
        await UntilAsync(() => RuntimeSwitch.Enabled, "the poller did not notice the switch file turning the agent back on within 3 s");
        await ExpectAsync(agent, HttpMethod.Get, "/agent/api/health", HttpStatusCode.OK);
    }

    [Fact]
    public async Task WithoutASwitchFileNothingIsPolled()
    {
        await using var agent = await CreateAsync(c => c.RuntimeToggle = true);

        Assert.False(RuntimeSwitch.IsPolling);
        Assert.True(RuntimeSwitch.CanToggle);
    }

    private static async Task UntilAsync(Func<bool> condition, string failure)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, failure);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task AStateChangeLogsExactlyOneLine()
    {
        var file = TempFile("true\n");
        await using var agent = await CreateAsync(c =>
        {
            c.RuntimeToggle = true;
            c.EnabledFile = file;
        });
        Assert.Empty(_lines); // the initial state from the file is not a change

        RuntimeSwitch.Enabled = false;
        RuntimeSwitch.Enabled = false; // same state: no second line
        Assert.Equal(["[debug-agent] runtime switch: agent disabled (API)"], _lines);

        _lines.Clear();
        RuntimeSwitch.PollFile(); // the file still says true, but its content did not change: no override
        File.WriteAllText(file, "on");
        RuntimeSwitch.PollFile();
        Assert.Equal([$"[debug-agent] runtime switch: agent enabled (file {file})"], _lines);

        _lines.Clear();
        File.WriteAllText(file, "off");
        RuntimeSwitch.PollFile();
        RuntimeSwitch.PollFile();
        Assert.Equal([$"[debug-agent] runtime switch: agent disabled (file {file})"], _lines);

        _lines.Clear();
        File.WriteAllText(file, "maybe");
        RuntimeSwitch.PollFile();
        RuntimeSwitch.PollFile();
        Assert.True(_lines.Count == 1 && _lines[0].Contains("holds \"maybe\""), string.Join(" | ", _lines));
        Assert.True(!RuntimeSwitch.Enabled, "an unparsable file changed the state");

        _lines.Clear();
        File.Delete(file);
        RuntimeSwitch.PollFile();
        RuntimeSwitch.PollFile();
        Assert.True(_lines.Count == 1 && _lines[0].Contains("cannot be read"), string.Join(" | ", _lines));

        _lines.Clear();
        File.WriteAllText(file, "yes");
        RuntimeSwitch.PollFile();
        Assert.Equal([$"[debug-agent] runtime switch: agent enabled (file {file})"], _lines);
    }

    // ── Configuration ──────────────────────────────────────────────────────────

    [Fact]
    public void DefaultsAreOff()
    {
        var cfg = new AgentConfig();

        Assert.False(cfg.RuntimeToggle);
        Assert.Equal("", cfg.EnabledFile);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)] // JSON true binds as "True"
    [InlineData("false", false)]
    [InlineData("not-a-bool", false)]
    [InlineData(null, false)]
    public void BindsTheSwitchFromTheConfigurationSection(string? toggle, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DebugAgent:RuntimeToggle"] = toggle,
            ["DebugAgent:EnabledFile"] = "/etc/myapp/debug-agent.enabled",
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDebugAgent(configuration);
        using var provider = services.BuildServiceProvider();

        var cfg = provider.GetRequiredService<AgentConfig>();
        Assert.Equal(expected, cfg.RuntimeToggle);
        Assert.Equal("/etc/myapp/debug-agent.enabled", cfg.EnabledFile);
    }

    [Theory]
    [InlineData("DEBUG_AGENT_RUNTIME_TOGGLE")]
    [InlineData("DEBUG_AGENT__RUNTIME_TOGGLE")]
    public void EnvironmentSuppliesTheSwitch(string variable)
    {
        using var runtimeToggle = new EnvironmentScope(variable, "true");
        using var enabledFile = new EnvironmentScope("DEBUG_AGENT_ENABLED_FILE", "/etc/myapp/enabled");

        var cfg = AgentConfig.FromEnvironment();
        Assert.True(cfg.RuntimeToggle);
        Assert.Equal("/etc/myapp/enabled", cfg.EnabledFile);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DebugAgent:RuntimeToggle"] = "false",
            ["DebugAgent:EnabledFile"] = "",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDebugAgent(configuration);
        using var provider = services.BuildServiceProvider();

        var bound = provider.GetRequiredService<AgentConfig>();
        Assert.True(bound.RuntimeToggle);
        Assert.Equal("/etc/myapp/enabled", bound.EnabledFile);
    }

    [Fact]
    public void BareRuntimeVariableNamesAreNotMistakenForTheSwitch()
    {
        // Only the DEBUG_AGENT_ (or DEBUG_AGENT__) prefix counts, like the other agent settings.
        using var runtimeToggle = new EnvironmentScope("RUNTIME_TOGGLE", "true");
        using var enabledFile = new EnvironmentScope("ENABLED_FILE", "/etc/myapp/enabled");
        using var _ = new EnvironmentScope("DEBUG_AGENT_RUNTIME_TOGGLE", null);
        using var __ = new EnvironmentScope("DEBUG_AGENT__RUNTIME_TOGGLE", null);
        using var ___ = new EnvironmentScope("DEBUG_AGENT_ENABLED_FILE", null);
        using var ____ = new EnvironmentScope("DEBUG_AGENT__ENABLED_FILE", null);

        var cfg = AgentConfig.FromEnvironment();
        Assert.False(cfg.RuntimeToggle);
        Assert.Equal("", cfg.EnabledFile);
    }

    [Fact]
    public async Task FirstRegistrationWins()
    {
        // The switch is configured once per process: a second registration changes nothing,
        // and it never reopens a gate the first one closed.
        await using var first = await CreateAsync(c => c.RuntimeToggle = true);
        RuntimeSwitch.Enabled = false;

        await using var second = await CreateAsync(c =>
        {
            c.RuntimeToggle = true;
            c.EnabledFile = "/nonexistent/second/enabled";
        });

        Assert.True(RuntimeSwitch.CanToggle);
        Assert.False(RuntimeSwitch.Enabled);
        Assert.False(RuntimeSwitch.IsPolling, "the second registration must not start a poller for its own file");
        await ExpectAsync(second, HttpMethod.Get, "/agent/api/health", HttpStatusCode.NotFound);
    }

    // ── Flight recorder ────────────────────────────────────────────────────────

    [Fact]
    public async Task TheSamplerPausesWhileTheGateIsClosed()
    {
        var calls = 0;
        MetricHistory.Collect = () =>
        {
            calls++;
            return new MetricSample();
        };
        await using var agent = await CreateAsync(c => c.RuntimeToggle = true);
        Assert.Equal(1, calls); // the sample taken when the host starts

        RuntimeSwitch.Enabled = false;
        MetricHistory.SampleNow();
        MetricHistory.SampleNow();
        Assert.Equal(1, calls); // no sample while closed ...
        Assert.Equal(1, MetricHistory.SampleCount); // ... and the history is kept

        RuntimeSwitch.Enabled = true;
        MetricHistory.SampleNow();
        Assert.Equal(2, calls);
        Assert.Equal(2, MetricHistory.SampleCount);
    }

    [Fact]
    public async Task TheStartSampleIsSkippedWhenTheFileSaysOff()
    {
        var file = TempFile("false\n");
        await using var agent = await CreateAsync(c =>
        {
            c.RuntimeToggle = true;
            c.EnabledFile = file;
        });

        Assert.True(MetricHistory.IsLoopRunning, "the sampler itself runs");
        Assert.Equal(0, MetricHistory.SampleCount); // but its first sample was skipped

        File.WriteAllText(file, "true");
        RuntimeSwitch.PollFile();
        MetricHistory.SampleNow();
        Assert.Equal(1, MetricHistory.SampleCount);
    }

    private sealed class EnvironmentScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        public EnvironmentScope(string name, string? value)
        {
            _name = name;
            _previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
    }
}
