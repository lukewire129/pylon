namespace Pylon.Core.Plugins.SafetyScan;

/// <summary>
/// The card window calls this when the safety-scan card opens, so the core refreshes the summary.
/// The page does not send an id. This card does not change files: a fix would need a separate
/// confirmation in the core, and leaving that out keeps the scan report-only.
/// </summary>
public static class SafetyScanNavigation
{
    public static Action? Refresh { get; set; }

    public static void RequestRefresh() => Refresh?.Invoke();
}
