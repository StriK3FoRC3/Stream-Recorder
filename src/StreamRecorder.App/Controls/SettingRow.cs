using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace StreamRecorder.App.Controls;

/// <summary>
/// A settings row: label on the left, the control (the content) on the right, an optional hint and extra content below.
/// When the content is a switch (a CheckBox or other ToggleButton) and it is on, the row is lit like OVR Space Control's switch tiles
/// (<see cref="IsLit"/>): lit pattern behind the row, light label colour, and the switch drawn the way it looks on a lit tile.
/// Rows that hold steppers, text boxes or buttons are never lit.
/// </summary>
public sealed class SettingRow : ContentControl
{
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(SettingRow), new PropertyMetadata(""));

    public static readonly DependencyProperty HintProperty = DependencyProperty.Register(
        nameof(Hint), typeof(string), typeof(SettingRow), new PropertyMetadata(""));

    public static readonly DependencyProperty BelowProperty = DependencyProperty.Register(
        nameof(Below), typeof(object), typeof(SettingRow), new PropertyMetadata(null));

    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));

    private static readonly DependencyPropertyKey IsLitPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsLit), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));

    /// <summary>True while the switch in this row is on.</summary>
    public static readonly DependencyProperty IsLitProperty = IsLitPropertyKey.DependencyProperty;

    private static readonly DependencyPropertyKey HasSwitchPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HasSwitch), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));

    /// <summary>True when the content is a switch: the row then shows the word On or Off beside it, as OVR's switch tiles do.</summary>
    public static readonly DependencyProperty HasSwitchProperty = HasSwitchPropertyKey.DependencyProperty;

    private ToggleButton? _switch;

    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string Hint { get => (string)GetValue(HintProperty); set => SetValue(HintProperty, value); }
    public object? Below { get => GetValue(BelowProperty); set => SetValue(BelowProperty, value); }
    /// <summary>A low row: the control stands beside label and hint instead of beside the label only. For rows that have no Below content.</summary>
    public bool IsCompact { get => (bool)GetValue(IsCompactProperty); set => SetValue(IsCompactProperty, value); }
    public bool IsLit => (bool)GetValue(IsLitProperty);
    public bool HasSwitch => (bool)GetValue(HasSwitchProperty);

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (_switch is not null)
        {
            _switch.Checked -= OnSwitchChanged;
            _switch.Unchecked -= OnSwitchChanged;
            _switch.Indeterminate -= OnSwitchChanged;
        }
        _switch = newContent as ToggleButton;
        if (_switch is not null)
        {
            _switch.Checked += OnSwitchChanged;
            _switch.Unchecked += OnSwitchChanged;
            _switch.Indeterminate += OnSwitchChanged;
        }
        UpdateLit();
    }

    private void OnSwitchChanged(object sender, RoutedEventArgs e) => UpdateLit();

    private void UpdateLit()
    {
        SetValue(HasSwitchPropertyKey, _switch is not null);
        SetValue(IsLitPropertyKey, _switch?.IsChecked == true);
    }
}
