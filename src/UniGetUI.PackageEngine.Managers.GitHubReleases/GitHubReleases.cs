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
public sealed class GitHubReleases : PackageManager, ICrossManagerPackageAliases
{
    public const string ManagerId = "github";

    /// <summary>The id WinGet gives its manager, used to name the WinGet packages a binding aliases.</summary>
    private const string WinGetManagerId = "winget";

    private static readonly TimeSpan EntryLifetime = TimeSpan.FromSeconds(30);

    private readonly Lock _entryLock = new();
    private IReadOnlyList<GitHubFeedEntry>? _entries;
    private DateTimeOffset _entriesAt;
    private bool _forceRefresh;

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
        // Only the parsed results are dropped. The HTTP response cache (and its ETags) stays:
        // the next scan revalidates with If-None-Match, reuses a 304 answer, and can fall back to
        // the last known release list when GitHub is unreachable.
        lock (_entryLock)
        {
            _entries = null;
            _forceRefresh = true;
        }
        ((BaseSourceHelper)SourcesHelper).RefreshSources();
    }

    /// <summary>
    /// A bound repository is the same app as every WinGet package whose manifest installs from
    /// that repository (the cache the suggestion scan fills). The updates list uses this to show
    /// the app once instead of once per manager.
    /// </summary>
    public IReadOnlyList<(string ManagerId, string PackageId)> GetAliases(IPackage package)
    {
        GitHubBinding? binding = GitHubBindingStore.FindByPackageId(package.Id);
        if (binding is null)
            return [];
        string repository = binding.Repository.Trim();
        List<(string, string)> aliases = [];
        foreach (GitHubWinGetEntry entry in GitHubWinGetCache.Load())
        {
            if (string.IsNullOrWhiteSpace(entry.Id)
                || !string.Equals(entry.Repository?.Trim(), repository, StringComparison.OrdinalIgnoreCase))
                continue;
            (string, string) alias = (WinGetManagerId, entry.Id.Trim());
            if (!aliases.Contains(alias))
                aliases.Add(alias);
        }
        return aliases;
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
        Comparer<string>.Create((left, right) => GitHubVersion.Compare(left, right) ?? string.CompareOrdinal(left, right));

    /// <summary>
    /// Checks what a binding resolves to right now, for the binding dialog: the repository, its
    /// newest matching release, the asset that would be installed and the Windows assets to pick from.
    /// </summary>
    public GitHubBindingPreview Preview(GitHubBinding binding, bool forceRefresh = false)
    {
        if (!GitHubBinding.TryParseRepository(binding.Repository, out string repository))
        {
            return new GitHubBindingPreview(false, binding.Repository, null, null, null, null, null, null, null, false,
                null,
                CoreTools.Translate("Enter a GitHub repository address, such as https://github.com/owner/repo."),
                [], [],
                CoreTools.Translate("Not a GitHub repository address."));
        }

        GitHubRepoInfo? info = null;
        try
        {
            info = GitHubClient.GetRepo(repository, forceRefresh);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ex is TaskCanceledException)
        {
            Logger.Warn($"Could not read the GitHub repository {repository}: {ex.Message}");
        }

        try
        {
            GitHubReleasesSnapshot snapshot = GitHubClient.FetchReleases(repository, forceRefresh);
            GitHubFeedEntry entry = GitHubFeed.Resolve(binding, snapshot.Releases);
            ReleaseAsset[] assets = entry.Release is null ? [] : GitHubFeed.AssetsOf(entry.Release);
            return new GitHubBindingPreview(true, repository, info, entry.Version, entry.Release?.TagName,
                entry.Release?.Name, entry.Release?.Body, entry.Release?.HtmlUrl, entry.Release?.PublishedAt,
                entry.Release?.Prerelease is true, entry.Asset, entry.Problem,
                AssetMatcher.AssetsForMode(assets, binding.InstallKind, AssetMatcher.ResolveArchitecture(binding.Architecture)), assets, null,
                snapshot.Stale ? snapshot.FetchedAt : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ex is TaskCanceledException)
        {
            return new GitHubBindingPreview(false, repository, info, null, null, null, null, null, null, false,
                null, null, [], [], GitHubErrors.Describe(ex));
        }
    }

    /// <summary>How a tracked repository stands right now, for the binding dialog's list.</summary>
    public GitHubBindingStatus GetBindingStatus(GitHubBinding binding)
    {
        GitHubFeedEntry entry = Resolve(binding);
        string? installedVersion = binding.IsLocalInstall
            ? FindLocalInstall(binding)?.InstalledVersion
            : FindInstalled(binding)?.InstalledVersion;
        bool hasUpdate = installedVersion is not null && entry.Installable
            && GitHubVersion.Compare(entry.Version, installedVersion) is > 0;
        return new GitHubBindingStatus(
            installedVersion,
            entry.Installable ? entry.Version : null,
            hasUpdate,
            entry.Problem,
            entry.Asset?.Name,
            entry.CachedFrom);
    }

    /// <summary>
    /// A portable folder or single-file program a binding updates: it is installed when the
    /// configured path exists. Its version comes from the receipt UniGetUI wrote after the last
    /// update, or, for a copy the user already had, from the program's own version resource.
    /// </summary>
    internal GitHubLocalInstallState? FindLocalInstall(GitHubBinding binding)
    {
        if (!binding.IsLocalInstall)
            return null;
        string raw = binding.InstallPath?.Trim() ?? "";
        if (raw.Length == 0 || !Path.IsPathFullyQualified(raw))
            return null;
        string path = Path.GetFullPath(raw);
        string mode = GitHubInstallModes.Normalize(binding.InstallKind);
        if (mode == GitHubInstallModes.SingleFile)
        {
            if (!File.Exists(path))
                return null;
        }
        else if (!Directory.Exists(path))
        {
            return null;
        }

        GitHubLocalInstall? receipt = GitHubLocalInstallStore.Find(binding.PackageId);
        string? version = receipt is not null
            && string.Equals(receipt.Mode, mode, StringComparison.OrdinalIgnoreCase)
            && string.Equals(SafeFullPath(receipt.Path), path, StringComparison.OrdinalIgnoreCase)
            && receipt.Version.Length > 0
                ? receipt.Version
                : null;
        version ??= ReadLocalVersion(binding, mode, path, receipt);
        return new GitHubLocalInstallState(version ?? "0", path, mode);
    }

    private static string SafeFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";
        try { return Path.GetFullPath(path.Trim()); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return ""; }
    }

    private static string? ReadLocalVersion(GitHubBinding binding, string mode, string path, GitHubLocalInstall? receipt)
    {
        if (mode == GitHubInstallModes.SingleFile)
            return LocalAppInstaller.ReadExecutableVersion(path);
        if (!string.IsNullOrWhiteSpace(receipt?.Entry))
        {
            string recorded = Path.Combine(path, receipt.Entry.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(recorded) && LocalAppInstaller.ReadExecutableVersion(recorded) is { } recordedVersion)
                return recordedVersion;
        }
        if (LocalAppInstaller.FindMainExecutable(path, binding) is { } entry)
            return LocalAppInstaller.ReadExecutableVersion(Path.Combine(path, entry.Replace('/', Path.DirectorySeparatorChar)));
        return null;
    }

    internal GitHubBinding? FindBinding(string packageId) => GitHubBindingStore.FindByPackageId(packageId);

    /// <summary>Resolves every binding to its release and asset, fetching in parallel.</summary>
    internal IReadOnlyList<GitHubFeedEntry> ListEntries(bool currentOnly = false)
    {
        bool forceRefresh;
        lock (_entryLock)
        {
            if (!currentOnly && _entries is not null && DateTimeOffset.UtcNow - _entriesAt < EntryLifetime)
                return _entries;
            // The pending refresh is consumed only when its results are written back below, so a
            // second listing that starts in parallel (Installed and Updates loaders at once) also
            // revalidates instead of reading the older HTTP cache.
            forceRefresh = _forceRefresh;
        }

        IReadOnlyList<GitHubBinding> bindings = GitHubBindingStore.Load();
        GitHubFeedEntry[] entries = new GitHubFeedEntry[bindings.Count];
        Parallel.For(0, bindings.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 },
            index => entries[index] = Resolve(bindings[index], forceRefresh));
        // A failed scan is not cached: the next listing retries instead of replaying the failure.
        if (!entries.Any(entry => entry.Error is not null))
        {
            lock (_entryLock)
            {
                _entries = entries;
                _entriesAt = DateTimeOffset.UtcNow;
                if (forceRefresh)
                    _forceRefresh = false;
            }
        }
        return entries;
    }

    internal GitHubFeedEntry Resolve(GitHubBinding binding, bool forceRefresh = false)
    {
        try
        {
            GitHubReleasesSnapshot snapshot = GitHubClient.FetchReleases(binding.Repository, forceRefresh);
            GitHubFeedEntry entry = GitHubFeed.Resolve(binding, snapshot.Releases);
            // Offline with a cached answer: keep the apps usable, but say the data is cached.
            return snapshot.Stale ? entry with { CachedFrom = snapshot.FetchedAt } : entry;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ex is TaskCanceledException)
        {
            Logger.Warn($"Could not read the GitHub releases of {binding.Repository}: {ex.Message}");
            return new GitHubFeedEntry(binding, null, "", null, GitHubErrors.Describe(ex), ex);
        }
    }

    /// <summary>
    /// Resolves a binding to one specific version (or its newest), fetching the release list again
    /// so an install never runs from a stale cache. Failures are thrown with their original
    /// message (token rejected, rate limit with reset time, repository not found, network).
    /// </summary>
    internal GitHubFeedEntry ResolveForInstall(GitHubBinding binding, string? version)
    {
        try
        {
            IReadOnlyList<GitHubRelease> releases = GitHubClient.GetReleases(binding.Repository, forceRefresh: true);
            return GitHubFeed.Resolve(binding, releases, version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ex is TaskCanceledException)
        {
            Logger.Warn($"Could not read the GitHub releases of {binding.Repository}: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// The installed app a binding belongs to, and the version to show for it. An uninstall key
    /// only matches within its own scope (per-user or per-machine), so a HKCU entry is never
    /// confused with a HKLM entry of the same name.
    /// </summary>
    internal (ArpEntry Entry, string InstalledVersion)? FindInstalled(GitHubBinding binding, IReadOnlyList<ArpEntry>? entries = null)
    {
        // A portable folder or single-file binding is tracked by its path, never by Apps and Features.
        if (binding.IsLocalInstall)
            return null;
        entries ??= ArpEntries.Read();
        ArpEntry? entry = null;
        if (!string.IsNullOrWhiteSpace(binding.UninstallKey))
        {
            entry = entries
                .Where(candidate => string.Equals(candidate.Key, binding.UninstallKey, StringComparison.OrdinalIgnoreCase)
                    && (binding.UninstallPerMachine is null || candidate.PerMachine == binding.UninstallPerMachine))
                .OrderByDescending(candidate => binding.UninstallPerMachine is null && candidate.PerMachine)
                .FirstOrDefault();
            if (entry is not null)
                return (entry, InstallReceipts.InstalledVersion(binding.PackageId, entry));
            // The app may have re-registered under a different key after an update: fall back to
            // the name/publisher matcher, but never across scopes.
            ArpEntry? renamed = InstalledMatcher.Find(ProbeItem(binding), entries);
            if (renamed is null || (binding.UninstallPerMachine is not null && renamed.PerMachine != binding.UninstallPerMachine))
                return null;
            return (renamed, InstallReceipts.InstalledVersion(binding.PackageId, renamed));
        }
        entry = InstalledMatcher.Find(ProbeItem(binding), entries);
        return entry is null ? null : (entry, InstallReceipts.InstalledVersion(binding.PackageId, entry));
    }

    // A feed item that carries only what the installed-app matcher reads (name, publisher, scope).
    private static WinFeedItem ProbeItem(GitHubBinding binding) => new(
        binding.PackageId,
        binding.Name,
        "0",
        new Uri("https://github.com/" + binding.Repository),
        null,
        0,
        [],
        null,
        new InstallerDetails(InstallerKind.Exe, Publisher: binding.Publisher, DisplayName: binding.Name, Scope: binding.Scope));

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

    // A failed GitHub request must not look like a successful scan with nothing to install: it is
    // reported to the listing pipeline so the updates list fails (or stays visibly incomplete)
    // instead of claiming the tracked apps are up to date.
    private static void ReportRequestFailures(IReadOnlyList<GitHubFeedEntry> entries)
    {
        foreach (GitHubFeedEntry entry in entries)
        {
            if (entry.Error is { } error)
                PackageListingScope.ReportIncomplete(error);
        }
    }

    protected override IReadOnlyList<Package> FindPackages_UnSafe(string query)
    {
        query = query.Trim();
        IReadOnlyList<GitHubFeedEntry> entries = ListEntries();
        ReportRequestFailures(entries);
        List<Package> packages = [];
        foreach (GitHubFeedEntry entry in entries)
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
        IReadOnlyList<GitHubFeedEntry> entries = ListEntries();
        ReportRequestFailures(entries);
        List<Package> packages = [];
        foreach (GitHubFeedEntry entry in entries)
        {
            if (entry.Binding.IsLocalInstall)
            {
                if (FindLocalInstall(entry.Binding) is not { } local)
                    continue;
                packages.Add(new Package(entry.Binding.Name, entry.Binding.PackageId, local.InstalledVersion, SourceFor(entry.Binding), this)
                {
                    InstallLocation = local.Mode == GitHubInstallModes.Portable ? local.Path : Path.GetDirectoryName(local.Path),
                });
                continue;
            }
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
        IReadOnlyList<GitHubFeedEntry> entries = ListEntries();
        ReportRequestFailures(entries);
        List<Package> updates = [];
        foreach (GitHubFeedEntry entry in entries)
        {
            if (!entry.Installable)
                continue;
            string? installedVersion = entry.Binding.IsLocalInstall
                ? FindLocalInstall(entry.Binding)?.InstalledVersion
                : FindInstalled(entry.Binding, arpEntries)?.InstalledVersion;
            if (installedVersion is null)
                continue;
            if (GitHubVersion.Compare(entry.Version, installedVersion) is > 0)
            {
                updates.Add(new Package(entry.Binding.Name, entry.Binding.PackageId, installedVersion,
                    entry.Version, SourceFor(entry.Binding), this));
            }
        }
        return updates;
    }
}
