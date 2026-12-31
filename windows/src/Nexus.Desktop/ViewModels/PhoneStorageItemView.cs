namespace Nexus.Desktop.ViewModels;

public sealed class PhoneStorageItemView : BaseViewModel
{
    private bool _isSelected;

    public PhoneStorageItemView(
        string name,
        string path,
        bool isDirectory,
        long sizeBytes,
        string sizeDisplay,
        string modifiedDisplay,
        string typeDisplay)
    {
        Name = name;
        Path = path;
        IsDirectory = isDirectory;
        SizeBytes = sizeBytes;
        SizeDisplay = sizeDisplay;
        ModifiedDisplay = modifiedDisplay;
        TypeDisplay = typeDisplay;
    }

    public string Name { get; }
    public string Path { get; }
    public bool IsDirectory { get; }
    public bool IsFile => !IsDirectory;
    public long SizeBytes { get; }
    public string SizeDisplay { get; }
    public string ModifiedDisplay { get; }
    public string TypeDisplay { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}
