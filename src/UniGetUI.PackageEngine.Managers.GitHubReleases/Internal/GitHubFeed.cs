using UniGetUI.PackageEngine.Managers.GitHubReleasesManager;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

/// <summary>The outcome of following one binding: the chosen release, its version and its asset.</summary>
public sealed record GitHubFeedEntry(GitHubBinding Binding, GitHubRelease? Release, string Version, ReleaseAsset? Asset, string? Problem)
{
    public bool Installable => Release is not null && Asset is not null && Problem is null;
}

internal static class GitHubFeed
{
    /// <summary>Picks the release a binding follows: the newest one allowed by its channel, or a specific version.</summary>
    public static GitHubRelease? PickRelease(GitHubBinding binding, IReadOnlyList<GitHubRelease> releases, string? requestedVersion = null)
    {
        bool allowPreReleases = string.Equals(binding.Channel, "pre-release", StringComparison.OrdinalIgnoreCase);
        foreach (GitHubRelease release in releases)
        {
            if (release.Draft)
                continue;
            if (requestedVersion is not null)
            {
                if (GitHubVersion.Compare(GitHubVersion.FromTag(release.TagName), requestedVersion) == 0)
                    return release;
                continue;
            }
            if (!allowPreReleases && release.Prerelease)
                continue;
            return release;
        }
        return null;
    }

    public static string VersionOf(GitHubRelease release)
    {
        string version = GitHubVersion.FromTag(release.TagName);
        if (version.Length > 0)
            return version;
        return GitHubVersion.FromTag(release.Name) is { Length: > 0 } named ? named : release.TagName.Trim();
    }

    public static ReleaseAsset[] AssetsOf(GitHubRelease release) =>
        release.Assets
            .Where(asset => asset.Name.Length > 0 && Uri.TryCreate(asset.BrowserDownloadUrl, UriKind.Absolute, out _))
            .Select(asset => new ReleaseAsset(asset.Name, new Uri(asset.BrowserDownloadUrl), asset.Sha256, asset.Size))
            .ToArray();

    public static GitHubFeedEntry Resolve(GitHubBinding binding, IReadOnlyList<GitHubRelease> releases, string? requestedVersion = null)
    {
        GitHubRelease? release = PickRelease(binding, releases, requestedVersion);
        if (release is null)
        {
            string problem = requestedVersion is null
                ? "No release matches the selected channel."
                : $"Release {requestedVersion} was not found on GitHub.";
            return new GitHubFeedEntry(binding, null, "", null, problem);
        }

        string version = VersionOf(release);
        ReleaseAsset[] assets = AssetsOf(release);
        if (assets.Length == 0)
            return new GitHubFeedEntry(binding, release, version, null, "The release has no downloadable assets.");

        ReleaseAsset? asset = AssetMatcher.Select(assets, binding);
        if (asset is null)
        {
            string problem = string.IsNullOrWhiteSpace(binding.AssetPattern)
                ? "No asset matches this computer. Pick one in the binding."
                : $"No asset matches the pattern \"{binding.AssetPattern}\". Pick another one in the binding.";
            return new GitHubFeedEntry(binding, release, version, null, problem);
        }
        if (!AssetMatcher.IsSupportedInstaller(asset.Name))
        {
            return new GitHubFeedEntry(binding, release, version, asset,
                $"{asset.Name} is not an .exe or .msi installer. Portable archives are not supported.");
        }
        return new GitHubFeedEntry(binding, release, version, asset, null);
    }
}
