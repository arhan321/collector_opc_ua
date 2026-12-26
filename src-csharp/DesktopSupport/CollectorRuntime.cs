using System.Collections.Concurrent;

namespace RmsCollector.DesktopSupport;

internal sealed record RobotLiveState(string Ip, DateTime? LastReadUtc, DateTime? TorqueAtUtc,
    bool Connected, bool TorqueOk, double[]? Torques, string Message,
    HomePositionObservation? Home = null, ShockAlarmObservation? Shock = null, double[]? Pulses = null)
{
    internal static TimeSpan FreshnessWindow(int telemetryMs) =>
        TimeSpan.FromSeconds(Math.Max(5, Math.Ceiling(telemetryMs / 1000d) * 2 + 5));
}

// Every session owns a node manager and one worker per robot. Robots may join or leave a
// running session, but no worker ever gets rebound to another IP/name: a changed robot
// gets a new worker, even when the displayed table is reordered or edited.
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
            // leave the current session untouched.
            var before = Document;
            Document = store.Save(candidate);
            if (current is not { } run || await UpdateRobotsAsync(run, before, Document).ConfigureAwait(false)) return;
            status = "APPLYING CONFIGURATION";
            await StopCore().ConfigureAwait(false);
            if (Document.Robots.Any(r => r.Enabled)) await StartCore().ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    // Adding, archiving or re-addressing one robot must not interrupt the others. A full restart
    // closes every controller connection (each new one downloads two controller files) and makes
    // Ignition subscribe every tag again. Returns false when a restart is really needed.
    private async Task<bool> UpdateRobotsAsync(RunSession run, RegistryDocument before, RegistryDocument after)
    {
        if (before.Endpoint != after.Endpoint || before.Source != after.Source || before.TelemetryMs != after.TelemetryMs) return false;
        var old = before.Robots.Where(r => r.Enabled).ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
        var next = after.Robots.Where(r => r.Enabled).ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
        if (next.Count == 0) return false;
        // These change the OPC UA nodes themselves, not only the controller behind them.
        if (old.Values.Any(o => next.TryGetValue(o.Name, out var n) &&
            (n.Name != o.Name || n.Group != o.Group || !n.Io.SequenceEqual(o.Io)))) return false;
        string[] removed = old.Keys.Where(name => !next.ContainsKey(name)).ToArray();
        var added = next.Values.Where(n => !old.ContainsKey(n.Name)).ToArray();
        var moved = next.Values.Where(n => old.TryGetValue(n.Name, out var o) && o.Ip != n.Ip).ToArray();
        if (removed.Length + added.Length + moved.Length == 0) return true;
        try
        {
            // All old connections end first, so two robots may also exchange addresses.
            var leaving = removed.Concat(moved.Select(r => r.Name)).ToDictionary(name => name, name => run.Workers[name], StringComparer.OrdinalIgnoreCase);
            foreach (var worker in leaving.Values) worker.Cancel.Cancel();
            await Task.WhenAll(leaving.Values.Select(w => w.Task)).ConfigureAwait(false);
            foreach (var (name, worker) in leaving)
            {
                run.Workers.Remove(name);
                worker.Cancel.Dispose();
                live.TryRemove(name, out _);
            }
            foreach (string name in removed) run.Host.Nodes.RemoveRobot(leaving[name].Device.Id);
            var starting = new List<Device>();
            foreach (var robot in moved)
            {
                var device = CollectorConfig.Target(++run.LastSlot, robot);
                run.Host.Nodes.MoveRobot(leaving[robot.Name].Device.Id, device);
                starting.Add(device);
            }
            foreach (var robot in added)
            {
                var device = CollectorConfig.Target(++run.LastSlot, robot);
                run.Host.Nodes.AddRobot(device);
                starting.Add(device);
            }
            StartWorkers(run, starting);
        }
        catch (Exception error)
        {
            AppLog.Write($"[DESKTOP] Perubahan robot tidak dapat diterapkan langsung ({error.GetType().Name}: {error.Message}); sesi dimulai ulang.");
            return false;
        }
        static string Names(IReadOnlyCollection<string> names) => names.Count == 0 ? "-" : string.Join(", ", names.Take(10)) + (names.Count > 10 ? $", dan {names.Count - 10} lainnya" : "");
        AppLog.Write($"[DESKTOP] Robot diperbarui tanpa menghentikan yang lain | masuk: {Names(added.Select(r => r.Name).ToArray())} | keluar: {Names(removed)} | ganti IP: {Names(moved.Select(r => r.Name).ToArray())} | total {run.Workers.Count}");
        return true;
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
            var run = new RunSession(host, robots, mock) { LastSlot = robots.Devices.Count };
            current = run;
            Interlocked.Increment(ref generation);
            StartWorkers(run, robots.Devices);
            status = mock ? "RUNNING / LOCAL DEMO" : "RUNNING / YMCONNECT REAL";
            AppLog.Write($"[DESKTOP] {Status} | endpoint={Document.Endpoint} | robots={robots.Devices.Count}");
            _ = Observe(run);
        }
        catch (Exception error)
        {
            if (current is not null) await StopCore().ConfigureAwait(false);
            status = "ERROR: " + error.Message;
            AppLog.Write("[DESKTOP] " + Status);
            throw;
        }
    }

    private void StartWorkers(RunSession run, IReadOnlyList<Device> devices)
    {
        for (int i = 0; i < devices.Count; i++)
        {
            var device = devices[i];
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(run.Cancel.Token);
            var work = OpcUaRunner.RunAsync(run.Config, device, run.Host.Nodes, run.Mock, cancel.Token, onSample: Record,
                onDisconnected: Disconnected, startDelay: OpcUaRunner.StartDelay(i, devices.Count, run.Config.TelemetryMs));
            run.Workers.Add(device.Name!, new Worker(device, cancel, Watch(run, work)));
        }
    }

    private static async Task Watch(RunSession run, Task work)
    {
        try { await work.ConfigureAwait(false); }
        catch (Exception error) { run.Ended.TrySetResult(error); }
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
        // Readers handle their own errors. Only a worker that could not run at all ends the session.
        if (await run.Ended.Task.ConfigureAwait(false) is not { } failure) return;
        AppLog.Write("[DESKTOP WORKER] " + failure.Message);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(current, run)) return;
            await StopCore().ConfigureAwait(false);
            status = "ERROR: " + failure.Message;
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
        await Task.WhenAll(run.Workers.Values.Select(w => w.Task)).ConfigureAwait(false);
        run.Ended.TrySetResult(null);
        try { await run.Host.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            current = null;
            foreach (var worker in run.Workers.Values) worker.Cancel.Dispose();
            run.Cancel.Dispose();
            live.Clear();
            status = "STOPPED";
        }
        AppLog.Write("[DESKTOP] STOPPED; pembacaan dan koneksi sebelumnya ditutup.");
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private sealed record Worker(Device Device, CancellationTokenSource Cancel, Task Task);

    private sealed class RunSession(OpcUaHost host, CollectorConfig config, bool mock)
    {
        public OpcUaHost Host { get; } = host;
        public CollectorConfig Config { get; } = config;
        public bool Mock { get; } = mock;
        public CancellationTokenSource Cancel { get; } = new();
        // Changed only while holding the runtime gate.
        public Dictionary<string, Worker> Workers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int LastSlot { get; set; }
        // Null: stopped on request. Otherwise the error that ended the session.
        public TaskCompletionSource<Exception?> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
