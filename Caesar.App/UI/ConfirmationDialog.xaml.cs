using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Caesar.App.Native;

using MediaColor = System.Windows.Media.Color;

namespace Caesar.App.UI;

public partial class ConfirmationDialog : Window
{
    public bool IsApproved { get; private set; }

    public ConfirmationDialog(string title, string detail, bool isRisky)
    {
        InitializeComponent();
        TitleText.Text = title;
        DetailText.Text = detail;

        if (isRisky)
        {
            BadgeText.Text = "HIGH RISK";
            BadgeText.Foreground = new SolidColorBrush(MediaColor.FromRgb(239, 68, 68));
            ApproveButton.Background = new SolidColorBrush(MediaColor.FromRgb(185, 28, 28));
            ApproveButton.Foreground = new SolidColorBrush(MediaColor.FromRgb(250, 250, 250));
        }

        SourceInitialized += (_, _) =>
        {
            Win32Api.ApplyExcludeFromCapture(new WindowInteropHelper(this).Handle);
        };
    }

    private void OnApproveClick(object sender, RoutedEventArgs e)
    {
        IsApproved = true;
        DialogResult = true;
        Close();
    }

    private void OnDenyClick(object sender, RoutedEventArgs e)
    {
        IsApproved = false;
        DialogResult = false;
        Close();
    }
}
