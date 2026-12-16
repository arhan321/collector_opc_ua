namespace RmsCollector.Desktop;

internal static class Theme
{
    public static readonly Color Background = Color.FromArgb(10, 19, 32);
    public static readonly Color Panel = Color.FromArgb(20, 33, 51);
    public static readonly Color Input = Color.FromArgb(29, 45, 65);
    public static readonly Color Text = Color.FromArgb(232, 239, 247);
    public static readonly Color Muted = Color.FromArgb(159, 178, 198);
    public static readonly Color Accent = Color.FromArgb(69, 205, 219);
    public static readonly Color Good = Color.FromArgb(119, 218, 175);
    public static readonly Color Warn = Color.FromArgb(247, 202, 111);
    public static readonly Color Bad = Color.FromArgb(255, 133, 145);

    public static Label Label(string text, bool title = false) => new()
    {
        Text = text, AutoSize = true, ForeColor = title ? Text : Muted,
        Font = new Font("Segoe UI", title ? 17 : 9.5f, title ? FontStyle.Bold : FontStyle.Regular),
        Margin = new Padding(0, 3, 8, 5)
    };
    public static Button Button(string text, Color? color = null) => new()
    {
        Text = text, AutoSize = true, MinimumSize = new Size(95, 36), Height = 36,
        BackColor = color ?? Input, ForeColor = color is null ? Text : Background,
        FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 3, 8, 3), Cursor = Cursors.Hand,
        Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), UseVisualStyleBackColor = false
    };
    public static TextBox TextBox(string text = "") => new()
    {
        Text = text, BackColor = Input, ForeColor = Text, BorderStyle = BorderStyle.FixedSingle,
        Font = new Font("Segoe UI", 10), Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 10)
    };
    public static void Form(Form form)
    {
        form.BackColor = Background;
        form.ForeColor = Text;
        form.Font = new Font("Segoe UI", 10);
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.StartPosition = FormStartPosition.CenterScreen;
    }
}
