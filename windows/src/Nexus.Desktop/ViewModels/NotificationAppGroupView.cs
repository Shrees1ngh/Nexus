namespace Nexus.Desktop.ViewModels;

public sealed class NotificationAppGroupView : BaseViewModel
{
    private bool _isExpanded = true;

    public NotificationAppGroupView(
        string groupKey,
        string deviceId,
        string deviceName,
        string appName,
        IReadOnlyList<NotificationItemView> items)
    {
        GroupKey = groupKey;
        DeviceId = deviceId;
        DeviceName = deviceName;
        AppName = appName;
        AppInitial = string.IsNullOrWhiteSpace(appName) ? "N" : appName.Trim()[..1].ToUpperInvariant();
        Items = items;
    }

    public string GroupKey { get; }
    public string DeviceId { get; }
    public string DeviceName { get; }
    public string AppName { get; }
    public string AppInitial { get; }
    public IReadOnlyList<NotificationItemView> Items { get; }
    public int Count => Items.Count;
    public string CountLabel => Items.Count == 1 ? "1 notification" : $"{Items.Count} notifications";
    public bool IsMultiple => Items.Count > 1;
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }
}
