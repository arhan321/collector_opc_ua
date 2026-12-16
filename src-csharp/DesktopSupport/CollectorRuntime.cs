using System.Collections.Concurrent;

namespace RmsCollector.DesktopSupport;

internal sealed record RobotLiveState(string Ip, DateTime? LastReadUtc, DateTime? TorqueAtUtc,
    bool Connected, bool TorqueOk, double[]? Torques, string Message,
    HomePositionObservation? Home = null, ShockAlarmObservation? Shock = null, double[]? Pulses = null)
{
    internal static TimeSpan FreshnessWindow(int telemetryMs) =>
        TimeSpan.FromSeconds(Math.Max(5, Math.Ceiling(telemetryMs / 1000d) * 2 + 5));
}

// Every session owns a fixed config, node manager and workers. No worker ever gets
// rebound to another IP/name, even when the displayed table is reordered or edited.
internal sealed class CollectorRuntime(RegistryStore store, RegistryDocument document) : IAsyncDisposable, SqlRegistry.ICollectorRuntime
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<string, RobotLiveState> live = new(StringComparer.OrdinalIgnoreCase);
    private volatile RunSession? current;
    private string status = "STOPPED";
    private long generation;
    public long SessionGeneration => Interlocked.Read(ref generation);
    public RegistryDocument Document { get; private set; } = RegistryRules.Validate(document);
    public bool Running => current is not null;
    public string Status => Volatile.Read(ref status);
    public string PkiDirectory => Path.Combine(store.DirectoryPath, "pki-opcua");
    public RobotLiveState? Read(string name) => live.GetValueOrDefault(name);

    public async Task StartAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { if (current is null) await StartCore().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    public async Task StopAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { await StopCore().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    public async Task ApplyAsync(RegistryDocument candidate)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Validate and commit before disrupting a working session. Save errors
            // leave the current immutable session untouched.
            Document = store.Save(candidate);
            bool restart = current is not null;
            if (restart)
            {
                status = "APPLYING CONFIGURATION";
                await StopCore().ConfigureAwait(false);
                if (Document.Robots.Any(r => r.Enabled)) await StartCore().ConfigureAwait(false);
            }
        }
        finally { gate.Release(); }
    }

    private async Task StartCore()
    {
        status = "STARTING";
        live.Clear();
        try
        {
            var robots = CollectorConfig.FromRegistry(Document);
            bool mock = Document.Source == "demo";
            if (!mock) YmConnectReader.CheckSdk();
            var settings = new OpcUaSettings(robots, new Uri(Document.Endpoint), PkiDirectory);
            var host = await OpcUaHost.StartAsync(settings, mock).ConfigureAwait(false);
            var run = new RunSession(host);
            current = run;
            Interlocked.Increment(ref generation);
            run.Workers = robots.Devices.Select(device => Task.Run(async () =>
            {
                try
                {
                    await OpcUaRunner.RunAsync(robots, device, host.Nodes, mock, run.Cancel.Token,
                        onSample: Record, onDisconnected: Disconnected).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    run.Failure = error;
                    run.Cancel.Cancel();
                    throw;
                }
            })).ToArray();
            status = mock ? "RUNNING / LOCAL DEMO" : "RUNNING / YMCONNECT REAL";
            AppLog.Write($"[DESKTOP] {Status} | endpoint={Document.Endpoint} | robots={robots.Devices.Count}");
            _ = Observe(run);
        }
        catch (Exception error)
        {
            status = "ERROR: " + error.Message;
            AppLog.Write("[DESKTOP] " + Status);
            throw;
        }
    }

    private void Record(Device device, RobotSample sample)
    {
        bool valid = sample.Torque.Ok && sample.Torques.Length >= 6 && sample.Torques.Take(6).All(double.IsFinite);
        bool communicating = sample.Simulation?.CommunicationAvailable ?? true;
        bool connected = communicating && (sample.Torque.Ok || sample.Position.Ok || sample.State.Ok);
        var previous = live.GetValueOrDefault(device.Name!);
        live[device.Name!] = new(device.Ip, DateTime.UtcNow, sample.Torque.SampledAtUtc,
            connected, valid, valid ? sample.Torques.Take(6).ToArray() : null,
            valid ? "Torque terbaca" : "Torque unavailable: " + sample.Torque.Error,
            connected ? HomePositionObservation.FromSample(sample) : null,
            connected ? (sample.Alarm.SampledAtUtc.HasValue || sample.AlarmHistory.SampledAtUtc.HasValue
                ? ShockAlarmObservation.FromSample(sample) : previous?.Shock) : null,
            connected && sample.Position.Ok && sample.Pulses.Length >= 6 && sample.Pulses.Take(6).All(double.IsFinite)
                ? sample.Pulses.Take(6).ToArray() : null);
    }

    private void Disconnected(Device device, string reason)
    {
        // Clear displayed values as well as OPC quality; do not show old torque as current.
        live[device.Name!] = new(device.Ip, null, null, false, false, null, reason);
    }

    private async Task Observe(RunSession run)
    {
        try { await Task.WhenAll(run.Workers).ConfigureAwait(false); }
        catch (Exception error) { AppLog.Write("[DESKTOP WORKER] " + error.Message); }
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(current, run)) return;
            await StopCore().ConfigureAwait(false);
            status = "ERROR: " + (run.Failure?.Message ?? "Worker berhenti tanpa permintaan Stop.");
        }
        catch (Exception error) { status = "ERROR: " + error.Message; }
        finally { gate.Release(); }
    }

    private async Task StopCore()
    {
        var run = current;
        if (run is null) { status = "STOPPED"; live.Clear(); return; }
        status = "STOPPING";
        run.Cancel.Cancel();
        try { await Task.WhenAll(run.Workers).ConfigureAwait(false); }
        catch (Exception error) { AppLog.Write("[DESKTOP STOP] " + error.Message); }
        try { await run.Host.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            current = null;
            run.Cancel.Dispose();
            live.Clear();
            status = "STOPPED";
        }
        AppLog.Write("[DESKTOP] STOPPED; pembacaan dan koneksi sebelumnya ditutup.");
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private sealed class RunSession(OpcUaHost host)
    {
        public OpcUaHost Host { get; } = host;
        public CancellationTokenSource Cancel { get; } = new();
        public Task[] Workers { get; set; } = [];
        public Exception? Failure;
    }
}
