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
    private readonly Dictionary<string, BaseDataVariableState> values = [];
    private readonly Dictionary<(int Robot, string Stream), DateTime> observed = [];
    private readonly Dictionary<string, int> ttls;

    public RmsNodeManager(IServerInternal server, ApplicationConfiguration configuration, CollectorConfig config, bool mock)
        : base(server, configuration, server.Telemetry.CreateLogger<RmsNodeManager>(), NamespaceUri)
    {
        this.config = config;
        this.mock = mock;
        int telemetryTtl = Math.Max(5, (int)Math.Ceiling(config.TelemetryMs / 1000d) * 2 + 5);
        ttls = new Dictionary<string, int>
        {
            ["Telemetry"] = telemetryTtl, ["Status"] = telemetryTtl,
            ["Job"] = config.JobEverySample ? telemetryTtl : config.ExtrasSeconds * 2 + 5,
            ["Operating"] = config.OperatingSeconds * 2 + 5,
            ["Alarms"] = config.AlarmSeconds * 2 + 5,
            ["IO"] = config.ExtrasSeconds * 2 + 5,
            ["System"] = config.ExtrasSeconds * 2 + 5
        };
        if (mock) ttls["Simulation"] = telemetryTtl;
        ttls["ServoMonitor/Torque"] = telemetryTtl;
        ttls["HomePosition"] = telemetryTtl;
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
            var robots = Folder(root, "RMS/Robots", "Robots");
            foreach (var device in config.Devices) CreateRobot(robots, device);
            AddPredefinedNode(SystemContext, root);
        }
    }

    private void CreateRobot(NodeState parent, Device device)
    {
        string path = device.OpcPath;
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
        Variable(parent, path, type);
        Set(path, value, StatusCodes.Good, DateTime.UtcNow);
    }

    private void Variable(NodeState parent, string path, NodeId type)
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
        values.Add(path, variable);
    }

    private void Set(string path, object? value, uint quality, DateTime at)
    {
        var variable = values[path];
        variable.Value = value;
        variable.StatusCode = quality;
        variable.Timestamp = at;
        variable.ClearChangeMasks(SystemContext, false);
    }

    private uint Quality(bool valid) => !valid ? StatusCodes.BadNoCommunication
        : mock ? StatusCodes.UncertainSubstituteValue : StatusCodes.Good;

    private string PathForSlot(int id) => config.Devices.Single(d => d.Id == id).OpcPath;

    private void Mark(int id, string stream, DateTime at, bool ok)
    {
        string path = PathForSlot(id) + "/" + stream;
        observed[(id, stream)] = at;
        Set(path + "/ReadOk", ok, StatusCodes.Good, at);
        Set(path + "/SampledAtUtc", at, StatusCodes.Good, at);
    }

    private static DateTime Stamp(DateTime? readAt, DateTime fallback) => (readAt ?? fallback).ToUniversalTime();

    public void Publish(Device device, RobotSample sample, string session, long sequence, DateTime at, bool operating, bool alarms, bool extras)
    {
        lock (Lock)
        {
            string p = device.OpcPath;
            if (alarms) sample.AxisAlarms = AnalyzeAxisAlarms(device, sample, at);
            DateTime pulseAt = Stamp(sample.Position.SampledAtUtc, at), torqueAt = Stamp(sample.Torque.SampledAtUtc, at);
            DateTime stateAt = Stamp(sample.State.SampledAtUtc, at);
            PublishServoMonitor(device, sample, at);
            var homePosition = HomePositionObservation.FromSample(sample);
            DateTime signalAt = Stamp(homePosition.SignalRead.SampledAtUtc, at);
            Mark(device.Id, "HomePosition", pulseAt > signalAt ? pulseAt : signalAt,
                homePosition.ZeroPulse.HasValue || homePosition.WorkHomeAreaSignal.HasValue);
            Set(p + "/HomePosition/ZeroPulse", homePosition.ZeroPulse, Quality(homePosition.ZeroPulse.HasValue), pulseAt);
            Set(p + "/HomePosition/WorkHomeAreaSignal", homePosition.WorkHomeAreaSignal,
                Quality(homePosition.SignalRead.Ok && homePosition.WorkHomeAreaSignal.HasValue), signalAt);
            Set(p + "/HomePosition/SignalReadOk", homePosition.SignalRead.Ok, StatusCodes.Good, signalAt);
            Set(p + "/HomePosition/SignalStatusCode", homePosition.SignalRead.Code, StatusCodes.Good, signalAt);
            bool communicating = sample.Simulation?.CommunicationAvailable ?? true;
            Set(p + "/Connected", communicating, StatusCodes.Good, at);
            Set(p + "/ConnectionMessage", mock ? "SIMULATED: " + (sample.Simulation?.Phase ?? "data") : "YMConnect connected", StatusCodes.Good, at);
            if (mock && sample.Simulation is { } simulation)
            {
                Mark(device.Id, "Simulation", at, true);
                Set(p + "/Simulation/Phase", simulation.Phase, Quality(true), at);
                Set(p + "/Simulation/HomeStatus", simulation.HomeStatus, Quality(true), at);
                Set(p + "/Simulation/CycleSecond", simulation.PhaseSecond, Quality(true), at);
                Set(p + "/Simulation/CycleIndex", simulation.CycleIndex, Quality(true), at);
                Set(p + "/Simulation/CompletedDemoJobs", simulation.CompletedJobs, Quality(true), at);
                Set(p + "/Simulation/CommunicationAvailable", simulation.CommunicationAvailable, Quality(true), at);
                Set(p + "/Simulation/Json", SampleJson.Json(simulation.Payload()), Quality(true), at);
            }
            bool torqueOk = sample.Torque.Ok && sample.Torques.Length >= 6 && sample.Torques.Take(6).All(double.IsFinite);
            bool pulseOk = sample.Position.Ok && sample.Pulses.Length >= 6 && sample.Pulses.Take(6).All(double.IsFinite);
            Mark(device.Id, "Telemetry", pulseAt > torqueAt ? pulseAt : torqueAt, torqueOk || pulseOk);
            Set(p + "/HasFreshTelemetry", torqueOk || pulseOk, StatusCodes.Good, at);
            foreach (var (name, read, valid, readAt) in new[] { ("Pulse", sample.Position, pulseOk, pulseAt), ("Torque", sample.Torque, torqueOk, torqueAt) })
            {
                Set(p + "/Telemetry/" + name + "/ReadOk", valid, StatusCodes.Good, readAt);
                Set(p + "/Telemetry/" + name + "/StatusCode", read.Code, StatusCodes.Good, readAt);
            }
            for (int i = 0; i < Axes.Length; i++)
            {
                Set(p + "/Telemetry/Torque/" + Axes[i], torqueOk ? sample.Torques[i] : null, Quality(torqueOk), torqueAt);
                Set(p + "/Telemetry/Pulse/" + Axes[i], pulseOk ? sample.Pulses[i] : null, Quality(pulseOk), pulseAt);
            }
            // Self-contained representation; independent SDK reads are not atomic.
            if (torqueOk == sample.Torque.Ok && pulseOk == sample.Position.Ok)
                Set(p + "/Telemetry/SnapshotJson", SampleJson.Snapshot(device, session, sequence, at.ToString("O"), sample, mock), Quality(torqueOk || pulseOk), at);
            else Set(p + "/Telemetry/SnapshotJson", null, StatusCodes.BadDecodingError, at);
            Set(p + "/Telemetry/SessionId", session, StatusCodes.Good, at);
            Set(p + "/Telemetry/Sequence", sequence, StatusCodes.Good, at);
            Mark(device.Id, "Status", stateAt, sample.State.Ok);
            var state = JsonSerializer.SerializeToElement(sample.StateData);
            foreach (var (tag, key) in new[] { ("Running", "running"), ("ServoOn", "servo_on"), ("Alarming", "alarm"), ("Hold", "hold"), ("Error", "error") })
                Set(p + "/Status/" + tag, sample.State.Ok ? Bool(state, key) : null, Quality(sample.State.Ok && Bool(state, key) is not null), stateAt);
            foreach (var (tag, key) in new[] { ("ControlMode", "control_mode"), ("CycleMode", "cycle_mode") })
                Set(p + "/Status/" + tag, sample.State.Ok ? Text(state, key) : null, Quality(sample.State.Ok && Text(state, key) is not null), stateAt);

            if (sample.JobReadAt is not null)
            {
                var job = JsonSerializer.SerializeToElement(JobMonitorEvidence.FromSample(sample, mock));
                bool ok = Bool(job, "read_ok") == true;
                DateTime readAt = DateTime.Parse(sample.JobReadAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                Mark(device.Id, "Job", readAt, ok);
                Set(p + "/Job/ReadAtUtc", readAt, StatusCodes.Good, readAt);
                Set(p + "/Job/ReadStatus", Text(job, "read_status"), StatusCodes.Good, readAt);
                Set(p + "/Job/Name", ok ? Text(job, "job_name") : null, Quality(ok), readAt);
                foreach (var (tag, key) in new[] { ("Line", "line"), ("Step", "step") })
                    Set(p + "/Job/" + tag, ok ? Integer(job, key) : null, Quality(ok && Integer(job, key) is not null), readAt);
                Set(p + "/Job/SpeedOverridePercent", ok ? Number(job, "speed_override_percent") : null, Quality(ok && Number(job, "speed_override_percent") is not null), readAt);
            }
            if (operating)
            {
                DateTime latest = sample.OperatingReadings.Select(r => Stamp(r.Result.SampledAtUtc, at)).DefaultIfEmpty(at).Max();
                Mark(device.Id, "Operating", latest, sample.OperatingReadings.Count == Counters.Length && sample.OperatingReadings.All(r => r.Result.Ok));
                foreach (string type in Counters)
                {
                    var counter = sample.OperatingReadings.FirstOrDefault(r => r.Type == type);
                    bool ok = counter?.Result.Ok == true && counter.Seconds is >= 0;
                    DateTime readAt = Stamp(counter?.Result.SampledAtUtc, at);
                    string path = p + "/Operating/" + type;
                    Set(path + "/ReadOk", ok, StatusCodes.Good, readAt);
                    Set(path + "/Seconds", ok ? counter!.Seconds : null, Quality(ok), readAt);
                    Set(path + "/Hours", ok ? counter!.Seconds / 3600d : null, Quality(ok), readAt);
                }
            }
            if (alarms)
            {
                DateTime activeAt = Stamp(sample.Alarm.SampledAtUtc, at), historyAt = Stamp(sample.AlarmHistory.SampledAtUtc, at);
                Mark(device.Id, "Alarms", activeAt, sample.Alarm.Ok);
                Set(p + "/Alarms/ActiveCount", sample.Alarm.Ok ? sample.ActiveAlarmCount : null, Quality(sample.Alarm.Ok && sample.ActiveAlarmCount is not null), activeAt);
                Set(p + "/Alarms/ActiveJson", sample.Alarm.Ok ? SampleJson.Json(sample.ActiveAlarms) : null, Quality(sample.Alarm.Ok), activeAt);
                Set(p + "/Alarms/HistoryReadOk", sample.AlarmHistory.Ok, StatusCodes.Good, historyAt);
                Set(p + "/Alarms/HistoryJson", sample.AlarmHistoryData is null ? null : SampleJson.Json(sample.AlarmHistoryData), Quality(sample.AlarmHistory.Ok), historyAt);
                var shock = ShockAlarmObservation.FromSample(sample);
                Set(p + "/Alarms/Collision4315Active", shock.Active4315, Quality(shock.Active4315.HasValue), activeAt);
                Set(p + "/Alarms/Collision4315HistoryCount", shock.History4315Count, Quality(shock.History4315Count.HasValue), historyAt);
                PublishAxisAlarms(device, sample.AxisAlarms!);
            }
            if (extras)
            {
                DateTime ioAt = Stamp(sample.Io.SampledAtUtc, at), systemAt = Stamp(sample.SystemReadAtUtc, at);
                Mark(device.Id, "IO", ioAt, sample.Io.Ok);
                Set(p + "/IO/Json", sample.IoData is null ? null : SampleJson.Json(sample.IoData), Quality(sample.Io.Ok), ioAt);
                var io = JsonSerializer.SerializeToElement(sample.IoData);
                foreach (int address in device.Io)
                {
                    int? value = IoByte(io, address);
                    DateTime readAt = DateTime.TryParse(Text(Get(io, address.ToString(CultureInfo.InvariantCulture)), "sampled_at"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var valueAt) ? valueAt : ioAt;
                    Set(p + "/IO/Byte" + address, value, Quality(value.HasValue), readAt);
                }
                var system = JsonSerializer.SerializeToElement(sample.SystemInfoData);
                bool systemOk = mock ? sample.SystemInfoData is not null : Bool(Get(system, "robot_r1"), "read_ok") == true;
                Mark(device.Id, "System", systemAt, systemOk);
                Set(p + "/System/Json", sample.SystemInfoData is null ? null : SampleJson.Json(sample.SystemInfoData), Quality(systemOk), systemAt);
            }
            // A slow auxiliary call must not make earlier axis reads look fresh.
            Expire(DateTime.UtcNow);
        }
    }

    public void Disconnect(int robotId, string message)
    {
        lock (Lock)
        {
            string prefix = PathForSlot(robotId) + "/";
            foreach (string stream in ttls.Keys) Invalidate(prefix + stream + "/", StatusCodes.BadNoCommunication);
            Set(prefix + "Connected", false, StatusCodes.Good, DateTime.UtcNow);
            Set(prefix + "HasFreshTelemetry", false, StatusCodes.Good, DateTime.UtcNow);
            Set(prefix + "ConnectionMessage", message, StatusCodes.Good, DateTime.UtcNow);
        }
    }

    public void Expire(DateTime now)
    {
        lock (Lock)
        {
            foreach (var (key, at) in observed)
            {
                string prefix = PathForSlot(key.Robot) + "/" + key.Stream + "/";
                foreach (var (path, variable) in values)
                {
                    if (!path.StartsWith(prefix, StringComparison.Ordinal) || IsConstant(path)) continue;
                    if (now - variable.Timestamp <= TimeSpan.FromSeconds(ttls[key.Stream]) ||
                        StatusCode.IsBad(variable.StatusCode)) continue;
                    variable.StatusCode = StatusCodes.BadNoCommunication;
                    variable.ClearChangeMasks(SystemContext, false);
                }
            }
            foreach (var device in config.Devices)
            {
                if (!observed.ContainsKey((device.Id, "Telemetry"))) continue;
                string p = device.OpcPath + "/";
                var pulse = values[p + "Telemetry/Pulse/S"];
                var torque = values[p + "Telemetry/Torque/S"];
                bool fresh = !StatusCode.IsBad(pulse.StatusCode) || !StatusCode.IsBad(torque.StatusCode);
                if (!Equals(values[p + "HasFreshTelemetry"].Value, fresh))
                    Set(p + "HasFreshTelemetry", fresh, StatusCodes.Good, now);
                if (!fresh && Equals(values[p + "Connected"].Value, true))
                {
                    Set(p + "Connected", false, StatusCodes.Good, now);
                    Set(p + "ConnectionMessage", "Telemetry stale or unavailable", StatusCodes.Good, now);
                }
                var snapshot = values[p + "Telemetry/SnapshotJson"];
                bool staleAxis = now - pulse.Timestamp > TimeSpan.FromSeconds(ttls["Telemetry"]) ||
                    now - torque.Timestamp > TimeSpan.FromSeconds(ttls["Telemetry"]);
                if ((!fresh || staleAxis) && !StatusCode.IsBad(snapshot.StatusCode))
                {
                    snapshot.StatusCode = StatusCodes.BadNoCommunication;
                    snapshot.ClearChangeMasks(SystemContext, false);
                }
            }
        }
    }

    private static bool IsConstant(string path) => path.EndsWith("/Unit", StringComparison.Ordinal) ||
        path.EndsWith("/SignalAddress", StringComparison.Ordinal) || path.EndsWith("/Task", StringComparison.Ordinal) || path.EndsWith("/OemDiagnosisAvailable", StringComparison.Ordinal);

    private void Invalidate(string prefix, uint quality)
    {
        foreach (var (path, variable) in values)
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal) || IsConstant(path)) continue;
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
