using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.Providers;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager;

/// <summary>
/// Follows GitHub releases of the repositories the user tracks and updates the installed apps
/// they are bound to. The download, signature check, silent install and uninstall are the ones
/// UniGetUI's installer packages already use (WinInstaller); this manager only decides which
/// release asset to fetch and which installed app it belongs to.
/// </summary>
public sealed class GitHubReleases : PackageManager
{
    public const string ManagerId = "github";

    private static readonly TimeSpan EntryLifetime = TimeSpan.FromSeconds(30);

    private readonly Lock _entryLock = new();
    private IReadOnlyList<GitHubFeedEntry>? _entries;
    private DateTimeOffset _entriesAt;

    public GitHubReleases()
    {
        Dependencies = [];

        Capabilities = new ManagerCapabilities
        {
            CanReinstallOnUpdate = true,
            CanRunAsAdmin = false,
            CanUninstall = true,
            InstalledPackagesKeepTheirSource = true,
            CanDownloadInstaller = true,
            SupportsCustomSources = true,
            SupportsEmptySearchQuery = true,
            SupportsCustomPackageIcons = true,
            SupportsCustomVersions = true,
            SupportsCustomVersionsOnUpdate = false,
            SerializesOperations = true,
            Sources = new SourceCapabilities
            {
                KnowsPackageCount = false,
                KnowsUpdateDate = false,
                CanBeEdited = false,
            },
            SupportsProxy = ProxySupport.Partially,
            SupportsProxyAuth = true,
            KnowsPackageReleaseDate = PackageReleaseDateSupport.No,
        };

        Properties = new ManagerProperties
        {
            Id = ManagerId,
            Name = "GitHub Releases",
            SetupGuide = "PACKAGE_MANAGERS.md#github-releases",
            DisplayName = "GitHub Releases",
            Description = CoreTools.Translate(
                "Apps updated straight from the GitHub releases of the repositories you track."
            ),
            IconId = IconType.Package,
            ColorIconId = "pkg_color",
            ExecutableFriendlyName = "github.com",
            InstallVerb = "install",
            UpdateVerb = "update",
            UninstallVerb = "uninstall",
            KnownSources = [],
            DefaultSource = new ManagerSource(this, "GitHub", new Uri("https://github.com/")),
        };

        SourcesHelper = new GitHubSourceHelper(this);
        DetailsHelper = new GitHubDetailsHelper(this);
        OperationHelper = new GitHubOperationHelper(this);
    }

    public override IReadOnlyList<string> FindCandidateExecutableFiles() => [];

    protected override void _loadManagerExecutableFile(out bool found, out string path, out string callArguments)
    {
        // GitHub is reached over HTTPS, so there is no executable to look for: the manager is
        // always available, and only does work for the repositories the user has bound.
        found = true;
        path = "";
        callArguments = "";
    }

    protected override void _loadManagerVersion(out string version) => version = "GitHub API";

    protected override bool IndexRefreshUpdatesOnlyCatalogues => true;

    public override void RefreshPackageIndexes()
    {
        GitHubClient.ForgetCached();
        lock (_entryLock)
            _entries = null;
        ((BaseSourceHelper)SourcesHelper).RefreshSources();
    }

    /// <summary>Drops cached releases and sources after a binding was added, changed or removed.</summary>
    public void NotifyBindingsChanged()
    {
        lock (_entryLock)
            _entries = null;
        ((BaseSourceHelper)SourcesHelper).RefreshSources();
        InvalidateInstalledPackages();
    }

    internal IComparer<string> VersionOrder =>
        Comparer<string>.Create((left, right) => CompareVersions(left, right) ?? string.CompareOrdinal(left, right));

