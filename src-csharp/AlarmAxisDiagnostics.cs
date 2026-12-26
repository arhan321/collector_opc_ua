using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RmsCollector;

// Alarm attribution, not a motor-health estimator. No SDK writes or motion commands.
internal sealed record AlarmAxisRule
{
    public string RobotName { get; init; } = "";
    public string ControllerIp { get; init; } = "";
    public string ControlGroup { get; init; } = "R1";
    public int AlarmCode { get; init; }
    public uint Subcode { get; init; }
    public string Scope { get; init; } = "axis";
    public string[] Axes { get; init; } = [];
    public bool Verified { get; init; }
    public string VerifiedBy { get; init; } = "";
    public string SourceReference { get; init; } = "";
}

internal sealed record AlarmAxisConfig
{
    public int SchemaVersion { get; init; } = 1;
    // Explicit installation profile. Unknown / other families disable built-in rules.
    public string ControllerFamily { get; init; } = "unknown";
    public bool EnableDocumentedRules { get; init; }
    public AlarmAxisRule[] Rules { get; init; } = [];
}

internal sealed record AlarmAxisResolution(string Status, string Scope, string? Group,
    string[] Axes, string Rule, string Reference, string Message)
{
    public bool Resolved => Status == "resolved";
    public object Payload() => SampleJson.Map(("status", Status), ("scope", Scope),
        ("control_group", Group), ("axes", Axes), ("rule", Rule),
        ("source_reference", Reference), ("message", Message));
    public static AlarmAxisResolution Unknown(string reason) =>
        new("unknown", "unknown", null, [], "", "", reason);
}

internal sealed record AlarmAxisRecord(object Original, AlarmAxisResolution Resolution,
    string Source, string? Category, int Index)
{
    public object Payload() => SampleJson.Map(("alarm", Original), ("axis_diagnosis", Resolution.Payload()),
        ("source", Source), ("category", Category), ("record_index", Index));
}

internal sealed record AlarmAxisState(string Axis, bool? HasActiveAlarm, int? ActiveCount,
    int? HistoryRecordCount, string Status)
{
    public object Payload() => SampleJson.Map(("axis", Axis), ("has_active_alarm", HasActiveAlarm),
        ("active_alarm_count", ActiveCount), ("history_record_count", HistoryRecordCount), ("status", Status));
}

internal sealed record AlarmAxisReport(bool ActiveReadOk, bool HistoryReadOk, DateTime ActiveAt,
    DateTime HistoryAt, AlarmAxisRecord[] Active, AlarmAxisRecord[] History, AlarmAxisState[] Axes,
    string MappingStatus, string MappingMessage, int RequestedPerCategory)
{
    public int ActiveUnresolved => Active.Count(x => !x.Resolution.Resolved);
    public int HistoryUnresolved => History.Count(x => !x.Resolution.Resolved);
    public object Payload(bool simulated) => SampleJson.Map(("schema_version", 1),
        ("metric", "alarm_axis_attribution"), ("simulated", simulated),
        ("mapping_status", MappingStatus), ("mapping_message", MappingMessage),
        ("active_read_ok", ActiveReadOk), ("active_sampled_at", ActiveAt),
        ("history_read_ok", HistoryReadOk), ("history_sampled_at", HistoryAt),
        ("active_attribution_complete", ActiveReadOk && ActiveUnresolved == 0),
        ("history_attribution_complete", HistoryReadOk && HistoryUnresolved == 0),
        ("active_unresolved_count", ActiveReadOk ? ActiveUnresolved : null),
        ("history_unresolved_count", HistoryReadOk ? HistoryUnresolved : null),
        ("history_requested_per_category", RequestedPerCategory),
        ("history_scope", "returned_controller_records_not_lifetime_totals"),
        ("history_records_deduplicated", false), ("motor_health_diagnosis", false),
        ("active", Active.Select(x => x.Payload()).ToArray()),
        ("history", History.Select(x => x.Payload()).ToArray()),
        ("axes", Axes.ToDictionary(x => x.Axis, x => x.Payload())));
}

internal sealed class AlarmAxisResolver
{
    internal static readonly string[] RobotAxes = ["S", "L", "U", "R", "B", "T"];
    private const string Alarm6022 = "https://knowledge.motoman.com/hc/en-us/articles/4411798364311-Alarm-6022-EXTERNAL-FORCE-ESTIMATION-ERROR-TORQUE-SENSOR-CALIBRATION-REQUIRED";
    private readonly AlarmAxisConfig config;
    public string MappingStatus { get; }
    public string MappingMessage { get; }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private AlarmAxisResolver(AlarmAxisConfig config, string status, string message)
    { this.config = config; MappingStatus = status; MappingMessage = message; }

