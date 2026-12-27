using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace StreamRecorder.App.Controls;

/// <summary>A Border that shows up as an element in UI Automation (a plain Border has no peer), so its AutomationId can be found.</summary>
public sealed class PeerBorder : Border
{
    protected override AutomationPeer OnCreateAutomationPeer() => new PeerBorderAutomationPeer(this);

    private sealed class PeerBorderAutomationPeer(PeerBorder owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(PeerBorder);
    }
}