    /// <summary>
    /// Checks what a binding resolves to right now, for the binding dialog: the repository, its
    /// newest matching release, the asset that would be installed and the Windows assets to pick from.
    /// </summary>
    public GitHubBindingPreview Preview(GitHubBinding binding, bool forceRefresh = false)
    {
        if (!GitHubBinding.TryParseRepository(binding.Repository, out string repository))
        {
            return new GitHubBindingPreview(false, binding.Repository, null, null, null, null, null, null, null, false,
                null, "Enter a GitHub repository address, such as https://github.com/owner/repo.",
                [], [], "Not a GitHub repository address.");
        }

        GitHubRepoInfo? info = null;
        try
        {
            info = GitHubClient.GetRepo(repository, forceRefresh);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warn($"Could not read the GitHub repository {repository}: {ex.Message}");
        }

        try
        {
            IReadOnlyList<GitHubRelease> releases = GitHubClient.GetReleases(repository, forceRefresh);
            GitHubFeedEntry entry = GitHubFeed.Resolve(binding, releases);
            ReleaseAsset[] assets = entry.Release is null ? [] : GitHubFeed.AssetsOf(entry.Release);
            return new GitHubBindingPreview(true, repository, info, entry.Version, entry.Release?.TagName,
                entry.Release?.Name, entry.Release?.Body, entry.Release?.HtmlUrl, entry.Release?.PublishedAt,
                entry.Release?.Prerelease is true, entry.Asset, entry.Problem,
                AssetMatcher.WindowsInstallers(assets), assets, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new GitHubBindingPreview(false, repository, info, null, null, null, null, null, null, false,
                null, null, [], [], ex.Message);
        }
    }

    /// <summary>How a tracked repository stands right now, for the binding dialog's list.</summary>
    public GitHubBindingStatus GetBindingStatus(GitHubBinding binding)
    {
        GitHubFeedEntry entry = Resolve(binding);
        (ArpEntry Entry, string InstalledVersion)? installed = FindInstalled(binding);
        bool hasUpdate = installed is not null && entry.Installable
            && CompareVersions(entry.Version, installed.Value.InstalledVersion) is > 0;
        return new GitHubBindingStatus(
            installed?.InstalledVersion,
            entry.Installable ? entry.Version : null,
            hasUpdate,
            entry.Problem,
            entry.Asset?.Name);
    }

    internal GitHubBinding? FindBinding(string packageId) => GitHubBindingStore.FindByPackageId(packageId);

    /// <summary>Resolves every binding to its release and asset, fetching in parallel.</summary>
    internal IReadOnlyList<GitHubFeedEntry> ListEntries(bool currentOnly = false)
    {
        lock (_entryLock)
        {
            if (!currentOnly && _entries is not null && DateTimeOffset.UtcNow - _entriesAt < EntryLifetime)
                return _entries;
        }

        IReadOnlyList<GitHubBinding> bindings = GitHubBindingStore.Load();
        GitHubFeedEntry[] entries = new GitHubFeedEntry[bindings.Count];
        Parallel.For(0, bindings.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 },
            index => entries[index] = Resolve(bindings[index]));
        lock (_entryLock)
        {
            _entries = entries;
            _entriesAt = DateTimeOffset.UtcNow;
        }
        return entries;
    }

    internal GitHubFeedEntry Resolve(GitHubBinding binding)
    {
        try
        {
            return GitHubFeed.Resolve(binding, GitHubClient.GetReleases(binding.Repository));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warn($"Could not read the GitHub releases of {binding.Repository}: {ex.Message}");
            return new GitHubFeedEntry(binding, null, "", null, ex.Message);
        }
    }

