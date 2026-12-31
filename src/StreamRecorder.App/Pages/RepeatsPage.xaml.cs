using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using StreamRecorder.App.Services;
using StreamRecorder.App.ViewModels;

namespace StreamRecorder.App.Pages;

/// <summary>Title row with the DJ filter, the settings of the repeat check and the list of finished recordings.</summary>
public partial class RepeatsPage : UserControl, IShotPage
{
    /// <summary>Below this page height an open Settings card leaves too little room for the list.</summary>
    private const double ShortPageHeight = 470;

    /// <summary>The list card with two rows: header 46, two rows with their gap 132, padding 10, edges 2.</summary>
    private const double MinListHeight = 190;

    private readonly RepeatsViewModel _vm;

    public RepeatsPage(RepeatsViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
        SizeChanged += (_, e) => vm.SetPageIsShort(e.NewSize.Height < ShortPageHeight);
        Scroll.SizeChanged += (_, _) => FitBody();
        SettingsCard.SizeChanged += (_, _) => FitBody();
    }

    /// <summary>The body is as high as the page, so only the list scrolls; higher only when the list would get too little.</summary>
    private void FitBody()
    {
        var needed = TitleRow.ActualHeight + TitleRow.Margin.Bottom + SettingsCard.ActualHeight + SettingsCard.Margin.Bottom + MinListHeight;
        Body.Height = Math.Max(Scroll.ActualHeight, needed);
        Body.Margin = new Thickness(0, 0, needed > Scroll.ActualHeight ? 6 : 0, 0);   // room beside the scroll bar, as on Settings
    }

    // Screenshots: the page as it opens, then all recordings with the Settings card open (also at the minimum window size).
    public int ShotCount => 2;

    public void ShowShot(int index)
    {
        if (index == 0) return;
        _vm.RepeatsOnly = false;
        _vm.SettingsOpen = true;
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)Resources["RowMenu"];
        menu.PlacementTarget = (UIElement)sender;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // Right-click and the menu key. What More_Click set stays on the shared menu as local values, so WPF would keep
    // using that button's row: point the menu at the row that was asked for.
    private void List_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(List, source) is not UIElement row) return;
        var menu = (ContextMenu)Resources["RowMenu"];
        menu.PlacementTarget = row;
        menu.ClearValue(ContextMenu.PlacementProperty);
    }

    // The menu is shared by all rows. Its target (the More button or the row) carries the row as DataContext.
    private static RepeatRowViewModel? RowOf(object sender) =>
        ((ItemsControl.ItemsControlFromItemContainer((MenuItem)sender) as ContextMenu)?.PlacementTarget as FrameworkElement)?.DataContext as RepeatRowViewModel;

    private void RowMenu_Opened(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        var row = (menu.PlacementTarget as FrameworkElement)?.DataContext as RepeatRowViewModel;
        foreach (var item in menu.Items.OfType<MenuItem>().Where(i => (string?)i.Tag == "Keep"))
            item.Header = row?.Keep == true ? "Stop keeping it" : "Keep this recording";
        foreach (var item in menu.Items.OfType<MenuItem>().Where(i => (string?)i.Tag == "Bin"))
        {
            item.IsEnabled = row?.Keep != true;
            item.ToolTip = row?.Keep == true ? "Kept. Remove the keep mark first." : null;
        }
    }

    private void Keep_Click(object sender, RoutedEventArgs e) => _vm.ToggleKeepCommand.Execute(RowOf(sender));

    private void MoveToBin_Click(object sender, RoutedEventArgs e) => _vm.MoveToBinCommand.Execute(RowOf(sender));
}
