using System.Windows;
using System.Windows.Controls;
using StreamRecorder.App.ViewModels;

namespace StreamRecorder.App.Pages;

/// <summary>The event list, newest on top. It stays at the top while the user is there; a scrolled position is left alone.</summary>
public partial class ActivityPage : UserControl
{
    private bool _atTop = true;

    public ActivityPage(ActivityViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        List.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrollChanged));
        Loaded += (_, _) =>
        {
            _atTop = true;
            if (List.Items.Count > 0) List.ScrollIntoView(List.Items[0]);
        };
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer sv) return;
        if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0)
        {
            if (_atTop) sv.ScrollToTop();
        }
        else _atTop = sv.VerticalOffset <= 0.5;
    }
}
