namespace DebugAgents;

/// <summary>
/// Process-wide on/off gate of the agent.
///
/// Without the opt-in (<see cref="AgentConfig.RuntimeToggle"/>) it is always open and the
/// agent behaves exactly as before: DEBUG_AGENT_ENABLED=false at start-up is a hard-off that
/// nothing can undo while the process runs.
///
/// With the opt-in the gate can be closed and opened while the process runs, from two sources:
///
/// <list type="bullet">
/// <item>a switch file (<see cref="AgentConfig.EnabledFile"/>) polled once a second - content
/// true/false, 1/0, yes/no, on/off, enabled/disabled; a missing, unreadable or unparsable file
/// keeps the last state;</item>
/// <item><see cref="Enabled"/>, for applications that drive the switch from their own admin UI
/// or config centre. The result sticks until the file content changes.</item>
/// </list>
///
/// While the gate is closed every agent endpoint answers 404 (before CORS, auth, rate limiting
/// and body limits, so nothing of the agent is visible) and the flight recorder pauses. A
/// request that already passed the gate finishes; sessions, history and the ring buffers are
/// kept for when the gate reopens.
///
/// The gate is static because it belongs to the process, like the flight recorder. Hosts that
/// prefer dependency injection get the same two properties from
/// <see cref="RuntimeSwitchAccessor"/>, which is registered by AddDebugAgent.
/// </summary>
public static class RuntimeSwitch
{
    /// <summary>How often the switch file is re-read. Tests stretch it so that only they poll.</summary>
    internal static TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private static readonly object Gate = new();

    private static int _toggleable;                 // 1 = opted in through AgentConfig.RuntimeToggle
    private static int _open = 1;                   // starts open, before any agent was created
    private static string _file = "";               // switch file, "" = no file polling
    private static string _lastContent = "";        // last content applied from the file
    private static string _warned = "";             // kind of the last warning (read / parse), for warn-once
    private static System.Threading.Timer? _poller;

    // Tests capture the lines. The default sink is stderr, where the Go agent's log package writes too.
    internal static Action<string> LogLine = line => Console.Error.WriteLine(line);

    /// <summary>
    /// Reports whether the agent currently serves requests and samples. The setter opens or
    /// closes the gate; it is a no-op unless <see cref="AgentConfig.RuntimeToggle"/> was opted
    /// into, so a hard-off agent (DEBUG_AGENT_ENABLED=false) can never be switched on from
    /// inside the process. <see cref="CanToggle"/> tells in advance whether the setter has an
    /// effect.
    /// </summary>
    public static bool Enabled
    {
        get => Volatile.Read(ref _open) == 1;
        set
        {
            if (!CanToggle) return;
            if (Interlocked.Exchange(ref _open, Bit(value)) != Bit(value))
                Log($"agent {OnOff(value)} (API)");
        }
    }

    /// <summary>
    /// Reports whether <see cref="Enabled"/>'s setter has an effect: true only with the opt-in
    /// (<see cref="AgentConfig.RuntimeToggle"/>) and never for a hard-off agent.
    /// </summary>
    public static bool CanToggle => Volatile.Read(ref _toggleable) == 1;

    /// <summary>
    /// Applies the opt-in and the switch file. It runs once per process: the first opt-in wins,
    /// like the flight recorder. Called only for an enabled agent - a hard-off one never gets here.
    /// </summary>
    internal static void Configure(AgentConfig config)
    {
        lock (Gate)
        {
            if (Volatile.Read(ref _toggleable) == 1) return;
            if (!config.RuntimeToggle) return;

            if (!string.IsNullOrEmpty(config.EnabledFile))
            {
                _file = config.EnabledFile;
                // The file decides the initial state; when it cannot be read or parsed the agent
                // starts open (the operator asked for a toggle, not for "off").
                if (TryReadSwitchFile(_file, out var content) && TryParseSwitchContent(content, out var enabled))
                {
                    _lastContent = content;
                    Volatile.Write(ref _open, Bit(enabled));
                }
                // Its own timer, independent of the flight recorder: it must also run when sampling is disabled.
                _poller = new System.Threading.Timer(static _ => PollFileSafely(), null, PollInterval, PollInterval);
            }

            // Armed last, so the setter and the sampler never see the switch before the file's state.
            Volatile.Write(ref _toggleable, 1);
        }
    }

    /// <summary>Applies the file only when its content changed since the last application, so a programmatic change is not overwritten every second.</summary>
    internal static void PollFile()
    {
        lock (Gate)
        {
            if (_file.Length == 0) return;

            if (!TryReadSwitchFile(_file, out var content))
            {
                WarnOnce("read", $"switch file {_file} cannot be read; the last state is kept");
                return;
            }
            if (content == _lastContent) return;
            if (!TryParseSwitchContent(content, out var enabled))
            {
                WarnOnce("parse", $"switch file {_file} holds \"{content}\" (want true/false); the last state is kept");
                return;
            }

            _lastContent = content;
            _warned = "";
            if (Interlocked.Exchange(ref _open, Bit(enabled)) != Bit(enabled))
                Log($"agent {OnOff(enabled)} (file {_file})");
        }
    }

    // An exception must never escape a thread-pool timer callback: it would take the host down.
    private static void PollFileSafely()
    {
        try
        {
            PollFile();
        }
        catch (Exception)
        {
            // the next tick retries
        }
    }

    // Logs each kind of problem once until a valid change is applied.
    private static void WarnOnce(string kind, string message)
    {
        if (_warned == kind) return;
        _warned = kind;
        Log(message);
    }

    private static void Log(string message) => LogLine("[debug-agent] runtime switch: " + message);

    /// <summary>Returns the trimmed content; false when the file cannot be read.</summary>
    internal static bool TryReadSwitchFile(string path, out string content)
    {
        content = "";
        try
        {
            content = File.ReadAllText(path).Trim();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Maps the file content onto on/off. Unrecognised content reports false.</summary>
    internal static bool TryParseSwitchContent(string? content, out bool enabled)
    {
        switch (content?.Trim().ToLowerInvariant())
        {
            case "true":
            case "1":
            case "yes":
            case "on":
            case "enabled":
                enabled = true;
                return true;
            case "false":
            case "0":
            case "no":
            case "off":
            case "disabled":
                enabled = false;
                return true;
            default:
                enabled = false;
                return false;
        }
    }

    private static int Bit(bool value) => value ? 1 : 0;

    private static string OnOff(bool enabled) => enabled ? "enabled" : "disabled";

    /// <summary>Restores the production default between tests: not opted in, open, not polling.</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _poller?.Dispose();
            _poller = null;
            _file = "";
            _lastContent = "";
            _warned = "";
        }
        Volatile.Write(ref _toggleable, 0);
        Volatile.Write(ref _open, 1);
    }

    internal static bool IsPolling
    {
        get { lock (Gate) return _poller != null; }
    }
}

/// <summary>
/// Injectable face of the static <see cref="RuntimeSwitch"/> (a static class cannot be a
/// service type). Registered as a singleton by AddDebugAgent; every instance reads and writes
/// the same process-wide gate.
/// </summary>
public sealed class RuntimeSwitchAccessor
{
    /// <inheritdoc cref="RuntimeSwitch.Enabled"/>
    public bool Enabled
    {
        get => RuntimeSwitch.Enabled;
        set => RuntimeSwitch.Enabled = value;
    }

    /// <inheritdoc cref="RuntimeSwitch.CanToggle"/>
    public bool CanToggle => RuntimeSwitch.CanToggle;
}
