using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace RmsCollector.ReducerCapture;

internal sealed record FileCapture(string FileName, bool TransferOk, bool CaptureOk, int? SdkStatusCode,
    string Message, long? Bytes = null, string? Sha256 = null, string? RelativePath = null);
internal sealed record AxisUnresolved(string Axis, double? RemainingLifeHours = null,
    double? MeasurementPercent = null, double? VariationPercentagePoints = null);
internal sealed record CaptureReport(int SchemaVersion, string CollectorFeature, string Source, bool Simulated,
    int RobotId, string ControllerIp, string ControlGroup, DateTimeOffset StartedAtUtc, DateTimeOffset CompletedAtUtc,
    string Status, bool NumericReady, string ParserStatus, IReadOnlyList<FileCapture> Files,
    IReadOnlyList<AxisUnresolved> Axes, string SessionId);

internal sealed class CaptureService(CaptureOptions options, Func<CaptureDevice, IControllerFileSource> factory, Action<string> log)
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true
    };
    internal static readonly string[] Axes = ["S", "L", "U", "R", "B", "T"];

    public async Task<CaptureReport> CaptureAsync(CaptureDevice device, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        DateTimeOffset start = DateTimeOffset.UtcNow;
        string session = Guid.NewGuid().ToString("N");
        string robotRoot = Path.Combine(options.OutputDirectory, "robot-" + device.Id);
        string cycleName = "capture-" + start.ToString("yyyyMMddTHHmmssfffZ") + "-" + session;
        string cycleRoot = Path.Combine(robotRoot, cycleName);
        Directory.CreateDirectory(cycleRoot);
        var files = new List<FileCapture>();
        try
        {
            using var source = factory(device);
            foreach (string file in options.Files)
            {
                cancellation.ThrowIfCancellationRequested();
                string temporary = Path.Combine(cycleRoot, file + ".part");
                try
                {
                    TransferResult transfer = source.SaveToLocalFile(file, temporary);
                    if (!transfer.Ok)
                        files.Add(new(file, false, false, transfer.Code, transfer.Message));
                    else
                    {
                        var info = new FileInfo(temporary);
                        if (!info.Exists || info.Length == 0 || info.Length > options.MaxFileBytes)
                            files.Add(new(file, true, false, transfer.Code, "SDK returned OK, but the local file is missing, empty or above max_file_bytes."));
                        else
                        {
                            long bytes = info.Length;
                            string hash;
                            using (var stream = File.OpenRead(temporary)) hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                            string final = Path.Combine(cycleRoot, file);
                            File.Move(temporary, final, false);
                            files.Add(new(file, true, true, transfer.Code, transfer.Message, bytes, hash,
                                Path.Combine(cycleName, file).Replace('\\', '/')));
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                catch (Exception e) when (Recoverable(e))
                {
                    files.Add(new(file, false, false, null, e.GetType().Name + ": " + e.Message));
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
                FileCapture result = files[^1];
                log($"[REDUCER robot={device.Id}] {file}: {(result.CaptureOk ? "RAW_CAPTURED" : "READ_FAILED")} code={result.SdkStatusCode?.ToString() ?? "n/a"}");
                if (options.DelayBetweenFilesMs > 0) await Task.Delay(options.DelayBetweenFilesMs, cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Incomplete cycles are not published as the latest successful attempt.
            if (Directory.Exists(cycleRoot)) Directory.Delete(cycleRoot, true);
            throw;
        }
        catch (Exception e) when (Recoverable(e))
        {
            foreach (string name in options.Files.Where(name => files.All(f => f.FileName != name)))
                files.Add(new(name, false, false, null, e.GetType().Name + ": " + e.Message));
        }
        bool all = files.Count == options.Files.Length && files.All(f => f.CaptureOk);
        bool any = files.Any(f => f.CaptureOk);
        // A file-transfer success is deliberately not a numerical diagnosis.
        // The controller-specific format must first be verified against pendant
        // values. No guessed byte offsets, SDK-raw-to-percent conversion, or life formula.
        var report = new CaptureReport(1, "reducer_raw_capture_v1", "YMConnect controller file transfer", false,
            device.Id, device.Ip, device.Group, start, DateTimeOffset.UtcNow,
            all ? "RAW_CAPTURED_SCHEMA_PENDING" : any ? "PARTIAL_CAPTURE_SCHEMA_PENDING" : "CAPTURE_FAILED",
            false, "OEM_FILE_SCHEMA_NOT_VERIFIED", files,
            Axes.Select(a => new AxisUnresolved(a)).ToArray(), session);
        AtomicJson(Path.Combine(cycleRoot, "capture-report.json"), report);
        AtomicJson(Path.Combine(robotRoot, "latest-capture.json"), report);
        Prune(robotRoot, cycleName);
        log($"[REDUCER robot={device.Id}] {report.Status}; numeric_ready=false; {Path.Combine(robotRoot, "latest-capture.json")}");
        return report;
    }

    internal static bool Recoverable(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidOperationException or TimeoutException or System.Net.Sockets.SocketException
        or System.Runtime.InteropServices.ExternalException or PlatformNotSupportedException;

    internal static void AtomicJson(string path, CaptureReport report)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(report, JsonOptions));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void Prune(string robotRoot, string keepCycle)
    {
        var cycles = Directory.EnumerateDirectories(robotRoot, "capture-*")
            .Where(p => File.Exists(Path.Combine(p, "capture-report.json")))
            .OrderByDescending(p => Path.GetFileName(p) == keepCycle)
            .ThenByDescending(p => Path.GetFileName(p), StringComparer.Ordinal).ToArray();
        foreach (string old in cycles.Skip(options.RetainCycles))
            if (Path.GetFileName(old) != keepCycle) Directory.Delete(old, true);
    }
}
