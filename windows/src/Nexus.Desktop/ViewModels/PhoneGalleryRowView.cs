namespace Nexus.Desktop.ViewModels;

public sealed class PhoneGalleryRowView : BaseViewModel
{
    private double _cardWidth;

    public PhoneGalleryRowView(IReadOnlyList<PhoneGalleryItemView> items, double cardWidth)
    {
        Items = items;
        _cardWidth = cardWidth;
    }

    public IReadOnlyList<PhoneGalleryItemView> Items { get; }
    public double CardWidth
    {
        get => _cardWidth;
        set
        {
            if (SetProperty(ref _cardWidth, value))
            {
                OnPropertyChanged(nameof(ThumbnailHeight));
            }
        }
    }

    public double ThumbnailHeight => CardWidth * 0.66;
}
