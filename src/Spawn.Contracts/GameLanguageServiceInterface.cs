namespace Spawn.Contracts;

/// <summary>
/// Inspects, switches, and restores per-game text language configurations across offline Steam emulators,
/// GOG offline packages, and read-only Steam official manifests, and provides engine-aware quick launch presets.
/// </summary>
public interface IGameLanguageService
{
    IReadOnlyList<GameLanguageOption> StandardLanguages { get; }

    Task<GameLanguageInspectionResult> InspectAsync(
        string gameId,
        CancellationToken cancellationToken = default);

    Task<GameLanguageSwitchResult> SwitchLanguageAsync(
        string gameId,
        string targetLanguageCode,
        bool includeCompanions = false,
        CancellationToken cancellationToken = default);

    Task<GameLanguageRestoreResult> RestoreOriginalAsync(
        string gameId,
        bool includeCompanions = true,
        CancellationToken cancellationToken = default);

    IReadOnlyList<QuickLaunchArgumentPreset> GetQuickLaunchPresets(GameEngineKind engineKind);

    Task<GameLanguageSwitchResult> LaunchGogLanguageSetupAsync(
        string gameId,
        CancellationToken cancellationToken = default);
}
