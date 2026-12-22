namespace Ipam.Services;

/// <summary>
/// Server-side push notification, raised whenever device/subnet/site/settings data changes
/// (local UI edits, background scans, incoming peer sync). Blazor Server pages subscribe and
/// re-render immediately instead of polling; each page keeps a slow fallback timer in case an
/// event is ever missed.
/// </summary>
public sealed class ChangeNotifier
{
    public event Action? Changed;

    public void Notify() => Changed?.Invoke();
}
