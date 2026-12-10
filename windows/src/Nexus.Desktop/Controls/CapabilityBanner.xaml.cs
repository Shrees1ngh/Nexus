using System.Windows;
using System.Windows.Controls;
using Nexus.Desktop.Services;
using UserControl = System.Windows.Controls.UserControl;

namespace Nexus.Desktop.Controls;

public partial class CapabilityBanner : UserControl
{
    public static readonly DependencyProperty DescriptorProperty =
        DependencyProperty.Register(nameof(Descriptor), typeof(CapabilityDescriptor), typeof(CapabilityBanner),
            new PropertyMetadata(null, OnDescriptorChanged));

    public CapabilityDescriptor? Descriptor
    {
        get => (CapabilityDescriptor?)GetValue(DescriptorProperty);
        set => SetValue(DescriptorProperty, value);
    }

    public CapabilityBanner()
    {
        InitializeComponent();
        ApplyDescriptor(null);
    }

    private static void OnDescriptorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CapabilityBanner banner)
        {
            banner.ApplyDescriptor(e.NewValue as CapabilityDescriptor);
        }
    }

    private void ApplyDescriptor(CapabilityDescriptor? descriptor)
    {
        if (descriptor is null)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        Visibility = Visibility.Visible;
        TitleText.Text = descriptor.Title;
        DetailText.Text = descriptor.DetailText;
        StatusBadgeText.Text = descriptor.StatusLabel;

        switch (descriptor.Availability)
        {
            case CapabilityAvailability.ReadyToUse:
                BannerBorder.SetResourceReference(Border.BackgroundProperty, "SuccessSurfaceBrush");
                BannerBorder.SetResourceReference(Border.BorderBrushProperty, "SuccessBrush");
                StatusBadge.SetResourceReference(Border.BackgroundProperty, "PrimarySurfaceBrush");
                StatusBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
                break;

            case CapabilityAvailability.PermissionRequired:
                BannerBorder.SetResourceReference(Border.BackgroundProperty, "WarningSurfaceBrush");
                BannerBorder.SetResourceReference(Border.BorderBrushProperty, "WarningBrush");
                StatusBadge.SetResourceReference(Border.BackgroundProperty, "PrimarySurfaceBrush");
                StatusBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
                break;

            case CapabilityAvailability.DeviceOffline:
                BannerBorder.SetResourceReference(Border.BackgroundProperty, "SecondarySurfaceBrush");
                BannerBorder.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
                StatusBadge.SetResourceReference(Border.BackgroundProperty, "OfflineSurfaceBrush");
                StatusBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "OfflineBrush");
                break;

            default:
                BannerBorder.SetResourceReference(Border.BackgroundProperty, "SecondarySurfaceBrush");
                BannerBorder.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
                StatusBadge.SetResourceReference(Border.BackgroundProperty, "DeviceFeatureSurfaceBrush");
                StatusBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
                break;
        }
    }
}
