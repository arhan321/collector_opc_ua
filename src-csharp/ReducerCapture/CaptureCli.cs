using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

[assembly: InternalsVisibleTo("RmsCollector.ReducerCapture.Tests")]

namespace RmsCollector.ReducerCapture;

internal static class CaptureCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            string path = "config/reducer-capture.conf";
            bool once = false;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--capture-reducer": break;
                    case "--capture-config":
                        path = ++i < args.Length ? args[i] : throw new ArgumentException("Missing --capture-config value.");
                        break;
                    case "--once": once = true; break;
                    case "--help":
                        Console.WriteLine("Reducer raw-file capture only; numerical diagnosis parser is NOT yet verified.\n" +
                            "dotnet RmsCollector.ReducerCapture.dll --capture-config config/reducer-capture.conf [--once]\n" +
                            "Or: rms_collector_opcua --capture-reducer --capture-config config/reducer-capture.conf [--once]\n" +
                            "Controller reads only. No reset, upload, servo command or database write. Ctrl+C stops after an active SDK read returns.");
                        return 0;
                    default: throw new ArgumentException("Unknown reducer-capture option: " + args[i]);
                }
            }
            CaptureOptions options = CaptureOptions.Load(path);
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("Run actual YMConnect reducer capture on Windows x64. This does not connect to a simulator.");
            if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "YMConnect.dll")))
                throw new FileNotFoundException("Keep the matching official YMConnect.dll beside the capture DLL.");
            Directory.CreateDirectory(options.OutputDirectory);
            using var singleInstance = new FileStream(Path.Combine(options.OutputDirectory, ".capture.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            Console.WriteLine("=== RMS REDUCER RAW CAPTURE v1 / NUMERICAL DIAGNOSIS PENDING ===");
            Console.WriteLine($"[CONFIG] {Path.GetFullPath(path)}");
            foreach (var d in options.Devices) Console.WriteLine($"[TARGET] robot={d.Id} ip={d.Ip} group={d.Group}");
            Console.WriteLine("[READ ONLY] " + string.Join(", ", options.Files));
            Console.WriteLine("[IMPORTANT] RAW_CAPTURED does not mean that remaining-life values have been decoded.");
            using var cancellation = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {
                var service = new CaptureService(options, d => new YmConnectFileSource(d), Console.WriteLine);
                do
                {
                    var results = new List<CaptureReport>();
                    foreach (var d in options.Devices)
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                        results.Add(await service.CaptureAsync(d, cancellation.Token));
                    }
                    if (once) return ExitCode(results);
                    Console.WriteLine($"[WAIT] Next attempt in {options.IntervalSeconds}s. Ctrl+C to stop.");
                    await Task.Delay(TimeSpan.FromSeconds(options.IntervalSeconds), cancellation.Token);
                } while (!cancellation.IsCancellationRequested);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return 130; }
            finally { Console.CancelKeyPress -= cancel; }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("[REDUCER ERROR] " + e.GetType().Name + ": " + e.Message);
            return 1;
        }
    }

    internal static int ExitCode(IEnumerable<CaptureReport> reports)
    {
        var list = reports.ToArray();
        return list.Length > 0 && list.All(r => r.Files.All(f => f.CaptureOk)) ? 0
            : list.Any(r => r.Files.Any(f => f.CaptureOk)) ? 2 : 1;
    }
}
