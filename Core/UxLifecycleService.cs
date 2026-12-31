namespace KoraKagaz;

/// <summary>
/// What is shown once and then not again, and the greeting on the home screen:
/// - First-Run Setup (shown once; skipped when launched directly with a PDF)
/// - What's New Spotlight (shown once per version; skipped on direct PDF open)
/// </summary>
public static class UxLifecycleService
{
    /// <summary>"Good morning", with the name if one was entered.</summary>
    public static string HomeGreeting(string? name, int? hourOverride = null)
    {
        string greeting = (hourOverride ?? DateTime.Now.Hour) switch
        {
            >= 5 and < 12 => "Good morning",
            >= 12 and < 17 => "Good afternoon",
            _ => "Good evening"
        };
        return string.IsNullOrWhiteSpace(name) ? greeting : $"{greeting}, {name.Trim()}";
    }

    public static bool IsPowerStudioMode(PersistedWindowState state)
        => string.Equals(state.WorkspaceMode, "power", StringComparison.OrdinalIgnoreCase);

    public static bool ShouldShowFirstRunSetup(PersistedWindowState state, bool launchedWithFile)
        => !launchedWithFile && !state.OnboardingCompleted;

    public static bool ShouldShowWhatsNew(PersistedWindowState state, string currentVersion, bool launchedWithFile)
        => !launchedWithFile
           && state.OnboardingCompleted
           && !string.Equals(state.LastSeenWhatsNewVersion, currentVersion, StringComparison.OrdinalIgnoreCase);

}
