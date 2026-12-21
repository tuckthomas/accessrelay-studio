using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AccessRelayStudio.Desktop;

internal static class DesktopAnnouncement
{
    // LiveSetting defines priority. Raise the change after focus has settled on the next
    // control, skipping messages superseded by a completion or a return to the editor.
    internal static void Update(TextBlock target, UIElement surface, string message, bool repeat = false)
    {
        if (!repeat && target.Text == message) return;
        target.Text = message;
        if (string.IsNullOrWhiteSpace(message) || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)) return;
        target.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!target.IsLoaded || surface.Visibility != Visibility.Visible || target.Text != message) return;
            var peer = FrameworkElementAutomationPeer.FromElement(target)
                ?? FrameworkElementAutomationPeer.CreatePeerForElement(target);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        });
    }
}
