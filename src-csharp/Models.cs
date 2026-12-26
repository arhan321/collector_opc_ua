using System.Globalization;
using System.Text.Json;

namespace RmsCollector;

internal sealed record Reading(bool Ok = false, int Code = -1, string Error = "unavailable", string Raw = "", DateTime? SampledAtUtc = null);
internal sealed record OperatingReading(string Type, Reading Result, long? Seconds);

// Torque is a percent magnitude (absolute value of the signed SDK reading).
internal static class TorqueMagnitude
{
    public const string Unit = "percent";
    public const string Representation = "absolute_magnitude";
    public static double FromSigned(double value) => Math.Abs(value);
}

// Read-only diagnostic observations; never a safety interlock or motion permission.
internal sealed record HomePositionObservation(bool? ZeroPulse, DateTime? PulseAtUtc,
    bool? WorkHomeAreaSignal, Reading SignalRead)
{
    public static HomePositionObservation FromSample(RobotSample sample) => new(
        sample.Position.Ok && sample.Pulses.Length >= 6 && sample.Pulses.Take(6).All(double.IsFinite)
            ? sample.Pulses.Take(6).All(v => v == 0d) : null,
        sample.Position.SampledAtUtc, sample.WorkHomeAreaSignal, sample.WorkHomeSignalRead);
    public object Payload() => SampleJson.Map(("zero_pulse", ZeroPulse), ("pulse_sampled_at", PulseAtUtc),
        ("work_home_area_signal", WorkHomeAreaSignal), ("signal_read", SampleJson.Availability(SignalRead)),
        ("source", "Specific output 50157 / interference cube 64; local mapping must be verified"),
        ("safety_interlock", false));
}

internal sealed record ShockAlarmObservation(bool? Active4315, DateTime? ActiveAtUtc,
    int? History4315Count, DateTime? HistoryAtUtc)
{
    public static ShockAlarmObservation FromSample(RobotSample sample)
    {
        static bool Is4315(JsonElement item) => item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty("alarm_code", out var code) && code.ValueKind == JsonValueKind.String && code.GetString() == "4315";
        bool? active = sample.Alarm.Ok && sample.ActiveAlarmCount == sample.ActiveAlarms.Length
            ? JsonSerializer.SerializeToElement(sample.ActiveAlarms).EnumerateArray().Any(Is4315) : null;
        int? history = null;
        if (sample.AlarmHistory.Ok && sample.AlarmHistoryData is not null)
        {
            var data = JsonSerializer.SerializeToElement(sample.AlarmHistoryData);
            if (data.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array)
                history = categories.EnumerateArray().Sum(c => c.GetProperty("alarms").EnumerateArray().Count(Is4315));
        }
        return new(active, sample.Alarm.SampledAtUtc, history, sample.AlarmHistory.SampledAtUtc);
    }
    public object Payload() => SampleJson.Map(("active_4315", Active4315), ("active_sampled_at", ActiveAtUtc),
        ("history_4315_returned_records", History4315Count), ("history_sampled_at", HistoryAtUtc),
        ("source", "YMConnect alarm code 4315; not live disturbance or lifetime count"));
}

internal sealed class RobotSample
{
    public bool? WorkHomeAreaSignal { get; set; }
    public Reading WorkHomeSignalRead { get; set; } = new(false, -1, "Work home area signal not read");
    public AlarmAxisReport? AxisAlarms { get; set; }
    public Reading Position { get; set; } = new();
    public Reading Torque { get; set; } = new();
    public Reading Alarm { get; set; } = new();
    public Reading State { get; set; } = new();
    public Reading Job { get; set; } = new();
    public string? JobReadAt { get; set; }
    public Reading Io { get; set; } = new();
    public Reading AlarmHistory { get; set; } = new();
    public double[] Pulses { get; set; } = new double[6];
    public double[] Torques { get; set; } = new double[6];
    public List<OperatingReading> OperatingReadings { get; } = [];
    public int? ActiveAlarmCount { get; set; }
    public object? StateData { get; set; }
    public object? JobData { get; set; }
    public object? IoData { get; set; }
    public object? AlarmHistoryData { get; set; }
    public object? SystemInfoData { get; set; }
    public DateTime? SystemReadAtUtc { get; set; }
    public DateTime? CollectionStartedAtUtc { get; set; }
    public DateTime? CollectionCompletedAtUtc { get; set; }
    public object[] ActiveAlarms { get; set; } = [];
    public MockObservation? Simulation { get; set; }
}

