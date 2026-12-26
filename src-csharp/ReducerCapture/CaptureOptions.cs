using System.Globalization;
using System.Net;

namespace RmsCollector.ReducerCapture;

internal sealed record CaptureDevice(int Id, string Ip, string Group);

internal sealed class CaptureOptions
{
    public static readonly string[] AllowedFiles = ["PMTRQDB.DAT", "PMCOND.CND", "PMTMMNG.DAT", "PMLOG.DAT", "SYSTEM.SYS"];
    public required string RobotConfig { get; init; }
    public required string OutputDirectory { get; init; }
    public required IReadOnlyList<CaptureDevice> Devices { get; init; }
    public string[] Files { get; init; } = ["PMTRQDB.DAT", "PMCOND.CND", "PMTMMNG.DAT", "PMLOG.DAT", "SYSTEM.SYS"];
    public int IntervalSeconds { get; init; } = 3600;
    public int RetainCycles { get; init; } = 8;
    public int MaxFileBytes { get; init; } = 16 * 1024 * 1024;
    public int DelayBetweenFilesMs { get; init; } = 500;

    internal static int Integer(string value, int min, int max, string label)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < min || n > max)
            throw new InvalidDataException($"{label} must be between {min} and {max}.");
        return n;
    }

    public static CaptureOptions Load(string path)
    {
        string configPath = Path.GetFullPath(path);
        string parent = Path.GetDirectoryName(configPath)!;
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in Entries(configPath))
        {
            if (key is not ("robot_config" or "output_dir" or "interval_s" or "retain_cycles" or "max_file_bytes" or "files") || !settings.TryAdd(key, value))
                throw new InvalidDataException($"Unknown or duplicate reducer-capture key: {key}");
        }
        if (!settings.TryGetValue("robot_config", out string? robotConfig) || string.IsNullOrWhiteSpace(robotConfig))
            throw new InvalidDataException("robot_config is required; point it to the verified REAL robot configuration.");
        string Resolve(string value) => Path.GetFullPath(value, parent);
        string robotPath = Resolve(robotConfig);
        string[] files = settings.GetValueOrDefault("files", string.Join(',', AllowedFiles)).Split(',').Select(s => s.Trim()).ToArray();
        if (files.Length == 0 || files.Any(f => !AllowedFiles.Contains(f, StringComparer.Ordinal)) || files.Distinct().Count() != files.Length)
            throw new InvalidDataException("files must contain unique documented file names from: " + string.Join(", ", AllowedFiles));
        return new()
        {
            RobotConfig = robotPath,
            OutputDirectory = Resolve(settings.GetValueOrDefault("output_dir", "../data/reducer-capture")),
            Devices = LoadRobots(robotPath), Files = files,
            IntervalSeconds = Integer(settings.GetValueOrDefault("interval_s", "3600"), 300, 86400, "interval_s"),
            RetainCycles = Integer(settings.GetValueOrDefault("retain_cycles", "8"), 1, 48, "retain_cycles"),
            MaxFileBytes = Integer(settings.GetValueOrDefault("max_file_bytes", "16777216"), 1024, 67108864, "max_file_bytes")
        };
    }

    private static IEnumerable<(string Key, string Value)> Entries(string path)
    {
        foreach (string source in File.ReadLines(path))
        {
            string line = source.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal)) continue;
            int equal = line.IndexOf('=');
            if (equal <= 0 || equal == line.Length - 1) throw new InvalidDataException($"Expected non-empty key=value in {Path.GetFileName(path)}.");
            yield return (line[..equal].Trim(), line[(equal + 1)..].Trim());
        }
    }

    private static IReadOnlyList<CaptureDevice> LoadRobots(string path)
    {
        var robots = new List<CaptureDevice>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in Entries(path))
        {
            if (key == "robot")
            {
                string[] parts = value.Split(',').Select(s => s.Trim()).ToArray();
                if (parts.Length is < 2 or > 4) throw new InvalidDataException("robot requires id,IPv4[,R1[,IO addresses]].");
                int id = Integer(parts[0], 1, 1000000, "robot ID");
                if (!IPAddress.TryParse(parts[1], out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
                    IPAddress.IsLoopback(ip) || ip.GetAddressBytes()[0] is 0 or >= 224 || ip.Equals(IPAddress.Broadcast))
                    throw new InvalidDataException("Reducer capture requires a real, unicast controller IPv4 address.");
                string group = parts.Length >= 3 ? parts[2] : "R1";
                if (group != "R1") throw new InvalidDataException("This pilot capture supports R1 only.");
                robots.Add(new(id, ip.ToString(), group));
            }
            else
            {
                if (!seenKeys.Add(key)) throw new InvalidDataException("Duplicate robot config key: " + key);
                if (key == "simulation_only")
                {
                    if (value != "0") throw new InvalidDataException("Simulation configuration is not an OEM reducer source.");
                }
                else if (key == "simulation_profiles") throw new InvalidDataException("Simulation profiles cannot be used for OEM reducer capture.");
                else if (key is not ("telemetry_ms" or "operating_every_s" or "alarms_every_s" or "extras_every_s" or "job_monitor_every_sample"))
                    throw new InvalidDataException("Unknown robot config key: " + key);
            }
        }
        if (robots.Count == 0 || robots.Select(r => r.Id).Distinct().Count() != robots.Count || robots.Select(r => r.Ip).Distinct().Count() != robots.Count)
            throw new InvalidDataException("Configure at least one robot; robot IDs and controller IPs must be unique.");
        return robots;
    }
}