    /// <summary>
    /// Resolves a binding to one specific version (or its newest), fetching the release list again
    /// so an install never runs from a stale cache.
    /// </summary>
    internal GitHubFeedEntry? ResolveForInstall(GitHubBinding binding, string? version)
    {
        try
        {
            IReadOnlyList<GitHubRelease> releases = GitHubClient.GetReleases(binding.Repository, forceRefresh: true);
            return GitHubFeed.Resolve(binding, releases, version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warn($"Could not read the GitHub releases of {binding.Repository}: {ex.Message}");
            return null;
        }
    }

    /// <summary>The installed app a binding belongs to, and the version to show for it.</summary>
    internal (ArpEntry Entry, string InstalledVersion)? FindInstalled(GitHubBinding binding, IReadOnlyList<ArpEntry>? entries = null)
    {
        entries ??= ArpEntries.Read();
        ArpEntry? entry = null;
        if (!string.IsNullOrWhiteSpace(binding.UninstallKey))
        {
            entry = entries
                .Where(candidate => string.Equals(candidate.Key, binding.UninstallKey, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(candidate => binding.UninstallPerMachine is null || candidate.PerMachine == binding.UninstallPerMachine)
                .FirstOrDefault();
        }
        if (entry is null)
            entry = InstalledMatcher.Find(ProbeItem(binding), entries);
        return entry is null ? null : (entry, InstallReceipts.InstalledVersion(binding.PackageId, entry));
    }

    // A feed item that carries only what the installed-app matcher reads (name, publisher).
    private static WinFeedItem ProbeItem(GitHubBinding binding) => new(
        binding.PackageId,
        binding.Name,
        "0",
        new Uri("https://github.com/" + binding.Repository),
        null,
        0,
        [],
        null,
        new InstallerDetails(InstallerKind.Exe, Publisher: binding.Publisher, DisplayName: binding.Name));

    internal WinFeedItem BuildFeedItem(GitHubFeedEntry entry)
    {
        GitHubBinding binding = entry.Binding;
        ReleaseAsset asset = entry.Asset ?? throw new InvalidOperationException(entry.Problem ?? $"No installer asset is available for {binding.Repository}.");
        if (!entry.Installable)
            throw new InvalidOperationException(entry.Problem ?? $"No installer asset is available for {binding.Repository}.");

        bool isMsi = Path.GetExtension(asset.Name).Equals(".msi", StringComparison.OrdinalIgnoreCase);
        InstallerDetails details = new(
            isMsi ? InstallerKind.Msi : InstallerKind.Exe,
            Publisher: binding.Publisher,
            UninstallKey: binding.UninstallKey,
            DisplayName: binding.Name,
            InstallArguments: binding.InstallArguments,
            UninstallArguments: binding.UninstallArguments,
            Scope: binding.Scope);
        return new WinFeedItem(
            binding.PackageId,
            binding.Name,
            entry.Version,
            asset.DownloadUrl,
            asset.Sha256,
            asset.Size,
            [],
            IconFor(binding),
            details);
    }

    internal Uri? IconFor(GitHubBinding binding) =>
        binding.Owner.Length > 0 ? new Uri($"https://github.com/{binding.Owner}.png?size=128") : null;

    internal GitHubSource SourceFor(GitHubBinding binding) =>
        SourcesHelper.GetSources().OfType<GitHubSource>().FirstOrDefault(source => source.Binding.PackageId == binding.PackageId)
        ?? new GitHubSource(this, binding);

    protected override IReadOnlyList<Package> FindPackages_UnSafe(string query)
    {
        query = query.Trim();
        List<Package> packages = [];
        foreach (GitHubFeedEntry entry in ListEntries())
        {
            if (!entry.Installable)
                continue;
            if (query.Length > 0
                && !entry.Binding.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !entry.Binding.Repository.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            packages.Add(new Package(entry.Binding.Name, entry.Binding.PackageId, entry.Version, SourceFor(entry.Binding), this));
        }
        return packages;
    }

    protected override IReadOnlyList<Package> GetInstalledPackages_UnSafe()
    {
        IReadOnlyList<ArpEntry> arpEntries = ArpEntries.Read();
        List<Package> packages = [];
        foreach (GitHubFeedEntry entry in ListEntries())
        {
            if (FindInstalled(entry.Binding, arpEntries) is not { } installed)
                continue;
            packages.Add(new Package(entry.Binding.Name, entry.Binding.PackageId, installed.InstalledVersion, SourceFor(entry.Binding), this)
            {
                InstalledEntry = installed.Entry.Location,
                InstallLocation = installed.Entry.InstallLocation,
            });
        }
        return packages;
    }

    protected override IReadOnlyList<Package> GetAvailableUpdates_UnSafe()
    {
        IReadOnlyList<ArpEntry> arpEntries = ArpEntries.Read();
        List<Package> updates = [];
        foreach (GitHubFeedEntry entry in ListEntries())
        {
            if (!entry.Installable)
                continue;
            if (FindInstalled(entry.Binding, arpEntries) is not { } installed)
                continue;
            if (CompareVersions(entry.Version, installed.InstalledVersion) is > 0)
            {
                updates.Add(new Package(entry.Binding.Name, entry.Binding.PackageId, installed.InstalledVersion,
                    entry.Version, SourceFor(entry.Binding), this));
            }
        }
        return updates;
    }
}
