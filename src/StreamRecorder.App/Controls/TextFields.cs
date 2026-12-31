using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace StreamRecorder.App.Controls;

/// <summary>
/// Makes the text boxes behave as in other apps: a click elsewhere leaves the field, Enter leaves a one-line field,
/// Esc takes back what was typed (a search box is emptied first), a right click focuses the field for its menu.
/// Registered once for the whole app.
/// </summary>
public static class TextFields
{
    /// <summary>Takes the focus when a field inside it is left (the dialog layer). Without one the window takes it.</summary>
    public static readonly DependencyProperty IsFocusHolderProperty = DependencyProperty.RegisterAttached(
        "IsFocusHolder", typeof(bool), typeof(TextFields), new PropertyMetadata(false));

    /// <summary>Esc empties this box before it leaves it (search boxes).</summary>
    public static readonly DependencyProperty EscapeClearsProperty = DependencyProperty.RegisterAttached(
        "EscapeClears", typeof(bool), typeof(TextFields), new PropertyMetadata(false));

    /// <summary>The text the box had when it got the focus; Esc puts it back.</summary>
    private static readonly DependencyProperty FocusTextProperty = DependencyProperty.RegisterAttached(
        "FocusText", typeof(string), typeof(TextFields), new PropertyMetadata(null));

    public static bool GetIsFocusHolder(DependencyObject d) => (bool)d.GetValue(IsFocusHolderProperty);
    public static void SetIsFocusHolder(DependencyObject d, bool value) => d.SetValue(IsFocusHolderProperty, value);
    public static bool GetEscapeClears(DependencyObject d) => (bool)d.GetValue(EscapeClearsProperty);
    public static void SetEscapeClears(DependencyObject d, bool value) => d.SetValue(EscapeClearsProperty, value);

    public static void Register()
    {
        EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler(OnWindowMouseDown));
        EventManager.RegisterClassHandler(typeof(TextBox), UIElement.PreviewMouseRightButtonDownEvent, new MouseButtonEventHandler(OnRightButtonDown));
        EventManager.RegisterClassHandler(typeof(TextBox), UIElement.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnGotFocus));
        EventManager.RegisterClassHandler(typeof(TextBox), UIElement.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnLostFocus));
        EventManager.RegisterClassHandler(typeof(TextBox), UIElement.KeyDownEvent, new KeyEventHandler(OnKeyDown));
    }

    /// <summary>
    /// True when the focus went to a real element that is not part of a right-click menu: the field was really left.
    /// Opening its menu or switching to another app is not leaving it.
    /// </summary>
    public static bool IsRealLeave(IInputElement? newFocus) =>
        newFocus is DependencyObject target && FindUp(target, d => d is ContextMenu) is null;

    /// <summary>Takes the focus out of a field and gives it to the holder around it.</summary>
    public static void Leave(FrameworkElement field)
    {
        var holder = FindUp(field, GetIsFocusHolder) as UIElement ?? Window.GetWindow(field);
        if (holder is not null)
        {
            if (holder is FrameworkElement element) element.FocusVisualStyle = null;   // never a focus rectangle on it
            // the window would hand the focus straight back to the element it remembers
            if (holder is Window window) FocusManager.SetFocusedElement(window, null);
            holder.Focus();
        }
        if (field.IsKeyboardFocusWithin)
        {
            // nothing took the focus: give up the logical focus too, so this does not look like a switch to another app
            FocusManager.SetFocusedElement(FocusManager.GetFocusScope(field), null);
            Keyboard.ClearFocus();
        }
        field.ClearValue(FocusTextProperty);
    }

    /// <summary>Leaves the field that has the focus, if it is one in <paramref name="window"/>.</summary>
    public static void LeaveFieldIn(Window window)
    {
        if (Keyboard.FocusedElement is TextBoxBase box && PresentationSource.FromDependencyObject(box) == PresentationSource.FromVisual(window)) Leave(box);
    }

    /// <summary>The first element from <paramref name="start"/> upwards that matches, or null.</summary>
    public static DependencyObject? FindUp(DependencyObject? start, Func<DependencyObject, bool> match)
    {
        for (var d = start; d is not null; d = ParentOf(d))
            if (match(d)) return d;
        return null;
    }

    private static DependencyObject? ParentOf(DependencyObject d) =>
        (d is Visual or Visual3D ? VisualTreeHelper.GetParent(d) : null) ?? LogicalTreeHelper.GetParent(d);

    // Tunnel phase on the window: what was typed is committed before the clicked control acts.
    private static void OnWindowMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.FocusedElement is not TextBoxBase box || e.OriginalSource is not DependencyObject source) return;
        // popups (drop-downs, menus) have a presentation source of their own: a click in them is not "outside"
        var here = PresentationSource.FromVisual((Window)sender);
        if (PresentationSource.FromDependencyObject(source) != here || PresentationSource.FromDependencyObject(box) != here) return;
        if (FindUp(source, d => ReferenceEquals(d, box) || d is ScrollBar) is null) Leave(box);
    }

    private static void OnRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var box = (TextBox)sender;
        if (!box.IsKeyboardFocused) box.Focus();
    }

    private static void OnGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box && ReferenceEquals(e.NewFocus, box) && box.ReadLocalValue(FocusTextProperty) == DependencyProperty.UnsetValue)
            box.SetValue(FocusTextProperty, box.Text);
    }

    private static void OnLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box && ReferenceEquals(e.OldFocus, box) && IsRealLeave(e.NewFocus)) box.ClearValue(FocusTextProperty);
    }

    // Bubble phase: a dialog has already taken Enter and Esc on its layer (PreviewKeyDown) when they are its own.
    private static void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key is not (Key.Enter or Key.Escape) || Keyboard.Modifiers != ModifierKeys.None) return;
        var box = (TextBox)sender;
        if (FindUp(box, GetIsFocusHolder) is not null) return;   // in a dialog nothing changes

        if (e.Key == Key.Enter)
        {
            if (box.AcceptsReturn) return;
        }
        else if (GetEscapeClears(box))
        {
            if (box.Text.Length > 0)
            {
                box.SetCurrentValue(TextBox.TextProperty, "");
                e.Handled = true;
                return;
            }
        }
        else if (box.GetValue(FocusTextProperty) is string before && box.Text != before && !box.IsReadOnly)
        {
            box.SetCurrentValue(TextBox.TextProperty, before);
        }
        Leave(box);
        e.Handled = true;
    }
}
