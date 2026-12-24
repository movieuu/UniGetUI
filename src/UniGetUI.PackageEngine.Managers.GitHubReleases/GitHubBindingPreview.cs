using UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager;

/// <summary>
/// What a binding resolves to right now: the repository, its newest matching release and the
/// asset that would be installed, or the reason none can be. Shown by the binding dialog.
/// </summary>
public sealed record GitHubBindingPreview(
    bool Ok,
    string Repository,
    GitHubRepoInfo? Info,
    string? Version,
    string? TagName,
    string? ReleaseName,
    string? ReleaseNotes,
    string? ReleaseUrl,
    DateTimeOffset? PublishedAt,
    bool Prerelease,
    ReleaseAsset? SelectedAsset,
    string? Problem,
    IReadOnlyList<ReleaseAsset> WindowsAssets,
    IReadOnlyList<ReleaseAsset> AllAssets,
    string? Error,
    DateTimeOffset? CachedFrom = null);

/// <summary>
/// How a tracked repository stands right now: what is installed, what is published, and any
/// problem. <see cref="CachedFrom"/> is set when GitHub could not be reached and the answer comes
/// from the last known release list, fetched at that moment.
/// </summary>
public sealed record GitHubBindingStatus(
    string? InstalledVersion,
    string? LatestVersion,
    bool HasUpdate,
    string? Problem,
    string? AssetName,
    DateTimeOffset? CachedFrom = null);
