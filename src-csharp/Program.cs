using System.Diagnostics;
using System.Text;

namespace RmsCollector;

internal static class AppLog
{
    private static readonly object Sync = new();
    public static event Action<string>? Written;
    public static void Write(string text)
    {
        lock (Sync) Console.WriteLine(text);
        foreach (Action<string> listener in Written?.GetInvocationList() ?? [])
        {
            try { listener(text); } catch { /* A log viewer must not break acquisition. */ }
        }
    }
}

public static class OpcUaProgram
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Contains("--capture-servo-monitor", StringComparer.Ordinal))
            return await ServoEvidenceCapture.RunCliAsync(args);
        if (args.Contains("--capture-reducer", StringComparer.Ordinal))
            return await ReducerCapture.CaptureCli.RunAsync(args);
        try
        {
            string path = "config/collector.opcua.conf";
            bool mock = false, real = false, checkSdk = false;
            int duration = 0;
            for (int i = 0; i < args.Length; i++)
            {
                string Value() => ++i < args.Length ? args[i] : throw new ArgumentException("Missing option value");
                switch (args[i])
                {
                    case "--config": path = Value(); break;
                    case "--mock": mock = true; break;
                    case "--real": real = true; break;
                    case "--check-sdk": checkSdk = true; break;
                    case "--duration": duration = CollectorConfig.Integer("duration", Value(), 1, 86400); break;
                    case "--help":
                        Console.WriteLine("rms_collector_opcua --config config/collector.opcua.conf --real|--mock [--duration seconds]\nrms_collector_opcua --check-sdk\nrms_collector_opcua --capture-reducer --capture-config config/reducer-capture.conf --once\nRead-only OPC UA server. Reducer mode captures raw diagnostic files; numerical decoder is pending. Run from the project/publish folder.");
                        return 0;
                    default: throw new ArgumentException($"Unknown option: {args[i]}");
                }
            }
            if (checkSdk)
            {
                if (mock || real || duration != 0) throw new ArgumentException("Use --check-sdk separately from collection options");
                YmConnectReader.CheckSdk();
                AppLog.Write("[SDK] Windows x64 YMConnect libraries load successfully. No robot connection was made.");
                return 0;
            }
            if (mock == real) throw new ArgumentException("Choose exactly one of --real or --mock");
            var settings = OpcUaSettings.Load(path);
            if (real && settings.Robots.SimulationOnly)
                throw new InvalidOperationException("This configuration is simulation-only. Use --mock, or use your separate verified real-robot configuration.");
            if (real) YmConnectReader.CheckSdk();
            using var cancellation = new CancellationTokenSource();
            if (duration > 0) cancellation.CancelAfter(TimeSpan.FromSeconds(duration));
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {
                await using var host = await OpcUaHost.StartAsync(settings, mock);
                AppLog.Write($"[OPCUA] {settings.Endpoint} | namespace={RmsNodeManager.NamespaceUri}");
                AppLog.Write($"[OPCUA] {(mock ? "SIMULATED DATA: not actual robot" : "YMConnect read-only data")} | security=Basic256Sha256/SignAndEncrypt");
                AppLog.Write($"[OPCUA] Trust the Ignition client certificate in {settings.PkiDirectory}/trusted/certs");
                foreach (var device in settings.Robots.Devices)
                    AppLog.Write($"[ROBOT] name={device.Label} ip={device.Ip} group={device.Group} source={(mock ? "SIMULATION" : "YMConnect")}");
                int count = settings.Robots.Devices.Count;
                var tasks = settings.Robots.Devices.Select(async (device, index) =>
                {
                    try
                    {
                        await OpcUaRunner.RunAsync(settings.Robots, device, host.Nodes, mock, cancellation.Token,
                            startDelay: OpcUaRunner.StartDelay(index, count, settings.Robots.TelemetryMs));
                    }
                    catch { cancellation.Cancel(); throw; }
                }).ToArray();
                await Task.WhenAll(tasks);
                return 0;
            }
            finally { Console.CancelKeyPress -= cancel; }
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception e) { Console.Error.WriteLine($"[ERROR] {e.Message}"); return 1; }
    }
}

internal static class OpcUaRunner
{
    internal static bool IsRecoverable(Exception error) => error is IOException or TimeoutException
        or InvalidOperationException or System.Net.Sockets.SocketException
        or System.Runtime.InteropServices.ExternalException;

    private static void CloseReader(IRobotReader reader, Device device, bool dispose = false)
    {
        try { if (dispose) reader.Dispose(); else reader.Disconnect(); }
        catch (Exception error) when (IsRecoverable(error))
        {
            AppLog.Write($"[ROBOT name={device.Label} ip={device.Ip}] cleanup failed: {error.GetType().Name}: {error.Message}");
        }
    }

    // Spread the first connections (at most 25 ms apart, 5 seconds for the whole fleet). Every robot keeps
    // its own rhythm afterwards, so hundreds of controllers are not read in the same instant.
    internal static TimeSpan StartDelay(int index, int count, int telemetryMs) =>
        TimeSpan.FromMilliseconds(index * Math.Min(25d, Math.Min(telemetryMs, 5000) / (double)Math.Max(1, count)));

