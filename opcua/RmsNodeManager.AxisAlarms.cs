using Opc.Ua;

namespace RmsCollector;

internal sealed partial class RmsNodeManager
{
    // Robots are analyzed on their own threads; the rules are still loaded only once.
    private readonly Lazy<AlarmAxisResolver> alarmAxisResolver = new(AlarmAxisResolver.LoadDefault);

    private void CreateAxisAlarms(NodeState alarms, string path)
    {
        var folder = Folder(alarms, path + "/Alarms/Axis", "Axis");
        string p = path + "/Alarms/Axis/";
        foreach (string name in new[] { "MappingStatus", "MappingMessage", "ActiveJson", "HistoryJson", "ReportJson" })
            Variable(folder, p + name, DataTypeIds.String);
        foreach (string name in new[] { "ActiveReadOk", "HistoryReadOk", "ActiveAttributionComplete", "HistoryAttributionComplete" })
            Variable(folder, p + name, DataTypeIds.Boolean);
        foreach (string name in new[] { "ActiveSampledAtUtc", "HistorySampledAtUtc" }) Variable(folder, p + name, DataTypeIds.DateTime);
        foreach (string name in new[] { "ActiveUnresolvedCount", "HistoryUnresolvedCount", "HistoryRequestedPerCategory" })
            Variable(folder, p + name, DataTypeIds.Int32);
        foreach (string axis in Axes)
        {
            var a = Folder(folder, p + axis, axis);
            Variable(a, p + axis + "/HasActiveAlarm", DataTypeIds.Boolean);
            Variable(a, p + axis + "/Status", DataTypeIds.String);
            Variable(a, p + axis + "/ActiveAlarmCount", DataTypeIds.Int32);
            Variable(a, p + axis + "/HistoryRecordCount", DataTypeIds.Int32);
        }
    }

    private AlarmAxisReport AnalyzeAxisAlarms(Device device, RobotSample sample, DateTime at) =>
        alarmAxisResolver.Value.Analyze(device, sample, at);

    private void PublishAxisAlarms(RobotUpdate update, Device device, AlarmAxisReport report)
    {
        string p = device.OpcPath + "/Alarms/Axis/";
        DateTime activeAt = report.ActiveAt.ToUniversalTime(), historyAt = report.HistoryAt.ToUniversalTime();
        bool activeComplete = report.ActiveReadOk && report.ActiveUnresolved == 0;
        bool historyComplete = report.HistoryReadOk && report.HistoryUnresolved == 0;
        update.Set(p + "MappingStatus", report.MappingStatus, StatusCodes.Good, activeAt);
        update.Set(p + "MappingMessage", report.MappingMessage, StatusCodes.Good, activeAt);
        update.Set(p + "ActiveReadOk", report.ActiveReadOk, StatusCodes.Good, activeAt);
        update.Set(p + "HistoryReadOk", report.HistoryReadOk, StatusCodes.Good, historyAt);
        update.Set(p + "ActiveSampledAtUtc", activeAt, StatusCodes.Good, activeAt);
        update.Set(p + "HistorySampledAtUtc", historyAt, StatusCodes.Good, historyAt);
        update.Set(p + "ActiveAttributionComplete", activeComplete, StatusCodes.Good, activeAt);
        update.Set(p + "HistoryAttributionComplete", historyComplete, StatusCodes.Good, historyAt);
        update.Set(p + "ActiveUnresolvedCount", report.ActiveReadOk ? report.ActiveUnresolved : null, Quality(report.ActiveReadOk), activeAt);
        update.Set(p + "HistoryUnresolvedCount", report.HistoryReadOk ? report.HistoryUnresolved : null, Quality(report.HistoryReadOk), historyAt);
        update.Set(p + "HistoryRequestedPerCategory", report.RequestedPerCategory, StatusCodes.Good, historyAt);
        update.Set(p + "ActiveJson", SampleJson.Json(report.Active.Select(x => x.Payload()).ToArray()), Quality(report.ActiveReadOk), activeAt);
        update.Set(p + "HistoryJson", SampleJson.Json(report.History.Select(x => x.Payload()).ToArray()), Quality(report.HistoryReadOk), historyAt);
        // Diagnostic envelope remains readable during a failed/partial SDK read;
        // its read_ok flags describe availability. Do not treat this as measurement quality.
        update.Set(p + "ReportJson", SampleJson.Json(report.Payload(mock)), Quality(true),
            activeAt < historyAt ? activeAt : historyAt);
        foreach (var a in report.Axes)
        {
            string axis = p + a.Axis + "/";
            update.Set(axis + "HasActiveAlarm", a.HasActiveAlarm,
                a.HasActiveAlarm.HasValue ? Quality(true) : StatusCodes.BadNoData, activeAt);
            update.Set(axis + "Status", a.Status, StatusCodes.Good, activeAt);
            uint activeQuality = !report.ActiveReadOk ? Quality(false)
                : !activeComplete ? StatusCodes.UncertainDataSubNormal : Quality(true);
            uint historyQuality = !report.HistoryReadOk ? Quality(false)
                : !historyComplete ? StatusCodes.UncertainDataSubNormal : Quality(true);
            update.Set(axis + "ActiveAlarmCount", a.ActiveCount, activeQuality, activeAt);
            update.Set(axis + "HistoryRecordCount", a.HistoryRecordCount, historyQuality, historyAt);
        }
    }
}
