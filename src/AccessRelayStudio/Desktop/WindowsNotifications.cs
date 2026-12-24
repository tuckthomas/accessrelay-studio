using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using AccessRelayStudio.Core;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace AccessRelayStudio.Desktop;

/// <summary>Shows a message in Windows' own notifications. The Windows App SDK's manager needs a separately
/// installed runtime package, which a self-contained build does not have, so this uses the Windows API itself.</summary>
internal static class WindowsNotifications
{
    private const string AppId = "AccessRelay.Studio";
    private static ToastNotifier? _notifier;
    // Windows raises Activated on this object, so keep the recent ones alive.
    private static readonly Queue<ToastNotification> Recent = new();

    /// <summary>Call on the window thread. <paramref name="opened"/> runs on another thread when the user selects the message.</summary>
    internal static void Show(StudioNotification notification, Action opened)
    {
        try
        {
            var document = new XmlDocument();
            document.LoadXml(Content(notification));
            var toast = new ToastNotification(document)
            {
                // A new shot result replaces the last one instead of filling the notification center.
                Tag = Name(notification.Key ?? notification.Id), Group = Name(notification.Source),
                ExpiresOnReboot = true
            };
            toast.Activated += (_, _) => opened();
            (_notifier ??= Register()).Show(toast);
            Recent.Enqueue(toast);
            while (Recent.Count > 20) Recent.Dequeue();
        }
        // The message is still under the bell. Windows can refuse for reasons Studio cannot fix, such as a policy.
        catch (Exception error) { Trace.TraceWarning("Windows notification unavailable: {0}", error.Message); }
    }

    internal static string Content(StudioNotification notification)
    {
        string title = notification.Title ?? notification.SourceName;
        return new XElement("toast",
            new XElement("visual", new XElement("binding", new XAttribute("template", "ToastGeneric"),
                new XElement("text", title), new XElement("text", notification.Message),
                notification.Title is null ? null : new XElement("text", new XAttribute("placement", "attribution"), notification.SourceName))),
            // Game audio and narration matter more than a chime after every shot.
            new XElement("audio", new XAttribute("silent", "true"))).ToString(SaveOptions.DisableFormatting);
    }

    // Windows takes the name and icon of an unpackaged app from this per-user key.
    private static ToastNotifier Register()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId))
        {
            key.SetValue("DisplayName", "AccessRelay Studio");
            key.SetValue("IconUri", Path.Combine(AppContext.BaseDirectory, "Assets", "AccessRelayStudio.png"));
        }
        return ToastNotificationManager.CreateToastNotifier(AppId);
    }

    // Windows 10 limits both names to 64 characters.
    private static string Name(string value) => value.Length <= 64 ? value : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
}
