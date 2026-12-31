using Nexus.Runtime.PcStorage;

namespace Nexus.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private StorageAccess _storage = StorageAccess.Off;
    private string? _storageDevice;
    private int _storageVersion;
    private bool _storageReady;
    private string? _storageMessage;
    public string? StorageMessage { get => _storageMessage; private set => SetProperty(ref _storageMessage, value); }
    public bool StorageReady { get => _storageReady; private set => SetProperty(ref _storageReady, value); }
    public SharedFolder[] SharedFolders => _storage.Folders;
    public bool StorageEnabled
    {
        get => _storage.Enabled;
        set { if (value != StorageEnabled) ChangeStorage(a => a with { Enabled = value }); }
    }
    public bool StorageRemovable
    {
        get => _storage.Removable;
        set { if (value != StorageRemovable) ChangeStorage(a => a with { Removable = value }); }
    }

    private RelayCommand? _addFolder;
    private RelayCommand? _revokeStorage;
    private RelayCommand<SharedFolder>? _removeFolder;
    public RelayCommand AddStorageFolder => _addFolder ??= new(() =>
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Share a read-only folder" };
        var id = _storageDevice;
        if (picker.ShowDialog() == true && id == _storageDevice)
        {
            var path = picker.FolderName;
            ChangeStorage(a => a.Add(path));
        }
    });
    public RelayCommand<SharedFolder> RemoveStorageFolder => _removeFolder ??= new(folder =>
        ChangeStorage(a => a with { Folders = a.Folders.Where(f => f != folder).ToArray() }));
    public RelayCommand RevokeStorage => _revokeStorage ??= new(() => ChangeStorage(_ => StorageAccess.Off));

    private void LoadStorageAccess()
    {
        _storageDevice = SelectedDevice?.DeviceId;
        _storage = StorageAccess.Off;
        ChangeStorage(null);
    }

    private async void ChangeStorage(Func<StorageAccess, StorageAccess>? update)
    {
        if (update is not null && !StorageReady) return;
        var version = ++_storageVersion;
        StorageReady = false;
        StorageMessage = null;
        var id = _storageDevice;
        var previous = _storage;
        try
        {
            var result = await Task.Run(() =>
            {
                if (id is null) return StorageAccess.Off;
                if (update is null) return _controller.GetStorageAccess(id);
                var changed = update(previous);
                _controller.SetStorageAccess(id, changed);
                return changed;
            });
            if (version == _storageVersion) _storage = result;
        }
        catch (Exception)
        {
            if (version == _storageVersion) StorageMessage = "Could not apply storage settings. Choose a distinct, available local folder outside existing shares.";
        }
        finally
        {
            if (version == _storageVersion)
            {
                OnPropertyChanged(nameof(StorageEnabled));
                OnPropertyChanged(nameof(StorageRemovable));
                OnPropertyChanged(nameof(SharedFolders));
                StorageReady = id is not null;
            }
        }
    }
}
