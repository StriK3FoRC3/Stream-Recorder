using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace StreamRecorder.App.Services;

/// <summary>Lets a dialog body finish the dialog and say what Enter does.</summary>
public sealed class DialogHandle<T>
{
    internal TaskCompletionSource<T?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Called when the user presses Enter (unless a button or a multi-line box has the focus).</summary>
    public Action? Accept { get; set; }

    /// <summary>Gets the keyboard focus when the dialog opens. Default: the first focusable element.</summary>
    public UIElement? InitialFocus { get; set; }

    public void Close(T? result = default) => Completion.TrySetResult(result);
}

/// <summary>In-window dialogs: a dimmed backdrop with a centred card, shown inside the overlay host of the main window.</summary>
public sealed class DialogService(Panel host)
{
    public bool IsOpen => host.Children.Count > 0;

    /// <summary>
    /// Shows a dialog and waits for it. <paramref name="buildBody"/> gets the handle and returns the content under the title;
    /// the content closes the dialog with <see cref="DialogHandle{T}.Close"/>. Esc closes with the default value.
    /// </summary>
    public async Task<T?> ShowAsync<T>(string title, Func<DialogHandle<T>, UIElement> buildBody, double width = 480)
    {
        var handle = new DialogHandle<T>();
        var previousFocus = Keyboard.FocusedElement;

        // Title row (fixed, with a close button) above a scrolling body. The card is measured against the window,
        // so it never grows taller than the window; the body scrolls instead.
        var closeIcon = new Controls.Icon { Data = (Geometry)Application.Current.FindResource("IconClose"), Size = 16 };
        var closeButton = new Button { Content = closeIcon, Style = StyleOf("WindowButton"), Width = 36, Height = 36, Margin = new Thickness(10, -4, -4, -4), VerticalAlignment = VerticalAlignment.Top, ToolTip = "Close" };
        System.Windows.Automation.AutomationProperties.SetName(closeButton, "Close");
        closeButton.Click += (_, _) => handle.Close();
        var titleText = new TextBlock { Text = title, Style = StyleOf("CardTitleText"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition());
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.Children.Add(titleText);
        Grid.SetColumn(closeButton, 1);
        titleRow.Children.Add(closeButton);

        var scroller = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = buildBody(handle) };
        // Mouse wheel scrolls the dialog also over text boxes, combo boxes and other controls that would swallow it;
        // only a nested scroll viewer that can really scroll (a long list, a multi-line box) keeps its own wheel.
        scroller.PreviewMouseWheel += (_, e) =>
        {
            for (var d = e.OriginalSource as DependencyObject; d is not null && !ReferenceEquals(d, scroller); d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            {
                if (d is ScrollViewer { ScrollableHeight: > 0 }) return;
                if (d is Controls.Stepper { IsEditing: true }) return;   // the wheel steps a number that is being typed
            }
            scroller.ScrollToVerticalOffset(scroller.VerticalOffset - e.Delta);
            e.Handled = true;
        };

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(titleRow);
        Grid.SetRow(scroller, 1);
        content.Children.Add(scroller);

        var card = MakeCard(content, new Thickness(22, 20, 22, 20), width);
        var layer = new Grid { Background = (Brush)Application.Current.FindResource("DimBrush"), Opacity = 0, Focusable = true, FocusVisualStyle = null };
        Controls.TextFields.SetIsFocusHolder(layer, true);   // a field in the dialog gives its focus back to the dialog
        // A click on the backdrop or an empty spot takes the focus into the dialog, so Esc keeps working.
        layer.PreviewMouseDown += (_, _) => { if (!layer.IsKeyboardFocusWithin) layer.Focus(); };
        layer.Children.Add(card);
        KeyboardNavigation.SetTabNavigation(layer, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetControlTabNavigation(layer, KeyboardNavigationMode.Cycle);

        layer.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { handle.Close(); e.Handled = true; }
            else if (e.Key == Key.Enter && handle.Accept is { } accept && Keyboard.FocusedElement is not (ButtonBase or TextBox { AcceptsReturn: true }))
            {
                // this runs before the box sees the key: take over a number that is still being typed
                if (Keyboard.FocusedElement is DependencyObject focused && Controls.TextFields.FindUp(focused, d => d is Controls.Stepper) is Controls.Stepper stepper)
                    stepper.CommitEdit();
                accept();
                e.Handled = true;
            }
        };

        host.Children.Add(layer);
        layer.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
        _ = layer.Dispatcher.InvokeAsync(() =>
        {
            if (handle.InitialFocus?.Focus() != true && !card.MoveFocus(new TraversalRequest(FocusNavigationDirection.First))) layer.Focus();
        }, System.Windows.Threading.DispatcherPriority.Loaded);

        try { return await handle.Completion.Task; }
        finally
        {
            host.Children.Remove(layer);
            if (previousFocus is IInputElement { Focusable: true } el) el.Focus();
        }
    }

    /// <summary>Dims the window and shows a message while something the user has to wait for runs. Dispose removes it.</summary>
    public IDisposable ShowBusy(string message)
    {
        var text = new TextBlock { Text = message, Style = StyleOf("CardTitleText") };
        var layer = new Grid { Background = (Brush)Application.Current.FindResource("DimBrush") };
        layer.Children.Add(MakeCard(text, new Thickness(30, 22, 30, 22), null));
        host.Children.Add(layer);
        return new Busy(() => host.Children.Remove(layer));
    }

    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK", bool danger = false) =>
        ShowAsync<bool>(title, h =>
        {
            h.Accept = () => h.Close(true);
            var confirm = MakeButton(confirmText, () => h.Close(true), danger ? "DangerButton" : "LitButton");
            h.InitialFocus = confirm;
            return Body(message, ButtonRow(MakeButton("Cancel", () => h.Close(false), "GhostButton"), confirm));
        });

    public Task MessageAsync(string title, string message, string okText = "OK") =>
        ShowAsync<bool>(title, h =>
        {
            h.Accept = () => h.Close(true);
            var ok = MakeButton(okText, () => h.Close(true), "LitButton");
            h.InitialFocus = ok;
            return Body(message, ButtonRow(ok));
        });

    /// <summary>A button with a theme style, for dialog bodies built in code.</summary>
    public static Button MakeButton(string text, Action onClick, string styleKey = "LitButton")
    {
        var b = new Button { Content = text, Style = StyleOf(styleKey), MinWidth = 90 };
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>Right-aligned row of buttons with the usual gap.</summary>
    public static StackPanel ButtonRow(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        foreach (var b in buttons)
        {
            if (row.Children.Count > 0) b.Margin = new Thickness(10, 0, 0, 0);
            row.Children.Add(b);
        }
        return row;
    }

    private static StackPanel Body(string message, UIElement buttons)
    {
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = message, Style = StyleOf("SecondaryText"), FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(buttons);
        return body;
    }

    /// <summary>
    /// The card. The shadow is an Effect on a separate empty Border behind the content, so the content (caret, lit pattern) changing
    /// never re-runs the (software) blur: the shadow Border is static.
    /// </summary>
    private static Grid MakeCard(UIElement child, Thickness padding, double? width)
    {
        var card = new Grid
        {
            Width = width ?? double.NaN,
            MaxWidth = width ?? double.PositiveInfinity,
            Margin = new Thickness(24),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // The window has a 56 px caption band (WindowChrome). Without this, a press on the top part of a tall dialog
        // (close button, title, first fields) is a title-bar click, not a control click. Inherited by everything in the card.
        // The backdrop stays caption, so dragging by it still moves the window, and the 24 px margin keeps the resize edges free.
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(card, true);
        card.Children.Add(new Border
        {
            Background = (Brush)Application.Current.FindResource("CardBrush"),
            CornerRadius = new CornerRadius(16),
            IsHitTestVisible = false,
            Effect = (System.Windows.Media.Effects.Effect)Application.Current.FindResource("MenuShadow"),
        });
        card.Children.Add(new Border
        {
            Background = (Brush)Application.Current.FindResource("CardBrush"),
            BorderBrush = (Brush)Application.Current.FindResource("EdgeBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = padding,
            Child = child,
        });
        return card;
    }

    private sealed class Busy(Action remove) : IDisposable
    {
        public void Dispose() => remove();
    }

    private static Style StyleOf(string key) => (Style)Application.Current.FindResource(key);
}
