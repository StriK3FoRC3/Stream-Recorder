using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace StreamRecorder.App.ViewModels;

/// <summary>One tab pill. The page is created on first use and then kept.</summary>
public sealed partial class TabItem(string key, string title, Geometry icon, Func<FrameworkElement> createPage) : ObservableObject
{
    private FrameworkElement? _page;

    public string Key { get; } = key;
    public string Title { get; } = title;
    public Geometry Icon { get; } = icon;
    public FrameworkElement Page => _page ??= createPage();

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>The item around the pill takes its name for assistive tools from this.</summary>
    public override string ToString() => Title;
}
