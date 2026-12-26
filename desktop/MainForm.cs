using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using RmsCollector.DesktopSupport;
using RmsCollector.SqlRegistry;

namespace RmsCollector.Desktop;

internal sealed class MainForm : Form
{
    private readonly RegistryStore store;
    private readonly CollectorRuntime runtime;
    private readonly SqlCollectorCoordinator sql;
    private readonly DatabaseProfileStore profile;
    private readonly Label databaseState = Theme.Label("SQL BELUM TERHUBUNG");
    private readonly Button database = Theme.Button("Database RMS...");
    private readonly Button reloadSql = Theme.Button("Muat Ulang SQL");
    private readonly ConcurrentQueue<string> pendingLogs = new();
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 500 };
    private readonly DataGridView grid = new RobotGrid();
    private SqlRobotRow[] shown = [];
    private readonly TextBox endpoint = Theme.TextBox();
    private readonly ComboBox source = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 205, BackColor = Theme.Input, ForeColor = Theme.Text };
    private readonly NumericUpDown cadence = new() { Minimum = 1000, Maximum = 3600000, Increment = 1000, Value = 5000, Width = 100, BackColor = Theme.Input, ForeColor = Theme.Text };
    private readonly Label state = Theme.Label("STOPPED", true);
    private readonly Label count = Theme.Label("0 ROBOT");
    private readonly Label selectedInfo = Theme.Label("Tambah robot untuk memulai.");
    private readonly TextBox torque = Theme.TextBox();
    private readonly TextBox position = Theme.TextBox();
    private readonly TextBox home = Theme.TextBox();
    private readonly TextBox shock = Theme.TextBox();
    private readonly TextBox log = Theme.TextBox();
    private readonly Button start = Theme.Button("Mulai Collector", Theme.Accent);
    private readonly Button stop = Theme.Button("Hentikan");
    private readonly Button add = Theme.Button("+ Tambah");
    private readonly Button edit = Theme.Button("Edit");
    private readonly Button delete = Theme.Button("Hapus / Arsip");
    private readonly Button apply = Theme.Button("Simpan Pengaturan");
    private bool busy, allowClose, dialogOpen;

    public MainForm(RegistryStore store, CollectorRuntime runtime)
    {
        this.store = store; this.runtime = runtime;
        sql = new SqlCollectorCoordinator(runtime);
        profile = new DatabaseProfileStore(store.DirectoryPath); profile.Load();
        Theme.Form(this);
        Text = "RMS Collector | v2.4.0 Auto SQL | Semua robot aktif";
        ClientSize = new Size(1380, 900);
        MinimumSize = new Size(1200, 820);
        var main = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22), RowCount = 9, ColumnCount = 1 };
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 85));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 47));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 102));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 166));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 120));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));

        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = Theme.Panel, Padding = new Padding(14, 7, 14, 7) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 52));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 48));
        var titleBox = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        titleBox.Controls.Add(Theme.Label("RMS  /  YMCONNECT COLLECTOR", true));
        titleBox.Controls.Add(Theme.Label("Master SQL RMS  |  Nama robot + IP controller  |  OPC UA"));
        var statusBox = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        state.Font = new Font("Segoe UI", 12, FontStyle.Bold);
        statusBox.Controls.Add(state); statusBox.Controls.Add(count);
        header.Controls.Add(titleBox, 0, 0); header.Controls.Add(statusBox, 1, 0);
        main.Controls.Add(header, 0, 0);
        var sqlBar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        databaseState.AutoSize = false; databaseState.Width = 620; databaseState.Height = 38; databaseState.AutoEllipsis = true;
        sqlBar.Controls.AddRange([database, reloadSql, databaseState]); main.Controls.Add(sqlBar, 0, 1);

        var settings = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 3, Padding = new Padding(0, 6, 0, 0) };
        settings.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        settings.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
        settings.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        settings.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
        settings.Controls.Add(Theme.Label("OPC UA endpoint di PC collector"), 0, 0);
        settings.Controls.Add(Theme.Label("Sumber data"), 1, 0);
        settings.Controls.Add(Theme.Label("Interval (ms)"), 2, 0);
        source.Items.AddRange(["YMConnect / ROBOT ASLI", "LOCAL DEMO / SIMULASI"]);
        source.SelectedIndexChanged += (_, _) => TickView();
        endpoint.TextChanged += (_, _) => TickView();
        cadence.ValueChanged += (_, _) => TickView();
        endpoint.Margin = new Padding(0, 3, 12, 0);
        settings.Controls.Add(endpoint, 0, 1); settings.Controls.Add(source, 1, 1);
        settings.Controls.Add(cadence, 2, 1); settings.Controls.Add(apply, 3, 1);
        var settingNote = Theme.Label("Tambah, arsip, dan ganti IP robot tidak menghentikan robot lain. Menyimpan pengaturan atau IO byte me-restart sesi OPC UA. Tidak ada fallback data demo.");
        settings.Controls.Add(settingNote, 0, 2); settings.SetColumnSpan(settingNote, 4);
        main.Controls.Add(settings, 0, 2);

        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        var copyPath = Theme.Button("Salin Path OPC");
        var files = Theme.Button("Folder Data");
        var certs = Theme.Button("Folder Sertifikat");
        toolbar.Controls.AddRange([add, edit, delete, start, stop, copyPath, files, certs]);
        main.Controls.Add(toolbar, 0, 3);
        SetupGrid(); main.Controls.Add(grid, 0, 4);

        var details = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 5, ColumnCount = 1, BackColor = Theme.Panel, Padding = new Padding(12, 5, 12, 3) };
        details.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        details.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        selectedInfo.AutoSize = false; selectedInfo.Dock = DockStyle.Fill; selectedInfo.AutoEllipsis = true;
        details.Controls.Add(selectedInfo, 0, 0);
        torque.ReadOnly = true; torque.Font = new Font("Consolas", 10); torque.Margin = new Padding(0, 2, 0, 2);
        details.Controls.Add(torque, 0, 1);
        for (int i = 2; i <= 3; i++) details.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        details.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        foreach (var field in new[] { position, home, shock })
        {
            field.ReadOnly = true; field.Font = new Font("Consolas", 9); field.Margin = new Padding(0, 2, 0, 2);
        }
        details.Controls.Add(position, 0, 2);
        details.Controls.Add(home, 0, 3);
        details.Controls.Add(shock, 0, 4);
        main.Controls.Add(details, 0, 5);
        main.Controls.Add(Theme.Label("EVENT LOG  /  koneksi, pergantian sesi, dan certificate trust"), 0, 6);
        log.Multiline = true; log.ReadOnly = true; log.ScrollBars = ScrollBars.Vertical; log.Font = new Font("Consolas", 9); log.WordWrap = true;
        main.Controls.Add(log, 0, 7);
        var footer = new LinkLabel { Text = store.FilePath, Dock = DockStyle.Fill, LinkColor = Theme.Muted, AutoEllipsis = true };
        footer.LinkClicked += (_, _) => OpenDirectory(store.DirectoryPath);
        main.Controls.Add(footer, 0, 8);
        Controls.Add(main);

        add.Click += async (_, _) => await EditRobotAsync(null);
        edit.Click += async (_, _) => { if (Selected() is { } robot) await EditRobotAsync(robot); };
        delete.Click += async (_, _) => await DeleteRobotAsync();
        start.Click += async (_, _) => await PerformAsync(sql.StartAsync);
        stop.Click += async (_, _) => await PerformAsync(sql.StopAsync);
        apply.Click += async (_, _) =>
        {
            var candidate = runtime.Document with { Endpoint = endpoint.Text, Source = source.SelectedIndex == 1 ? "demo" : "real", TelemetryMs = (int)cadence.Value };
            await PerformAsync(() => runtime.ApplyAsync(candidate));
        };
        database.Click += async (_, _) => await ConfigureDatabaseAsync();
        reloadSql.Click += async (_, _) => await PerformAsync(sql.RefreshAsync, preserveSettings: true);
        copyPath.Click += (_, _) =>
        {
            if (Selected() is { } robot)
            {
                try { Clipboard.SetText(robot.OpcPath); QueueLog("[OPC PATH] " + robot.OpcPath + " (namespace index: browse dari server)"); }
                catch (System.Runtime.InteropServices.ExternalException error) { QueueLog("[CLIPBOARD] " + error.Message); }
            }
        };
        files.Click += (_, _) => OpenDirectory(store.DirectoryPath);
        certs.Click += (_, _) =>
        {
            try { Directory.CreateDirectory(Path.Combine(runtime.PkiDirectory, "trusted", "certs")); }
            catch (IOException error) { QueueLog("[CERT] " + error.Message); return; }
            catch (UnauthorizedAccessException error) { QueueLog("[CERT] " + error.Message); return; }
            QueueLog("[CERT] Trust hanya sertifikat Ignition yang sudah diverifikasi ke trusted/certs; trust sertifikat server collector juga di Ignition. Restart collector setelah trust.");
            OpenDirectory(runtime.PkiDirectory);
        };
        grid.SelectionChanged += (_, _) => RefreshDetails();
        grid.CellDoubleClick += async (_, e) => { if (e.RowIndex >= 0 && Selected() is { } robot && !busy && edit.Enabled) await EditRobotAsync(robot); };
        AppLog.Written += QueueLog;
        timer.Tick += async (_, _) =>
        {
            TickView();
            if (!busy && !dialogOpen && sql.Ready && sql.LastSyncUtc is { } sync && DateTime.UtcNow - sync >= TimeSpan.FromSeconds(10))
                await PerformAsync(sql.RefreshAsync, showMessage: false, preserveSettings: true);
        };
        FormClosing += ClosingAsync;
        FormClosed += (_, _) => { timer.Dispose(); AppLog.Written -= QueueLog; };
        RefreshConfiguration();
        QueueLog("[READY] Atur Database RMS lalu Muat SQL. Mulai Collector membaca SEMUA robot aktif secara otomatis, tanpa batas jumlah. Klik judul kolom KONEKSI untuk mengumpulkan robot yang bermasalah.");
        if (profile.LoadProblem is { } problem) QueueLog("[SQL PROFILE] " + problem);
        Shown += async (_, _) =>
        {
            if (profile.Password.Length > 0)
                await PerformAsync(() => sql.ConnectAsync(new SqlRobotRepository(profile.Options, profile.Password)));
        };
        timer.Start(); TickView();
    }

    private void SetupGrid()
    {
        grid.Dock = DockStyle.Fill; grid.ReadOnly = true; grid.MultiSelect = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.AllowUserToAddRows = grid.AllowUserToDeleteRows = grid.AllowUserToResizeRows = false;
        grid.RowHeadersVisible = false; grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.BackgroundColor = Theme.Panel; grid.BorderStyle = BorderStyle.None;
        grid.EnableHeadersVisualStyles = false; grid.GridColor = Theme.Input;
        grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Theme.Input, ForeColor = Theme.Muted, Font = new Font("Segoe UI", 9, FontStyle.Bold) };
        grid.DefaultCellStyle = new DataGridViewCellStyle { BackColor = Theme.Panel, ForeColor = Theme.Text, SelectionBackColor = Color.FromArgb(29, 80, 95), SelectionForeColor = Theme.Text, Padding = new Padding(6, 2, 6, 2) };
        grid.RowTemplate.Height = 38; grid.ColumnHeadersHeight = 34;
        foreach (var column in new[] { ("name", "KODE ROBOT", 130), ("display", "NAMA TAMPILAN", 140), ("ip", "IP CONTROLLER", 120), ("group", "GROUP", 60),
            ("active", "MASTER SQL", 90), ("status", "KONEKSI / SUMBER", 150), ("read", "TORQUE TERAKHIR", 140) })
        {
            int index = grid.Columns.Add(column.Item1, column.Item2);
            grid.Columns[index].FillWeight = column.Item3;
            grid.Columns[index].SortMode = DataGridViewColumnSortMode.Automatic;
        }
    }

    private SqlRobotRow? Selected() => grid.SelectedRows.Count == 1 ? grid.SelectedRows[0].Tag as SqlRobotRow : null;

    private void RefreshConfiguration(bool preserveSettings = false)
    {
        if (!preserveSettings)
        {
            endpoint.Text = runtime.Document.Endpoint;
            source.SelectedIndex = runtime.Document.Source == "demo" ? 1 : 0;
            cadence.Value = runtime.Document.TelemetryMs;
        }
        // SQL is read again every 10 seconds. Rebuild only when the master really changed, so a long
        // list keeps its scroll position while someone is reading it.
        if (!shown.SequenceEqual(sql.Snapshot.Robots)) ShowRobots(sql.Snapshot.Robots);
        RefreshDetails();
    }

    private void ShowRobots(SqlRobotRow[] robots)
    {
        string? selected = Selected()?.RobotCode;
        int top = grid.FirstDisplayedScrollingRowIndex;
        var column = grid.SortedColumn;
        var direction = grid.SortOrder == SortOrder.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        grid.Rows.Clear();
        foreach (var robot in robots)
        {
            int index = grid.Rows.Add(robot.RobotCode, robot.DisplayName, robot.Ip, robot.ControlGroup,
                robot.IsActive ? "AKTIF / OTOMATIS" : "ARSIP", "STOPPED", "--");
            grid.Rows[index].Tag = robot;
        }
        if (column is not null)
        {
            RefreshRows(); // Sort by the real connection state, not by the placeholder text above.
            grid.Sort(column, direction);
        }
        foreach (DataGridViewRow row in grid.Rows)
            if (row.Tag is SqlRobotRow robot && string.Equals(robot.RobotCode, selected, StringComparison.OrdinalIgnoreCase)) row.Selected = true;
        // The grid refuses to scroll while it has no visible rows, for example when minimized.
        if (top >= 0 && grid.Rows.Count > 0 && grid.DisplayedRowCount(false) > 0)
            grid.FirstDisplayedScrollingRowIndex = Math.Min(top, grid.Rows.Count - 1);
        shown = robots;
    }

    private async Task ConfigureDatabaseAsync()
    {
        using var dialog = new DatabaseDialog(profile);
        DialogResult answer;
        dialogOpen = true;
        try { answer = dialog.ShowDialog(this); } finally { dialogOpen = false; }
        if (answer != DialogResult.OK || dialog.Repository is not { } repository) return;
        await PerformAsync(() => sql.ConnectAsync(repository));
    }

    private async Task EditRobotAsync(SqlRobotRow? original)
    {
        var local = original is null ? null : runtime.Document.Robots.FirstOrDefault(r => r.Name.Equals(original.RobotCode, StringComparison.OrdinalIgnoreCase));
        using var dialog = new SqlRobotDialog(original, sql.Snapshot.Groups, local);
        DialogResult answer;
        dialogOpen = true;
        try { answer = dialog.ShowDialog(this); } finally { dialogOpen = false; }
        if (answer != DialogResult.OK || dialog.Result is not { } replacement) return;
        await PerformAsync(() => sql.SaveRobotAsync(original, replacement, dialog.Io));
    }

    private async Task DeleteRobotAsync()
    {
        if (Selected() is not { } robot) return;
        DialogResult answer;
        dialogOpen = true;
        try { answer = MessageBox.Show(this, "Arsipkan " + robot.RobotCode + " (" + robot.Ip + ") pada master SQL? is_active menjadi 0. Histori dan relasi database tetap disimpan. " +
                "Robot ini otomatis berhenti dikoleksi.", "Hapus / Arsip robot SQL", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning); }
        finally { dialogOpen = false; }
        if (answer != DialogResult.OK) return;
        await PerformAsync(() => sql.ArchiveAsync(robot));
    }

    private async Task PerformAsync(Func<Task> action, bool showMessage = true, bool preserveSettings = false)
    {
        if (busy) return;
        busy = true; TickView();
        try { await Task.Run(action); }
        catch (Exception error)
        {
            QueueLog("[ERROR] " + error.Message);
            if (showMessage) MessageBox.Show(this, error.Message + "\n\nJika SQL mungkin sudah tersimpan, Muat Ulang SQL sebelum mengulangi CRUD. Periksa hasilnya agar tidak membuat duplikat. Lihat event log untuk status collector.",
                "RMS Collector", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { busy = false; RefreshConfiguration(preserveSettings); TickView(); }
    }

    private void TickView()
    {
        bool waiting = sql.CollectionRequested && sql.Ready && !runtime.Running;
        state.Text = busy ? "MEMPROSES... / " + runtime.Status : sql.TargetError.Length > 0 ? "MASTER ROBOT PERLU DILENGKAPI" : waiting ? "MENUNGGU ROBOT AKTIF SQL" : runtime.Status;
        state.ForeColor = runtime.Status.StartsWith("ERROR", StringComparison.Ordinal) ? Theme.Bad : runtime.Running ? Theme.Good : Theme.Warn;
        bool settingsDirty = endpoint.Text != runtime.Document.Endpoint ||
            source.SelectedIndex != (runtime.Document.Source == "demo" ? 1 : 0) || cadence.Value != runtime.Document.TelemetryMs;
        apply.Text = settingsDirty ? "Simpan Pengaturan *" : "Simpan Pengaturan";
        start.Enabled = !busy && sql.Ready && !settingsDirty && !runtime.Running && !sql.CollectionRequested && sql.Snapshot.Robots.Any(r => r.IsActive);
        stop.Enabled = !busy && (runtime.Running || sql.CollectionRequested);
        apply.Enabled = endpoint.Enabled = source.Enabled = cadence.Enabled = !busy;
        add.Enabled = !busy && !settingsDirty && sql.Ready && sql.Snapshot.CanWrite;
        edit.Enabled = !busy && !settingsDirty && sql.Ready && sql.Snapshot.CanWrite && Selected() is { ControlGroup: "R1", AxisCount: 6 };
        delete.Enabled = !busy && !settingsDirty && sql.Ready && sql.Snapshot.CanWrite && Selected() is { IsActive: true };
        database.Enabled = !busy;
        reloadSql.Enabled = !busy && sql.HasRepository;
        databaseState.Text = profile.Options.Server + " / rms / " + sql.Status + (sql.LastSyncUtc is { } last ? " / " + last.ToLocalTime().ToString("HH:mm:ss") : "");
        databaseState.ForeColor = sql.Ready ? Theme.Good : Theme.Warn;
        var (activeRobots, readRobots) = RefreshRows();
        count.Text = $"{grid.Rows.Count} MASTER SQL  /  {activeRobots} AKTIF" +
            (runtime.Running ? $"  /  {readRobots} TERBACA  /  {activeRobots - readRobots} BELUM" : "") +
            (runtime.Document.Source == "demo" ? "  /  SIMULASI" : "  /  ROBOT ASLI");
        RefreshDetails();
        int drained = 0;
        while (drained++ < 50 && pendingLogs.TryDequeue(out string? entry)) log.AppendText(entry + Environment.NewLine);
        if (log.TextLength > 65000) log.Text = log.Text[^45000..];
    }

    private (int Active, int Read) RefreshRows()
    {
        int activeRobots = 0, readRobots = 0;
        foreach (DataGridViewRow row in grid.Rows)
        {
            var robot = (SqlRobotRow)row.Tag!;
            var reading = runtime.Read(robot.RobotCode);
            if (reading is not null && reading.Ip != robot.Ip) reading = null;
            bool fresh = Fresh(reading);
            bool skipped = robot.IsActive && sql.Skipped.ContainsKey(robot.RobotKey);
            string text = !robot.IsActive ? "ARSIP SQL" : !sql.Ready ? "SQL UNAVAILABLE" : sql.TargetError.Length > 0 ? "PERIKSA MASTER SQL" : skipped ? "DATA BELUM LENGKAP" : !runtime.Running ? "SIAP OTOMATIS / STOPPED" : reading is null ? "MENUNGGU DATA" :
                !reading.Connected ? "DISCONNECTED" : !fresh ? "TORQUE UNAVAILABLE" : runtime.Document.Source == "demo" ? "SIMULASI / TERBACA" : "YMCONNECT / TERBACA";
            var color = fresh ? (runtime.Document.Source == "demo" ? Theme.Warn : Theme.Good) : skipped || reading is { Connected: false } ? Theme.Bad : Theme.Muted;
            // Assign only what changed; every assignment repaints a cell and this runs twice a second.
            var status = row.Cells["status"];
            if (!text.Equals(status.Value)) status.Value = text;
            if (status.Style.ForeColor != color) status.Style.ForeColor = color;
            string readAt = fresh ? reading!.TorqueAtUtc!.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "--";
            if (!readAt.Equals(row.Cells["read"].Value)) row.Cells["read"].Value = readAt;
            if (robot.IsActive) activeRobots++;
            if (robot.IsActive && fresh) readRobots++;
        }
        return (activeRobots, readRobots);
    }

    private bool Fresh(RobotLiveState? reading)
    {
        DateTime now = DateTime.UtcNow;
        return runtime.Running && reading is { Connected: true, TorqueOk: true, TorqueAtUtc: not null } &&
            reading.TorqueAtUtc.Value <= now && now - reading.TorqueAtUtc.Value <= RobotLiveState.FreshnessWindow(runtime.Document.TelemetryMs);
    }

    private void RefreshDetails()
    {
        string[] axes = ["S", "L", "U", "R", "B", "T"];
        if (Selected() is not { } robot)
        {
            selectedInfo.Text = "Muat master SQL, lalu klik Mulai Collector untuk membaca semua robot aktif. Pilih baris untuk melihat detail.";
            torque.Text = "TORQUE MAGNITUDE (%) | --";
            position.Text = "POSITION (PULSE) | --";
            home.Text = "HOME | UNKNOWN";
            shock.Text = "SHOCK | UNKNOWN";
            return;
        }
        var reading = runtime.Read(robot.RobotCode);
        // Do not display a cached sample under a new SQL identity/IP.
        if (reading is not null && reading.Ip != robot.Ip) reading = null;
        selectedInfo.Text = robot.OpcPath + "  |  " + robot.Ip + "  |  " + (sql.TargetError.Length > 0 ? sql.TargetError :
            robot.IsActive && sql.Skipped.TryGetValue(robot.RobotKey, out string? problem) ? problem : reading?.Message ?? "Belum ada pembacaan sesi ini");
        bool active = runtime.Running && sql.IsTarget(robot.RobotCode);
        bool fresh = active && Fresh(reading);
        torque.Text = "TORQUE MAGNITUDE (%) | " + string.Join("   ", axes.Select((axis, i) => axis + ": " +
            (fresh && reading!.Torques is { } values ? values[i].ToString("0.###", CultureInfo.InvariantCulture) : "--")));
        DateTime now = DateTime.UtcNow;
        bool IsFresh(DateTime? stamp, TimeSpan ttl) => active && reading?.Connected == true &&
            stamp is DateTime at && at <= now && now - at <= ttl;
        var telemetryTtl = RobotLiveState.FreshnessWindow(runtime.Document.TelemetryMs);
        var h = reading?.Home;
        bool pulseFresh = IsFresh(h?.PulseAtUtc, telemetryTtl);
        bool areaFresh = IsFresh(h?.SignalRead.SampledAtUtc, telemetryTtl) && h?.SignalRead.Ok == true;
        string Mark(bool? value, string yes, string no) => value is true ? yes : value is false ? no : "UNKNOWN";
        position.Text = "POSITION (PULSE) | " + string.Join("   ", axes.Select((axis, i) => axis + ": " +
            (pulseFresh && reading!.Pulses is { } pulses ? pulses[i].ToString("0.###", CultureInfo.InvariantCulture) : "--")));
        home.Text = "HOME | ZERO PULSE: " + Mark(pulseFresh ? h?.ZeroPulse : null, "YES", "NO") +
            " | CUBE 64 / IO 50157: " + Mark(areaFresh ? h?.WorkHomeAreaSignal : null, "ON", "OFF") + " (verify mapping)";
        var a = reading?.Shock;
        var alarmTtl = TimeSpan.FromSeconds(65); // Desktop alarm interval 30s; same TTL as OPC UA.
        bool activeFresh = IsFresh(a?.ActiveAtUtc, alarmTtl);
        bool historyFresh = IsFresh(a?.HistoryAtUtc, alarmTtl);
        shock.Text = "SHOCK | 4315: " + Mark(activeFresh ? a?.Active4315 : null, "ACTIVE", "NOT ACTIVE") +
            " | HISTORY RECORDS: " + (historyFresh ? a?.History4315Count?.ToString(CultureInfo.InvariantCulture) ?? "--" : "--");
    }

    private void QueueLog(string text)
    {
        if (pendingLogs.Count < 1000) pendingLogs.Enqueue(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + text);
    }

    private void OpenDirectory(string directory)
    {
        try { Directory.CreateDirectory(directory); Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true }); }
        catch (Exception error) { MessageBox.Show(this, error.Message, "Folder tidak dapat dibuka"); }
    }

    private async void ClosingAsync(object? sender, FormClosingEventArgs args)
    {
        if (allowClose) return;
        args.Cancel = true;
        if (busy) { QueueLog("[CLOSE] Tunggu perubahan selesai, lalu tutup kembali."); return; }
        busy = true; TickView(); timer.Stop();
        try { await Task.Run(async () => await runtime.DisposeAsync()); }
        catch (Exception error) { MessageBox.Show(this, error.Message, "Penutupan collector"); }
        allowClose = true; Close();
    }

    // Hundreds of rows repaint without flicker.
    private sealed class RobotGrid : DataGridView
    {
        public RobotGrid() => DoubleBuffered = true;
    }
}
