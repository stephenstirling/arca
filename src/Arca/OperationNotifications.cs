using System.Security;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Arca;

/// <summary>Best-effort Windows toast notifications. Sparse package identity supplies Arca's notification identity.</summary>
internal static class OperationNotifications
{
    public static void Show(string title, string message)
    {
        try
        {
            var xml = new XmlDocument();
            xml.LoadXml(
                "<toast><visual><binding template=\"ToastGeneric\">" +
                "<text>" + SecurityElement.Escape(title) + "</text>" +
                "<text>" + SecurityElement.Escape(message) + "</text>" +
                "</binding></visual></toast>");
            ToastNotificationManager.CreateToastNotifier().Show(new ToastNotification(xml));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Notifications are optional; an unavailable notification platform must not affect archive work.
        }
    }
}
