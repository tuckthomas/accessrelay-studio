namespace AccessRelayStudio.Core;

public enum NotificationTone { Info, Success, Warning, Danger }

/// <summary>Lets an add-on tell the user something. Requires runtime contract 22. Studio names the add-on,
/// keeps the message under the bell and lets the user turn that add-on's pop-ups off.
/// Every member can be called from any thread and never throws.</summary>
public interface IPluginNotifications
{
    void Post(PluginNotification notification);
    /// <summary>Removes the message posted with this key, for example once a problem is solved.</summary>
    void Withdraw(string key);
}

public sealed record PluginNotification(string Message)
{
    public string? Title { get; init; }
    public NotificationTone Tone { get; init; }
    /// <summary>A later message with the same key replaces this one.</summary>
    public string? Key { get; init; }
    /// <summary>Keep the message under the bell without a pop-up or an unread mark.</summary>
    public bool Quiet { get; init; }
    /// <summary>For results that matter only while playing. Shown over the game or as a Windows notification,
    /// whichever the user chose, without a pop-up or an unread mark in Studio.</summary>
    public bool LiveOnly { get; init; }
    /// <summary>Add a button that opens the add-on's page. Ignored for an add-on without one.</summary>
    public bool OffersPage { get; init; }
}

internal sealed class NoPluginNotifications : IPluginNotifications
{
    internal static readonly NoPluginNotifications Instance = new();
    public void Post(PluginNotification notification) { }
    public void Withdraw(string key) { }
}
