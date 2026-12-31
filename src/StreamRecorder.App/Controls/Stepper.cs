using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace StreamRecorder.App.Controls;

/// <summary>
/// Round minus / plus buttons with the value in between. The value can also be typed: click it, or with the focus on the
/// stepper press F2 or start with a digit. Enter or leaving the field takes the number, Esc drops it.
/// </summary>
[TemplatePart(Name = "PART_Edit", Type = typeof(TextBox))]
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

    private TextBox? _edit;
    private string? _seeded;   // what the box showed when typing began: unchanged text is not read back

    /// <summary>True from the moment the number gets the focus until it is left.</summary>
    public bool IsEditing { get; private set; }

    public Stepper()
    {
        // typing must never get stuck: a stepper that leaves the screen or is switched off takes what was typed
        Unloaded += (_, _) => EndEdit(commit: true);
        IsEnabledChanged += (_, _) => { if (!IsEnabled) EndEdit(commit: true); };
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
        if (_edit is not null && !IsEditing) _edit.Text = DisplayText;
    }

    /// <summary>One step up (+1) or down (-1): by <see cref="Step"/>, or along <see cref="Steps"/> when that is set.</summary>
    private void Move(int direction)
    {
        if (Steps is not { Count: > 0 } steps)
        {
            SetClamped(Value + direction * Step);
            return;
        }
        // the next value in the list that lies beyond the current one; past the end of the list the range limit is the goal
        const double tolerance = 1e-9;
        Value = direction > 0
            ? steps.Where(v => v > Value + tolerance).Cast<double?>().FirstOrDefault() ?? Maximum
            : steps.Where(v => v < Value - tolerance).Cast<double?>().LastOrDefault() ?? Minimum;
    }

    // A two-way binding would get the value from before the coercion, so it is clamped here.
    private void SetClamped(double value) => Value = Math.Clamp(value, Minimum, Math.Max(Minimum, Maximum));

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Minus") is RepeatButton minus) minus.Click += (_, _) => StepBy(-1);
        if (GetTemplateChild("PART_Plus") is RepeatButton plus) plus.Click += (_, _) => StepBy(1);
        _edit = GetTemplateChild("PART_Edit") as TextBox;
        IsEditing = false;
        if (_edit is null) return;
        _edit.Text = DisplayText;
        _edit.GotKeyboardFocus += (_, _) => BeginEdit();
        _edit.LostKeyboardFocus += OnEditLostFocus;
        _edit.LostFocus += (_, _) => EndEdit(commit: true);   // logical focus: also ends a field that another app's switch left open
        _edit.PreviewKeyDown += OnEditKeyDown;
        _edit.PreviewMouseLeftButtonDown += OnEditMouseDown;
    }

    /// <summary>Takes a number that is being typed. Does nothing when nothing was typed.</summary>
    public void CommitEdit()
    {
        if (!IsEditing || _edit is null || _edit.Text == _seeded) return;
        Apply(_edit.Text);
        ShowEditText();
    }

    private void Apply(string text)
    {
        if (DisplayConverter is { } converter)
        {
            if (converter.ConvertBack(text, typeof(double), Value, CultureInfo.CurrentCulture) is double converted) SetClamped(converted);
            return;
        }
        var decimals = Steps is { Count: > 0 } ? 0 : TypedText.Decimals(Step);
        if (TypedText.TryNumber(text, Suffix, decimals, out var typed)) SetClamped(typed);
    }

    /// <summary>Puts the current value into the box, ready to be typed over.</summary>
    private void ShowEditText()
    {
        _seeded = DisplayConverter is null ? Value.ToString("0.##", CultureInfo.CurrentCulture) : DisplayText;
        _edit!.Text = _seeded;
        _edit.SelectAll();
    }

    private void BeginEdit()
    {
        if (IsEditing) return;   // back from its own right-click menu
        IsEditing = true;
        ShowEditText();
        ResetUndo();
    }

    private void EndEdit(bool commit)
    {
        if (!IsEditing || _edit is null) return;
        var typed = commit && _edit.Text != _seeded ? _edit.Text : null;
        IsEditing = false;   // first: a second focus event for the same leave finds nothing to do
        if (typed is not null) Apply(typed);
        _edit.Text = DisplayText;
        _edit.Select(0, 0);
        ResetUndo();
    }

    // Undo must not bring back the text from before typing began (the one with the unit).
    private void ResetUndo()
    {
        _edit!.IsUndoEnabled = false;
        _edit.IsUndoEnabled = true;
    }

    private void OnEditLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // into its own right-click menu the field is not left
        if (e.NewFocus is DependencyObject target && TextFields.FindUp(target, d => d is ContextMenu) is not null) return;
        // nor by a switch to another app: no new focus, and the box keeps the logical focus. Typing goes on afterwards.
        if (e.NewFocus is null && ReferenceEquals(FocusManager.GetFocusedElement(FocusManager.GetFocusScope(_edit!)), _edit)) return;
        EndEdit(commit: true);
    }

    private void OnEditMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsEditing) return;   // already typing: the click places the caret
        _edit!.Focus();
        _edit.SelectAll();
        e.Handled = true;
    }

    // Handled here, before the handlers for all text boxes.
    private void OnEditKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                EndEdit(commit: true);
                Focus();
                break;
            case Key.Escape:
                EndEdit(commit: false);
                Focus();
                break;
            case Key.Up: StepBy(1); break;
            case Key.Down: StepBy(-1); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>One step from a button, a key or the wheel: what is being typed counts first.</summary>
    private void StepBy(int direction)
    {
        if (!IsEditing)
        {
            Move(direction);
            return;
        }
        CommitEdit();
        Move(direction);
        ShowEditText();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_edit?.IsKeyboardFocused == true)
        {
            // the caret keys belong to the text, also at its ends: they never step
            if (e.Key is Key.Left or Key.Right or Key.Home or Key.End) e.Handled = true;
            else base.OnKeyDown(e);
            return;
        }
        switch (e.Key)
        {
            case Key.Left or Key.Down: Move(-1); e.Handled = true; break;
            case Key.Right or Key.Up: Move(1); e.Handled = true; break;
            case Key.F2 when _edit is not null: _edit.Focus(); e.Handled = true; break;
            default: base.OnKeyDown(e); break;
        }
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        // a digit or a minus on the stepper itself starts typing with it
        if (_edit is not null && ReferenceEquals(Keyboard.FocusedElement, this) && e.Text is [var first] && (char.IsAsciiDigit(first) || first == '-') && _edit.Focus())
        {
            _seeded = null;
            _edit.Text = e.Text;
            _edit.CaretIndex = e.Text.Length;
            e.Handled = true;
            return;
        }
        base.OnTextInput(e);
    }

    // The text box would swallow the wheel, also when nobody is typing. It is sent on from the stepper instead,
    // so it steps a focused stepper and otherwise scrolls the page.
    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);
        if (e.Handled || _edit is null || e.OriginalSource is not DependencyObject source || TextFields.FindUp(source, d => ReferenceEquals(d, _edit)) is null) return;
        e.Handled = true;
        RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (!IsKeyboardFocusWithin) return;
        StepBy(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }
}
