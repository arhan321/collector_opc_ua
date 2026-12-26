using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using YMConnect;

namespace RmsCollector;

// EACH AXIS LEVEL is shock detection evidence, independent of ReadTorqueData.
// No address is supplied by this release: controller-specific mappings must be verified.
internal sealed record ServoReadSource
{
    public string Kind { get; init; } = "";
    public ushort? Address { get; init; }
    public string? ParameterType { get; init; }
    public int? ParameterNumber { get; init; }
    public int? ParameterGroup { get; init; }
    public double Scale { get; init; } = 1;
    public string Reference => Kind == "register" ? $"YMConnect.IO.ReadRegister({Address}) x {Scale.ToString(CultureInfo.InvariantCulture)}"
        : $"YMConnect.Status.ReadSystemParam({ParameterType},{ParameterNumber},{ParameterGroup?.ToString(CultureInfo.InvariantCulture) ?? "ungrouped"}) x {Scale.ToString(CultureInfo.InvariantCulture)}";

    public void Validate()
    {
        if (!double.IsFinite(Scale) || Scale <= 0) throw new InvalidDataException("Servo monitor scale must be finite and positive.");
        if (Kind == "register")
        {
            if (Address is null || ParameterType is not null || ParameterNumber is not null || ParameterGroup is not null)
                throw new InvalidDataException("Register source requires Address only; do not mix parameter fields.");
        }
        else if (Kind == "system_parameter")
        {
            if (Address is not null || ParameterNumber is null or < 0 || !Enum.TryParse<SystemParameterType>(ParameterType, false, out var type) || !Enum.IsDefined(type))
                throw new InvalidDataException("Invalid servo monitor system parameter source.");
            bool grouped = type is SystemParameterType.S1CG or SystemParameterType.AP or SystemParameterType.SE;
            if (grouped ? ParameterGroup is null or < 1 or > 24 : ParameterGroup is not null)
                throw new InvalidDataException("S1CG/AP/SE require an explicitly verified ParameterGroup; other types are ungrouped.");
        }
        else throw new InvalidDataException("Source Kind must be register or system_parameter.");
    }
}

internal sealed record ServoMonitorMapping
{
    public string RobotName { get; init; } = "";
    public string ControllerIp { get; init; } = "";
    public string ControlGroup { get; init; } = "R1";
    public bool Enabled { get; init; }
    public bool Verified { get; init; }
    public string VerifiedBy { get; init; } = "";
    public string VerifiedAtUtc { get; init; } = "";
    public string SourceReference { get; init; } = "";
    // condition_file is the photo with COND. NO.; current is the effective CURRENT screen.
    public string LevelContext { get; init; } = "condition_file";
    public int? ConditionNumber { get; init; }
    public ServoReadSource? ConditionNumberSource { get; init; }
    public ServoReadSource? FunctionEnabledSource { get; init; }
    public Dictionary<string, ServoReadSource> MaxDisturbance { get; init; } = [];
    public Dictionary<string, ServoReadSource> DetectLevel { get; init; } = [];

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(RobotName) || !System.Net.IPAddress.TryParse(ControllerIp, out var ip) ||
            ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || ControlGroup != "R1")
            throw new InvalidDataException("Servo mapping requires a robot name, IPv4 controller identity and R1.");
        if (!Enabled || !Verified) return;
        if (string.IsNullOrWhiteSpace(VerifiedBy) || string.IsNullOrWhiteSpace(SourceReference) ||
            !(VerifiedAtUtc.EndsWith('Z') || VerifiedAtUtc.EndsWith("+00:00", StringComparison.Ordinal)) ||
            !DateTimeOffset.TryParse(VerifiedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.None, out var verifiedAt) ||
            verifiedAt.Offset != TimeSpan.Zero || verifiedAt > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new InvalidDataException("Verified servo mapping requires VerifiedBy, SourceReference and a valid UTC VerifiedAtUtc.");
        if (LevelContext is not ("condition_file" or "current")) throw new InvalidDataException("Invalid LevelContext.");
        if (LevelContext == "condition_file" && (ConditionNumber is null or < 1 or > 9 || ConditionNumberSource is not null))
            throw new InvalidDataException("condition_file requires ConditionNumber 1..9 and no dynamic condition source.");
        if (LevelContext == "current" && (ConditionNumberSource is null || ConditionNumber is not null))
            throw new InvalidDataException("current requires a verified ConditionNumberSource; do not assume a static condition.");
        ConditionNumberSource?.Validate();
        FunctionEnabledSource?.Validate();
        foreach (var axisMap in new[] { MaxDisturbance, DetectLevel })
        {
            if (axisMap is null || axisMap.Count != 6 || ServoMonitorResult.Axes.Any(a => !axisMap.ContainsKey(a)))
                throw new InvalidDataException("Verified servo mapping requires six explicit S/L/U/R/B/T sources for each metric.");
            foreach (var source in axisMap.Values) (source ?? throw new InvalidDataException("Null servo source.")).Validate();
        }
        if ((ConditionNumberSource?.Scale ?? 1) != 1 || (FunctionEnabledSource?.Scale ?? 1) != 1)
            throw new InvalidDataException("Condition and function status sources must have Scale=1.");
    }
}