    public static AlarmAxisResolver LoadDefault()
    {
        // Published app first, then a source-tree run. Read only once per server instance.
        string[] candidates = [Path.Combine(AppContext.BaseDirectory, "config", "alarm-axis-rules.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "config", "alarm-axis-rules.json")];
        string? path = candidates.FirstOrDefault(File.Exists);
        if (path is null)
        {
            AppLog.Write("[AXIS ALARM] Konfigurasi belum tersedia: config/alarm-axis-rules.json; axis yang belum diketahui tetap UNKNOWN.");
            return new(new(), "not_configured", "File config/alarm-axis-rules.json belum tersedia.");
        }
        try
        {
            var resolver = FromJson(File.ReadAllText(path));
            AppLog.Write($"[AXIS ALARM] Konfigurasi dimuat: {Path.GetFullPath(path)} | profil={resolver.config.ControllerFamily} | aturan tambahan terverifikasi={resolver.config.Rules.Count(r => r.Verified)} | kode belum terpetakan=UNKNOWN");
            return resolver;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            AppLog.Write($"[AXIS ALARM] Configuration rejected ({error.GetType().Name}); alarms remain unattributed.");
            return new(new(), "configuration_error", "Konfigurasi pemetaan alarm tidak valid; periksa file aturan.");
        }
    }

    internal static AlarmAxisResolver FromJson(string text)
    {
        var c = JsonSerializer.Deserialize<AlarmAxisConfig>(text, Json) ?? throw new InvalidDataException("Empty alarm axis configuration");
        if (c.SchemaVersion != 1 || c.ControllerFamily is not ("unknown" or "YRC1000") || c.Rules is null || c.Rules.Length > 1024)
            throw new InvalidDataException("Unsupported alarm axis schema/controller family");
        foreach (var r in c.Rules)
        {
            if (r is null || r.RobotName is null || r.ControllerIp is null || r.Axes is null ||
                r.ControlGroup != "R1" || r.AlarmCode is < 1 or > 9999 || r.Scope is not ("axis" or "controller") ||
                r.Axes.Any(a => !RobotAxes.Contains(a, StringComparer.Ordinal)) || r.Axes.Distinct().Count() != r.Axes.Length ||
                (r.Verified && r.Scope == "axis" && r.Axes.Length == 0) || (r.Scope == "controller" && r.Axes.Length != 0))
                throw new InvalidDataException("Invalid exact alarm axis rule");
            if (r.Verified && (string.IsNullOrWhiteSpace(r.RobotName + r.ControllerIp) ||
                string.IsNullOrWhiteSpace(r.VerifiedBy) || string.IsNullOrWhiteSpace(r.SourceReference)))
                throw new InvalidDataException("Verified rules require a robot selector, verifier and source reference");
        }
        return new(c, "loaded", "Pemetaan berbasis aturan terdokumentasi dan pasangan kode/subcode yang diverifikasi.");
    }

    public AlarmAxisResolution Resolve(Device device, int code, uint subcode)
    {
        if (code is < 1 or > 9999 || device.Group != "R1") return AlarmAxisResolution.Unknown("Kode alarm atau control group tidak didukung.");
        var exact = config.Rules.Where(r => r.Verified && r.AlarmCode == code && r.Subcode == subcode &&
            r.ControlGroup == device.Group &&
            (r.RobotName.Length == 0 || string.Equals(r.RobotName, device.Name, StringComparison.OrdinalIgnoreCase)) &&
            (r.ControllerIp.Length == 0 || string.Equals(r.ControllerIp, device.Ip, StringComparison.Ordinal))).ToArray();
        if (exact.Length > 0)
        {
            var first = exact[0];
            if (exact.Any(r => r.Scope != first.Scope || !r.Axes.Order().SequenceEqual(first.Axes.Order())))
                return AlarmAxisResolution.Unknown("Aturan terverifikasi saling bertentangan untuk robot/kode/subcode ini.");
            return new("resolved", first.Scope, first.Scope == "axis" ? device.Group : null,
                RobotAxes.Where(first.Axes.Contains).ToArray(), "verified_exact_code_subcode",
                first.SourceReference, "Pasangan kode/subcode diverifikasi oleh " + first.VerifiedBy + ".");
        }
        if (!config.EnableDocumentedRules || config.ControllerFamily != "YRC1000")
            return AlarmAxisResolution.Unknown("Belum ada aturan terverifikasi untuk kode/subcode ini.");

        // The official 6022 article explicitly assigns bit 2 (decimal 4) to U and
        // decimal 63 to all six axes. Do not reuse this mask for unrelated alarms.
        if (code == 6022 && subcode is > 0 and <= 63)
            return new("resolved", "axis", "R1", Mask(subcode), "YRC1000_6022_six_axis_mask",
                Alarm6022, "Axis terkait alarm sensor torque/PFL; bukan diagnosis motor rusak.");

        // Other alarms, including 4337 and 4444, require verified installation
        // rules. Do not infer numeric axis/group encoding from an alarm name.
        return AlarmAxisResolution.Unknown("Belum ada aturan numerik terverifikasi; kode/subcode asli tetap tersedia.");
    }

    private static string[] Mask(uint bits) => RobotAxes.Where((_, i) => (bits & (1u << i)) != 0).ToArray();

    private AlarmAxisRecord Record(Device device, JsonElement value, string source, string? category, int index)
    {
        string? codeText = Text(value, "alarm_code"), subText = Text(value, "subcode");
        AlarmAxisResolution resolution;
        if (!int.TryParse(codeText, NumberStyles.None, CultureInfo.InvariantCulture, out int code) ||
            !uint.TryParse(subText, NumberStyles.None, CultureInfo.InvariantCulture, out uint subcode))
            resolution = AlarmAxisResolution.Unknown("Format kode/subcode alarm tidak valid atau tidak tersedia.");
        else resolution = Resolve(device, code, subcode);
        return new(value.Clone(), resolution, source, category, index);
    }

    public AlarmAxisReport Analyze(Device device, RobotSample sample, DateTime fallbackAt)
    {
        var active = JsonSerializer.SerializeToElement(sample.ActiveAlarms);
        var history = JsonSerializer.SerializeToElement(sample.AlarmHistoryData);
        bool activeOk = sample.Alarm.Ok && sample.ActiveAlarmCount is >= 0 &&
            active.ValueKind == JsonValueKind.Array && active.GetArrayLength() == sample.ActiveAlarmCount;
        var activeRecords = activeOk ? active.EnumerateArray().Select((x, i) => Record(device, x, "active", null, i)).ToArray() : [];
        var historyRecords = new List<AlarmAxisRecord>();
        var categories = Get(history, "categories");
        bool historyOk = sample.AlarmHistory.Ok && categories.ValueKind == JsonValueKind.Array && categories.GetArrayLength() > 0;
        if (categories.ValueKind == JsonValueKind.Array)
            foreach (var category in categories.EnumerateArray())
            {
                var records = Get(category, "alarms");
                bool ok = Get(category, "read_ok").ValueKind == JsonValueKind.True && records.ValueKind == JsonValueKind.Array;
                if (ok && Get(category, "fetched_count").TryGetInt32Safe(out int fetched))
                    ok = fetched >= 0 && fetched == records.GetArrayLength();
                historyOk &= ok;
                if (ok) historyRecords.AddRange(records.EnumerateArray().Select((x, i) => Record(device, x, "history", Text(category, "category"), i)));
            }
        bool unresolved = activeRecords.Any(r => !r.Resolution.Resolved);
        var axes = RobotAxes.Select(axis =>
        {
            int activeCount = activeRecords.Count(x => x.Resolution.Scope == "axis" && x.Resolution.Group == device.Group && x.Resolution.Axes.Contains(axis));
            bool? present = !activeOk ? null : activeCount > 0 ? true : unresolved ? null : false;
            return new AlarmAxisState(axis, present, activeOk ? activeCount : null,
                historyOk ? historyRecords.Count(x => x.Resolution.Scope == "axis" && x.Resolution.Group == device.Group && x.Resolution.Axes.Contains(axis)) : null,
                present is true ? "ALARM" : present is false ? "NO_REPORTED_ALARM" : "UNKNOWN");
        }).ToArray();
        int requested = Get(history, "requested_per_category").TryGetInt32Safe(out int count) && count >= 0 ? count : 0;
        return new(activeOk, historyOk, sample.Alarm.SampledAtUtc ?? fallbackAt,
            sample.AlarmHistory.SampledAtUtc ?? fallbackAt, activeRecords, historyRecords.ToArray(), axes,
            MappingStatus, MappingMessage, requested);
    }

    private static JsonElement Get(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) ? item : default;
    private static string? Text(JsonElement value, string key) => Get(value, key) is var item ? item.ValueKind switch
    { JsonValueKind.String => item.GetString(), JsonValueKind.Number => item.GetRawText(), _ => null } : null;
}

internal static class AlarmAxisJson
{
    internal static bool TryGetInt32Safe(this JsonElement value, out int number)
    { number = 0; return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number); }
}
