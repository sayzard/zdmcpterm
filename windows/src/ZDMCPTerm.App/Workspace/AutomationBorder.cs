using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// A border that UI Automation sees, with its automation id and bounds; a plain <see cref="Border"/> has no peer and
/// is left out of the tree. The window check finds tabs and sidebar rows by these to right-click or drag them.
/// </summary>
internal class AutomationBorder : Border
{
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