    // YMConnect calls block until the controller answers; an unreachable controller holds its caller for
    // about two seconds per call. Each robot therefore runs on its own thread. One slow or switched-off
    // controller never delays another robot, the OPC UA server or the window.
    public static Task RunAsync(CollectorConfig config, Device device, RmsNodeManager nodes, bool mock,
        CancellationToken cancellation, Func<IRobotReader>? factory = null, Action<Device, RobotSample>? onSample = null,
        Action<Device, string>? onDisconnected = null, TimeSpan startDelay = default) =>
        Task.Factory.StartNew(() => Run(config, device, nodes, mock, cancellation, factory, onSample, onDisconnected, startDelay),
            CancellationToken.None, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

    private static void Run(CollectorConfig config, Device device, RmsNodeManager nodes, bool mock, CancellationToken cancellation,
        Func<IRobotReader>? factory, Action<Device, RobotSample>? onSample, Action<Device, string>? onDisconnected, TimeSpan startDelay)
    {
        var reader = factory?.Invoke() ?? (mock ? (IRobotReader)new MockReader(device, config.JobEverySample, config.TelemetryMs) : new YmConnectReader(device, config.JobEverySample));
        string session = Guid.NewGuid().ToString();
        long sequence = 0;
        int badReads = 0, retryAttempt = 0, unlogged = 0;
        string? lastSimulationPhase = null, loggedReason = null;
        var clock = Stopwatch.StartNew();
        TimeSpan nextOperating = TimeSpan.Zero, nextAlarms = TimeSpan.Zero, nextExtras = TimeSpan.Zero, logAgain = TimeSpan.Zero;
        void Pause(TimeSpan span) => cancellation.WaitHandle.WaitOne(span); // Ends early when this robot is stopped.
        void Retry(string reason, string? detail = null)
        {
            nodes.Disconnect(device.Id, reason);
            onDisconnected?.Invoke(device, reason);
            CloseReader(reader, device);
            badReads = 0;
            nextOperating = nextAlarms = nextExtras = TimeSpan.Zero;
            double milliseconds = Math.Min(30000, Math.Min(config.TelemetryMs, 5000) * Math.Pow(2, Math.Min(retryAttempt++, 5)));
            // Log a new problem at once and an unchanged one every 10 minutes. A switched-off line
            // would otherwise push every other event out of the log.
            string text = reason + (detail is null ? "" : $" ({detail})");
            if (text != loggedReason || clock.Elapsed >= logAgain)
            {
                AppLog.Write($"[ROBOT name={device.Label} ip={device.Ip}] {text}; " +
                    (unlogged > 0 ? $"still retrying, {unlogged} more attempts since the last message" : $"reconnect in {milliseconds / 1000:0.#}s"));
                loggedReason = text;
                logAgain = clock.Elapsed + TimeSpan.FromMinutes(10);
                unlogged = 0;
            }
            else unlogged++;
            Pause(TimeSpan.FromMilliseconds(milliseconds));
        }
        try
        {
            if (startDelay > TimeSpan.Zero) Pause(startDelay);
            while (!cancellation.IsCancellationRequested)
            {
                TimeSpan start = clock.Elapsed;
                bool reading = true;
                try
                {
                    if (!reader.Connected)
                    {
                        if (!reader.Connect())
                        {
                            Retry("Robot connection failed", reader.ConnectProblem);
                            continue;
                        }
                        nextOperating = nextAlarms = nextExtras = TimeSpan.Zero;
                    }
                    bool operating = start >= nextOperating;
                    bool alarms = start >= nextAlarms;
                    bool extras = start >= nextExtras;
                    var sample = reader.Collect(sequence, extras, operating, alarms);
                    reading = false;
                    // A native read may finish after Stop/IP reconfiguration was requested.
                    // Never publish that completed read into a session being retired.
                    if (cancellation.IsCancellationRequested) break;
                    if (mock && sample.Simulation is { } simulation && simulation.Phase != lastSimulationPhase)
                    {
                        AppLog.Write($"[SIM robot={device.Label} ip={device.Ip}] phase={simulation.Phase} home={simulation.HomeStatus}");
                        lastSimulationPhase = simulation.Phase;
                    }
                    nodes.Publish(device, sample, session, sequence++, DateTime.UtcNow, operating, alarms, extras);
                    onSample?.Invoke(device, sample);
                    if (sample.Position.Ok || sample.Torque.Ok)
                    {
                        badReads = retryAttempt = 0;
                        loggedReason = null;
                        unlogged = 0;
                    }
                    else if (++badReads >= 3)
                    {
                        Retry("Three consecutive telemetry failures");
                        continue;
                    }
                    if (operating) nextOperating = start + TimeSpan.FromSeconds(config.OperatingSeconds);
                    if (alarms) nextAlarms = start + TimeSpan.FromSeconds(config.AlarmSeconds);
                    if (extras) nextExtras = start + TimeSpan.FromSeconds(config.ExtrasSeconds);
                    TimeSpan delay = start + TimeSpan.FromMilliseconds(config.TelemetryMs) - clock.Elapsed;
                    if (delay > TimeSpan.Zero) Pause(delay);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
                catch (Exception error) when (reading && IsRecoverable(error))
                {
                    Retry($"Reader failure ({error.GetType().Name}): {error.Message}");
                }
                catch (Exception error)
                {
                    // Unexpected data from one controller must not stop the rest of the fleet.
                    // This robot goes offline with a visible reason and is retried like any other.
                    Retry($"Internal error ({error.GetType().Name}): {error.Message}", error.StackTrace?.Split('\n')[0].Trim());
                }
            }
        }
        finally
        {
            nodes.Disconnect(device.Id, "Collector stopped");
            onDisconnected?.Invoke(device, "Collector stopped");
            CloseReader(reader, device, dispose: true);
        }
    }
}
