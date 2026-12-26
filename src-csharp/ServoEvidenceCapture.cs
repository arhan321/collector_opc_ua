using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using YMConnect;

namespace RmsCollector;

internal sealed record ServoControllerInfo(bool ReadOk, int StatusCode, string Model, string SoftwareVersion, string Message);
internal sealed record ServoFileTransfer(bool Ok, int StatusCode, string Message);
internal interface IServoEvidenceSource : IDisposable
{
    ServoControllerInfo ReadInformation();
    ServoFileTransfer SaveShockLevelFile(string localPath);
}

internal sealed class YmConnectServoEvidenceSource : IServoEvidenceSource
{
    private readonly MotomanController controller;
    public YmConnectServoEvidenceSource(string ip)
    {
        YmConnectReader.CheckSdk();
        var opened = MotomanController.OpenConnection(ip, out StatusInfo status, 1000, 1, false);
        if (status.StatusCode != 0 || opened is null)
        {
            opened?.CloseConnection();
            throw new IOException($"YMConnect open failed: {status.StatusCode}; {status.Message}");
        }
        controller = opened;
    }
    public ServoControllerInfo ReadInformation()
    {
        var status = controller.Status.ReadSystemInformation(SystemInfoId.R1, out SystemInfoData info);
        return new(status.StatusCode == 0, status.StatusCode,
            status.StatusCode == 0 ? SampleJson.Text(info.ModelName) : "",
            status.StatusCode == 0 ? SampleJson.Text(info.SoftwareVersion) : "", status.Message ?? "");
    }
    public ServoFileTransfer SaveShockLevelFile(string localPath)
    {
        // Fixed, documented condition file. Save FROM controller only; no load/delete.
        var status = controller.Files.SaveFromControllerToFile("SHOCKLVL.CND", localPath, false);
        return new(status.StatusCode == 0, status.StatusCode, status.Message ?? "");
    }
    public void Dispose() => controller.CloseConnection();
}

internal sealed record ServoCaptureReport(int SchemaVersion, string RobotName, string ControllerIp,
    string ControlGroup, string Source, DateTime CapturedAtUtc, string Status, bool RawCaptured,
    bool NumericDecoderVerified, int? TransferStatusCode, string Message, ServoControllerInfo? Controller,
    string? File, long Bytes, string? Sha256, string Directory, string Manifest);

internal static class ServoEvidenceCapture
{
    public static ServoCaptureReport Capture(string robotName, string controllerIp, string outputRoot,
        Func<IServoEvidenceSource>? factory = null)
    {
        if (!Regex.IsMatch(robotName, "^[A-Za-z][A-Za-z0-9_.-]{0,63}$") ||
            !IPAddress.TryParse(controllerIp, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new InvalidDataException("Capture requires a valid robot code and IPv4 controller address.");
        string directory = Path.Combine(Path.GetFullPath(outputRoot), robotName.ToUpperInvariant(),
            DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff") + "_" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "SHOCKLVL.CND"), manifest = Path.Combine(directory, "capture-report.json");
        bool captured = false; int? code = null; long bytes = 0; string? hash = null;
        string statusText = "connection_or_read_failed", message = "";
        ServoControllerInfo? info = null;
        try
        {
            using var source = factory?.Invoke() ?? new YmConnectServoEvidenceSource(controllerIp);
            try { info = source.ReadInformation(); }
            catch (Exception error) when (OpcUaRunner.IsRecoverable(error))
            { info = new(false, -1, "", "", error.Message); }
            var transfer = source.SaveShockLevelFile(file);
            code = transfer.StatusCode;
            bytes = System.IO.File.Exists(file) ? new FileInfo(file).Length : 0;
            captured = transfer.Ok && bytes is > 0 and <= 10 * 1024 * 1024;
            statusText = captured ? "raw_captured_decoder_pending" : "file_read_failed";
            message = captured
                ? "SHOCKLVL.CND was retrieved via YMConnect. Numerical layout is not yet verified against this controller; no Detect Level has been fabricated."
                : $"SHOCKLVL.CND read unavailable/invalid; SDK code={transfer.StatusCode}; {transfer.Message}";
            if (captured)
            {
                using var stream = System.IO.File.OpenRead(file);
                hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
        }
        catch (Exception error) when (OpcUaRunner.IsRecoverable(error) || error is PlatformNotSupportedException)
        { message = error.Message; }
        if (!captured && System.IO.File.Exists(file))
        {
            System.IO.File.Move(file, file + ".partial");
            file += ".partial";
        }
        var report = new ServoCaptureReport(1, robotName.ToUpperInvariant(), controllerIp, "R1",
            "YMConnect.Files.SaveFromControllerToFile", DateTime.UtcNow, statusText, captured, false,
            code, message, info, System.IO.File.Exists(file) ? Path.GetFileName(file) : null, bytes, hash, directory, manifest);
        string temp = manifest + ".tmp";
        System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        System.IO.File.Move(temp, manifest);
        AppLog.Write($"[SERVO CAPTURE] {robotName} {controllerIp}: {statusText}; report={manifest}");
        return report;
    }

    public static async Task<int> RunCliAsync(string[] args)
    {
        try
        {
            string? name = null, ip = null;
            string output = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ADM", "RMSCollector", "servo-capture");
            for (int i = 0; i < args.Length; i++)
            {
                string Value() => ++i < args.Length ? args[i] : throw new ArgumentException("Missing capture argument value.");
                switch (args[i])
                {
                    case "--capture-servo-monitor": break;
                    case "--name": name = Value(); break;
                    case "--ip": ip = Value(); break;
                    case "--output": output = Value(); break;
                    default: throw new ArgumentException("Unknown capture argument: " + args[i]);
                }
            }
            if (name is null || ip is null) throw new ArgumentException("Use --capture-servo-monitor --name ROBOT_CODE --ip CONTROLLER_IP [--output directory].");
            var report = await Task.Run(() => Capture(name, ip, output));
            Console.WriteLine(report.Message);
            return report.RawCaptured ? 0 : 2;
        }
        catch (Exception error) { Console.Error.WriteLine("[SERVO CAPTURE] " + error.Message); return 1; }
    }
}
