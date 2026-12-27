using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace StreamRecorder.App.Controls;

/// <summary>
/// Rounded card: header (icon chip, title, right-hand slot) above the content.
/// With <see cref="IsCollapsible"/> the whole header is a toggle (chevron on the right) that shows or hides the content.
/// </summary>
public sealed class Card : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(Card), new PropertyMetadata("", (d, _) => ((Card)d).UpdateToggleName()));

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(Geometry), typeof(Card), new PropertyMetadata(null));

    public static readonly DependencyProperty HeaderContentProperty = DependencyProperty.Register(
        nameof(HeaderContent), typeof(object), typeof(Card), new PropertyMetadata(null));

    public static readonly DependencyProperty IsCollapsibleProperty = DependencyProperty.Register(
        nameof(IsCollapsible), typeof(bool), typeof(Card), new PropertyMetadata(false));

    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded), typeof(bool), typeof(Card),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((Card)d).UpdateToggleName()));

    private ToggleButton? _toggle;

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public Geometry? Icon { get => (Geometry?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public object? HeaderContent { get => GetValue(HeaderContentProperty); set => SetValue(HeaderContentProperty, value); }

    /// <summary>The header toggles the content. Off by default: the card is a plain card.</summary>
    public bool IsCollapsible { get => (bool)GetValue(IsCollapsibleProperty); set => SetValue(IsCollapsibleProperty, value); }

    /// <summary>The content is shown. Only matters when <see cref="IsCollapsible"/> is on.</summary>
    public bool IsExpanded { get => (bool)GetValue(IsExpandedProperty); set => SetValue(IsExpandedProperty, value); }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _toggle = GetTemplateChild("PART_Toggle") as ToggleButton;
        UpdateToggleName();
    }

    /// <summary>The screen reader hears the card name and its state, for example "Accent colors, collapsed".</summary>
    private void UpdateToggleName()
    {
        if (_toggle is null) return;
        AutomationProperties.SetName(_toggle, $"{Title}, {(IsExpanded ? "expanded" : "collapsed")}");
    }
}