internal static class ServoMonitorConfiguration
{
    private sealed record Document(int SchemaVersion, ServoMonitorMapping[] Robots);
    public static void Attach(CollectorConfig config, string path)
    {
        if (!File.Exists(path)) return;
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), options)
            ?? throw new InvalidDataException("Empty servo-monitor.json.");
        if (document.SchemaVersion != 1 || document.Robots is null || document.Robots.Length > DesktopSupport.RegistryRules.SanityLimit || document.Robots.Any(x => x is null))
            throw new InvalidDataException("Unsupported servo-monitor.json schema or robot count.");
        if (document.Robots.Select(x => x.RobotName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != document.Robots.Length)
            throw new InvalidDataException("Duplicate robot name in servo-monitor.json.");
        foreach (var mapping in document.Robots) mapping.Validate();
        foreach (var device in config.Devices)
        {
            var mapping = document.Robots.SingleOrDefault(x => x.RobotName.Equals(device.Label, StringComparison.OrdinalIgnoreCase));
            if (mapping is null) continue;
            if (mapping.ControllerIp != device.Ip || mapping.ControlGroup != device.Group)
                throw new InvalidDataException($"Servo monitor mapping identity differs from SQL/config target {device.Label}.");
            device.ServoMonitor = mapping;
        }
        AppLog.Write($"[SERVO MONITOR] Loaded {path}; only enabled, verified mappings can make SDK reads.");
    }
}

internal sealed record ServoValue(bool Ok, double? Value, int Code, string Message, DateTime At, string Source)
{
    public static ServoValue Missing(string reason, DateTime at) => new(false, null, -1, reason, at, "unavailable");
    public object Payload() => SampleJson.Map(("read_ok", Ok), ("value", Ok ? Value : null),
        ("status_code", Code), ("message", Message), ("sampled_at", At), ("source", Source));
}

internal sealed record ServoMonitorResult
{
    public static readonly string[] Axes = ["S", "L", "U", "R", "B", "T"];
    public string Status { get; init; } = "not_configured";
    public string Message { get; init; } = "No verified controller mapping for EACH AXIS LEVEL / DETECT LEVEL. This is not ReadTorqueData.";
    public string LevelContext { get; init; } = "unknown";
    public int? ConditionNumber { get; init; }
    public bool? FunctionEnabled { get; init; }
    public bool MappingVerified { get; init; }
    public string SourceReference { get; init; } = "";
    public string VerifiedBy { get; init; } = "";
    public DateTime At { get; init; } = DateTime.UtcNow;
    public Dictionary<string, ServoValue> MaxDisturbance { get; init; } = [];
    public Dictionary<string, ServoValue> DetectLevel { get; init; } = [];
    public bool MaxReadOk => Complete(MaxDisturbance);
    public bool DetectReadOk => Complete(DetectLevel);
    public bool ReadOk => MaxReadOk && DetectReadOk && Status is "read_ok" or "reference_only";
    // A configured condition file is reference data, not necessarily the active threshold.
    public bool CurrentThresholdVerified => ReadOk && LevelContext == "current" && FunctionEnabled == true && ConditionNumber is not null;
    private static bool Complete(Dictionary<string, ServoValue> map) => Axes.All(a => map.TryGetValue(a, out var value) && value.Ok && value.Value is not null);
    public ServoValue Field(Dictionary<string, ServoValue> map, string axis) => map.GetValueOrDefault(axis) ?? ServoValue.Missing(Message, At);
    public object Payload() => SampleJson.Map(("schema_version", 1), ("metric", "shock_detection_each_axis_level"),
        ("source_status", Status), ("message", Message), ("sampled_at", At), ("level_context", LevelContext),
        ("condition_number", ConditionNumber), ("function_enabled", FunctionEnabled),
        ("mapping_verified", MappingVerified), ("source_reference", SourceReference), ("verified_by", VerifiedBy),
        ("read_ok", ReadOk), ("max_disturbance_read_ok", MaxReadOk), ("detect_level_read_ok", DetectReadOk),
        ("current_threshold_verified", CurrentThresholdVerified), ("torque_threshold_compatible", false),
        ("sampling_atomic", false),
        ("max_disturbance_axes", Axes.ToDictionary(a => a, a => Field(MaxDisturbance, a).Value)),
        ("detect_level_axes", Axes.ToDictionary(a => a, a => Field(DetectLevel, a).Value)),
        ("max_disturbance_reads", Axes.ToDictionary(a => a, a => Field(MaxDisturbance, a).Payload())),
        ("detect_level_reads", Axes.ToDictionary(a => a, a => Field(DetectLevel, a).Payload())));
}

