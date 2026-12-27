using System.Windows;
using System.Windows.Controls;
using StreamRecorder.App.Services;
using StreamRecorder.App.ViewModels;

namespace StreamRecorder.App.Dialogs;

/// <summary>Body of the Add / Edit stream dialog.</summary>
public partial class StreamEditDialog : UserControl
{
    private readonly StreamEditViewModel _vm;
    private readonly DialogHandle<bool> _handle;

    public StreamEditDialog(StreamEditViewModel vm, DialogHandle<bool> handle)
    {
        _vm = vm;
        _handle = handle;
        InitializeComponent();
        DataContext = vm;
        handle.Accept = Save;
        handle.InitialFocus = vm.Name.Length == 0 ? NameBox : UrlBox;
    }

    private void Save()
    {
        if (_vm.CanSave && _vm.Save()) _handle.Close(true);
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Save();

    private async void Choose_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a picture",
            Filter = "Pictures|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|All files|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() == true) await _vm.ChoosePictureAsync(dialog.FileName);
    }

    private void RemovePicture_Click(object sender, RoutedEventArgs e) => _vm.RemovePicture();

    private void Cancel_Click(object sender, RoutedEventArgs e) => _handle.Close();
}
