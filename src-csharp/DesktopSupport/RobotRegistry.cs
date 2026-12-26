using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RmsCollector.DesktopSupport;

internal sealed record RobotRegistration
{
    public string Name { get; init; } = "";
    public string Ip { get; init; } = "";
    public string Group { get; init; } = "R1";
    public bool Enabled { get; init; } = true;
    public int[] Io { get; init; } = [];
    [JsonIgnore] public string OpcPath => "RMS/Robots/" + Name.ToUpperInvariant();
}

internal sealed record RegistryDocument
{
    public int SchemaVersion { get; init; } = 1;
    public long Revision { get; init; }
    public string Endpoint { get; init; } = RegistryRules.DefaultEndpoint;
    public string Source { get; init; } = "real";
    public int TelemetryMs { get; init; } = 5000;
    public RobotRegistration[] Robots { get; init; } = [];
}

internal static partial class RegistryRules
{
    // Not a fleet limit: rejects a damaged file or a query against the wrong table.
    public const int SanityLimit = 5000;

    // Advertise this Windows PC, not the Ignition Gateway's loopback address.
    // A custom DNS name or IP explicitly saved by the operator is retained.
    public static string DefaultEndpoint => $"opc.tcp://{Environment.MachineName}:4845/RMS/Collector";

    private static string NormalizeEndpoint(Uri endpoint, string original)
    {
        if (!endpoint.IsLoopback) return original.Trim();
        // Migrate old localhost/127.0.0.1/::1 settings without changing port or path.
        var builder = new UriBuilder(endpoint) { Host = Environment.MachineName };
        return builder.Uri.AbsoluteUri;
    }
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidName();

    public static RobotRegistration ValidateRobot(RobotRegistration robot)
    {
        if (robot is null) throw new InvalidDataException("Data robot kosong.");
        string name = robot.Name?.Trim() ?? "";
        if (!ValidName().IsMatch(name))
            throw new InvalidDataException("Nama robot harus diawali huruf; maksimal 64 karakter: huruf, angka, _ - atau titik. Contoh: DMR-103L.");
        string ip = robot.Ip?.Trim() ?? "";
        if (ip.Split('.').Length != 4 || !IPAddress.TryParse(ip, out var parsed) ||
            parsed.AddressFamily != AddressFamily.InterNetwork || parsed.ToString() != ip ||
            parsed.GetAddressBytes()[0] is 0 or >= 224 || parsed.Equals(IPAddress.Broadcast))
            throw new InvalidDataException("IP controller harus IPv4 unicast lengkap, contoh 192.168.1.31; bukan hostname atau alamat broadcast.");
        if (robot.Group != "R1") throw new InvalidDataException("Collector pilot ini mendukung control group R1.");
        if (robot.Io is null || robot.Io.Length > 24 || robot.Io.Any(n => n is < 1 or > 99999) || robot.Io.Distinct().Count() != robot.Io.Length)
            throw new InvalidDataException("IO: maksimal 24 alamat byte unik antara 1 dan 99999.");
        return robot with { Name = name, Ip = ip, Io = robot.Io.ToArray() };
    }

    public static RegistryDocument Validate(RegistryDocument document)
    {
        if (document.SchemaVersion != 1 || document.Revision < 0 || document.Robots is null || document.Robots.Length > SanityLimit)
            throw new InvalidDataException($"Format konfigurasi tidak didukung (schemaVersion=1; {SanityLimit} robot terdaftar atau kurang).");
        if (document.Source is not ("real" or "demo")) throw new InvalidDataException("Source harus real atau demo.");
        if (document.TelemetryMs is < 1000 or > 3600000) throw new InvalidDataException("Interval telemetry minimal 1000 ms.");
        if (!Uri.TryCreate(document.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "opc.tcp" ||
            endpoint.Port is < 1 or > 65535 || endpoint.Host is "0.0.0.0" or "::" ||
            !string.IsNullOrEmpty(endpoint.Query + endpoint.Fragment + endpoint.UserInfo))
            throw new InvalidDataException("Endpoint harus opc.tcp://nama-PC:port/RMS/Collector (gunakan alamat PC collector yang terjangkau Ignition).");
        var robots = document.Robots.Select(ValidateRobot).ToArray();
        if (robots.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != robots.Length)
            throw new InvalidDataException("Nama robot sudah dipakai (huruf besar/kecil dianggap sama).");
        if (robots.Select(r => r.Ip).Distinct(StringComparer.Ordinal).Count() != robots.Length)
            throw new InvalidDataException("IP sudah dipakai robot lain. Satu IP controller hanya satu robot R1 pada pilot ini.");
        return document with { Endpoint = NormalizeEndpoint(endpoint, document.Endpoint), Robots = robots };
    }
}

internal sealed class RegistryStore : IDisposable
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly FileStream lease;
    private string? lastContent;
    private long lastRevision;
    public string FilePath { get; }
    public string DirectoryPath => Path.GetDirectoryName(FilePath)!;

    public RegistryStore(string path)
    {
        FilePath = Path.GetFullPath(path);
        Directory.CreateDirectory(DirectoryPath);
        try { lease = new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) { throw new IOException("Konfigurasi sedang dipakai aplikasi collector lain. Tutup instance yang memakai folder sama.", error); }
    }

    public RegistryDocument Load()
    {
        lastContent = File.Exists(FilePath) ? File.ReadAllText(FilePath) : null;
        if (lastContent is null) { lastRevision = 0; return new RegistryDocument(); }
        try
        {
            var loaded = JsonSerializer.Deserialize<RegistryDocument>(lastContent, Json)
                ?? throw new InvalidDataException("Konfigurasi kosong.");
            var document = RegistryRules.Validate(loaded);
            lastRevision = document.Revision;
            // Persist the migrated address once, using the existing revision check,
            // file lease, atomic replacement and .bak backup mechanism.
            // This does not change the robot list, source, or polling interval.
            return !string.Equals(loaded.Endpoint, document.Endpoint, StringComparison.Ordinal)
                ? Save(document)
                : document;
        }
        catch (JsonException error) { throw new InvalidDataException("robots.json tidak valid. Pulihkan robots.json.bak setelah menutup aplikasi; file asli tidak ditimpa.", error); }
    }

    public RegistryDocument Save(RegistryDocument document)
    {
        var valid = RegistryRules.Validate(document);
        if (valid.Revision != lastRevision) throw new IOException("Versi konfigurasi sudah berubah. Muat ulang sebelum menyimpan perubahan lama.");
        string? disk = File.Exists(FilePath) ? File.ReadAllText(FilePath) : null;
        if (disk != lastContent) throw new IOException("robots.json berubah di luar aplikasi. Buka ulang collector agar perubahan tidak tertimpa.");
        var saved = valid with { Revision = checked(valid.Revision + 1) };
        string content = JsonSerializer.Serialize(saved, Json) + Environment.NewLine;
        string temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(content);
                stream.Write(bytes);
                stream.Flush(true);
            }
            if (disk is null) File.Move(temp, FilePath);
            else File.Replace(temp, FilePath, FilePath + ".bak");
            lastContent = content;
            lastRevision = saved.Revision;
            return saved;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void Dispose() => lease.Dispose();
}
