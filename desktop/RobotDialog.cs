using System.Globalization;
using RmsCollector.DesktopSupport;

namespace RmsCollector.Desktop;

internal sealed class RobotDialog : Form
{
    private readonly TextBox name, ip, io;
    private readonly CheckBox enabled;
    private readonly RobotRegistration? original;
    public RobotRegistration? Result { get; private set; }

    public RobotDialog(RobotRegistration? robot)
    {
        original = robot;
        Theme.Form(this);
        Text = robot is null ? "Tambah robot" : "Edit robot - " + robot.Name;
        ClientSize = new Size(540, 475);
        MinimumSize = new Size(520, 510);
        MaximizeBox = false;
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 11, Padding = new Padding(24), AutoScroll = true
        };
        name = Theme.TextBox(robot?.Name ?? "");
        ip = Theme.TextBox(robot?.Ip ?? "");
        io = Theme.TextBox(string.Join(";", robot?.Io ?? []));
        enabled = new CheckBox { Text = "Aktifkan pengambilan data (control group R1)", Checked = robot?.Enabled ?? true, AutoSize = true, Margin = new Padding(0, 8, 0, 8) };
        layout.Controls.Add(Theme.Label("ROBOT / NAMA DAN IP", true));
        layout.Controls.Add(Theme.Label("Nama robot / kode unik (contoh: DMR-103L)"));
        layout.Controls.Add(name);
        layout.Controls.Add(Theme.Label("IP controller (IPv4)"));
        layout.Controls.Add(ip);
        layout.Controls.Add(Theme.Label("IO byte opsional, pisahkan ; (biarkan kosong bila tidak dipakai)"));
        layout.Controls.Add(io);
        layout.Controls.Add(enabled);
        var note = Theme.Label("Nama menjadi path OPC UA; mengganti nama memerlukan pembaruan binding Ignition. Mengganti IP akan memulai sesi pembacaan baru.");
        note.AutoSize = false; note.Height = 60; note.Dock = DockStyle.Fill;
        layout.Controls.Add(note);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        var save = Theme.Button("Simpan", Theme.Accent);
        var cancel = Theme.Button("Batal");
        save.Click += Save;
        cancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
        buttons.Controls.AddRange([save, cancel]);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = save; CancelButton = cancel;
    }

    private void Save(object? sender, EventArgs args)
    {
        try
        {
            int[] addresses = string.IsNullOrWhiteSpace(io.Text) ? [] : io.Text.Split(';')
                .Select(text => int.Parse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture)).ToArray();
            var result = RegistryRules.ValidateRobot(new() { Name = name.Text, Ip = ip.Text, Io = addresses, Enabled = enabled.Checked });
            if (original is not null && original.Name != result.Name && MessageBox.Show(this,
                    "Nama robot berubah. Path lama " + original.OpcPath + " akan diganti menjadi " + result.OpcPath +
                    ". Binding Ignition harus diperbarui. Simpan perubahan nama?", "Perubahan path OPC UA",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            Result = result;
            DialogResult = DialogResult.OK;
        }
        catch (Exception error) when (error is InvalidDataException or FormatException or OverflowException)
        { MessageBox.Show(this, error.Message, "Periksa data robot", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }
}
