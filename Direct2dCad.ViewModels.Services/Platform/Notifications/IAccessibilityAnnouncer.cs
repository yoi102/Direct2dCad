namespace Direct2dCad.ViewModels.Services.Platform.Notifications;

/// <summary>How urgently a screen reader should speak an announcement.</summary>
public enum AccessibilityAnnouncementPriority
{
    /// <summary>Spoken after the current speech, for results and replies.</summary>
    Polite,

    /// <summary>Interrupts the current speech, for errors that block the user's input.</summary>
    Assertive
}

/// <summary>
/// Speaks a short message through the platform screen reader without moving focus, for
/// state changes that happen away from the focused control (step input errors, command
/// output, finished AI replies). Hosts implement it with UI Automation events.
/// </summary>
public interface IAccessibilityAnnouncer
{
    void Announce(string message, AccessibilityAnnouncementPriority priority = AccessibilityAnnouncementPriority.Polite);
}

/// <summary>Used where no screen reader channel exists, such as tests and headless runs.</summary>
public sealed class NullAccessibilityAnnouncer : IAccessibilityAnnouncer
{
    public static NullAccessibilityAnnouncer Instance { get; } = new();

    private NullAccessibilityAnnouncer()
    {
    }

    public void Announce(string message, AccessibilityAnnouncementPriority priority = AccessibilityAnnouncementPriority.Polite)
    {
    }
}
