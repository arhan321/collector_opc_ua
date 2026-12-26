using System.Globalization;
using System.Runtime.InteropServices;
using YMConnect;

namespace RmsCollector;

// Only read APIs are used here. The collector never commands motion, servo power,
// job execution, parameter changes or IO writes.
internal sealed class YmConnectReader(Device device, bool jobEverySample = false) : IRobotReader
{
    // YMConnect: no reply within the SDK timeout after all retries. Every such call blocks about two seconds.
    private const int NoResponse = 0x30006;
    private YmConnection? connection;
    public bool Connected => connection is not null;
    public string? ConnectProblem { get; private set; }

    public static void CheckSdk()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("REAL requires Windows x64. Mock can run on other platforms.");
        string native = Path.Combine(AppContext.BaseDirectory, "YMConnect.dll");
        if (!File.Exists(native)) throw new FileNotFoundException("YMConnect.dll is missing beside rms_collector_opcua.exe", native);
        try
        {
            nint handle = NativeLibrary.Load(native);
            NativeLibrary.Free(handle);
            if (YmConnection.InstalledSdk.ToString(3) != YmConnection.TestedSdk.ToString(3))
                throw new InvalidOperationException($"SDK YMConnect {YmConnection.InstalledSdk.ToString(3)} belum diuji dengan collector ini. Pakai pasangan YMConnect.dll dan YMConnect_CS.dll versi {YmConnection.TestedSdk.ToString(3)} dari folder sdk/dotnet.");
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException)
        {
            throw new InvalidOperationException("Cannot load the official Windows x64 YMConnect SDK. Install the supported Visual C++ v14 Redistributable x64 and keep the matching YMConnect.dll/YMConnect_CS.dll pair together. MSVC Build Tools are not needed.", e);
        }
    }

    public bool Connect()
    {
        Disconnect();
        connection = YmConnection.Open(device.Ip, out int code);
        if (connection is null)
        {
            ConnectProblem = $"YMConnect open code={code}";
            return false;
        }
        ConnectProblem = null;
        AppLog.Write($"[YMConnect] Connected {device.Ip}");
        return true;
    }

    public void Disconnect()
    {
        var previous = connection;
        connection = null;
        previous?.Close();
    }
    public void Dispose() => Disconnect();
    private static Reading Result(int code, string failure, string raw = "") =>
        new(code == 0, code, code == 0 ? "" : failure, code == 0 ? raw : "", DateTime.UtcNow);

    public RobotSample Collect(long sequence, bool extras, bool operating, bool alarms)
    {
        var c = connection ?? throw new InvalidOperationException("Not connected to robot");
        var s = new RobotSample { CollectionStartedAtUtc = DateTime.UtcNow };
        int ps = c.ReadPulses(out double[] pulses);
        s.Position = Result(ps, "YMConnect position read failed");
        if (s.Position.Ok)
        {
            if (pulses.Length < 6 || pulses.Take(6).Any(v => !double.IsFinite(v)))
                s.Position = s.Position with { Ok = false, Code = -1, Error = "Invalid position axis data from SDK" };
            else s.Pulses = pulses.Take(6).ToArray();
        }
        int ts = c.ReadTorque(out int[] torque);
        s.Torque = Result(ts, "YMConnect torque read failed");
        if (s.Torque.Ok)
        {
            if (torque.Length < 6) s.Torque = s.Torque with { Ok = false, Code = -1, Error = "Invalid torque axis data from SDK" };
            else s.Torques = torque.Take(6).Select(v => TorqueMagnitude.FromSigned((double)v)).ToArray();
        }
        // A controller that stopped answering would hold every remaining call for the full SDK
        // timeout (over 30 seconds with alarms). Report this sample as unread instead.
        if (ps == NoResponse && ts == NoResponse)
        {
            s.State = new(false, NoResponse, "Controller stopped responding", SampledAtUtc: DateTime.UtcNow);
            s.CollectionCompletedAtUtc = DateTime.UtcNow;
            return s;
        }
        // Keep the job observation close to the torque read. These are separate SDK calls.
        if (extras || jobEverySample) ReadJobMonitorForTelemetry(c, s);

        // State must be refreshed at the telemetry rate, not only at extras rate.
        int stateStatus = c.ReadState(out ControllerStateData state);
        s.State = Result(stateStatus, "YMConnect state read failed");
        if (s.State.Ok)
        {
            s.StateData = SampleJson.Map(("known", true), ("running", state.IsRunning), ("servo_on", state.IsServoOn),
                ("alarm", state.IsAlarming), ("hold", state.IsInHold), ("error", state.IsErroring),
                ("control_mode", Enum.IsDefined(state.ControlMode) ? state.ControlMode.ToString() : "Unknown"),
                ("cycle_mode", Enum.IsDefined(state.CycleMode) ? state.CycleMode.ToString() : "Unknown"));
            s.State = s.State with { Raw = SampleJson.Json(s.StateData) };
        }
        if (operating) ReadOperating(c, s);
        if (alarms) ReadAlarms(c, s);
        if (extras) ReadExtras(c, s);
        ReadWorkHomeArea(c, s);
        s.CollectionCompletedAtUtc = DateTime.UtcNow;
        return s;
    }

    // OEM documented specific output #120 (50157) is cube 64, not exact taught
    // work-home coordinates. The byte API already used for IO reads 50150..50157.
    private static void ReadWorkHomeArea(YmConnection c, RobotSample s)
    {
        try
        {
            int status = c.ReadIoByte(50150, out byte value);
            s.WorkHomeSignalRead = Result(status, "YMConnect work-home area IO read failed");
            if (s.WorkHomeSignalRead.Ok) s.WorkHomeAreaSignal = (value & 0x80) != 0;
        }
        catch (Exception error) when (OpcUaRunner.IsRecoverable(error))
        {
            s.WorkHomeSignalRead = new(false, -1, $"Work-home area IO read failed ({error.GetType().Name})", SampledAtUtc: DateTime.UtcNow);
        }
    }

    private static void ReadJobMonitorForTelemetry(YmConnection c, RobotSample s)
    {
        try
        {
            int status = c.ReadJob(out JobData job);
            s.Job = Result(status, "YMConnect job read failed", status == 0 ? SampleJson.Text(job.Name) : "");
            if (s.Job.Ok)
            {
                s.JobData = SampleJson.Map(("name", SampleJson.Text(job.Name)),
                    ("line", job.Line), ("step", job.StepNumber),
                    ("speed_override_percent", job.SpeedOverride), ("task", "Master"));
            }
        }
        catch (Exception exception) when (OpcUaRunner.IsRecoverable(exception))
        {
            s.Job = new(false, -1, $"YMConnect job read failed ({exception.GetType().Name})", SampledAtUtc: DateTime.UtcNow);
            s.JobData = null;
        }
        finally { s.JobReadAt = (s.Job.SampledAtUtc ?? DateTime.UtcNow).ToString("O", CultureInfo.InvariantCulture); }
    }

    private static void ReadOperating(YmConnection c, RobotSample s)
    {
        foreach (TimeType type in new[] { TimeType.ControllerOnTime, TimeType.ServoPowerOnTimeRobot, TimeType.PlayBackTimeRobot, TimeType.MovingTimeRobot })
        {
            int status = c.ReadOperatingTime(type, out ElapsedTime elapsed);
            Reading result = Result(status, "Operating time read failed");
            long? seconds = null;
            if (result.Ok)
            {
                if (elapsed.Minutes >= 60 || elapsed.Seconds >= 60) result = result with { Ok = false, Code = -1, Error = "YMConnect elapsed time components are out of range" };
                else
                {
                    seconds = checked((long)elapsed.Hours * 3600 + elapsed.Minutes * 60L + elapsed.Seconds);
                    result = result with { Raw = FormattableString.Invariant($"Elapsed Time: {elapsed.Hours} Hours : {elapsed.Minutes} Minutes : {elapsed.Seconds} Seconds") };
                }
            }
            s.OperatingReadings.Add(new(type.ToString(), result, seconds));
        }
    }

    private static object AlarmObject(AlarmData alarm) => SampleJson.Map(
        ("alarm_code", alarm.Code.ToString(CultureInfo.InvariantCulture)), ("subcode", alarm.Subcode.ToString(CultureInfo.InvariantCulture)),
        ("alarm_name", SampleJson.Text(alarm.Name)), ("controller_time_raw", SampleJson.Text(alarm.Time)));

    private static void ReadAlarms(YmConnection c, RobotSample s)
    {
        int status = c.ReadActiveAlarms(out ActiveAlarms active);
        s.Alarm = Result(status, "Active alarm read failed");
        if (s.Alarm.Ok)
        {
            if (active.Count < 0 || active.Count > (active.Alarms?.Length ?? 0))
                s.Alarm = s.Alarm with { Ok = false, Code = -1, Error = "Invalid active alarm count from SDK" };
            else
            {
                s.ActiveAlarmCount = active.Count;
                s.ActiveAlarms = (active.Alarms ?? []).Take(active.Count).Select(AlarmObject).ToArray();
                string text = active.Count == 0 ? "No active alarms." : $"{active.Count} alarm{(active.Count == 1 ? "" : "s")} active.";
                foreach (var (a, i) in (active.Alarms ?? []).Take(active.Count).Select((a, i) => (a, i)))
                    text += $"\nAlarm {i + 1}: Code: {a.Code}\nSubcode: {a.Subcode}\nName: {SampleJson.Text(a.Name)}\nTime: {SampleJson.Text(a.Time)}";
                s.Alarm = s.Alarm with { Raw = text };
            }
        }
        var categories = new List<object>();
        bool allOk = true, anyOk = false;
        foreach (AlarmCategory category in Enum.GetValues<AlarmCategory>())
        {
            int result = c.ReadAlarmHistory(category, 20, out AlarmHistory history);
            bool ok = result == 0;
            int count = ok ? Math.Min(Math.Max(history.NumberOfAlarmsFetched, 0), history.Alarms?.Length ?? 0) : 0;
            allOk &= ok;
            anyOk |= ok;
            categories.Add(SampleJson.Map(("category", category.ToString()), ("read_ok", ok), ("status_code", result),
                ("requested_count", 20), ("fetched_count", ok ? count : null),
                ("alarms", ok ? (history.Alarms ?? []).Take(count).Select(AlarmObject).ToArray() : Array.Empty<object>())));
        }
        s.AlarmHistoryData = SampleJson.Map(("requested_per_category", 20), ("categories", categories));
        s.AlarmHistory = new(allOk, allOk ? 0 : -1, allOk ? "" : anyOk ? "Some alarm history categories failed" : "All alarm history category reads failed",
            SampleJson.Json(s.AlarmHistoryData), DateTime.UtcNow);
    }

    private void ReadExtras(YmConnection c, RobotSample s)
    {
        var info = new Dictionary<string, object?>();
        foreach (var (name, id) in new[] { ("robot_r1", SystemInfoId.R1), ("station_s1", SystemInfoId.S1), ("application_a1", SystemInfoId.A1) })
        {
            int status = c.ReadSystemInformation(id, out SystemInfoData data);
            bool ok = status == 0;
            info[name] = SampleJson.Map(("read_ok", ok), ("status_code", status), ("sampled_at", DateTime.UtcNow),
                ("model_name", ok ? SampleJson.Text(data.ModelName) : null), ("software_version", ok ? SampleJson.Text(data.SoftwareVersion) : null));
        }
        s.SystemInfoData = info;
        s.SystemReadAtUtc = DateTime.UtcNow;
        if (device.Io.Length == 0) { s.Io = new(false, -1, "No IO addresses configured", SampledAtUtc: DateTime.UtcNow); return; }
        var values = new Dictionary<string, object?>();
        bool allOk = true;
        foreach (int address in device.Io)
        {
            int status = c.ReadIoByte((uint)address, out byte value);
            bool ok = status == 0;
            allOk &= ok;
            values[address.ToString(CultureInfo.InvariantCulture)] = SampleJson.Map(("read_ok", ok), ("status_code", status), ("sampled_at", DateTime.UtcNow),
                ("sdk_raw_text", ok ? Convert.ToString(value, 2).PadLeft(8, '0') : null));
        }
        s.IoData = values;
        s.Io = new(allOk, allOk ? 0 : -1, allOk ? "" : "Some IO address reads failed", SampleJson.Json(values), DateTime.UtcNow);
    }
}
