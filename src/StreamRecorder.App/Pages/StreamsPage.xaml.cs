using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using StreamRecorder.App.ViewModels;

namespace StreamRecorder.App.Pages;

/// <summary>The default page: title row, auto-record banner and the list of streams.</summary>
public partial class StreamsPage : UserControl
{
    private readonly StreamsViewModel _vm;

    public StreamsPage(StreamsViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
    }

    /// <summary>Scrolls the list to its last row (screenshots).</summary>
    public void ScrollListToEnd()
    {
        List.UpdateLayout();
        (VisualTreeHelper.GetChild(List, 0) as ScrollViewer)?.ScrollToEnd();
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

    private void Row_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        // A double click on a button or toggle inside the row is not an edit.
        for (var d = e.OriginalSource as DependencyObject; d is not null and not ListBoxItem; d = VisualTreeHelper.GetParent(d))
            if (d is ButtonBase) return;
        if (((FrameworkElement)sender).DataContext is StreamRowViewModel row) _vm.EditCommand.Execute(row);
    }

    // The menu is shared by all rows. Its target (the More button or the row) carries the row as DataContext.
    private StreamRowViewModel? RowOf(object sender) =>
        ((ItemsControl.ItemsControlFromItemContainer((MenuItem)sender) as ContextMenu)?.PlacementTarget as FrameworkElement)?.DataContext as StreamRowViewModel;

    // Listen only makes sense for a row that records; its text follows the listen state of the row that opened the menu.
    private void RowMenu_Opened(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        var row = (menu.PlacementTarget as FrameworkElement)?.DataContext as StreamRowViewModel;
        var item = menu.Items.OfType<MenuItem>().First(i => (string)i.Tag == "Listen");
        item.Visibility = row?.IsRecording == true ? Visibility.Visible : Visibility.Collapsed;
        item.Header = row?.IsListening == true ? "Stop listening" : "Listen";
    }

    private void Listen_Click(object sender, RoutedEventArgs e) => _vm.ToggleListenCommand.Execute(RowOf(sender));

    // Space is handled by the toggle button; Enter opens and closes a section as well.
    private void SectionHeader_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        var button = (ToggleButton)sender;
        button.IsChecked = button.IsChecked != true;
        e.Handled = true;
    }

    private void CheckNow_Click(object sender, RoutedEventArgs e) => _vm.CheckNowCommand.Execute(RowOf(sender));

    private void Edit_Click(object sender, RoutedEventArgs e) => _vm.EditCommand.Execute(RowOf(sender));

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => _vm.OpenFolderCommand.Execute(RowOf(sender));

    private void CopyLink_Click(object sender, RoutedEventArgs e) => _vm.CopyLinkCommand.Execute(RowOf(sender));

    private void Remove_Click(object sender, RoutedEventArgs e) => _vm.RemoveCommand.Execute(RowOf(sender));
}
