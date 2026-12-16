using System.Globalization;
using RmsCollector.DesktopSupport;
using RmsCollector.SqlRegistry;

namespace RmsCollector.Desktop;

internal sealed class SqlRobotDialog : Form
{
    public SqlRobotEdit? Result { get; private set; }
    public int[] Io { get; private set; } = [];

    public SqlRobotDialog(SqlRobotRow? original, SqlGroup[] groups, RobotRegistration? local)
    {
        Theme.Form(this);
        Text = original is null ? "Tambah robot ke SQL RMS" : "Edit master SQL - " + original.RobotCode;
        ClientSize = new Size(720, 670); MinimumSize = new Size(700, 650); MaximizeBox = false;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(24), AutoScroll = true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        var code = Theme.TextBox(original?.RobotCode ?? ""); var ip = Theme.TextBox(original?.Ip ?? "");
        var name = Theme.TextBox(original?.DisplayName ?? ""); var model = Theme.TextBox(original?.Model ?? "UNKNOWN");
        var controllerModel = Theme.TextBox(original?.ControllerModel ?? "UNKNOWN");
        var line = Theme.TextBox(original?.Line ?? ""); var station = Theme.TextBox(original?.Station ?? "");
        var io = Theme.TextBox(string.Join(";", local?.Io ?? []));
        var group = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Theme.Input, ForeColor = Theme.Text };
        var choices = new[] { new GroupChoice(null, "-- Belum ditentukan --") }.Concat(groups.Select(g => new GroupChoice(g.Key, g.Name))).ToArray();
        group.Items.AddRange(choices.Cast<object>().ToArray());
        group.SelectedIndex = Array.FindIndex(choices, choice => choice.Key == original?.RobotGroupKey);
        if (group.SelectedIndex < 0) group.SelectedIndex = 0;
        var active = new CheckBox { Text = "Aktif pada master SQL", Checked = original?.IsActive ?? true, AutoSize = true };
        int row = 0;
        void Field(string label, Control control, int column)
        {
            layout.Controls.Add(Theme.Label(label), column, row);
            layout.Controls.Add(control, column, row + 1);
        }
        Field("Kode/nama unik robot (path OPC)", code, 0); Field("IP controller / IPv4", ip, 1); row += 2;
        Field("Nama tampilan (kosong = kode)", name, 0); Field("Model robot (UNKNOWN bila belum diverifikasi)", model, 1); row += 2;
        Field("Model controller untuk IP baru", controllerModel, 0); Field("Group area pada master RMS", group, 1); row += 2;
        Field("Line (opsional)", line, 0); Field("Station (opsional)", station, 1); row += 2;
        Field("IO byte lokal opsional; pisahkan ;", io, 0);
        layout.Controls.Add(Theme.Label("Control group: R1  /  6 axis S L U R B T"), 1, row + 1); row += 2;
        layout.Controls.Add(active, 0, row); row++;
        var note = Theme.Label("Semua robot aktif di SQL otomatis menjadi target saat Mulai Collector. Status aktif mengikuti master SQL. IP baru diarahkan ke record controller yang sesuai; controller lama dan histori dipertahankan.");
        note.AutoSize = false; note.Height = 68; note.Dock = DockStyle.Fill; layout.Controls.Add(note, 0, row++); layout.SetColumnSpan(note, 2);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var save = Theme.Button("Simpan ke SQL", Theme.Accent); var cancel = Theme.Button("Batal");
        buttons.Controls.AddRange([save, cancel]); layout.Controls.Add(buttons, 0, row); layout.SetColumnSpan(buttons, 2);
        Controls.Add(layout); AcceptButton = save; CancelButton = cancel;
        save.Click += (_, _) =>
        {
            try
            {
                int[] addresses = string.IsNullOrWhiteSpace(io.Text) ? [] : io.Text.Split(';').Select(text => int.Parse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture)).ToArray();
                var edit = SqlRegistryRules.Validate(new(code.Text, string.IsNullOrWhiteSpace(name.Text) ? code.Text : name.Text,
                    model.Text, ip.Text, controllerModel.Text, active.Checked, line.Text, station.Text, ((GroupChoice)group.SelectedItem!).Key));
                _ = RegistryRules.ValidateRobot(new() { Name = edit.RobotCode, Ip = edit.Ip, Io = addresses });
                if (original is not null && !edit.RobotCode.Equals(original.RobotCode, StringComparison.Ordinal) && MessageBox.Show(this,
                        "Kode berubah: path OPC menjadi RMS/Robots/" + edit.RobotCode.ToUpperInvariant() + ". Perbarui binding Ignition. Simpan nama baru?",
                        "Perubahan identitas OPC", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
                Result = edit; Io = addresses; DialogResult = DialogResult.OK;
            }
            catch (Exception error) when (error is InvalidDataException or FormatException or OverflowException)
            { MessageBox.Show(this, error.Message, "Periksa data robot", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        cancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
    }

    private sealed record GroupChoice(long? Key, string Name) { public override string ToString() => Name; }
}
