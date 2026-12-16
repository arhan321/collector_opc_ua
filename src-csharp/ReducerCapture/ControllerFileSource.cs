using System.Runtime.InteropServices;
using YMConnect;

namespace RmsCollector.ReducerCapture;

internal sealed record TransferResult(bool Ok, int Code, string Message);
internal interface IControllerFileSource : IDisposable
{
    TransferResult SaveToLocalFile(string controllerFileName, string localPath);
}

internal sealed class YmConnectFileSource : IControllerFileSource
{
    private readonly MotomanController controller;

    public YmConnectFileSource(CaptureDevice device)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("OEM reducer capture requires Windows x64 and the existing matching YMConnect DLL pair.");
        // A separate session is used; this mode never shares the telemetry reader.
        var opened = MotomanController.OpenConnection(device.Ip, out StatusInfo status, 1000, 1, false);
        if (status.StatusCode != 0 || opened is null)
        {
            opened?.CloseConnection();
            throw new IOException($"YMConnect connection failed: code={status.StatusCode}; {status.Message}");
        }
        controller = opened;
    }

    public TransferResult SaveToLocalFile(string controllerFileName, string localPath)
    {
        if (!CaptureOptions.AllowedFiles.Contains(controllerFileName, StringComparer.Ordinal))
            throw new InvalidDataException("Controller file is outside the documented capture allowlist.");
        // Save FROM controller to a unique PC path. No LoadToController, reset,
        // parameter change, servo command, job command, deletion or IO write.
        StatusInfo status = controller.Files.SaveFromControllerToFile(controllerFileName, localPath, false);
        return new(status.StatusCode == 0, status.StatusCode, status.Message ?? "");
    }

    public void Dispose() => controller.CloseConnection();
}
