using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Threading;
using Direct2dCad.ViewModels.Services.Platform.Notifications;

namespace Direct2dCad.wpf.Services.Notifications;

/// <summary>
/// Speaks announcements through a UI Automation notification event raised on the active window,
/// which Narrator, NVDA and JAWS read without the focus moving. View models may announce from
/// any thread; the event is raised on the UI thread.
/// </summary>
internal sealed class WpfAccessibilityAnnouncer : IAccessibilityAnnouncer
{
    internal const string PoliteActivityId = "Direct2dCad.Announcement";
    internal const string AssertiveActivityId = "Direct2dCad.Announcement.Important";
    private readonly Dispatcher _dispatcher;
    private readonly Func<UIElement?> _source;
    private readonly Action<AutomationPeer, string, AccessibilityAnnouncementPriority> _raise;

    public WpfAccessibilityAnnouncer(Dispatcher dispatcher)
        : this(dispatcher, ActiveWindow, RaiseNotification)
    {
    }

    internal WpfAccessibilityAnnouncer(
        Dispatcher dispatcher,
        Func<UIElement?> source,
        Action<AutomationPeer, string, AccessibilityAnnouncementPriority> raise)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _raise = raise ?? throw new ArgumentNullException(nameof(raise));
    }

    public void Announce(string message, AccessibilityAnnouncementPriority priority = AccessibilityAnnouncementPriority.Polite)
    {
        if (string.IsNullOrWhiteSpace(message) || _dispatcher.HasShutdownStarted) return;
        if (_dispatcher.CheckAccess()) Raise(message, priority);
        else _dispatcher.BeginInvoke(DispatcherPriority.Background, () => Raise(message, priority));
    }

    private void Raise(string message, AccessibilityAnnouncementPriority priority)
    {
        if (_source() is not { } source) return;
        var peer = UIElementAutomationPeer.FromElement(source) ?? UIElementAutomationPeer.CreatePeerForElement(source);
        if (peer is not null) _raise(peer, message.Trim(), priority);
    }

    private static UIElement? ActiveWindow()
    {
        var application = System.Windows.Application.Current;
        if (application is null) return null;
        foreach (Window window in application.Windows)
            if (window.IsActive) return window;
        return application.MainWindow;
    }

    private static void RaiseNotification(AutomationPeer peer, string message, AccessibilityAnnouncementPriority priority)
    {
        // Notification events need Windows 10 1709 or later and are ignored without a listener.
        var assertive = priority == AccessibilityAnnouncementPriority.Assertive;
        peer.RaiseNotificationEvent(
            AutomationNotificationKind.Other,
            assertive ? AutomationNotificationProcessing.ImportantMostRecent : AutomationNotificationProcessing.MostRecent,
            message,
            assertive ? AssertiveActivityId : PoliteActivityId);
    }
}
