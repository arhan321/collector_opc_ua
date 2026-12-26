using System.Runtime.InteropServices;
using System.Text;
using YMConnect;

namespace RmsCollector;

// Direct, read-only access to the official YMConnect.dll for the readings that run all day.
//
// The official .NET wrapper (YMConnect_CS.dll 1.1.10) finds the end of a returned text with a vectorized search that
// reads up to 64 bytes at once, also past the end of the text. If that text is the last block before unmapped memory,
// Windows ends the whole process with an access violation; no try/catch can stop it. One alarm read returns about
// 1,000 texts per robot, so the more robots, the sooner it happens and all of them go offline together.
//
// The functions, arguments and memory layout below are the ones the official wrapper uses. Only the texts are read
// differently: byte by byte, up to their terminator and never beyond.
internal sealed class YmConnection
{
    // The memory layout belongs to this SDK version. Repeat the layout check before accepting another one.
    public static readonly Version TestedSdk = new(1, 1, 10);
    public static Version InstalledSdk => typeof(MotomanController).Assembly.GetName().Version ?? new Version(0, 0, 0);

    private const string Library = "YMConnect";
    private const int TimeoutMs = 500, Retries = 3; // Defaults of the official wrapper.
    private nint controller;

    private YmConnection(nint controller) => this.controller = controller;

    public static YmConnection? Open(string ip, out int code)
    {
        var status = new Status { Code = -1 };
        nint opened = open_connection(ip, ref status, TimeoutMs, Retries, 1, InstalledSdk.ToString(3));
        code = Take(status);
        if (opened == 0) return null;
        if (code == 0) return new(opened);
        close_connection(opened);
        return null;
    }

    public void Close()
    {
        nint closing = controller;
        controller = 0;
        if (closing != 0) close_connection(closing);
    }

    public int ReadPulses(out double[] axes)
    {
        var data = new Position();
        int code = Take(control_group_interface_read_position_data(Opened, ControlGroupId.R1, CoordinateType.Pulse, 0, 0, ref data));
        axes = data.Axes ?? [];
        return code;
    }

    public int ReadTorque(out int[] axes)
    {
        var data = new Torque();
        int code = Take(control_group_interface_read_torque_data(Opened, ControlGroupId.R1, ref data));
        axes = data.Axes ?? [];
        return code;
    }

    public int ReadJob(out JobData job)
    {
        var data = new Job();
        int code = Take(job_interface_get_executing_job_information(Opened, InformTaskNumber.Master, ref data));
        job = new(TakeText(data.Name) ?? "none", data.Line, data.Step, data.SpeedOverride);
        return code;
    }

    public int ReadState(out ControllerStateData state)
    {
        var data = new State();
        int code = Take(controller_state_interface_read_state(Opened, ref data));
        state = new(data.CycleMode, data.Running == 1, data.ControlMode, data.Hold == 1, data.Alarming == 1, data.Error == 1, data.ServoOn == 1);
        return code;
    }

    public int ReadOperatingTime(TimeType type, out ElapsedTime elapsed)
    {
        var data = new OperatingTime();
        int code = Take(controller_state_interface_read_operating_times(Opened, ControlGroupId.R1, type, ref data, ApplicationNumber.ApplicationOne));
        elapsed = new(data.Hours, data.Minutes, data.Seconds);
        return code;
    }

    public int ReadSystemInformation(SystemInfoId id, out SystemInfoData info)
    {
        var data = new SystemInfo();
        int code = Take(controller_state_interface_read_system_information(Opened, id, ref data));
        info = new() { SoftwareVersion = TakeText(data.SoftwareVersion) ?? "", ModelName = TakeText(data.ModelName) ?? "" };
        return code;
    }

    public int ReadActiveAlarms(out ActiveAlarms active)
    {
        var data = new Active();
        int code = Take(fault_interface_get_active_alarms(Opened, ref data));
        active = new(data.Count, TakeAlarms(data.Alarms));
        return code;
    }

