using RmsCollector.SqlRegistry;

namespace RmsCollector.Desktop;

internal sealed class DatabaseDialog : Form
{
    public ISqlRobotRepository? Repository { get; private set; }
    private bool testing;

    public DatabaseDialog(DatabaseProfileStore profile)
    {
        Theme.Form(this);
        Text = "Koneksi SQL Server / master robot RMS";
        ClientSize = new Size(620, 510); MinimumSize = new Size(620, 550); MaximizeBox = false;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(24), AutoScroll = true };
        var server = Theme.TextBox(profile.Options.Server);
        var database = Theme.TextBox("rms"); database.ReadOnly = true;
        var user = Theme.TextBox(profile.Options.User);
        var password = Theme.TextBox(profile.Password); password.UseSystemPasswordChar = true;
        var remember = new CheckBox { Text = "Simpan password terenkripsi untuk akun Windows ini (DPAPI)", AutoSize = true, Checked = profile.Remember };
        var trust = new CheckBox { Text = "Percayai sertifikat SQL privat yang telah diverifikasi CIT", AutoSize = true, Checked = profile.Options.TrustServerCertificate };
        var status = Theme.Label("Uji koneksi hanya membaca database, schema, master dan izin CRUD.");
        status.AutoSize = false; status.Height = 54; status.Dock = DockStyle.Fill;
        foreach (var pair in new[] { ("Host / instance SQL (boleh host,port)", server), ("Database", database), ("Username SQL", user), ("Password SQL", password) })
        { layout.Controls.Add(Theme.Label(pair.Item1)); layout.Controls.Add(pair.Item2); }
        layout.Controls.Add(remember); layout.Controls.Add(trust);
        layout.Controls.Add(Theme.Label("Encrypt tetap aktif. Opsi trust tidak menonaktifkan enkripsi; jangan aktifkan tanpa memastikan server yang benar."));
        layout.Controls.Add(status);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var save = Theme.Button("Uji & Gunakan", Theme.Accent); var cancel = Theme.Button("Batal");
        buttons.Controls.AddRange([save, cancel]); layout.Controls.Add(buttons); Controls.Add(layout);
        save.Click += async (_, _) =>
        {
            if (testing) return;
            testing = true; save.Enabled = cancel.Enabled = false;
            server.Enabled = user.Enabled = password.Enabled = remember.Enabled = trust.Enabled = false;
            status.Text = "Menguji SQL Server...";
            try
            {
                var options = new DatabaseOptions { Server = server.Text, Database = "rms", User = user.Text, TrustServerCertificate = trust.Checked };
                string enteredPassword = password.Text;
                bool savePassword = remember.Checked;
                var repository = new SqlRobotRepository(options, enteredPassword);
                var result = await Task.Run(() => repository.LoadAsync());
                profile.Save(options, enteredPassword, savePassword);
                Repository = repository;
                status.Text = $"SQL berhasil: {result.Robots.Length} robot; {(result.CanWrite ? "izin CRUD tersedia" : "izin hanya baca")}.";
                testing = false; DialogResult = DialogResult.OK;
            }
            catch (Exception error)
            {
                status.Text = "Koneksi gagal. Periksa host, akun, jaringan dan sertifikat.";
                MessageBox.Show(this, error.Message, "Uji koneksi SQL gagal", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                testing = false; save.Enabled = cancel.Enabled = true;
                server.Enabled = user.Enabled = password.Enabled = remember.Enabled = trust.Enabled = true;
            }
        };
        cancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
        FormClosing += (_, e) => { if (testing) e.Cancel = true; };
        AcceptButton = save; CancelButton = cancel;
    }
}
