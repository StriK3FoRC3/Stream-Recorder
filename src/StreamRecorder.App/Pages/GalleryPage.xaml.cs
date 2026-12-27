using System.Windows;
using System.Windows.Controls;
using StreamRecorder.App.Services;

namespace StreamRecorder.App.Pages;

/// <summary>Every control of the theme in every state, to judge the look. Not part of the final app.</summary>
public partial class GalleryPage : UserControl, IShotPage
{
    private readonly DialogService _dialogs;

    public GalleryPage(DialogService dialogs)
    {
        _dialogs = dialogs;
        InitializeComponent();
    }

    public int ShotCount => 2;

    public void ShowShot(int index)
    {
        UpdateLayout();
        Scroll.ScrollToVerticalOffset(index * Math.Max(0, Scroll.ScrollableHeight));
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)Resources["RowMenu"];
        menu.PlacementTarget = (UIElement)sender;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async void Danger_Click(object sender, RoutedEventArgs e) =>
        await _dialogs.ConfirmAsync("Remove this stream?", "Recorded files and history are kept.", "Remove", danger: true);
}
