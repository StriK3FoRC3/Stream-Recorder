using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace StreamRecorder.App.Controls;

/// <summary>Round minus / plus buttons with the value in between.</summary>
public sealed class Stepper : Control
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(Stepper),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValueChanged, CoerceValue));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(Stepper), new PropertyMetadata(0.0, OnRangeChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(Stepper), new PropertyMetadata(100.0, OnRangeChanged));

    public static readonly DependencyProperty StepProperty = DependencyProperty.Register(
        nameof(Step), typeof(double), typeof(Stepper), new PropertyMetadata(1.0));

    public static readonly DependencyProperty SuffixProperty = DependencyProperty.Register(
        nameof(Suffix), typeof(string), typeof(Stepper), new PropertyMetadata("", (d, _) => ((Stepper)d).UpdateState()));

    /// <summary>Optional list of the values the buttons walk through (ascending). Plus goes to the next higher one, minus to the next lower one; <see cref="Step"/> is not used then.</summary>
    public static readonly DependencyProperty StepsProperty = DependencyProperty.Register(
        nameof(Steps), typeof(IReadOnlyList<double>), typeof(Stepper), new PropertyMetadata(null));

    /// <summary>Optional: turns the value into the text that is shown (for example seconds into "2 min"). The suffix is not added then.</summary>
    public static readonly DependencyProperty DisplayConverterProperty = DependencyProperty.Register(
        nameof(DisplayConverter), typeof(IValueConverter), typeof(Stepper), new PropertyMetadata(null, (d, _) => ((Stepper)d).UpdateState()));

    private static readonly DependencyPropertyKey DisplayTextKey = DependencyProperty.RegisterReadOnly(
        nameof(DisplayText), typeof(string), typeof(Stepper), new PropertyMetadata("0"));
    public static readonly DependencyProperty DisplayTextProperty = DisplayTextKey.DependencyProperty;

    private static readonly DependencyPropertyKey CanDecreaseKey = DependencyProperty.RegisterReadOnly(
        nameof(CanDecrease), typeof(bool), typeof(Stepper), new PropertyMetadata(true));
    public static readonly DependencyProperty CanDecreaseProperty = CanDecreaseKey.DependencyProperty;

    private static readonly DependencyPropertyKey CanIncreaseKey = DependencyProperty.RegisterReadOnly(
        nameof(CanIncrease), typeof(bool), typeof(Stepper), new PropertyMetadata(true));
    public static readonly DependencyProperty CanIncreaseProperty = CanIncreaseKey.DependencyProperty;

    static Stepper()
    {
        FocusableProperty.OverrideMetadata(typeof(Stepper), new FrameworkPropertyMetadata(true));
    }

    public Stepper()
    {
        UpdateState();
    }

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double Step { get => (double)GetValue(StepProperty); set => SetValue(StepProperty, value); }
    public string Suffix { get => (string)GetValue(SuffixProperty); set => SetValue(SuffixProperty, value); }
    public IReadOnlyList<double>? Steps { get => (IReadOnlyList<double>?)GetValue(StepsProperty); set => SetValue(StepsProperty, value); }
    public IValueConverter? DisplayConverter { get => (IValueConverter?)GetValue(DisplayConverterProperty); set => SetValue(DisplayConverterProperty, value); }
    public string DisplayText => (string)GetValue(DisplayTextProperty);
    public bool CanDecrease => (bool)GetValue(CanDecreaseProperty);
    public bool CanIncrease => (bool)GetValue(CanIncreaseProperty);

    public event RoutedPropertyChangedEventHandler<double>? ValueChanged;

    private static object CoerceValue(DependencyObject d, object value)
    {
        var s = (Stepper)d;
        return Math.Clamp((double)value, s.Minimum, Math.Max(s.Minimum, s.Maximum));
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var s = (Stepper)d;
        s.UpdateState();
        s.ValueChanged?.Invoke(s, new RoutedPropertyChangedEventArgs<double>((double)e.OldValue, (double)e.NewValue));
    }

    private static void OnRangeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        d.CoerceValue(ValueProperty);
        ((Stepper)d).UpdateState();
    }

    private void UpdateState()
    {
        var text = DisplayConverter?.Convert(Value, typeof(string), null!, CultureInfo.CurrentCulture) as string;
        SetValue(DisplayTextKey, text ?? Value.ToString("0.##", CultureInfo.CurrentCulture) + Suffix);
        SetValue(CanDecreaseKey, Value > Minimum);
        SetValue(CanIncreaseKey, Value < Maximum);
    }

    /// <summary>One step up (+1) or down (-1): by <see cref="Step"/>, or along <see cref="Steps"/> when that is set.</summary>
    private void Move(int direction)
    {
        if (Steps is not { Count: > 0 } steps)
        {
            Value += direction * Step;
            return;
        }
        // the next value in the list that lies beyond the current one; past the end of the list the range limit is the goal
        const double tolerance = 1e-9;
        Value = direction > 0
            ? steps.Where(v => v > Value + tolerance).Cast<double?>().FirstOrDefault() ?? Maximum
            : steps.Where(v => v < Value - tolerance).Cast<double?>().LastOrDefault() ?? Minimum;
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Minus") is RepeatButton minus) minus.Click += (_, _) => Move(-1);
        if (GetTemplateChild("PART_Plus") is RepeatButton plus) plus.Click += (_, _) => Move(1);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Left or Key.Down: Move(-1); e.Handled = true; break;
            case Key.Right or Key.Up: Move(1); e.Handled = true; break;
            default: base.OnKeyDown(e); break;
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (!IsKeyboardFocusWithin) return;
        Move(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }
}
