using System.Windows;
using System.Windows.Controls;

namespace StreamRecorder.App.Controls;

/// <summary>Picks the container style of a list item by the type of the item, for lists that mix rows with headers and notes.</summary>
public sealed class ItemStyleSelector : StyleSelector
{
    public Style? Row { get; set; }
    public Style? Header { get; set; }
    public Style? Note { get; set; }

    public override Style? SelectStyle(object item, DependencyObject container) => item switch
    {
        ViewModels.SectionViewModel => Header,
        ViewModels.EmptySectionNote => Note,
        _ => Row,
    };
}