    public int ReadAlarmHistory(AlarmCategory category, uint quantity, out AlarmHistory history)
    {
        var data = new History();
        int code = Take(fault_interface_get_alarm_history(Opened, category, quantity, ref data));
        history = new(data.Count, TakeAlarms(data.Alarms));
        return code;
    }

    public int ReadIoByte(uint address, out byte value)
    {
        value = 0;
        return Take(io_interface_uint8_address_ReadByte(Opened, address, ref value));
    }

    private nint Opened => controller != 0 ? controller : throw new InvalidOperationException("Not connected to robot");

    // Every returned text was allocated for the caller, also when the read failed.
    private static int Take(Status status)
    {
        Marshal.FreeCoTaskMem(status.Message);
        return status.Code;
    }

    private static string? TakeText(nint text)
    {
        try { return Text(text); }
        finally { Marshal.FreeCoTaskMem(text); }
    }

    private static AlarmData[] TakeAlarms(Alarm[]? alarms) =>
        alarms?.Select(a => new AlarmData(a.Code, a.Subcode, TakeText(a.Time), TakeText(a.Name))).ToArray() ?? [];

    private static string? Text(nint text)
    {
        if (text == 0) return null;
        int length = 0;
        while (Marshal.ReadByte(text, length) != 0) length++;
        if (length == 0) return "";
        var bytes = new byte[length];
        Marshal.Copy(text, bytes, 0, length);
        return Encoding.ASCII.GetString(bytes);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Status { public int Code; public nint Message; }
    [StructLayout(LayoutKind.Sequential)] private struct Position
    {
        public int CoordinateType, FrontOrBack, UpperOrLower, FlipOrNoFlip;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public int[]? AxisAngles;
        public uint Tool, UserFrame;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public double[]? Axes;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Torque
    {
        public int Group;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public int[]? Axes;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Job { public nint Name; public uint Line, Step; public double SpeedOverride; }
    [StructLayout(LayoutKind.Sequential)] private struct State
    {
        public CycleMode CycleMode; public byte Running; public ControlMode ControlMode; public byte Hold, Alarming, Error, ServoOn;
    }
    [StructLayout(LayoutKind.Sequential)] private struct OperatingTime { public long Start; public uint Seconds, Minutes, Hours; }
    [StructLayout(LayoutKind.Sequential)] private struct SystemInfo { public nint SoftwareVersion, ModelName; }
    [StructLayout(LayoutKind.Sequential)] private struct Alarm { public int Code, Subcode; public nint Time, Name; }
    [StructLayout(LayoutKind.Sequential)] private struct Active
    {
        public int Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public Alarm[]? Alarms;
    }
    [StructLayout(LayoutKind.Sequential)] private struct History
    {
        public int Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 100)] public Alarm[]? Alarms;
    }

    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint open_connection([MarshalAs(UnmanagedType.LPUTF8Str)] string ip, ref Status status, int timeoutMs, int retries, byte logging,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string version);
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern void close_connection(nint controller);
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern Status control_group_interface_read_position_data(nint controller, ControlGroupId group, CoordinateType type, byte userFrame, byte tool, ref Position data);
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern Status control_group_interface_read_torque_data(nint controller, ControlGroupId group, ref Torque data);
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern Status job_interface_get_executing_job_information(nint controller, InformTaskNumber task, ref Job data);
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern Status controller_state_interface_read_state(nint controller, ref State data);
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern Status controller_state_interface_read_operating_times(nint controller, ControlGroupId group, TimeType type, ref OperatingTime data, ApplicationNumber application);
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern Status controller_state_interface_read_system_information(nint controller, SystemInfoId id, ref SystemInfo data);
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern Status fault_interface_get_active_alarms(nint controller, ref Active data);
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern Status fault_interface_get_alarm_history(nint controller, AlarmCategory category, uint quantity, ref History data);
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern Status io_interface_uint8_address_ReadByte(nint controller, uint address, ref byte value);
}
