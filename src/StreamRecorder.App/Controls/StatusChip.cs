using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace StreamRecorder.App.Controls;

public enum ChipKind { Neutral, Ok, Rec, Pending, Warning }

/// <summary>Round status chip with an optional (pulsing) dot. Colours come from the style per Kind.</summary>
public sealed class StatusChip : ContentControl
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(ChipKind), typeof(StatusChip), new PropertyMetadata(ChipKind.Neutral));

    public static readonly DependencyProperty ShowDotProperty = DependencyProperty.Register(
        nameof(ShowDot), typeof(bool), typeof(StatusChip), new PropertyMetadata(true));

    public static readonly DependencyProperty PulseProperty = DependencyProperty.Register(
        nameof(Pulse), typeof(bool), typeof(StatusChip), new PropertyMetadata(false));

    public static readonly DependencyProperty DotBrushProperty = DependencyProperty.Register(
        nameof(DotBrush), typeof(Brush), typeof(StatusChip), new PropertyMetadata(Brushes.Gray));

    /// <summary>False while the owning window is minimized: the pulse storyboard is gated on it (IsVisible stays true then).</summary>
    public static readonly DependencyProperty WindowShownProperty = DependencyProperty.Register(
        nameof(WindowShown), typeof(bool), typeof(StatusChip), new PropertyMetadata(true));

    private Window? _window;

    public StatusChip()
    {
        Loaded += (_, _) =>
        {
            _window = Window.GetWindow(this);
            if (_window is null) return;
            _window.StateChanged += OnWindowStateChanged;
            OnWindowStateChanged(null, EventArgs.Empty);
        };
        Unloaded += (_, _) =>
        {
            if (_window is not null) _window.StateChanged -= OnWindowStateChanged;
            _window = null;
        };
    }

    private void OnWindowStateChanged(object? sender, EventArgs e) =>
        WindowShown = _window is not { WindowState: WindowState.Minimized };

    public bool WindowShown { get => (bool)GetValue(WindowShownProperty); set => SetValue(WindowShownProperty, value); }
    public ChipKind Kind { get => (ChipKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public bool ShowDot { get => (bool)GetValue(ShowDotProperty); set => SetValue(ShowDotProperty, value); }
    public bool Pulse { get => (bool)GetValue(PulseProperty); set => SetValue(PulseProperty, value); }
    public Brush DotBrush { get => (Brush)GetValue(DotBrushProperty); set => SetValue(DotBrushProperty, value); }
}
