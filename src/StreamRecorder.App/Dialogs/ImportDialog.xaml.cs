using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StreamRecorder.App.Services;
using StreamRecorder.Core;

namespace StreamRecorder.App.Dialogs;

/// <summary>Body of the Import dialog: a file picker that fills the paste box. Closes with the text to import.</summary>
public partial class ImportDialog : UserControl
{
    private readonly DialogHandle<string> _handle;

    public ImportDialog(DialogHandle<string> handle)
    {
        _handle = handle;
        InitializeComponent();
        handle.Accept = Import;
        handle.InitialFocus = PasteBox;
    }

    private async void Choose_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "Choose a links file", Filter = "Text files (*.txt)|*.txt|All files|*.*", CheckFileExists = true };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            PasteBox.Text = await LinksFile.ReadAsync(picker.FileName);
            ErrorText.Visibility = Visibility.Collapsed;
        }
        catch (UserInputException ex)
        {
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }

    private void PasteBox_TextChanged(object sender, TextChangedEventArgs e) =>
        ImportButton.IsEnabled = !string.IsNullOrWhiteSpace(PasteBox.Text);

    private void Import()
    {
        if (ImportButton.IsEnabled) _handle.Close(PasteBox.Text);
    }

    private void Import_Click(object sender, RoutedEventArgs e) => Import();

    private void Cancel_Click(object sender, RoutedEventArgs e) => _handle.Close();
}
