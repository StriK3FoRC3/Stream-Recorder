using CommunityToolkit.Mvvm.ComponentModel;

namespace StreamRecorder.App.ViewModels;

/// <summary>
/// An item of the streams list that is one piece of a group card. The list is flat (so it stays virtualized), and each group
/// is drawn as one card: the header is the top piece, the others are middle pieces, and the last piece closes the card.
/// </summary>
public interface ICardPiece
{
    /// <summary>True for the last item of its group: the card ends here (bottom corners and edge).</summary>
    bool IsLast { get; set; }
}

/// <summary>Header of one section of the streams list. Its open state is not saved: Active starts open, Offline closed.</summary>
public sealed partial class SectionViewModel(StreamSection section, bool isOpen, Action changed) : ObservableObject, ICardPiece
{
    /// <summary>True for a header with another card above it: 12 px of page background are kept between the two cards.</summary>
    [ObservableProperty]
    private bool _gapAbove;

    [ObservableProperty]
    private bool _isLast;

    public StreamSection Section { get; } = section;
    public string Title => StreamRules.SectionName(Section);
    public string AutomationId => Title + "Section";
    public string AutomationName => StreamRules.HeaderName(Section, Count);

    [ObservableProperty, NotifyPropertyChangedFor(nameof(AutomationName))]
    private int _count;

    [ObservableProperty]
    private bool _isOpen = isOpen;

    partial void OnIsOpenChanged(bool value) => changed();

    /// <summary>The list item takes its name for assistive tools from this.</summary>
    public override string ToString() => AutomationName;
}

/// <summary>The line under an open Active header while nobody is live.</summary>
public sealed partial class EmptySectionNote : ObservableObject, ICardPiece
{
    [ObservableProperty]
    private bool _isLast;

    public string Text => "No one is live right now.";

    public override string ToString() => Text;
}