internal static class ServoMonitorReader
{
    public static ServoMonitorResult Read(ServoMonitorMapping? mapping, Func<ServoReadSource, ServoValue> read)
    {
        var now = DateTime.UtcNow;
        if (mapping is null || !mapping.Enabled) return new() { At = now };
        mapping.Validate();
        if (!mapping.Verified) return new() { At = now, Status = "mapping_unverified", Message = "Mapping exists but has not been verified; no SDK read was attempted." };
        var allTimes = new List<DateTime>();
        ServoValue Safe(ServoReadSource source, double low, double high)
        {
            ServoValue value;
            try { value = read(source); }
            catch (Exception error) when (OpcUaRunner.IsRecoverable(error))
            { value = new(false, null, -1, $"Read failed ({error.GetType().Name})", DateTime.UtcNow, source.Reference); }
            allTimes.Add(value.At);
            return value.Ok && value.Value is double v && double.IsFinite(v) && v >= low && v <= high
                ? value with { Source = source.Reference }
                : value with { Ok = false, Value = null, Source = source.Reference, Message = value.Ok ? "Invalid controller value/range." : value.Message };
        }
        var before = mapping.ConditionNumberSource is { } condition ? Safe(condition, 1, 9) : null;
        var functionBefore = mapping.FunctionEnabledSource is { } enabled ? Safe(enabled, 0, 1) : null;
        var max = ServoMonitorResult.Axes.ToDictionary(a => a, a => Safe(mapping.MaxDisturbance[a], 0, int.MaxValue));
        // The configured file is 1..500; CURRENT can include an OEM cold-start offset.
        var detect = ServoMonitorResult.Axes.ToDictionary(a => a, a => Safe(mapping.DetectLevel[a], 1,
            mapping.LevelContext == "condition_file" ? 500 : int.MaxValue));
        var after = mapping.ConditionNumberSource is { } endCondition ? Safe(endCondition, 1, 9) : null;
        var functionAfter = mapping.FunctionEnabledSource is { } endEnabled ? Safe(endEnabled, 0, 1) : null;
        bool whole(ServoValue? value) => value?.Ok == true && value.Value == Math.Truncate(value.Value!.Value);
        bool stable = mapping.LevelContext != "current" || whole(before) && whole(after) && before!.Value == after!.Value;
        bool functionStable = mapping.FunctionEnabledSource is null || whole(functionBefore) && whole(functionAfter) && functionBefore!.Value == functionAfter!.Value;
        if (!stable || !functionStable)
        {
            // Reject the whole observation, rather than associate levels with the wrong condition.
            foreach (var a in ServoMonitorResult.Axes)
            {
                max[a] = max[a] with { Ok = false, Value = null, Message = "Condition/function context unavailable or changed during read." };
                detect[a] = detect[a] with { Ok = false, Value = null, Message = "Condition/function context unavailable or changed during read." };
            }
        }
        bool complete = max.Values.All(v => v.Ok) && detect.Values.All(v => v.Ok);
        string status = !stable || !functionStable ? "context_changed" : !complete ? "partial_or_failed"
            : mapping.LevelContext == "condition_file" ? "reference_only" : "read_ok";
        return new()
        {
            Status = status, Message = status switch
            {
                "read_ok" => "Verified mapped EACH AXIS LEVEL reads; separate non-atomic SDK calls.",
                "reference_only" => "Configured condition file, not proof of the effective CURRENT threshold.",
                "context_changed" => "Condition or function context was unavailable/changed; numeric values rejected.",
                _ => "At least one mapped controller read failed or returned an invalid value."
            },
            At = allTimes.Min(), LevelContext = mapping.LevelContext, MappingVerified = true,
            ConditionNumber = stable ? (before?.Value is double number ? (int)number : mapping.ConditionNumber) : null,
            FunctionEnabled = functionBefore?.Ok == true && functionStable ? functionBefore.Value == 1 : null,
            SourceReference = mapping.SourceReference, VerifiedBy = mapping.VerifiedBy,
            MaxDisturbance = max, DetectLevel = detect
        };
    }

    public static ServoValue ReadSdk(MotomanController controller, ServoReadSource source)
    {
        StatusInfo status;
        double value;
        if (source.Kind == "register")
        {
            status = controller.IO.ReadRegister(source.Address!.Value, out ushort data);
            value = data;
        }
        else
        {
            var type = Enum.Parse<SystemParameterType>(source.ParameterType!);
            int raw;
            status = source.ParameterGroup is int group
                ? controller.Status.ReadSystemParam(type, source.ParameterNumber!.Value, group, out raw)
                : controller.Status.ReadSystemParam(type, source.ParameterNumber!.Value, out raw);
            value = raw;
        }
        bool ok = status.StatusCode == 0;
        return new(ok, ok ? value * source.Scale : null, status.StatusCode,
            ok ? "" : "YMConnect mapped source read failed.", DateTime.UtcNow, source.Reference);
    }
}
