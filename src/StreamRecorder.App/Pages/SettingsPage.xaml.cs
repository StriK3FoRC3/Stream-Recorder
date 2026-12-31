using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using StreamRecorder.App.Controls;
using StreamRecorder.App.Services;
using StreamRecorder.App.ViewModels;

namespace StreamRecorder.App.Pages;

/// <summary>Settings cards. Every control writes to the engine through the view-model at once.</summary>
public partial class SettingsPage : UserControl, IShotPage
{
    private readonly SettingsViewModel _vm;

    public SettingsPage(SettingsViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
    }

    /// <summary>The page is taller than the window: one shot from the top and one from the bottom.</summary>
    public int ShotCount => 2;

    public void ShowShot(int index)
    {
        UpdateLayout();
        Scroll.ScrollToVerticalOffset(index * Math.Max(0, Scroll.ScrollableHeight));
    }

    /// <summary>For the screenshot: opens the Accent colors card and scrolls it into view.</summary>
    public void ShowAccentExpanded()
    {
        _vm.IsAccentExpanded = true;
        UpdateLayout();
        AccentCard.BringIntoView();
        UpdateLayout();
    }

    /// <summary>For the screenshots: scrolls to the Silence card.</summary>
    public void ShowSilenceCard()
    {
        UpdateLayout();
        SilenceCard.BringIntoView();
        UpdateLayout();
    }

    private void HexBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (TextFields.IsRealLeave(e.NewFocus)) _vm.ShowAppliedHex();
    }

    private async void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        var current = _vm.RecordingsFolderPath;
        var dialog = new OpenFolderDialog { Title = "Choose the recordings folder", InitialDirectory = Directory.Exists(current) ? current : null };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await _vm.SetRecordingsFolderAsync(dialog.FolderName);
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Title = "Export stream list", FileName = "streams.txt", Filter = "Text file (*.txt)|*.txt", DefaultExt = ".txt" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await _vm.ExportStreamListAsync(dialog.FileName);
    }
}