internal static class SampleJson
{
    public static string Timestamp() => DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    public static string Json(object value) => JsonSerializer.Serialize(value);
    public static string Text(string? value) => (value ?? "").Replace("\0", "", StringComparison.Ordinal);
    public static Dictionary<string, object?> Map(params (string Key, object? Value)[] values) => values.ToDictionary(v => v.Key, v => v.Value);
    public static object Availability(Reading r) => Map(("read_ok", r.Ok), ("status_code", r.Code), ("message", r.Error), ("raw", r.Ok ? r.Raw : null), ("sampled_at", r.SampledAtUtc));
    private static object Axes(double[] values)
    {
        if (values.Length < 6 || values.Take(6).Any(x => !double.IsFinite(x))) throw new InvalidDataException("Invalid axis values");
        string[] axes = ["S", "L", "U", "R", "B", "T"];
        return Enumerable.Range(0, 6).ToDictionary(i => axes[i], i => values[i]);
    }
    public static object Metadata(RobotSample s, bool mock, Device d)
    {
        // Metadata belongs to this OPC UA sample, including independent SDK read results.
        var data = Map(
            ("simulated", mock), ("torque_unit", TorqueMagnitude.Unit), ("torque_representation", TorqueMagnitude.Representation), ("position_unit", "pulses"), ("group", d.Group),
            ("controller_state", s.StateData), ("job", s.JobData), ("system_info", s.SystemInfoData),
            ("io_values", s.IoData), ("alarm_history", s.AlarmHistoryData),
            ("state_read", Availability(s.State)), ("job_read", Availability(s.Job)),
            ("io_read", Availability(s.Io)), ("alarm_history_read", Availability(s.AlarmHistory)));
        data["job_monitor"] = JobMonitorEvidence.FromSample(s, mock);
        data["home_position"] = HomePositionObservation.FromSample(s).Payload();
        data["shock_alarm"] = ShockAlarmObservation.FromSample(s).Payload();
        if (s.AxisAlarms is not null) data["alarm_axis"] = s.AxisAlarms.Payload(mock);
        data["sampling"] = Map(("atomic", false), ("timestamp_basis", "read_completion_utc"),
            ("started_at", s.CollectionStartedAtUtc), ("completed_at", s.CollectionCompletedAtUtc));
        if (mock)
        {
            data["robot_identity"] = d.MockProfile.Identity(d);
            data["simulation"] = s.Simulation?.Payload();
        }
        return data;
    }
    public static string Snapshot(Device d, string session, long seq, string at, RobotSample s, bool mock)
    {
        var data = Map(
        ("robot_id", d.Id), ("controller_ip", d.Ip), ("collector_session_id", session), ("sequence", seq), ("sampled_at", at),
        ("position_ok", s.Position.Ok), ("position_status_code", s.Position.Code), ("position_status_message", s.Position.Error),
        ("position_sampled_at", s.Position.Ok ? s.Position.SampledAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? at : null), ("position_pulses", s.Position.Ok ? Axes(s.Pulses) : null),
        ("torque_ok", s.Torque.Ok), ("torque_status_code", s.Torque.Code), ("torque_status_message", s.Torque.Error),
        ("torque_sampled_at", s.Torque.Ok ? s.Torque.SampledAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? at : null), ("torque_axes", s.Torque.Ok ? Axes(s.Torques) : null),
        ("torque_unit", TorqueMagnitude.Unit), ("torque_representation", TorqueMagnitude.Representation), ("raw_payload", Metadata(s, mock, d)));
        if (d.Name is not null)
        {
            data.Remove("robot_id");
            data["robot_name"] = d.Name;
            data["identity_basis"] = "robot_name+controller_ip";
            data["schema_version"] = 3;
        }
        return Json(data);
    }
}
