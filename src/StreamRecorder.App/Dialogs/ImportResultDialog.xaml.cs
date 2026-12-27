using System.Windows;
using System.Windows.Controls;
using StreamRecorder.App.Services;
using StreamRecorder.Core;

namespace StreamRecorder.App.Dialogs;

/// <summary>Result of an import: "Added 10 · 2 already in the list · 1 line skipped" and the skipped lines.</summary>
public partial class ImportResultDialog : UserControl
{
    private readonly DialogHandle<bool> _handle;

    public ImportResultDialog(ImportResult result, DialogHandle<bool> handle)
    {
        _handle = handle;
        InitializeComponent();
        Summary.Text = Describe(result);
        SkippedList.ItemsSource = result.Rejected;
        SkippedPanel.Visibility = result.Rejected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        handle.Accept = () => handle.Close(true);
        handle.InitialFocus = OkButton;
    }

    public static string Describe(ImportResult r)
    {
        var parts = new List<string> { $"Added {r.Added}" };
        if (r.Duplicates > 0) parts.Add($"{r.Duplicates} already in the list");
        if (r.Rejected.Count > 0) parts.Add(r.Rejected.Count == 1 ? "1 line skipped" : $"{r.Rejected.Count} lines skipped");
        return string.Join(" · ", parts);
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => _handle.Close(true);
}
