using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

/// <summary>
/// The outcome of following one binding: the chosen release, its version and its asset. A
/// problem describes a reachable repository that has nothing to install (channel, asset, archive);
/// an error records that the repository could not be read at all (network, 401, 404, rate limit).
/// <see cref="CachedFrom"/> is set when the answer comes from the last known release list because
/// GitHub could not be reached, and holds the moment that list was last fetched.
/// </summary>
public sealed record GitHubFeedEntry(
    GitHubBinding Binding,
    GitHubRelease? Release,
    string Version,
    ReleaseAsset? Asset,
    string? Problem,
    Exception? Error = null,
    DateTimeOffset? CachedFrom = null)
{
    public bool Installable => Release is not null && Asset is not null && Problem is null;
}

internal static class GitHubFeed
{
    /// <summary>
    /// Picks the release a binding follows: the highest version allowed by its channel (or the
    /// requested version / tag). The order GitHub returns releases in is ignored: it follows the
    /// creation date, so a hotfix on an older branch can appear before a newer major release.
    /// </summary>
    public static GitHubRelease? PickRelease(GitHubBinding binding, IReadOnlyList<GitHubRelease> releases, string? requestedVersion = null)
    {
        bool allowPreReleases = string.Equals(binding.Channel, "pre-release", StringComparison.OrdinalIgnoreCase);
        GitHubRelease[] candidates = releases
            .Where(release => !release.Draft && (allowPreReleases || !release.Prerelease))
            .ToArray();
        if (candidates.Length == 0)
            return null;

        if (requestedVersion is not null)
        {
            string requested = requestedVersion.Trim();
            GitHubRelease? byTag = candidates.FirstOrDefault(release =>
                string.Equals(release.TagName, requested, StringComparison.OrdinalIgnoreCase));
            if (byTag is not null)
                return byTag;
            return candidates.FirstOrDefault(release =>
                string.Equals(VersionOf(release), requested, StringComparison.OrdinalIgnoreCase)
                || GitHubVersion.Compare(VersionOf(release), requested) == 0);
        }

        GitHubRelease? best = null;
        foreach (GitHubRelease release in candidates)
        {
            if (best is null)
            {
                best = release;
                continue;
            }
            int? order = GitHubVersion.Compare(VersionOf(release), VersionOf(best));
            if (order is > 0)
                best = release;
            else if (order == 0)
            {
                // Same version: prefer the stable release, then the most recently published one.
                if (best.Prerelease && !release.Prerelease)
                    best = release;
                else if (release.Prerelease == best.Prerelease
                    && (release.PublishedAt ?? DateTimeOffset.MinValue) > (best.PublishedAt ?? DateTimeOffset.MinValue))
                    best = release;
            }
        }
        return best;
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
                ? CoreTools.Translate("No release matches the selected channel.")
                : CoreTools.Translate("Release {0} was not found on GitHub.", requestedVersion);
            return new GitHubFeedEntry(binding, null, "", null, problem);
        }

        string version = VersionOf(release);
        ReleaseAsset[] assets = AssetsOf(release);
        if (assets.Length == 0)
            return new GitHubFeedEntry(binding, release, version, null,
                CoreTools.Translate("The release has no downloadable assets."));

        ReleaseAsset? asset = AssetMatcher.Select(assets, binding);
        string mode = GitHubInstallModes.Normalize(binding.InstallKind);
        if (asset is null)
        {
            string architecture = AssetMatcher.ResolveArchitecture(binding.Architecture);
            string problem;
            if (!string.IsNullOrWhiteSpace(binding.AssetPattern))
                problem = CoreTools.Translate("No asset matches the pattern \"{0}\". Pick another one in the binding.", binding.AssetPattern);
            else if (mode == GitHubInstallModes.Portable)
                problem = CoreTools.Translate("This release has no portable Windows .zip archive for this computer. Pick another asset in the binding.");
            else if (mode == GitHubInstallModes.SingleFile)
                problem = CoreTools.Translate("This release has no standalone Windows .exe for this computer. Pick another asset in the binding.");
            else if (AssetMatcher.WindowsInstallers(assets, architecture).Count == 0
                && AssetMatcher.LegacyWindowsInstallers(assets, architecture).Count > 0)
                problem = CoreTools.Translate(
                    "This release only offers builds for older Windows versions (such as Windows 7 or 8), which UniGetUI does not support.");
            else if (!string.IsNullOrWhiteSpace(binding.AssetExtension))
                problem = CoreTools.Translate("No asset with the extension {0} matches this computer. Pick another one in the binding.", binding.AssetExtension);
            else if (assets.Any(candidate => candidate.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                problem = CoreTools.Translate("This release only publishes portable .zip archives; switch the binding to \"Portable folder\" to update it.");
            else
                problem = CoreTools.Translate("No asset matches this computer. Pick one in the binding.");
            return new GitHubFeedEntry(binding, release, version, null, problem);
        }
        if (!AssetMatcher.IsAssetForMode(asset.Name, binding.InstallKind))
        {
            return new GitHubFeedEntry(binding, release, version, asset,
                CoreTools.Translate("{0} does not fit how this binding installs the app. Pick another asset in the binding.", asset.Name));
        }
        return new GitHubFeedEntry(binding, release, version, asset, null);
    }
}
