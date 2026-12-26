using Opc.Ua;

namespace RmsCollector;

internal sealed partial class RmsNodeManager
{
    private void CreateServoMonitor(NodeState robot, string path)
    {
        var monitor = Folder(robot, path + "/ServoMonitor", "ServoMonitor");
        var torque = Stream(monitor, path + "/ServoMonitor", "Torque");
        Static(torque, path + "/ServoMonitor/Torque/Unit", DataTypeIds.String, TorqueMagnitude.Unit);
        Variable(torque, path + "/ServoMonitor/Torque/Source", DataTypeIds.String);
        foreach (string axis in Axes) Variable(torque, path + "/ServoMonitor/Torque/" + axis, DataTypeIds.Double);
    }

    private void PublishServoMonitor(RobotUpdate update, Device device, RobotSample sample, DateTime at)
    {
        string torquePath = device.OpcPath + "/ServoMonitor/Torque/";
        bool valid = sample.Torque.Ok && sample.Torques.Length >= 6 && sample.Torques.Take(6).All(double.IsFinite);
        DateTime torqueAt = Stamp(sample.Torque.SampledAtUtc, at);
        update.Mark("ServoMonitor/Torque", torqueAt, valid);
        update.Set(torquePath + "Source", mock ? "MockReader; simulated absolute torque magnitude" :
            "YMConnect.ControlGroup.ReadTorqueData; absolute torque magnitude", StatusCodes.Good, torqueAt);
        for (int i = 0; i < Axes.Length; i++)
            update.Set(torquePath + Axes[i], valid ? sample.Torques[i] : null, Quality(valid), torqueAt);
    }
}
