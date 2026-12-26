using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Server;

namespace RmsCollector;

internal sealed partial class RmsNodeManager : CustomNodeManager2
{
    public const string NamespaceUri = "urn:adm:rms:ymconnect:opcua";
    private static readonly string[] Axes = ["S", "L", "U", "R", "B", "T"];
    private static readonly string[] Counters = ["ControllerOnTime", "ServoPowerOnTimeRobot", "PlayBackTimeRobot", "MovingTimeRobot"];
    private readonly CollectorConfig config;
    private readonly bool mock;
    private readonly ConcurrentDictionary<int, RobotNodes> robots = new();
    private readonly Dictionary<string, TimeSpan> ttls;
    private FolderState? robotsFolder;
    private RobotNodes? building; // robot whose nodes are being created; only used under Lock

    // Everything one robot owns. Publishing, expiry and disconnect touch only this
    // set, so the cost of one robot does not grow with the size of the fleet.
    private sealed class RobotNodes(string path)
    {
        public string Path { get; } = path;
        public Dictionary<string, BaseDataVariableState> Values { get; } = new(StringComparer.Ordinal);
        // Measurements per stream, without constants such as units.
        public Dictionary<string, BaseDataVariableState[]> Streams { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Observed { get; } = new(StringComparer.Ordinal);
    }

    // One publish, prepared outside the address-space lock and applied in one step.
    // OPC reads wait only for the assignment, not for JSON and alarm analysis.
    private sealed class RobotUpdate(RobotNodes nodes)
    {
        private readonly List<(BaseDataVariableState Variable, object? Value, uint Quality, DateTime At)> changes = new(192);
        private readonly List<string> streams = new(12);

        public void Set(string path, object? value, uint quality, DateTime at) => changes.Add((nodes.Values[path], value, quality, at));

        public void Mark(string stream, DateTime at, bool ok)
        {
            streams.Add(stream);
            Set(nodes.Path + "/" + stream + "/ReadOk", ok, StatusCodes.Good, at);
            Set(nodes.Path + "/" + stream + "/SampledAtUtc", at, StatusCodes.Good, at);
        }

        public void Apply(ISystemContext context)
        {
            foreach (string stream in streams) nodes.Observed.Add(stream);
            foreach (var (variable, value, quality, at) in changes) Assign(context, variable, value, quality, at);
        }
    }

    public RmsNodeManager(IServerInternal server, ApplicationConfiguration configuration, CollectorConfig config, bool mock)
        : base(server, configuration, server.Telemetry.CreateLogger<RmsNodeManager>(), NamespaceUri)
    {
        this.config = config;
        this.mock = mock;
        int telemetryTtl = Math.Max(5, (int)Math.Ceiling(config.TelemetryMs / 1000d) * 2 + 5);
        var seconds = new Dictionary<string, int>
        {
            ["Telemetry"] = telemetryTtl, ["Status"] = telemetryTtl,
            ["Job"] = config.JobEverySample ? telemetryTtl : config.ExtrasSeconds * 2 + 5,
            ["Operating"] = config.OperatingSeconds * 2 + 5,
            ["Alarms"] = config.AlarmSeconds * 2 + 5,
            ["IO"] = config.ExtrasSeconds * 2 + 5,
            ["System"] = config.ExtrasSeconds * 2 + 5
        };
        if (mock) seconds["Simulation"] = telemetryTtl;
        seconds["ServoMonitor/Torque"] = telemetryTtl;
        seconds["HomePosition"] = telemetryTtl;
        ttls = seconds.ToDictionary(x => x.Key, x => TimeSpan.FromSeconds(x.Value), StringComparer.Ordinal);
    }

