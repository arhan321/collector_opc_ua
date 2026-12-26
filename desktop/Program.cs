using RmsCollector.DesktopSupport;

namespace RmsCollector.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ADM", "RMSCollector");
            if (args.Length == 2 && args[0] == "--data-dir") directory = Path.GetFullPath(args[1]);
            else if (args.Length != 0) throw new ArgumentException("Opsi tersedia: --data-dir <folder-konfigurasi>");
            using var store = new RegistryStore(Path.Combine(directory, "robots.json"));
            var document = store.Load();
            // A clean install starts empty and stopped; no bundled robot is contacted.
            Application.Run(new MainForm(store, new CollectorRuntime(store, document)));
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "RMS Collector - tidak dapat dibuka", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
