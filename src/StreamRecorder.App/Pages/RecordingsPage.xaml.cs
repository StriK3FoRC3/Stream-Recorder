using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using StreamRecorder.App.ViewModels;
using StreamRecorder.Core;

namespace StreamRecorder.App.Pages;

/// <summary>Title row with search and DJ filter, and the list of recorded files.</summary>
public partial class RecordingsPage : UserControl
{
    private readonly RecordingsViewModel _vm;
    private readonly DispatcherTimer _rescan = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _applyingSelection;

    public RecordingsPage(RecordingsViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
        vm.SelectionSyncRequested += ApplySelection;
        _rescan.Tick += (_, _) => vm.RefreshFiles();
        Loaded += (_, _) =>
        {
            vm.RefreshFiles();   // each time the tab is shown, so files moved or deleted in Explorer show up
            _rescan.Start();     // and while it stays visible
        };
        Unloaded += (_, _) => _rescan.Stop();
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_applyingSelection) return;
        _vm.UpdateSelection(e.AddedItems.OfType<RecordingRowViewModel>(), e.RemovedItems.OfType<RecordingRowViewModel>());
    }

    /// <summary>Makes the list's selection match the view model's (after rows moved, or Clear).</summary>
    private void ApplySelection()
    {
        _applyingSelection = true;
        try
        {
            var wanted = _vm.SelectedRows;
            foreach (var row in List.SelectedItems.OfType<RecordingRowViewModel>().Where(r => !wanted.Contains(r)).ToList())
                List.SelectedItems.Remove(row);
            foreach (var row in wanted)
                if (!List.SelectedItems.Contains(row)) List.SelectedItems.Add(row);
        }
        finally { _applyingSelection = false; }
    }

    private void List_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || _vm.SelectedCount == 0) return;
        e.Handled = true;
        _ = _vm.DeleteSelectedCommand.ExecuteAsync(null);
    }

    /// <summary>The whole selection when the menu's row is part of a multi selection, otherwise just that row.</summary>
    private IReadOnlyList<RecordingRowViewModel> TargetsOf(RecordingRowViewModel? row)
    {
        if (row is null) return [];
        return _vm.SelectedCount >= 2 && _vm.IsSelected(row) ? _vm.SelectedRows : [row];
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
    private static RecordingRowViewModel? RowOf(object sender) =>
        ((ItemsControl.ItemsControlFromItemContainer((MenuItem)sender) as ContextMenu)?.PlacementTarget as FrameworkElement)?.DataContext as RecordingRowViewModel;

    private void RowMenu_Opened(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        var row = (menu.PlacementTarget as FrameworkElement)?.DataContext as RecordingRowViewModel;
        var targets = TargetsOf(row);
        var batch = targets.Count > 1;
        foreach (var item in menu.Items.OfType<MenuItem>().Where(i => (string?)i.Tag == "Repair"))
            item.Visibility = !batch && row?.CanRepair == true ? Visibility.Visible : Visibility.Collapsed;
        // "Cut silence" is for one finished recording that has its file and is not busy
        foreach (var item in menu.Items.OfType<MenuItem>().Where(i => (string?)i.Tag == "CutSilence"))
            item.Visibility = !batch && row?.CanCutSilence == true ? Visibility.Visible : Visibility.Collapsed;
        // A running recording or conversion cannot be removed; the engine would ignore it silently.
        var anyDoable = targets.Any(r => r.Entry.Status is not (RecordingStatus.Recording or RecordingStatus.Converting));
        foreach (var item in menu.Items.OfType<MenuItem>().Where(i => (string?)i.Tag is not ("Repair" or "CutSilence")))
        {
            item.IsEnabled = anyDoable;
            if ((string?)item.Tag == "Remove") item.Header = batch ? $"Remove {targets.Count} from list" : "Remove from list";
            if ((string?)item.Tag == "Delete") item.Header = batch ? $"Delete {targets.Count} files" : "Delete file";
        }
    }

    private void Repair_Click(object sender, RoutedEventArgs e) => _vm.RepairCommand.Execute(RowOf(sender));

    private void CutSilence_Click(object sender, RoutedEventArgs e) => _vm.CutSilenceCommand.Execute(RowOf(sender));

    private void RemoveFromList_Click(object sender, RoutedEventArgs e) => _vm.RemoveRowsFromList(TargetsOf(RowOf(sender)));

    private async void DeleteFile_Click(object sender, RoutedEventArgs e) => await _vm.DeleteRowsAsync(TargetsOf(RowOf(sender)));
}
