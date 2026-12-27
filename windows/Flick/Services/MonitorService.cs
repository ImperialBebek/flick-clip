namespace Flick.App.Services;

public static class MonitorService
{
    public static IReadOnlyList<Models.MonitorInfo> GetMonitors(bool includeAutoOption = true)
    {
        List<Models.MonitorInfo> list = [];
        if (includeAutoOption) list.Add(Models.MonitorInfo.AutoOption);
        foreach (var item in ReplayRecorder.ListMonitors())
            list.Add(new Models.MonitorInfo
            {
                Index = item.Index, FriendlyName = $"Display {item.Index + 1}", DeviceName = item.Name,
                Width = item.Width, Height = item.Height, IsPrimary = item.Primary
            });
        return list;
    }

    public static string DescribeSelection(int monitorIndex) =>
        monitorIndex < 0 ? "Auto (game monitor)" :
        GetMonitors(false).FirstOrDefault(m => m.Index == monitorIndex)?.DisplayLabel ?? $"Display {monitorIndex + 1}";
}
