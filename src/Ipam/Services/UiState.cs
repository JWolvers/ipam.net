using Microsoft.AspNetCore.Components;

namespace Ipam.Services;

/// <summary>
/// Per-circuit UI chrome state shared between MainLayout (toolbar + status bar) and the
/// current page. Pages set the toolbar title/actions and an optional page-specific status
/// bar fragment; MainLayout re-renders when <see cref="Changed"/> fires.
/// </summary>
public class UiState
{
    public string Title { get; private set; } = "";
    public RenderFragment? Actions { get; private set; }
    public RenderFragment? StatusExtra { get; private set; }
    public event Action? Changed;

    public void SetToolbar(string title, RenderFragment? actions = null, RenderFragment? statusExtra = null)
    {
        Title = title;
        Actions = actions;
        StatusExtra = statusExtra;
        Changed?.Invoke();
    }

    public void Refresh() => Changed?.Invoke();
}
