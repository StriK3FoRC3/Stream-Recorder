using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace StreamRecorder.App.Controls;

/// <summary>
/// The right-click menu of every text box (set by the TextBox style). One instance serves many boxes: the items are
/// switched on or off each time it opens, and act on the box it opened on.
/// </summary>
public sealed class TextMenu : ContextMenu
{
    private readonly MenuItem _undo, _cut, _copy, _paste, _delete, _selectAll;
    private TextBox? _box;

    public TextMenu()
    {
        SetResourceReference(StyleProperty, typeof(ContextMenu));   // the app's menu look; implicit styles skip subclasses
        _undo = Add("Undo", "IconUndo", box => box.Undo());
        Items.Add(new Separator());
        _cut = Add("Cut", "IconScissors", box => box.Cut());
        _copy = Add("Copy", "IconCopy", box => box.Copy());
        _paste = Add("Paste", "IconPaste", box => box.Paste());
        _delete = Add("Delete", "IconTrash", box => box.SelectedText = "");
        Items.Add(new Separator());
        _selectAll = Add("Select all", "IconSelectAll", box => box.SelectAll());
    }

    protected override void OnOpened(RoutedEventArgs e)
    {
        _box = PlacementTarget as TextBox;
        var editable = _box is { IsReadOnly: false };
        var selected = _box is { SelectionLength: > 0 };
        _undo.IsEnabled = editable && _box!.CanUndo;
        _cut.IsEnabled = editable && selected;
        _copy.IsEnabled = selected;
        _paste.IsEnabled = editable && ClipboardHasText();
        _delete.IsEnabled = editable && selected;
        _selectAll.IsEnabled = _box is { Text.Length: > 0 };
        base.OnOpened(e);
    }

    private MenuItem Add(string header, string icon, Action<TextBox> action)
    {
        var item = new MenuItem { Header = header };
        item.SetResourceReference(Ui.IconProperty, icon);
        item.Click += (_, _) =>
        {
            if (_box is not { } box) return;
            box.Focus();
            action(box);
        };
        Items.Add(item);
        return item;
    }

    private static bool ClipboardHasText()
    {
        try { return Clipboard.ContainsText(); }
        catch (ExternalException) { return false; }   // another program holds the clipboard
    }
}
