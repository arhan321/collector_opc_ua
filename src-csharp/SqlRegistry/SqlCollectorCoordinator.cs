using RmsCollector.DesktopSupport;

namespace RmsCollector.SqlRegistry;

// The UI serializes calls. Runtime independently serializes all session changes.
// A SQL failure fences collection; a cached local IP is never silently used as
// a substitute for a successfully loaded SQL master.
internal sealed class SqlCollectorCoordinator(ICollectorRuntime runtime)
{
    private ISqlRobotRepository? repository;
    public bool HasRepository => repository is not null;
    public SqlMasterSnapshot Snapshot { get; private set; } = new([], [], false);
    public bool Ready { get; private set; }
    public DateTime? LastSyncUtc { get; private set; }
    public string Status { get; private set; } = "SQL BELUM TERHUBUNG";
    public bool CollectionRequested { get; private set; }
    public string TargetError { get; private set; } = "";
    public IReadOnlyDictionary<long, string> Skipped { get; private set; } = new Dictionary<long, string>();
    public bool IsTarget(string name) => Ready && TargetError.Length == 0 && runtime.Document.Robots.Any(r => r.Enabled && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public async Task ConnectAsync(ISqlRobotRepository candidate)
    {
        // Changing database connection is an explicit stop boundary.
        CollectionRequested = false;
        TargetError = "";
        await runtime.StopAsync().ConfigureAwait(false);
        repository = candidate;
        Ready = false;
        await RefreshAsync().ConfigureAwait(false);
    }

    public async Task RefreshAsync()
    {
        if (repository is null) throw new InvalidOperationException("Atur koneksi SQL terlebih dahulu.");
        try
        {
            var snapshot = await repository.LoadAsync().ConfigureAwait(false);
            await ApplySnapshot(snapshot).ConfigureAwait(false);
        }
        catch
        {
            await Fence("SQL GAGAL / COLLECTOR DIHENTIKAN").ConfigureAwait(false);
            throw;
        }
    }

    private async Task ApplySnapshot(SqlMasterSnapshot snapshot, IReadOnlyDictionary<string, int[]>? localIo = null)
    {
        SqlProjection projection;
        try { projection = SqlRegistryRules.Project(runtime.Document, snapshot, localIo); }
        catch (InvalidDataException error)
        {
            // SQL is connected. Keep its latest rows editable so the problem
            // can be corrected without a dead end.
            bool changed = TargetError != error.Message || CollectionRequested || runtime.Running;
            CollectionRequested = false;
            await runtime.StopAsync().ConfigureAwait(false);
            Snapshot = snapshot;
            Ready = true;
            LastSyncUtc = DateTime.UtcNow;
            TargetError = error.Message;
            Skipped = new Dictionary<long, string>();
            Status = "SQL TERHUBUNG / KONFIGURASI ROBOT BELUM SIAP";
            if (changed) AppLog.Write("[SQL CONFIG] " + TargetError);
            return;
        }
        var projected = projection.Document;
        foreach (var robot in snapshot.Robots)
            if (projection.Skipped.TryGetValue(robot.RobotKey, out string? reason) && Skipped.GetValueOrDefault(robot.RobotKey) != reason)
                AppLog.Write($"[SQL CONFIG] {robot.RobotCode} belum dapat dibaca: {reason} Robot lain tetap berjalan.");
        Skipped = projection.Skipped;
        if (!SqlRegistryRules.SameTargets(runtime.Document, projected))
            await runtime.ApplyAsync(projected).ConfigureAwait(false);
        // If SQL temporarily has no active robots, keep the user's Start intent.
        // A later active master row joins automatically. Explicit Stop cancels it.
        if (CollectionRequested && !runtime.Running && projected.Robots.Any(r => r.Enabled))
            await runtime.StartAsync().ConfigureAwait(false);
        Snapshot = snapshot;
        TargetError = "";
        Ready = true;
        LastSyncUtc = DateTime.UtcNow;
        Status = snapshot.CanWrite ? "SQL TERHUBUNG / SEMUA ROBOT AKTIF OTOMATIS" : "SQL TERHUBUNG / OTOMATIS / MASTER HANYA BACA";
    }

    public async Task StartAsync()
    {
        await RefreshAsync().ConfigureAwait(false); // Always validate current IP before starting SDK.
        if (TargetError.Length > 0) throw new InvalidDataException(TargetError);
        if (!runtime.Document.Robots.Any(r => r.Enabled))
            throw new InvalidOperationException(Skipped.Count > 0
                ? "Belum ada robot yang datanya lengkap pada master SQL. Contoh: " + Snapshot.Robots.Where(r => Skipped.ContainsKey(r.RobotKey)).Select(r => r.RobotCode + ": " + Skipped[r.RobotKey]).First()
                : "Belum ada robot aktif pada master SQL. Tambahkan/aktifkan robot, lalu Mulai Collector.");
        await runtime.StartAsync().ConfigureAwait(false);
        CollectionRequested = true;
    }

    public async Task StopAsync()
    {
        CollectionRequested = false;
        await runtime.StopAsync().ConfigureAwait(false);
    }

    public async Task SaveRobotAsync(SqlRobotRow? original, SqlRobotEdit edit, int[] io)
    {
        if (!Ready || repository is null || !Snapshot.CanWrite) throw new InvalidOperationException("Koneksi SQL dengan izin INSERT/UPDATE dibutuhkan untuk CRUD.");
        edit = SqlRegistryRules.Validate(edit);
        var localIo = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase) { [edit.RobotCode] = io.ToArray() };
        // Validate against the other master rows before committing a database change.
        var preview = new SqlRobotRow(original?.RobotKey ?? -1, original?.ControllerKey ?? -1,
            edit.RobotCode, edit.DisplayName, edit.Model, edit.Ip, "PREVIEW", edit.NewControllerModel, "R1", 6,
            edit.IsActive, edit.Line, edit.Station, edit.RobotGroupKey, null);
        var previewRows = Snapshot.Robots.Where(r => original is null || r.RobotKey != original.RobotKey).Append(preview).ToArray();
        _ = RegistryRules.ValidateRobot(new() { Name = edit.RobotCode, Ip = edit.Ip, Io = io });
        // Other rows may still need work; only a problem with this robot blocks its save.
        if (TargetError.Length == 0 && SqlRegistryRules.Project(runtime.Document, Snapshot with { Robots = previewRows }, localIo)
            .Skipped.TryGetValue(preview.RobotKey, out string? problem))
            throw new InvalidDataException(problem);
        try
        {
            if (original is null) await repository.CreateAsync(edit).ConfigureAwait(false);
            else await repository.UpdateAsync(original, edit).ConfigureAwait(false);
            AppLog.Write("[SQL] " + (original is null ? "CREATE " : "UPDATE ") + edit.RobotCode + " | IP=" + edit.Ip + "; commit diterima, memuat master terbaru.");
            await ApplySnapshot(await repository.LoadAsync().ConfigureAwait(false), localIo).ConfigureAwait(false);
        }
        catch
        {
            // SQL may already have committed even if the later read/local write fails.
            // Stop the old IP session, expose the error, and require a fresh SQL load.
            await Fence("CRUD BELUM TERKONFIRMASI; MUAT ULANG SQL SEBELUM MENGULANG").ConfigureAwait(false);
            throw;
        }
    }

    public async Task ArchiveAsync(SqlRobotRow original)
    {
        if (!Ready || repository is null || !Snapshot.CanWrite) throw new InvalidOperationException("Izin UPDATE SQL dibutuhkan untuk mengarsipkan robot.");
        try
        {
            await repository.ArchiveAsync(original).ConfigureAwait(false);
            AppLog.Write("[SQL] ARCHIVE " + original.RobotCode + "; histori dipertahankan, memuat master terbaru.");
            await ApplySnapshot(await repository.LoadAsync().ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch
        {
            await Fence("ARSIP BELUM TERKONFIRMASI; MUAT ULANG SQL").ConfigureAwait(false);
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        CollectionRequested = false;
        TargetError = "";
        Skipped = new Dictionary<long, string>();
        await runtime.StopAsync().ConfigureAwait(false);
        Ready = false; repository = null;
        Status = "SQL BELUM TERHUBUNG";
    }

    private async Task Fence(string message)
    {
        CollectionRequested = false;
        Ready = false;
        Status = message;
        try { await runtime.StopAsync().ConfigureAwait(false); }
        finally { AppLog.Write("[SQL] " + message); }
    }
}
