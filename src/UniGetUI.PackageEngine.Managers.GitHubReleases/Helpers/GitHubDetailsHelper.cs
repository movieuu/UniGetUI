using UniGetUI.Core.IconEngine;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager;

internal sealed class GitHubDetailsHelper : BasePkgDetailsHelper
{
    private readonly GitHubReleases _manager;

    public GitHubDetailsHelper(GitHubReleases manager)
        : base(manager)
    {
        _manager = manager;
    }

    protected override void GetDetails_UnSafe(IPackageDetails details)
    {
        GitHubBinding? binding = _manager.FindBinding(details.Package.Id);
        if (binding is null)
            return;
        GitHubFeedEntry entry = _manager.Resolve(binding);
        if (entry.Version.Length > 0)
            details.Version = entry.Version;
        details.Publisher = binding.Publisher;
        details.HomepageUrl = new Uri("https://github.com/" + binding.Repository);
        if (entry.Asset is { } asset)
        {
            details.InstallerUrl = asset.DownloadUrl;
            details.InstallerHash = asset.Sha256;
            details.InstallerType = "GitHub release asset";
            details.InstallerSize = asset.Size;
        }
        if (entry.Release is { } release)
        {
            details.ReleaseNotes = release.Body;
            details.ReleaseNotesUrl = Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out Uri? url) ? url : null;
            if (release.PublishedAt is { } published)
                details.UpdateDate = published.ToLocalTime().ToString("yyyy-MM-dd");
        }
        details.Description = entry.Problem
            ?? CoreTools.Translate("Updated from the GitHub releases of {0}.", binding.Repository);
    }

    protected override CacheableIcon? GetIcon_UnSafe(IPackage package)
    {
        GitHubBinding? binding = _manager.FindBinding(package.Id);
        return binding is not null && _manager.IconFor(binding) is { } icon
            ? new CacheableIcon(icon, package.VersionString)
            : null;
    }

    protected override IReadOnlyList<Uri> GetScreenshots_UnSafe(IPackage package) => [];

    protected override string? GetInstallLocation_UnSafe(IPackage package)
    {
        GitHubBinding? binding = _manager.FindBinding(package.Id);
        return binding is { IsLocalInstall: true } ? binding.InstallPath : null;
    }

    protected override IReadOnlyList<string> GetInstallableVersions_UnSafe(IPackage package)
    {
        GitHubBinding? binding = _manager.FindBinding(package.Id);
        if (binding is null)
            return [];
        try
        {
            bool allowPreReleases = string.Equals(binding.Channel, "pre-release", StringComparison.OrdinalIgnoreCase);
            return GitHubClient.GetReleases(binding.Repository)
                .Where(release => !release.Draft && (allowPreReleases || !release.Prerelease))
                .Select(GitHubFeed.VersionOf)
                .Where(version => version.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .OrderDescending(_manager.VersionOrder)
                .ToArray();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not list the versions of {binding.Repository}: {ex.Message}");
            return [];
        }
    }
}
