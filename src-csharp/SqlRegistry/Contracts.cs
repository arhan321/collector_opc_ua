using RmsCollector.DesktopSupport;
using Microsoft.Data.SqlClient;

namespace RmsCollector.SqlRegistry;

internal sealed record DatabaseOptions
{
    public string Server { get; init; } = "sv-db-ignkep";
    public string Database { get; init; } = "rms";
    public string User { get; init; } = "arhan";
    public bool TrustServerCertificate { get; init; }

    public string ConnectionString(string password)
    {
        if (string.IsNullOrWhiteSpace(Server) || Server.Length > 256 || Server.Any(char.IsControl))
            throw new InvalidDataException("Host SQL Server tidak valid.");
        if (!Database.Equals("rms", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Paket ini hanya mengelola database rms sesuai schema yang ditinjau.");
        if (string.IsNullOrWhiteSpace(User) || string.IsNullOrEmpty(password))
            throw new InvalidDataException("Username dan password SQL diperlukan.");
        return new SqlConnectionStringBuilder
        {
            DataSource = Server.Trim(), InitialCatalog = Database, UserID = User.Trim(), Password = password,
            IntegratedSecurity = false, Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = TrustServerCertificate, PersistSecurityInfo = false,
            ConnectTimeout = 5, ConnectRetryCount = 0, ApplicationName = "RMS Collector Desktop 2.3 Auto SQL",
            Pooling = true, MinPoolSize = 0, MaxPoolSize = 4, MultipleActiveResultSets = false
        }.ConnectionString;
    }
}

// Database keys are hidden relationship/concurrency keys only. Acquisition takes
// RobotCode + Ip and never derives a controller address from these numbers.
internal sealed record SqlRobotRow(long RobotKey, long ControllerKey, string RobotCode, string DisplayName,
    string Model, string Ip, string ControllerCode, string ControllerModel, string ControlGroup,
    short AxisCount, bool IsActive, string? Line, string? Station, long? RobotGroupKey,
    DateTimeOffset? UpdatedAt)
{
    public string OpcPath => "RMS/Robots/" + RobotCode.ToUpperInvariant();
}

internal sealed record SqlRobotEdit(string RobotCode, string DisplayName, string Model, string Ip,
    string NewControllerModel, bool IsActive, string? Line, string? Station, long? RobotGroupKey);
internal sealed record SqlGroup(long Key, string Name);
internal sealed record SqlMasterSnapshot(SqlRobotRow[] Robots, SqlGroup[] Groups, bool CanWrite);
// Skipped: active master rows that cannot be collected yet, by robot key, with the reason to show.
internal sealed record SqlProjection(RegistryDocument Document, IReadOnlyDictionary<long, string> Skipped);

internal interface ISqlRobotRepository
{
    Task<SqlMasterSnapshot> LoadAsync(CancellationToken token = default);
    Task<SqlRobotRow> CreateAsync(SqlRobotEdit edit, CancellationToken token = default);
    Task<SqlRobotRow> UpdateAsync(SqlRobotRow original, SqlRobotEdit edit, CancellationToken token = default);
    Task ArchiveAsync(SqlRobotRow original, CancellationToken token = default);
}

// Separates coordinator decisions from Windows/SDK/network runtime execution.
internal interface ICollectorRuntime
{
    RegistryDocument Document { get; }
    bool Running { get; }
    Task StartAsync();
    Task StopAsync();
    Task ApplyAsync(RegistryDocument candidate);
}

internal static class SqlRegistryRules
{
    public static SqlRobotEdit Validate(SqlRobotEdit edit)
    {
        var identity = RegistryRules.ValidateRobot(new() { Name = edit.RobotCode, Ip = edit.Ip });
        static string Text(string? value, int max, string label, bool required = false)
        {
            string text = value?.Trim() ?? "";
            if (text.Length > max || text.Any(char.IsControl) || (required && text.Length == 0))
                throw new InvalidDataException(label + " tidak valid.");
            return text;
        }
        return edit with
        {
            RobotCode = identity.Name, Ip = identity.Ip,
            DisplayName = Text(edit.DisplayName, 150, "Nama tampilan", true),
            Model = Text(edit.Model, 80, "Model robot", true),
            NewControllerModel = Text(edit.NewControllerModel, 80, "Model controller", true),
            Line = Text(edit.Line, 100, "Line") is { Length: > 0 } line ? line : null,
            Station = Text(edit.Station, 100, "Station") is { Length: > 0 } station ? station : null
        };
    }

    public static void RequireUnchanged(SqlRobotRow original, SqlRobotRow locked)
    {
        if (original != locked)
            throw new InvalidOperationException("Data robot berubah sejak dibuka (mungkin diperbarui CIT). Muat Ulang SQL lalu ulangi edit agar perubahan terbaru tidak tertimpa.");
    }

    // A master row that cannot be collected is reported by robot and reason; it never stops
    // the robots whose data is complete and it is never left out silently.
    public static SqlProjection Project(RegistryDocument current, SqlMasterSnapshot snapshot,
        IReadOnlyDictionary<string, int[]>? localIo = null)
    {
        var active = snapshot.Robots.Where(r => r.IsActive).ToArray();
        var savedByName = current.Robots.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
        var savedByIp = current.Robots.ToDictionary(r => r.Ip, StringComparer.Ordinal);
        var skipped = new Dictionary<long, string>();
        var ready = new List<(SqlRobotRow Row, RobotRegistration Target)>();
        foreach (var robot in active)
        {
            if (robot.ControlGroup != "R1" || robot.AxisCount != 6)
            {
                skipped[robot.RobotKey] = "Collector hanya mendukung R1 / 6 axis.";
                continue;
            }
            // Local IO remains configurable; collection membership comes ONLY from SQL activity.
            int[] io = localIo is not null && localIo.TryGetValue(robot.RobotCode, out var configured) ? configured
                : (savedByName.GetValueOrDefault(robot.RobotCode) ?? savedByIp.GetValueOrDefault(robot.Ip))?.Io ?? [];
            try
            {
                ready.Add((robot, RegistryRules.ValidateRobot(new()
                {
                    Name = robot.RobotCode, Ip = robot.Ip, Enabled = true, Group = robot.ControlGroup, Io = io.ToArray()
                })));
            }
            catch (InvalidDataException error) { skipped[robot.RobotKey] = error.Message; }
        }
        // Do not guess which of two rows is right. A robot already collected under this name and address
        // continues; every other claimant waits until the master is corrected.
        void Ambiguous(Func<RobotRegistration, string> key, StringComparer comparer, string label)
        {
            foreach (var same in ready.GroupBy(x => key(x.Target), comparer).Where(x => x.Count() > 1).Select(x => x.ToArray()).ToArray())
            {
                var known = same.Where(x => savedByName.TryGetValue(x.Target.Name, out var saved) && saved.Ip == x.Target.Ip).ToArray();
                foreach (var (row, _) in same)
                    if (known.Length != 1 || row.RobotKey != known[0].Row.RobotKey)
                        skipped[row.RobotKey] = $"{label} dipakai {same.Length} robot aktif: {string.Join(", ", same.Take(5).Select(x => x.Row.RobotCode))}.";
            }
            ready.RemoveAll(x => skipped.ContainsKey(x.Row.RobotKey));
        }
        Ambiguous(r => r.Name, StringComparer.OrdinalIgnoreCase, "Kode robot");
        Ambiguous(r => r.Ip, StringComparer.Ordinal, "IP controller");
        var robots = ready.Select(x => x.Target).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(RegistryRules.Validate(current with { Robots = robots }), skipped);
    }

    public static bool SameTargets(RegistryDocument left, RegistryDocument right) =>
        left.Endpoint == right.Endpoint && left.Source == right.Source && left.TelemetryMs == right.TelemetryMs &&
        left.Robots.Length == right.Robots.Length && left.Robots.Zip(right.Robots).All(pair =>
            pair.First.Name == pair.Second.Name && pair.First.Ip == pair.Second.Ip && pair.First.Group == pair.Second.Group &&
            pair.First.Enabled == pair.Second.Enabled && pair.First.Io.SequenceEqual(pair.Second.Io));
}