    public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
    {
        lock (Lock)
        {
            if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out var refs))
                externalReferences[ObjectIds.ObjectsFolder] = refs = new List<IReference>();
            var root = Folder(null, "RMS", "RMS");
            root.AddReference(ReferenceTypes.Organizes, true, ObjectIds.ObjectsFolder);
            refs.Add(new NodeStateReference(ReferenceTypes.Organizes, false, root.NodeId));
            robotsFolder = Folder(root, "RMS/Robots", "Robots");
            foreach (var device in config.Devices) CreateRobot(robotsFolder, device);
            AddPredefinedNode(SystemContext, root);
        }
    }

    // Robots can join or leave while the server keeps running. Sessions, tags and
    // controller connections of every other robot stay as they are.
    public void AddRobot(Device device)
    {
        lock (Lock)
        {
            var parent = robotsFolder ?? throw new InvalidOperationException("No RMS OPC UA address space");
            if (robots.ContainsKey(device.Id) || robots.Values.Any(r => r.Path == device.OpcPath))
                throw new InvalidOperationException("Robot already has OPC UA nodes: " + device.OpcPath);
            AddPredefinedNode(SystemContext, CreateRobot(parent, device));
            parent.ClearChangeMasks(SystemContext, false);
        }
    }

    public void RemoveRobot(int robotId)
    {
        if (!robots.TryRemove(robotId, out var nodes)) return;
        // DeleteNode takes the lock itself and may call other node managers after releasing it.
        DeleteNode(SystemContext, new NodeId(nodes.Path, NamespaceIndex));
        lock (Lock) robotsFolder?.ClearChangeMasks(SystemContext, false);
    }

    // Same robot name on another controller address: keep the nodes so that existing
    // tags continue, but mark every reading of the previous controller as bad.
    public void MoveRobot(int robotId, Device device)
    {
        lock (Lock)
        {
            if (!robots.TryGetValue(robotId, out var nodes) || nodes.Path != device.OpcPath)
                throw new InvalidOperationException("Robot has no OPC UA nodes: " + device.OpcPath);
            robots.TryRemove(robotId, out _);
            nodes.Observed.Clear();
            robots[device.Id] = nodes;
            Set(nodes, "/IpAddress", device.Ip, StatusCodes.Good, DateTime.UtcNow);
            Disconnect(device.Id, "Waiting for robot data");
        }
    }

    private FolderState CreateRobot(NodeState parent, Device device)
    {
        string path = device.OpcPath;
        var nodes = building = new RobotNodes(path);
        var robot = Folder(parent, path, device.Label);
        if (device.Name is null) Static(robot, path + "/RobotId", DataTypeIds.Int32, device.Id);
        else
        {
            Static(robot, path + "/RobotName", DataTypeIds.String, device.Name);
            Static(robot, path + "/IdentityBasis", DataTypeIds.String, "robot_name+controller_ip");
        }
        Static(robot, path + "/IpAddress", DataTypeIds.String, device.Ip);
        Static(robot, path + "/Group", DataTypeIds.String, device.Group);
        Static(robot, path + "/Simulated", DataTypeIds.Boolean, mock);
        Static(robot, path + "/Connected", DataTypeIds.Boolean, false);
        Static(robot, path + "/HasFreshTelemetry", DataTypeIds.Boolean, false);
        Static(robot, path + "/ConnectionMessage", DataTypeIds.String, "Waiting for robot data");
        if (mock)
        {
            var profile = device.MockProfile;
            var identity = Folder(robot, path + "/Identity", "Identity");
            foreach (var (name, value) in new[] { ("RobotCode", device.Name ?? profile.RobotCode), ("Name", device.Name ?? profile.Name),
                ("Model", profile.Model), ("ControllerModel", profile.ControllerModel), ("SerialNumber", profile.SerialNumber),
                ("LineName", profile.LineName), ("StationName", profile.StationName) })
                Static(identity, path + "/Identity/" + name, DataTypeIds.String, value);
            Static(identity, path + "/Identity/AxisCount", DataTypeIds.Int32, 6);
            Static(identity, path + "/Identity/Json", DataTypeIds.String, SampleJson.Json(profile.Identity(device)));
            var home = Folder(identity, path + "/Identity/ReferenceHome", "ReferenceHome");
            for (int i = 0; i < Axes.Length; i++) Static(home, path + "/Identity/ReferenceHome/" + Axes[i], DataTypeIds.Double, profile.HomePulses[i]);
            var simulation = Stream(robot, path, "Simulation");
            foreach (string name in new[] { "Phase", "HomeStatus", "Json" }) Variable(simulation, path + "/Simulation/" + name, DataTypeIds.String);
            Variable(simulation, path + "/Simulation/CycleSecond", DataTypeIds.Double);
            Variable(simulation, path + "/Simulation/CycleIndex", DataTypeIds.Int64);
            Variable(simulation, path + "/Simulation/CompletedDemoJobs", DataTypeIds.Int64);
            Variable(simulation, path + "/Simulation/CommunicationAvailable", DataTypeIds.Boolean);
        }

        var telemetry = Stream(robot, path, "Telemetry");
        Variable(telemetry, path + "/Telemetry/SessionId", DataTypeIds.String);
        Variable(telemetry, path + "/Telemetry/Sequence", DataTypeIds.Int64);
        Variable(telemetry, path + "/Telemetry/SnapshotJson", DataTypeIds.String);
        var torque = Folder(telemetry, path + "/Telemetry/Torque", "Torque");
        var pulse = Folder(telemetry, path + "/Telemetry/Pulse", "Pulse");
        Static(torque, path + "/Telemetry/Torque/Unit", DataTypeIds.String, TorqueMagnitude.Unit);
        Static(pulse, path + "/Telemetry/Pulse/Unit", DataTypeIds.String, "pulses");
        foreach (string axis in Axes)
        {
            Variable(torque, path + "/Telemetry/Torque/" + axis, DataTypeIds.Double);
            Variable(pulse, path + "/Telemetry/Pulse/" + axis, DataTypeIds.Double);
        }
        foreach (var (kind, folder) in new[] { ("Pulse", pulse), ("Torque", torque) })
        {
            Variable(folder, path + "/Telemetry/" + kind + "/ReadOk", DataTypeIds.Boolean);
            Variable(folder, path + "/Telemetry/" + kind + "/StatusCode", DataTypeIds.Int32);
        }
        var status = Stream(robot, path, "Status");
        foreach (string name in new[] { "Running", "ServoOn", "Alarming", "Hold", "Error" })
            Variable(status, path + "/Status/" + name, DataTypeIds.Boolean);
        foreach (string name in new[] { "ControlMode", "CycleMode" })
            Variable(status, path + "/Status/" + name, DataTypeIds.String);
        var job = Stream(robot, path, "Job");
        Variable(job, path + "/Job/Name", DataTypeIds.String);
        foreach (string name in new[] { "Line", "Step" }) Variable(job, path + "/Job/" + name, DataTypeIds.Int32);
        Variable(job, path + "/Job/SpeedOverridePercent", DataTypeIds.Double);
        Variable(job, path + "/Job/ReadAtUtc", DataTypeIds.DateTime);
        Variable(job, path + "/Job/ReadStatus", DataTypeIds.String);
        Static(job, path + "/Job/Task", DataTypeIds.String, "Master");
        Static(job, path + "/Job/OemDiagnosisAvailable", DataTypeIds.Boolean, false);
        var operating = Stream(robot, path, "Operating");
        foreach (string type in Counters)
        {
            var counter = Folder(operating, path + "/Operating/" + type, type);
            Variable(counter, path + "/Operating/" + type + "/Seconds", DataTypeIds.Int64);
            Variable(counter, path + "/Operating/" + type + "/Hours", DataTypeIds.Double);
            Variable(counter, path + "/Operating/" + type + "/ReadOk", DataTypeIds.Boolean);
        }
        var homePosition = Stream(robot, path, "HomePosition");
        Variable(homePosition, path + "/HomePosition/ZeroPulse", DataTypeIds.Boolean);
        Variable(homePosition, path + "/HomePosition/WorkHomeAreaSignal", DataTypeIds.Boolean);
        Variable(homePosition, path + "/HomePosition/SignalReadOk", DataTypeIds.Boolean);
        Variable(homePosition, path + "/HomePosition/SignalStatusCode", DataTypeIds.Int32);
        Static(homePosition, path + "/HomePosition/SignalAddress", DataTypeIds.String, "50157 (cube 64; verify locally)");
        var alarms = Stream(robot, path, "Alarms");
        Variable(alarms, path + "/Alarms/Collision4315Active", DataTypeIds.Boolean);
        Variable(alarms, path + "/Alarms/Collision4315HistoryCount", DataTypeIds.Int32);
        Variable(alarms, path + "/Alarms/ActiveCount", DataTypeIds.Int32);
        Variable(alarms, path + "/Alarms/ActiveJson", DataTypeIds.String);
        Variable(alarms, path + "/Alarms/HistoryJson", DataTypeIds.String);
        Variable(alarms, path + "/Alarms/HistoryReadOk", DataTypeIds.Boolean);
        var io = Stream(robot, path, "IO");
        Variable(io, path + "/IO/Json", DataTypeIds.String);
        foreach (int address in device.Io) Variable(io, path + "/IO/Byte" + address, DataTypeIds.Int32);
        var system = Stream(robot, path, "System");
        Variable(system, path + "/System/Json", DataTypeIds.String);
        CreateServoMonitor(robot, path);
        CreateAxisAlarms(alarms, path);
        foreach (string stream in ttls.Keys)
        {
            string prefix = path + "/" + stream + "/";
            nodes.Streams[stream] = nodes.Values.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal) && !IsConstant(x.Key))
                .Select(x => x.Value).ToArray();
        }
        robots[device.Id] = nodes;
        building = null;
        return robot;
    }

    private FolderState Stream(NodeState parent, string path, string name)
    {
        var stream = Folder(parent, path + "/" + name, name);
        Variable(stream, path + "/" + name + "/ReadOk", DataTypeIds.Boolean);
        Variable(stream, path + "/" + name + "/SampledAtUtc", DataTypeIds.DateTime);
        return stream;
    }

    private FolderState Folder(NodeState? parent, string path, string name)
    {
        var folder = new FolderState(parent)
        {
            NodeId = new NodeId(path, NamespaceIndex), BrowseName = new QualifiedName(name, NamespaceIndex),
            DisplayName = name, SymbolicName = name, ReferenceTypeId = ReferenceTypeIds.Organizes,
            TypeDefinitionId = ObjectTypeIds.FolderType, WriteMask = AttributeWriteMask.None, UserWriteMask = AttributeWriteMask.None
        };
        parent?.AddChild(folder);
        return folder;
    }

    private void Static(NodeState parent, string path, NodeId type, object value)
    {
        Assign(SystemContext, Variable(parent, path, type), value, StatusCodes.Good, DateTime.UtcNow);
    }

    private BaseDataVariableState Variable(NodeState parent, string path, NodeId type)
    {
        string name = path[(path.LastIndexOf('/') + 1)..];
        var variable = new BaseDataVariableState(parent)
        {
            NodeId = new NodeId(path, NamespaceIndex), BrowseName = new QualifiedName(name, NamespaceIndex),
            DisplayName = name, SymbolicName = name, ReferenceTypeId = ReferenceTypeIds.HasComponent,
            TypeDefinitionId = VariableTypeIds.BaseDataVariableType, DataType = type, ValueRank = ValueRanks.Scalar,
            AccessLevel = AccessLevels.CurrentRead, UserAccessLevel = AccessLevels.CurrentRead,
            WriteMask = AttributeWriteMask.None, UserWriteMask = AttributeWriteMask.None,
            Historizing = false, MinimumSamplingInterval = 500,
            StatusCode = StatusCodes.BadWaitingForInitialData, Timestamp = DateTime.UtcNow
        };
        parent.AddChild(variable);
        building!.Values.Add(path, variable);
        return variable;
    }

    private static void Assign(ISystemContext context, BaseDataVariableState variable, object? value, uint quality, DateTime at)
    {
        variable.Value = value;
        variable.StatusCode = quality;
        variable.Timestamp = at;
        variable.ClearChangeMasks(context, false);
    }

    private void Set(RobotNodes nodes, string name, object? value, uint quality, DateTime at) =>
        Assign(SystemContext, nodes.Values[nodes.Path + name], value, quality, at);

    private uint Quality(bool valid) => !valid ? StatusCodes.BadNoCommunication
        : mock ? StatusCodes.UncertainSubstituteValue : StatusCodes.Good;

    private static DateTime Stamp(DateTime? readAt, DateTime fallback) => (readAt ?? fallback).ToUniversalTime();

    public void Publish(Device device, RobotSample sample, string session, long sequence, DateTime at, bool operating, bool alarms, bool extras)
    {
        if (!robots.TryGetValue(device.Id, out var nodes)) return; // Robot left while its last read was finishing.
        var update = new RobotUpdate(nodes);
        string p = device.OpcPath;
        if (alarms) sample.AxisAlarms = AnalyzeAxisAlarms(device, sample, at);
        DateTime pulseAt = Stamp(sample.Position.SampledAtUtc, at), torqueAt = Stamp(sample.Torque.SampledAtUtc, at);
        DateTime stateAt = Stamp(sample.State.SampledAtUtc, at);
        PublishServoMonitor(update, device, sample, at);
        var homePosition = HomePositionObservation.FromSample(sample);
        DateTime signalAt = Stamp(homePosition.SignalRead.SampledAtUtc, at);
        update.Mark("HomePosition", pulseAt > signalAt ? pulseAt : signalAt,
            homePosition.ZeroPulse.HasValue || homePosition.WorkHomeAreaSignal.HasValue);
        update.Set(p + "/HomePosition/ZeroPulse", homePosition.ZeroPulse, Quality(homePosition.ZeroPulse.HasValue), pulseAt);
        update.Set(p + "/HomePosition/WorkHomeAreaSignal", homePosition.WorkHomeAreaSignal,
            Quality(homePosition.SignalRead.Ok && homePosition.WorkHomeAreaSignal.HasValue), signalAt);
        update.Set(p + "/HomePosition/SignalReadOk", homePosition.SignalRead.Ok, StatusCodes.Good, signalAt);
        update.Set(p + "/HomePosition/SignalStatusCode", homePosition.SignalRead.Code, StatusCodes.Good, signalAt);
        bool communicating = sample.Simulation?.CommunicationAvailable ?? true;
        update.Set(p + "/Connected", communicating, StatusCodes.Good, at);
        update.Set(p + "/ConnectionMessage", mock ? "SIMULATED: " + (sample.Simulation?.Phase ?? "data") : "YMConnect connected", StatusCodes.Good, at);
        if (mock && sample.Simulation is { } simulation)
        {
            update.Mark("Simulation", at, true);
            update.Set(p + "/Simulation/Phase", simulation.Phase, Quality(true), at);
            update.Set(p + "/Simulation/HomeStatus", simulation.HomeStatus, Quality(true), at);
            update.Set(p + "/Simulation/CycleSecond", simulation.PhaseSecond, Quality(true), at);
            update.Set(p + "/Simulation/CycleIndex", simulation.CycleIndex, Quality(true), at);
            update.Set(p + "/Simulation/CompletedDemoJobs", simulation.CompletedJobs, Quality(true), at);
            update.Set(p + "/Simulation/CommunicationAvailable", simulation.CommunicationAvailable, Quality(true), at);
            update.Set(p + "/Simulation/Json", SampleJson.Json(simulation.Payload()), Quality(true), at);
        }
        bool torqueOk = sample.Torque.Ok && sample.Torques.Length >= 6 && sample.Torques.Take(6).All(double.IsFinite);
        bool pulseOk = sample.Position.Ok && sample.Pulses.Length >= 6 && sample.Pulses.Take(6).All(double.IsFinite);
        update.Mark("Telemetry", pulseAt > torqueAt ? pulseAt : torqueAt, torqueOk || pulseOk);
        update.Set(p + "/HasFreshTelemetry", torqueOk || pulseOk, StatusCodes.Good, at);
        foreach (var (name, read, valid, readAt) in new[] { ("Pulse", sample.Position, pulseOk, pulseAt), ("Torque", sample.Torque, torqueOk, torqueAt) })
        {
            update.Set(p + "/Telemetry/" + name + "/ReadOk", valid, StatusCodes.Good, readAt);
            update.Set(p + "/Telemetry/" + name + "/StatusCode", read.Code, StatusCodes.Good, readAt);
        }
        for (int i = 0; i < Axes.Length; i++)
        {
            update.Set(p + "/Telemetry/Torque/" + Axes[i], torqueOk ? sample.Torques[i] : null, Quality(torqueOk), torqueAt);
            update.Set(p + "/Telemetry/Pulse/" + Axes[i], pulseOk ? sample.Pulses[i] : null, Quality(pulseOk), pulseAt);
        }
        // Self-contained representation; independent SDK reads are not atomic.
        if (torqueOk == sample.Torque.Ok && pulseOk == sample.Position.Ok)
            update.Set(p + "/Telemetry/SnapshotJson", SampleJson.Snapshot(device, session, sequence, at.ToString("O"), sample, mock), Quality(torqueOk || pulseOk), at);
        else update.Set(p + "/Telemetry/SnapshotJson", null, StatusCodes.BadDecodingError, at);
        update.Set(p + "/Telemetry/SessionId", session, StatusCodes.Good, at);
        update.Set(p + "/Telemetry/Sequence", sequence, StatusCodes.Good, at);
        update.Mark("Status", stateAt, sample.State.Ok);
        var state = JsonSerializer.SerializeToElement(sample.StateData);
        foreach (var (tag, key) in new[] { ("Running", "running"), ("ServoOn", "servo_on"), ("Alarming", "alarm"), ("Hold", "hold"), ("Error", "error") })
            update.Set(p + "/Status/" + tag, sample.State.Ok ? Bool(state, key) : null, Quality(sample.State.Ok && Bool(state, key) is not null), stateAt);
        foreach (var (tag, key) in new[] { ("ControlMode", "control_mode"), ("CycleMode", "cycle_mode") })
            update.Set(p + "/Status/" + tag, sample.State.Ok ? Text(state, key) : null, Quality(sample.State.Ok && Text(state, key) is not null), stateAt);

        if (sample.JobReadAt is not null)
        {
            var job = JsonSerializer.SerializeToElement(JobMonitorEvidence.FromSample(sample, mock));
            bool ok = Bool(job, "read_ok") == true;
            DateTime readAt = DateTime.Parse(sample.JobReadAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            update.Mark("Job", readAt, ok);
            update.Set(p + "/Job/ReadAtUtc", readAt, StatusCodes.Good, readAt);
            update.Set(p + "/Job/ReadStatus", Text(job, "read_status"), StatusCodes.Good, readAt);
            update.Set(p + "/Job/Name", ok ? Text(job, "job_name") : null, Quality(ok), readAt);
            foreach (var (tag, key) in new[] { ("Line", "line"), ("Step", "step") })
                update.Set(p + "/Job/" + tag, ok ? Integer(job, key) : null, Quality(ok && Integer(job, key) is not null), readAt);
            update.Set(p + "/Job/SpeedOverridePercent", ok ? Number(job, "speed_override_percent") : null, Quality(ok && Number(job, "speed_override_percent") is not null), readAt);
        }
        if (operating)
        {
            DateTime latest = sample.OperatingReadings.Select(r => Stamp(r.Result.SampledAtUtc, at)).DefaultIfEmpty(at).Max();
            update.Mark("Operating", latest, sample.OperatingReadings.Count == Counters.Length && sample.OperatingReadings.All(r => r.Result.Ok));
            foreach (string type in Counters)
            {
                var counter = sample.OperatingReadings.FirstOrDefault(r => r.Type == type);
                bool ok = counter?.Result.Ok == true && counter.Seconds is >= 0;
                DateTime readAt = Stamp(counter?.Result.SampledAtUtc, at);
                string path = p + "/Operating/" + type;
                update.Set(path + "/ReadOk", ok, StatusCodes.Good, readAt);
                update.Set(path + "/Seconds", ok ? counter!.Seconds : null, Quality(ok), readAt);
                update.Set(path + "/Hours", ok ? counter!.Seconds / 3600d : null, Quality(ok), readAt);
            }
        }
        if (alarms)
        {
            DateTime activeAt = Stamp(sample.Alarm.SampledAtUtc, at), historyAt = Stamp(sample.AlarmHistory.SampledAtUtc, at);
            update.Mark("Alarms", activeAt, sample.Alarm.Ok);
            update.Set(p + "/Alarms/ActiveCount", sample.Alarm.Ok ? sample.ActiveAlarmCount : null, Quality(sample.Alarm.Ok && sample.ActiveAlarmCount is not null), activeAt);
            update.Set(p + "/Alarms/ActiveJson", sample.Alarm.Ok ? SampleJson.Json(sample.ActiveAlarms) : null, Quality(sample.Alarm.Ok), activeAt);
            update.Set(p + "/Alarms/HistoryReadOk", sample.AlarmHistory.Ok, StatusCodes.Good, historyAt);
            update.Set(p + "/Alarms/HistoryJson", sample.AlarmHistoryData is null ? null : SampleJson.Json(sample.AlarmHistoryData), Quality(sample.AlarmHistory.Ok), historyAt);
            var shock = ShockAlarmObservation.FromSample(sample);
            update.Set(p + "/Alarms/Collision4315Active", shock.Active4315, Quality(shock.Active4315.HasValue), activeAt);
            update.Set(p + "/Alarms/Collision4315HistoryCount", shock.History4315Count, Quality(shock.History4315Count.HasValue), historyAt);
            PublishAxisAlarms(update, device, sample.AxisAlarms!);
        }
        if (extras)
        {
            DateTime ioAt = Stamp(sample.Io.SampledAtUtc, at), systemAt = Stamp(sample.SystemReadAtUtc, at);
            update.Mark("IO", ioAt, sample.Io.Ok);
            update.Set(p + "/IO/Json", sample.IoData is null ? null : SampleJson.Json(sample.IoData), Quality(sample.Io.Ok), ioAt);
            var io = JsonSerializer.SerializeToElement(sample.IoData);
            foreach (int address in device.Io)
            {
                int? value = IoByte(io, address);
                DateTime readAt = DateTime.TryParse(Text(Get(io, address.ToString(CultureInfo.InvariantCulture)), "sampled_at"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var valueAt) ? valueAt : ioAt;
                update.Set(p + "/IO/Byte" + address, value, Quality(value.HasValue), readAt);
            }
            var system = JsonSerializer.SerializeToElement(sample.SystemInfoData);
            bool systemOk = mock ? sample.SystemInfoData is not null : Bool(Get(system, "robot_r1"), "read_ok") == true;
            update.Mark("System", systemAt, systemOk);
            update.Set(p + "/System/Json", sample.SystemInfoData is null ? null : SampleJson.Json(sample.SystemInfoData), Quality(systemOk), systemAt);
        }
        lock (Lock)
        {
            update.Apply(SystemContext);
            // A slow auxiliary call must not make earlier axis reads look fresh.
            Expire(nodes, DateTime.UtcNow);
        }
    }

    public void Disconnect(int robotId, string message)
    {
        lock (Lock)
        {
            if (!robots.TryGetValue(robotId, out var nodes)) return;
            foreach (var stream in nodes.Streams.Values) Invalidate(stream, StatusCodes.BadNoCommunication);
            Set(nodes, "/Connected", false, StatusCodes.Good, DateTime.UtcNow);
            Set(nodes, "/HasFreshTelemetry", false, StatusCodes.Good, DateTime.UtcNow);
            Set(nodes, "/ConnectionMessage", message, StatusCodes.Good, DateTime.UtcNow);
        }
    }

    public void Expire(DateTime now)
    {
        // Release the lock between robots so OPC reads can run in between.
        foreach (var nodes in robots.Values)
            lock (Lock) Expire(nodes, now);
    }

    private void Expire(RobotNodes nodes, DateTime now)
    {
        foreach (string stream in nodes.Observed)
        {
            TimeSpan ttl = ttls[stream];
            foreach (var variable in nodes.Streams[stream])
            {
                if (now - variable.Timestamp <= ttl || StatusCode.IsBad(variable.StatusCode)) continue;
                variable.StatusCode = StatusCodes.BadNoCommunication;
                variable.ClearChangeMasks(SystemContext, false);
            }
        }
        if (!nodes.Observed.Contains("Telemetry")) return;
        string p = nodes.Path;
        var pulse = nodes.Values[p + "/Telemetry/Pulse/S"];
        var torque = nodes.Values[p + "/Telemetry/Torque/S"];
        bool fresh = !StatusCode.IsBad(pulse.StatusCode) || !StatusCode.IsBad(torque.StatusCode);
        if (!Equals(nodes.Values[p + "/HasFreshTelemetry"].Value, fresh))
            Set(nodes, "/HasFreshTelemetry", fresh, StatusCodes.Good, now);
        if (!fresh && Equals(nodes.Values[p + "/Connected"].Value, true))
        {
            Set(nodes, "/Connected", false, StatusCodes.Good, now);
            Set(nodes, "/ConnectionMessage", "Telemetry stale or unavailable", StatusCodes.Good, now);
        }
        var snapshot = nodes.Values[p + "/Telemetry/SnapshotJson"];
        bool staleAxis = now - pulse.Timestamp > ttls["Telemetry"] || now - torque.Timestamp > ttls["Telemetry"];
        if ((!fresh || staleAxis) && !StatusCode.IsBad(snapshot.StatusCode))
        {
            snapshot.StatusCode = StatusCodes.BadNoCommunication;
            snapshot.ClearChangeMasks(SystemContext, false);
        }
    }

    private static bool IsConstant(string path) => path.EndsWith("/Unit", StringComparison.Ordinal) ||
        path.EndsWith("/SignalAddress", StringComparison.Ordinal) || path.EndsWith("/Task", StringComparison.Ordinal) || path.EndsWith("/OemDiagnosisAvailable", StringComparison.Ordinal);

    private void Invalidate(BaseDataVariableState[] variables, uint quality)
    {
        foreach (var variable in variables)
        {
            // Keep the old source timestamp so old data cannot look newly sampled.
            variable.StatusCode = quality;
            variable.ClearChangeMasks(SystemContext, false);
        }
    }

    private static JsonElement Get(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var found) ? found : default;
    private static string? Text(JsonElement value, string key) => Get(value, key) is var item && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    private static bool? Bool(JsonElement value, string key) => Get(value, key).ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
    private static int? Integer(JsonElement value, string key) => Get(value, key) is var item && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int n) ? n : null;
    private static double? Number(JsonElement value, string key) => Get(value, key) is var item && item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double n) && double.IsFinite(n) ? n : null;
    private static int? IoByte(JsonElement io, int address)
    {
        string key = address.ToString(CultureInfo.InvariantCulture);
        var value = Get(io, key);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int direct) && direct is >= 0 and <= 255) return direct;
        if (Bool(value, "read_ok") == true && Text(value, "sdk_raw_text") is string bits && bits.Length == 8 && bits.All(c => c is '0' or '1')) return Convert.ToInt32(bits, 2);
        return null;
    }
}
