using System.IO;
using System.Windows;
using Nexus.Desktop.Services;
using Nexus.Desktop.ViewModels;

namespace Nexus.Desktop;

public partial class ShareWindow : Window
{
    private readonly MainViewModel _model;
    public ExplorerShare Request { get; private set; }
    public DateTime OpenedUtc { get; } = DateTime.UtcNow;

    public ShareWindow(MainViewModel model, ExplorerShare request)
    {
        InitializeComponent();
        _model = model;
        Request = request;
        UpdateFileList();
        RefreshPeers();
    }

    public void AddPaths(IEnumerable<string> paths)
    {
        var merged = Request.Paths
            .Concat(paths)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(ExplorerShare.MaxFiles)
            .ToArray();
        if (merged.Length == Request.Paths.Length) return;
        Request = Request with { Paths = merged };
        UpdateFileList();
    }

    private void UpdateFileList()
    {
        Names.ItemsSource = Request.Paths.Select(Path.GetFileName).ToList();
        try { Summary.Text = $"{Request.Paths.Length} file(s) · {Request.Paths.Sum(p => new FileInfo(p).Length):N0} bytes"; }
        catch (IOException) { Summary.Text = "Review selected files"; }
    }

    private void RefreshPeers()
    {
        var selected = Peers.SelectedValue as string ?? _model.SelectedDevice?.DeviceId;
        var online = _model.Devices.Where(d => d.IsAuthenticatedOnline && !d.IsRevoked).ToList();
        Peers.ItemsSource = online;
        Peers.SelectedItem = online.FirstOrDefault(d => d.DeviceId == selected) ?? online.FirstOrDefault();
        SendButton.IsEnabled = online.Count > 0;
        Status.Text = online.Count == 0 ? "Start the Windows host and connect a paired phone, then refresh." : "";
    }

    private void OnSend(object sender, RoutedEventArgs e)
    {
        if (Peers.SelectedValue is not string id) return;
        try
        {
            var (count, errors) = _model.QueueExplorerShare(id, Request);
            if (count == 0) { RefreshPeers(); Status.Text = errors.FirstOrDefault() ?? "Could not queue these files."; return; }
            if (errors.Count > 0) System.Windows.MessageBox.Show(this, $"{count} queued. {errors[0]}", "Send with Nexus");
            Close();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
    private void OnRefresh(object sender, RoutedEventArgs e) => RefreshPeers();
}
