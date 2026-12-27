using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;
using UniGetUI.PackageEngine.Managers.WingetManager;

namespace UniGetUI.Avalonia.Views.DialogPages;

/// <summary>
/// Manages the GitHub repositories UniGetUI follows: binds an installed app to a repository,
/// picks the release asset, adjusts channel and silent switches, and stores the optional token.
/// </summary>
public partial class GitHubReleasesDialog : ImmersiveDialog
{
    private static GitHubReleases? Manager => PEInterface.GitHubReleases;

    // One manifest scan at a time across dialog instances, so closing and reopening the dialog
    // does not run two scans over the WinGet index at once.
    private static readonly SemaphoreSlim ScanGate = new(1, 1);

    private IReadOnlyList<InstalledAppInfo> _apps = [];
    private IReadOnlyList<InstalledAppInfo> _visibleApps = [];
    private GitHubBinding? _editing;
    private GitHubBindingPreview? _preview;
    private IReadOnlyList<ReleaseAsset> _previewAssets = [];
    private string? _assetOverride;
    private string _assetOverrideMode = "exact";
    private string? _assetExtension;
    private bool _assetSelectionDirty;
    private int _assetOptionOffset = 1;
    private string? _previewRule;
    private int _inFlightChecks;
    private bool _fromSuggestion;
    private string? _suggestedRepository;
    private int _checkSequence;
    private int _searchSequence;
    private bool _scanningManifests;
    private int _winGetRetries;
    private bool _closed;
    private string? _previewSignature;
    private bool _bindingsChanged;
    private bool _updating;
    private bool _loadedOnce;
    private bool _bindingSelected;
    private bool _updatingBulk;
    private int _bulkSavedCount;
    private string _installKind = GitHubInstallModes.Installer;
    private CancellationTokenSource? _autoCheckCts;
    private readonly List<SuggestionRow> _suggestionRows = [];

    // How long the repository box has to stay unchanged before the dialog checks it on its own.
    private static readonly TimeSpan AutoCheckDelay = TimeSpan.FromMilliseconds(600);

    private sealed record SuggestionRow(GitHubSuggestion Suggestion, CheckBox Check, Button Bind);

    /// <summary>
    /// Whether a binding was added, edited or removed while the dialog was open. Bulk bind runs
    /// increment <see cref="_bulkSavedCount"/> from a background thread as soon as each binding is
    /// written, so bindings saved before the dialog was closed mid-run are still reported.
    /// </summary>
    public bool BindingsChanged => _bindingsChanged || Volatile.Read(ref _bulkSavedCount) > 0;

    public GitHubReleasesDialog()
    {
        InitializeComponent();
        ApplyLabels();
        WireEvents();
        ResetForm();
        Loaded += async (_, _) =>
        {
            if (_loadedOnce)
                return;
            _loadedOnce = true;
            await RefreshAllAsync();
        };
    }

    private static string T(string text) => CoreTools.Translate(text);

    private static string T(string text, params object[] args) => CoreTools.Translate(text, args);

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        CancelAutoCheck();
        base.OnClosed(e);
    }

    private void ApplyLabels()
    {
        Title = T("GitHub Releases");
        IntroText.Text = T("Track apps from the GitHub releases of their repositories. Bind an installed app to its repository; UniGetUI then picks the Windows installer of each new release and installs it like any other update. Portable folders (ZIP archives) and single-file programs (standalone EXEs) can be tracked too: choose how the app is installed and point to its folder or program file.");

        TokenHeading.Text = T("GitHub access token (optional)");
        TokenHint.Text = T("Without a token GitHub allows 60 requests per hour; a fine-grained token with read-only access to public repositories raises the limit to 5000. The token is kept in Windows Credential Manager.");
        SaveTokenButton.Content = T("Save token");
        ClearTokenButton.Content = T("Remove token");

        SuggestedHeading.Text = T("Detected from installed apps");
        SuggestedHint.Text = T("These installed apps point to a GitHub repository in their WinGet manifest or in their own publisher information. Review the address before binding.");
        SuggestedEmpty.Text = T("No installed app points to a GitHub repository.");
        SelectAllCheck.Content = T("Select all");

        TrackedHeading.Text = T("Tracked repositories");
        TrackedEmpty.Text = T("No repositories are tracked yet. Bind one below.");

        AppLabel.Text = T("Installed app");
        AppFilterBox.Watermark = T("Filter installed apps");
        InstallKindLabel.Text = T("How this app is installed");
        _updating = true;
        try
        {
            InstallKindCombo.Items.Clear();
            InstallKindCombo.Items.Add(T("Windows installer (MSI / EXE)"));
            InstallKindCombo.Items.Add(T("Portable folder (ZIP archive)"));
            InstallKindCombo.Items.Add(T("Single-file program (EXE)"));
            InstallKindCombo.SelectedIndex = 0;
        }
        finally
        {
            _updating = false;
        }
        BrowsePathButton.Content = T("Browse…");
        RepoLabel.Text = T("GitHub repository");
        RepoBox.Watermark = "https://github.com/owner/repo";
        SearchButton.Content = T("Search GitHub");
        CheckButton.Content = T("Check");

        AssetLabel.Text = T("Installer to download");
        PreReleaseCheck.Content = T("Include pre-release versions");
        UnsignedCheck.Content = T("Allow unsigned installers (skip the Authenticode check)");

        InstallArgsLabel.Text = T("Silent install arguments (optional; detected automatically for Inno Setup, NSIS and WiX bundles)");
        InstallArgsBox.Watermark = T("For example /S or /VERYSILENT");
        UninstallArgsLabel.Text = T("Silent uninstall arguments (optional)");
        ResetFormButton.Content = T("Clear");
        CloseButton.Content = T("Close");
    }

    private void WireEvents()
    {
        SaveTokenButton.Click += async (_, _) => await SaveTokenAsync();
        ClearTokenButton.Click += (_, _) => ClearToken();
        AppFilterBox.TextChanged += (_, _) =>
        {
            if (!_updating)
                FillApps();
        };
        RepoBox.TextChanged += (_, _) => OnRepositoryEdited();
        RepoBox.KeyDown += OnRepositoryKeyDown;
        SelectAllCheck.IsCheckedChanged += (_, _) => OnSelectAllChanged();
        BindSelectedButton.Click += async (_, _) => await BindSelectedAsync();
        SearchButton.Click += async (_, _) => await SearchRepositoriesAsync();
        CheckButton.Click += async (_, _) => await CheckAsync();
        AssetCombo.SelectionChanged += (_, _) => OnAssetChanged();
        InstallKindCombo.SelectionChanged += async (_, _) => await OnInstallKindChangedAsync();
        BrowsePathButton.Click += async (_, _) => await BrowseInstallPathAsync();
        PreReleaseCheck.IsCheckedChanged += (_, _) => OnOptionChanged();
        UnsignedCheck.IsCheckedChanged += (_, _) => OnOptionChanged();
        SaveBindingButton.Click += async (_, _) => await SaveAsync();
        ResetFormButton.Click += (_, _) => ResetForm();
        CloseButton.Click += (_, _) => Close();
    }

    private async Task RefreshAllAsync()
    {
        TokenStatus.Text = GitHubTokenStore.GetToken() is null
            ? T("No token stored. GitHub requests are limited to 60 per hour.")
            : T("A token is stored in Windows Credential Manager.");
        try
        {
            _apps = await Task.Run(GitHubDiscovery.ListInstalledApps);
        }
        catch (Exception ex)
        {
            _apps = [];
            CheckStatus.Text = ex.Message;
        }
        FillApps();
        await RefreshSuggestionsAsync();
        await RefreshTrackedAsync();
    }

    private async Task RefreshSuggestionsAsync()
    {
        (IReadOnlyList<(string AppId, IPackage Package)> rows, Dictionary<string, string> manifestRepositories, bool listingPending) =
            await LoadWinGetManifestsAsync();
        if (_closed)
            return;
        SuggestedEmpty.Text = T("No installed app points to a GitHub repository.");
        IReadOnlyList<GitHubSuggestion> suggestions;
        try
        {
            suggestions = await Task.Run(() => GitHubDiscovery.SuggestBindings(manifestRepositories));
        }
        catch (Exception ex)
        {
            suggestions = [];
            SuggestedEmpty.Text = GitHubErrorText(ex);
        }
        if (_closed)
            return;
        FillSuggestions(suggestions);
        if (rows.Count > 0)
        {
            _winGetRetries = 0;
            SuggestedProgress.IsVisible = false;
            if (!_scanningManifests)
                _ = ScanManifestsAsync(rows, manifestRepositories);
        }
        else if (listingPending)
        {
            // WinGet may still be listing the installed packages right after startup: say so and
            // look again in a moment instead of leaving the dialog silently without matches.
            SuggestedProgress.IsVisible = true;
            if (_winGetRetries < 3)
            {
                SuggestedProgress.Text = T("WinGet has not finished listing installed packages yet. Manifest matches will appear when it does.");
                _winGetRetries++;
                _ = RetryWinGetListingAsync();
            }
            else
            {
                // No more automatic retries: tell the user what to do instead of promising a
                // result that will not arrive on its own.
                SuggestedProgress.Text = T("WinGet is still listing installed packages. Reopen this dialog in a moment to see manifest matches.");
            }
        }
        else
        {
            SuggestedProgress.IsVisible = false;
        }
    }

    private async Task RetryWinGetListingAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(5));
        if (_closed || _scanningManifests)
            return;
        await RefreshSuggestionsAsync();
    }

    // Maps the installed apps to their WinGet packages and reads the manifest links cached so far.
    private async Task<(
        IReadOnlyList<(string AppId, IPackage Package)> Rows,
        Dictionary<string, string> Repositories,
        bool ListingPending)> LoadWinGetManifestsAsync()
    {
        IReadOnlyList<InstalledAppInfo> apps = _apps;
        try
        {
            return await Task.Run(() =>
            {
                IReadOnlyList<(string AppId, IPackage Package)> rows = WinGetPackagesForApps(apps, out bool listingPending);
                Dictionary<string, string> repositories = new(StringComparer.OrdinalIgnoreCase);
                if (rows.Count > 0)
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    Dictionary<string, GitHubWinGetEntry> cache = GitHubWinGetCache.Load()
                        .ToDictionary(entry => entry.Id, StringComparer.OrdinalIgnoreCase);
                    foreach ((string appId, IPackage package) in rows)
                    {
                        if (cache.TryGetValue(package.Id, out GitHubWinGetEntry? entry)
                            && GitHubWinGetCache.IsFresh(entry, now)
                            && entry.Repository is { Length: > 0 } repository)
                            repositories[appId] = repository;
                    }
                }
                return (rows, repositories, listingPending);
            });
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not read the WinGet manifest links of the installed apps: {ex.Message}");
            return ([], new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false);
        }
    }

    // The WinGet packages behind the installed apps, when WinGet has already listed them.
    private static IReadOnlyList<(string AppId, IPackage Package)> WinGetPackagesForApps(
        IReadOnlyList<InstalledAppInfo> apps, out bool listingPending)
    {
        listingPending = false;
        if (apps.Count == 0 || PEInterface.WinGet is not { } winGet)
            return [];
        if (!winGet.IsReady())
        {
            listingPending = true;
            return [];
        }
        IReadOnlyList<IPackage>? rows = winGet.PeekInstalledRows(TimeSpan.FromSeconds(1));
        if (rows is null || rows.Count == 0)
        {
            listingPending = true;
            return [];
        }
        HashSet<string> known = apps.Select(GitHubDiscovery.AppId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<(string AppId, IPackage Package)> matched = [];
        foreach (IPackage row in rows)
        {
            if (row.InstalledEntry is not ArpInstalledEntry arp || !IsCatalogId(row.Id))
                continue;
            string appId = GitHubDiscovery.AppId(arp.Key, arp.Hive == ArpHive.Machine);
            if (known.Contains(appId) && seen.Add(appId))
                matched.Add((appId, row));
        }
        return matched;
    }

    private static bool IsCatalogId(string? id) =>
        !string.IsNullOrWhiteSpace(id)
        && !id.StartsWith("ARP\\", StringComparison.OrdinalIgnoreCase)
        && !id.StartsWith("MSIX\\", StringComparison.OrdinalIgnoreCase)
        && !id.Contains('…');

    // Reads the manifests WinGet does not know yet, caches the answers and refreshes the list.
    private async Task ScanManifestsAsync(
        IReadOnlyList<(string AppId, IPackage Package)> rows,
        Dictionary<string, string> repositories)
    {
        _scanningManifests = true;
        if (!_closed)
            UpdateBulkBar();
        await ScanGate.WaitAsync();
        try
        {
            Dictionary<string, GitHubWinGetEntry> cache = await Task.Run(() =>
                GitHubWinGetCache.Load().ToDictionary(entry => entry.Id, StringComparer.OrdinalIgnoreCase));
            DateTimeOffset now = DateTimeOffset.UtcNow;
            // Rebuild the mapping from the latest cache: a scan that ran while this dialog was
            // opening may have written entries after this dialog read the cache.
            foreach ((string appId, IPackage package) in rows)
            {
                if (cache.TryGetValue(package.Id, out GitHubWinGetEntry? cached)
                    && GitHubWinGetCache.IsFresh(cached, now)
                    && cached.Repository is { Length: > 0 } repository)
                    repositories[appId] = repository;
                else
                    repositories.Remove(appId);
            }
            List<(string AppId, IPackage Package)> stale = rows
                .Where(row => !cache.TryGetValue(row.Package.Id, out GitHubWinGetEntry? entry)
                    || !GitHubWinGetCache.IsFresh(entry, now))
                .ToList();
            if (stale.Count == 0)
            {
                if (!_closed)
                    FillSuggestions(await Task.Run(() => GitHubDiscovery.SuggestBindings(repositories)));
                return;
            }
            if (!_closed)
            {
                SuggestedProgress.IsVisible = true;
                SuggestedProgress.Text = T("Reading WinGet manifests for GitHub links ({0} apps)...", stale.Count);
            }
            IReadOnlyDictionary<string, IReadOnlyList<string>> urls = await Task.Run(() =>
                WinGet.TryGetInstallerUrls(stale.Select(row => row.Package).ToArray()));
            DateTimeOffset checkedAt = DateTimeOffset.UtcNow;
            List<GitHubWinGetEntry> scanned = [];
            foreach ((string appId, IPackage package) in stale)
            {
                string? repository = urls.TryGetValue(package.Id, out IReadOnlyList<string>? installerUrls)
                    ? GitHubDiscovery.FindRepository(installerUrls)
                    : null;
                scanned.Add(new GitHubWinGetEntry
                {
                    Id = package.Id,
                    Repository = repository,
                    CheckedAt = checkedAt.ToString("O"),
                });
                if (repository is not null)
                    repositories[appId] = repository;
                else
                    repositories.Remove(appId);
            }
            // Merge only the packages this scan read, so entries another scan wrote meanwhile
            // are kept.
            await Task.Run(() => GitHubWinGetCache.Merge(scanned));
            if (_closed)
                return;
            IReadOnlyList<GitHubSuggestion> suggestions = await Task.Run(() => GitHubDiscovery.SuggestBindings(repositories));
            if (!_closed)
                FillSuggestions(suggestions);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not scan the WinGet manifests for GitHub links: {ex.Message}");
        }
        finally
        {
            _scanningManifests = false;
            if (!_closed)
            {
                SuggestedProgress.IsVisible = false;
                UpdateBulkBar();
            }
            ScanGate.Release();
        }
    }

    private async Task RefreshTrackedAsync()
    {
        IReadOnlyList<GitHubBinding> bindings = GitHubBindingStore.Load();
        TrackedList.Children.Clear();
        TrackedEmpty.IsVisible = bindings.Count == 0;
        if (bindings.Count == 0)
            return;

        GitHubBindingStatus[] statuses;
        try
        {
            statuses = await Task.Run(() => bindings.Select(binding =>
                Manager?.GetBindingStatus(binding)
                ?? new GitHubBindingStatus(null, null, false, T("GitHub Releases is not available."), null)).ToArray());
        }
        catch (Exception ex)
        {
            statuses = bindings.Select(_ => new GitHubBindingStatus(null, null, false, GitHubErrorText(ex), null)).ToArray();
        }
        for (int i = 0; i < bindings.Count; i++)
            TrackedList.Children.Add(BuildTrackedRow(bindings[i], statuses[i]));
    }

    private Control BuildTrackedRow(GitHubBinding binding, GitHubBindingStatus status)
    {
        StackPanel text = new() { Spacing = 2 };
        text.Children.Add(new TextBlock
        {
            Text = $"{binding.Name} — {binding.Repository}",
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });

        List<string> parts = [];
        if (binding.IsLocalInstall)
        {
            string modeLabel = GitHubInstallModes.Normalize(binding.InstallKind) == GitHubInstallModes.Portable
                ? T("Portable folder")
                : T("Single-file program");
            parts.Add(binding.InstallPath is { Length: > 0 } localPath ? $"{modeLabel}: {localPath}" : modeLabel);
            parts.Add(status.InstalledVersion is { Length: > 0 } localInstalled
                ? T("Installed version: {0}", localInstalled)
                : T("Not installed at this path yet"));
        }
        else
        {
            parts.Add(status.InstalledVersion is { Length: > 0 } installed
                ? T("Installed version: {0}", installed)
                : T("Not found in Apps and Features"));
        }
        if (status.LatestVersion is { Length: > 0 } latest)
            parts.Add(T("Latest release: {0}", latest));
        if (status.HasUpdate)
            parts.Add(T("An update is available"));
        if (status.Problem is { Length: > 0 } problem)
            parts.Add(problem);
        if (binding.AssetPattern is { Length: > 0 } pattern)
            parts.Add(T("Asset rule: {0}", pattern));
        if (binding.Channel == "pre-release")
            parts.Add(T("Includes pre-releases"));
        if (binding.AllowUnsigned)
            parts.Add(T("Unsigned installers allowed"));
        if (status.CachedFrom is { } cachedAt)
            parts.Add(T("Offline: showing cached data last updated {0}", cachedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        text.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", parts),
            FontSize = 12,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
        });

        Button edit = new() { Content = T("Edit"), Classes = { "secondary-action" }, MinWidth = 70 };
        edit.Click += async (_, _) =>
        {
            LoadIntoForm(binding);
            ShowForm();
            await CheckAsync();
            ShowForm();
        };
        Button remove = new() { Content = T("Remove"), Classes = { "secondary-action" }, MinWidth = 70 };
        remove.Click += async (_, _) =>
        {
            GitHubBindingStore.Remove(binding.PackageId);
            GitHubLocalInstallStore.Remove(binding.PackageId);
            _bindingsChanged = true;
            Manager?.NotifyBindingsChanged();
            if (_editing is not null && string.Equals(_editing.PackageId, binding.PackageId, StringComparison.OrdinalIgnoreCase))
                ResetForm();
            await RefreshTrackedAsync();
            await RefreshSuggestionsAsync();
        };
        StackPanel buttons = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(edit);
        buttons.Children.Add(remove);

        Grid row = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        row.Children.Add(text);
        Grid.SetColumn(buttons, 1);
        row.Children.Add(buttons);
        return row;
    }

    private void FillSuggestions(IReadOnlyList<GitHubSuggestion> suggestions)
    {
        _suggestionRows.Clear();
        SuggestedList.Children.Clear();
        SuggestedEmpty.IsVisible = suggestions.Count == 0;
        _updatingBulk = true;
        try
        {
            foreach (GitHubSuggestion suggestion in suggestions)
            {
                GitHubSuggestion captured = suggestion;
                CheckBox check = new()
                {
                    IsChecked = true,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsEnabled = !_bindingSelected,
                };
                check.IsCheckedChanged += (_, _) => OnSuggestionCheckChanged();
                Button bind = new()
                {
                    Content = T("Bind"),
                    Classes = { "secondary-action" },
                    MinWidth = 80,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsEnabled = !_bindingSelected,
                };
                bind.Click += async (_, _) =>
                {
                    _fromSuggestion = true;
                    _suggestedRepository = captured.Repository;
                    SelectApp(captured.App);
                    SetRepositoryText("https://github.com/" + captured.Repository);
                    ShowForm();
                    await CheckAsync();
                    ShowForm();
                };
                Grid row = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
                row.Children.Add(check);
                string label = $"{captured.App.DisplayName} — {captured.Repository}";
                if (captured.Source == GitHubDiscovery.WinGetSource)
                    label += " · " + T("WinGet manifest");
                TextBlock text = new()
                {
                    Text = label,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                };
                Grid.SetColumn(text, 1);
                row.Children.Add(text);
                Grid.SetColumn(bind, 2);
                row.Children.Add(bind);
                SuggestedList.Children.Add(row);
                _suggestionRows.Add(new SuggestionRow(captured, check, bind));
            }
            SelectAllCheck.IsChecked = suggestions.Count > 0;
        }
        finally
        {
            _updatingBulk = false;
        }
        UpdateBulkBar();
    }

    private void OnSelectAllChanged()
    {
        if (_updatingBulk)
            return;
        bool select = SelectAllCheck.IsChecked == true;
        _updatingBulk = true;
        try
        {
            foreach (SuggestionRow row in _suggestionRows)
                row.Check.IsChecked = select;
        }
        finally
        {
            _updatingBulk = false;
        }
        UpdateBulkBar();
    }

    private void OnSuggestionCheckChanged()
    {
        if (_updatingBulk)
            return;
        _updatingBulk = true;
        try
        {
            SelectAllCheck.IsChecked = _suggestionRows.Count > 0
                && _suggestionRows.All(row => row.Check.IsChecked == true);
        }
        finally
        {
            _updatingBulk = false;
        }
        UpdateBulkBar();
    }

    private void UpdateBulkBar()
    {
        int count = _suggestionRows.Count(row => row.Check.IsChecked == true);
        bool busy = _bindingSelected || _scanningManifests;
        BulkBar.IsVisible = _suggestionRows.Count > 0;
        BindSelectedButton.Content = T("Bind selected ({0})", count);
        BindSelectedButton.IsEnabled = count > 0 && !busy;
        SelectAllCheck.IsEnabled = !busy;
    }

    // Binds every checked suggestion at once: each repository is checked the same way the
    // single-binding form checks it, and only repositories that resolve to an installer are saved.
    private async Task BindSelectedAsync()
    {
        if (_bindingSelected || Manager is null)
            return;
        List<GitHubSuggestion> selected = _suggestionRows
            .Where(row => row.Check.IsChecked == true)
            .Select(row => row.Suggestion)
            .ToList();
        if (selected.Count == 0)
            return;
        _bindingSelected = true;
        GitHubReleases manager = Manager;
        bool includePrerelease = PreReleaseCheck.IsChecked == true;
        bool allowUnsigned = UnsignedCheck.IsChecked == true;
        BulkStatus.IsVisible = true;
        BulkStatus.Text = T("Checking and binding {0} repositories...", selected.Count);
        SetSuggestionRowsEnabled(false);
        UpdateBulkBar();
        try
        {
            IProgress<(int Done, int Total)> progress = new Progress<(int Done, int Total)>(p =>
            {
                if (!_closed && _bindingSelected)
                    BulkStatus.Text = T("Checking and binding {0} repositories ({1}/{2})...", p.Total, p.Done, p.Total);
            });
            GitHubBulkOutcome outcome = await Task.Run(() => GitHubBulkBinder.Bind(
                selected,
                includePrerelease,
                allowUnsigned,
                draft => manager.Preview(draft, forceRefresh: false),
                draft =>
                {
                    GitHubBindingStore.Upsert(draft);
                    // Notify as soon as the binding hits disk, even if the dialog was closed while
                    // this run was still going: the manager cache must not keep serving stale data.
                    Interlocked.Increment(ref _bulkSavedCount);
                    manager.NotifyBindingsChanged();
                },
                (done, total) => progress.Report((done, total)),
                () => _closed,
                repository => GitHubBindingStore.FindByRepository(repository) is not null));
            if (_closed)
                return;
            if (outcome.Bound > 0)
                _bindingsChanged = true;
            BulkStatus.Text = GitHubBulkBinder.Summarize(outcome);
            await RefreshTrackedAsync();
            await RefreshSuggestionsAsync();
        }
        catch (Exception ex)
        {
            if (!_closed)
                BulkStatus.Text = GitHubErrorText(ex);
        }
        finally
        {
            _bindingSelected = false;
            if (!_closed)
            {
                SetSuggestionRowsEnabled(true);
                UpdateBulkBar();
            }
        }
    }

    private void SetSuggestionRowsEnabled(bool enabled)
    {
        foreach (SuggestionRow row in _suggestionRows)
        {
            row.Check.IsEnabled = enabled;
            row.Bind.IsEnabled = enabled;
        }
    }

    private void FillApps()
    {
        _updating = true;
        try
        {
            string filter = AppFilterBox.Text?.Trim() ?? "";
            _visibleApps = filter.Length == 0
                ? _apps
                : _apps.Where(app => app.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || (app.Publisher?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)).ToArray();
            AppCombo.Items.Clear();
            foreach (InstalledAppInfo app in _visibleApps)
                AppCombo.Items.Add(app.DisplayVersion is { Length: > 0 } version ? $"{app.DisplayName} ({version})" : app.DisplayName);
            AppCombo.SelectedIndex = -1;
        }
        finally
        {
            _updating = false;
        }
    }

    private InstalledAppInfo? SelectedApp() =>
        AppCombo.SelectedIndex >= 0 && AppCombo.SelectedIndex < _visibleApps.Count
            ? _visibleApps[AppCombo.SelectedIndex]
            : null;

    private static bool SameApp(InstalledAppInfo left, InstalledAppInfo right) =>
        string.Equals(left.Key, right.Key, StringComparison.OrdinalIgnoreCase) && left.PerMachine == right.PerMachine;

    private void SelectApp(InstalledAppInfo app)
    {
        _updating = true;
        try
        {
            AppFilterBox.Text = "";
        }
        finally
        {
            _updating = false;
        }
        FillApps();
        for (int i = 0; i < _visibleApps.Count; i++)
        {
            if (SameApp(_visibleApps[i], app))
            {
                AppCombo.SelectedIndex = i;
                return;
            }
        }
    }

    private void LoadIntoForm(GitHubBinding binding)
    {
        CancelAutoCheck();
        _editing = binding;
        _fromSuggestion = false;
        _suggestedRepository = null;
        _assetOverride = binding.AssetPattern;
        _assetOverrideMode = string.IsNullOrWhiteSpace(binding.AssetPatternMode) ? "exact" : binding.AssetPatternMode;
        _assetExtension = binding.AssetExtension;
        _assetSelectionDirty = false;
        _updating = true;
        try
        {
            AppFilterBox.Text = "";
        }
        finally
        {
            _updating = false;
        }
        FillApps();
        if (binding.UninstallKey is { Length: > 0 } key)
        {
            for (int i = 0; i < _visibleApps.Count; i++)
            {
                InstalledAppInfo app = _visibleApps[i];
                if (string.Equals(app.Key, key, StringComparison.OrdinalIgnoreCase)
                    && (binding.UninstallPerMachine is null || app.PerMachine == binding.UninstallPerMachine))
                {
                    AppCombo.SelectedIndex = i;
                    break;
                }
            }
        }
        _updating = true;
        try
        {
            RepoBox.Text = "https://github.com/" + binding.Repository;
            _installKind = GitHubInstallModes.Normalize(binding.InstallKind);
            InstallKindCombo.SelectedIndex = IndexOfInstallKind(_installKind);
            InstallPathBox.Text = binding.InstallPath ?? "";
            PreReleaseCheck.IsChecked = binding.Channel == "pre-release";
            UnsignedCheck.IsChecked = binding.AllowUnsigned;
            InstallArgsBox.Text = binding.InstallArguments ?? "";
            UninstallArgsBox.Text = binding.UninstallArguments ?? "";
        }
        finally
        {
            _updating = false;
        }
        ApplyInstallKindUi();
        InvalidatePreview();
        ClearSearch();
        FormHeading.Text = $"{T("Edit binding")} — {binding.Repository}";
        SaveBindingButton.Content = T("Save changes");
    }

    // The bind/edit form sits below the suggestion and tracked lists: with many repositories it
    // is off screen, so clicking Edit or Bind must scroll it into view to show the result.
    private void ShowForm()
    {
        Dispatcher.UIThread.Post(() => FormBorder.BringIntoView(), DispatcherPriority.Loaded);
    }

    private void ResetForm()
    {
        CancelAutoCheck();
        _editing = null;
        _fromSuggestion = false;
        _suggestedRepository = null;
        _preview = null;
        _previewSignature = null;
        _previewRule = null;
        _assetOverride = null;
        _assetOverrideMode = "exact";
        _assetExtension = null;
        _assetSelectionDirty = false;
        _assetOptionOffset = 1;
        _installKind = GitHubInstallModes.Installer;
        _checkSequence++;
        CheckButton.IsEnabled = true;
        _updating = true;
        try
        {
            AppFilterBox.Text = "";
            RepoBox.Text = "";
            InstallKindCombo.SelectedIndex = 0;
            InstallPathBox.Text = "";
            PreReleaseCheck.IsChecked = false;
            UnsignedCheck.IsChecked = false;
            InstallArgsBox.Text = "";
            UninstallArgsBox.Text = "";
        }
        finally
        {
            _updating = false;
        }
        ApplyInstallKindUi();
        AppCombo.SelectedIndex = -1;
        PreviewPanel.IsVisible = false;
        ClearSearch();
        CheckStatus.Text = "";
        FormHeading.Text = T("Bind a repository to an installed app");
        SaveBindingButton.Content = T("Save binding");
    }

    private void InvalidatePreview(string? message = null)
    {
        _checkSequence++;
        _preview = null;
        _previewSignature = null;
        _previewRule = null;
        PreviewPanel.IsVisible = false;
        // The invalidated check may still be in flight; its answer will be discarded, but the
        // user must be able to start a new one right away.
        CheckButton.IsEnabled = true;
        if (message is not null)
            CheckStatus.Text = message;
    }

    private void OnOptionChanged()
    {
        if (_updating)
            return;
        if (_preview is not null || _previewSignature is not null)
            InvalidatePreview(T("Options changed. Check the repository again before saving."));
    }

    // Sets the repository box without treating the assignment as the user typing: callers that
    // fill the box themselves run their own check.
    private void SetRepositoryText(string text)
    {
        _updating = true;
        try
        {
            RepoBox.Text = text;
        }
        finally
        {
            _updating = false;
        }
    }

    private async void OnRepositoryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Return))
            return;
        e.Handled = true;
        CancelAutoCheck();
        await CheckAsync();
    }

    private void OnRepositoryEdited()
    {
        if (_updating)
            return;
        string input = RepoBox.Text?.Trim() ?? "";
        bool valid = GitHubBinding.TryParseRepository(input, out string repository);
        if (_fromSuggestion && (!valid || !string.Equals(repository, _suggestedRepository, StringComparison.OrdinalIgnoreCase)))
        {
            _fromSuggestion = false;
            _suggestedRepository = null;
        }
        if (_preview is not null && (!valid || !string.Equals(repository, _preview.Repository, StringComparison.OrdinalIgnoreCase)))
            InvalidatePreview("");
        if (_editing is not null && (!valid || !string.Equals(repository, _editing.Repository, StringComparison.OrdinalIgnoreCase)))
        {
            _editing = null;
            FormHeading.Text = T("Bind a repository to an installed app");
            SaveBindingButton.Content = T("Save binding");
        }
        // A full repository or release address (https://github.com/owner/repo/releases/...)
        // already names the repository, so check it as soon as the user stops typing instead of
        // making them press Search or Check. Partial input waits for a complete address.
        if (!valid
            || (_preview is not null && string.Equals(_preview.Repository, repository, StringComparison.OrdinalIgnoreCase)))
        {
            CancelAutoCheck();
            return;
        }
        ScheduleAutoCheck(repository);
    }

    private void ScheduleAutoCheck(string repository)
    {
        CancelAutoCheck();
        CancellationTokenSource cts = new();
        _autoCheckCts = cts;
        _ = RunAutoCheckAsync(repository, cts);
    }

    private void CancelAutoCheck()
    {
        CancellationTokenSource? cts = _autoCheckCts;
        _autoCheckCts = null;
        cts?.Cancel();
        cts?.Dispose();
    }

    private async Task RunAutoCheckAsync(string repository, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(AutoCheckDelay, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_closed || cts.IsCancellationRequested || !ReferenceEquals(_autoCheckCts, cts))
            return;
        string input = RepoBox.Text?.Trim() ?? "";
        if (!GitHubBinding.TryParseRepository(input, out string current)
            || !string.Equals(current, repository, StringComparison.OrdinalIgnoreCase))
            return;
        if (_preview is not null && string.Equals(_preview.Repository, repository, StringComparison.OrdinalIgnoreCase))
            return;
        await CheckAsync();
    }

    private int _tokenOpSequence;

    private async Task SaveTokenAsync()
    {
        string? token = TokenBox.Text?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            TokenStatus.Text = T("Paste a token first.");
            return;
        }
        int sequence = ++_tokenOpSequence;
        SaveTokenButton.IsEnabled = false;
        ClearTokenButton.IsEnabled = false;
        TokenBox.IsEnabled = false;
        TokenStatus.Text = T("Verifying the token...");
        try
        {
            string? login = await Task.Run(() => GitHubClient.ValidateToken(token));
            if (_closed || sequence != _tokenOpSequence)
                return;
            GitHubTokenStore.StoreToken(token);
            if (string.Equals(TokenBox.Text?.Trim(), token, StringComparison.Ordinal))
                TokenBox.Text = "";
            GitHubClient.ForgetCached();
            if (GitHubTokenStore.GetToken() is null)
                TokenStatus.Text = T("The token could not be stored.");
            else if (!string.IsNullOrWhiteSpace(login))
                TokenStatus.Text = T("Token verified for @{0} and saved in Windows Credential Manager.", login);
            else
                TokenStatus.Text = T("Token verified and saved in Windows Credential Manager.");
        }
        catch (Exception ex)
        {
            // Never let a token check failure (timeout, network, GitHub error) escape this
            // async void click handler: every failure is shown in the token status line.
            if (!_closed && sequence == _tokenOpSequence)
                TokenStatus.Text = T("Could not verify the token: {0}", GitHubErrorText(ex));
        }
        finally
        {
            if (!_closed && sequence == _tokenOpSequence)
            {
                SaveTokenButton.IsEnabled = true;
                ClearTokenButton.IsEnabled = true;
                TokenBox.IsEnabled = true;
            }
        }
    }

    private static string GitHubErrorText(Exception exception) => GitHubErrors.Describe(exception);

    private void ClearToken()
    {
        _tokenOpSequence++;
        SaveTokenButton.IsEnabled = true;
        ClearTokenButton.IsEnabled = true;
        TokenBox.IsEnabled = true;
        GitHubTokenStore.DeleteToken();
        GitHubClient.ForgetCached();
        TokenStatus.Text = T("No token stored. GitHub requests are limited to 60 per hour.");
    }

    private static int IndexOfInstallKind(string? kind) => GitHubInstallModes.Normalize(kind) switch
    {
        GitHubInstallModes.Portable => 1,
        GitHubInstallModes.SingleFile => 2,
        _ => 0,
    };

    private static string InstallKindAt(int index) => index switch
    {
        1 => GitHubInstallModes.Portable,
        2 => GitHubInstallModes.SingleFile,
        _ => GitHubInstallModes.Installer,
    };

    // Shows the install-location row and hides the installer-only silent switches for portable
    // folders and single-file programs, and labels the row for the selected mode.
    private void ApplyInstallKindUi()
    {
        bool local = GitHubInstallModes.IsLocal(_installKind);
        bool portable = _installKind == GitHubInstallModes.Portable;
        InstallPathPanel.IsVisible = local;
        SilentArgsPanel.IsVisible = !local;
        InstallPathLabel.Text = portable
            ? T("Install folder (the archive is extracted into this folder)")
            : T("Program file (.exe)");
        InstallPathBox.Watermark = portable ? @"D:\Apps\MyApp" : @"D:\Apps\MyApp.exe";
        InstallPathHint.Text = portable
            ? T("Point this to the folder that holds the program. New releases replace the files inside it; other files in the folder are left alone.")
            : T("Point this to the program's .exe. New releases replace that file. Close the program before updating.");
    }

    private async Task OnInstallKindChangedAsync()
    {
        if (_updating)
            return;
        string kind = InstallKindAt(InstallKindCombo.SelectedIndex);
        if (kind == _installKind)
            return;
        _installKind = kind;
        ApplyInstallKindUi();
        InvalidatePreview();
        if (GitHubBinding.TryParseRepository(RepoBox.Text?.Trim(), out _))
            await CheckAsync();
    }

    private async Task BrowseInstallPathAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
            return;
        try
        {
            if (_installKind == GitHubInstallModes.Portable)
            {
                IReadOnlyList<IStorageFolder> folders = await NativePickerTracker.Track(
                    top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                    {
                        AllowMultiple = false,
                        Title = T("Choose the portable app's folder"),
                    }));
                if (folders.Count > 0 && folders[0].TryGetLocalPath() is { Length: > 0 } folder)
                    InstallPathBox.Text = folder;
            }
            else
            {
                IReadOnlyList<IStorageFile> files = await NativePickerTracker.Track(
                    top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                    {
                        AllowMultiple = false,
                        Title = T("Choose the program's .exe"),
                        FileTypeFilter = [new FilePickerFileType(T("Programs")) { Patterns = ["*.exe"] }],
                    }));
                if (files.Count > 0 && files[0].TryGetLocalPath() is { Length: > 0 } file)
                    InstallPathBox.Text = file;
            }
        }
        catch (Exception ex)
        {
            CheckStatus.Text = ex.Message;
        }
    }

    private GitHubBinding BuildDraft(string repository)
    {
        InstalledAppInfo? app = SelectedApp();
        bool sameRepository = _editing is not null
            && string.Equals(_editing.Repository, repository, StringComparison.OrdinalIgnoreCase);
        GitHubBinding? existing = sameRepository ? _editing : null;
        bool autoMatched = existing?.AutoMatched
            ?? (_fromSuggestion && string.Equals(_suggestedRepository, repository, StringComparison.OrdinalIgnoreCase));
        bool local = GitHubInstallModes.IsLocal(_installKind);
        string fallbackName = repository.Split('/') is [_, var repoName, ..] && repoName.Length > 0 ? repoName : repository;
        return new GitHubBinding
        {
            Repository = repository,
            Name = existing is { Name.Length: > 0 } ? existing.Name : app?.DisplayName ?? fallbackName,
            UninstallKey = local ? null : app?.Key ?? existing?.UninstallKey,
            UninstallPerMachine = local ? null : app?.PerMachine ?? existing?.UninstallPerMachine,
            Publisher = app?.Publisher ?? existing?.Publisher,
            AssetPattern = _assetOverride,
            AssetPatternMode = _assetOverrideMode,
            AssetExtension = _assetExtension,
            Channel = PreReleaseCheck.IsChecked == true ? "pre-release" : "stable",
            AllowUnsigned = UnsignedCheck.IsChecked == true,
            InstallArguments = local ? null : NullIfEmpty(InstallArgsBox.Text),
            UninstallArguments = local ? null : NullIfEmpty(UninstallArgsBox.Text),
            Scope = local ? null : app is not null ? (app.PerMachine ? "machine" : "user") : existing?.Scope,
            InstallKind = local ? _installKind : null,
            InstallPath = local ? NullIfEmpty(InstallPathBox.Text) : null,
            AutoMatched = autoMatched,
            AddedAt = existing?.AddedAt ?? DateTimeOffset.UtcNow.ToString("O"),
        };
    }

    private static string PreviewSignature(GitHubBinding binding) =>
        $"{binding.Repository}|{binding.Channel}|{binding.Architecture}|{binding.AssetExtension}|{GitHubInstallModes.Normalize(binding.InstallKind)}";

    private async Task CheckAsync()
    {
        CancelAutoCheck();
        if (Manager is null)
        {
            CheckStatus.Text = T("GitHub Releases is not available.");
            return;
        }
        string input = RepoBox.Text?.Trim() ?? "";
        if (!GitHubBinding.TryParseRepository(input, out string repository))
        {
            CheckStatus.Text = T("Enter a GitHub repository address, such as https://github.com/owner/repo.");
            InvalidatePreview();
            return;
        }

        GitHubBinding draft = BuildDraft(repository);
        int sequence = ++_checkSequence;
        _inFlightChecks++;
        _preview = null;
        _previewSignature = null;
        _previewRule = null;
        PreviewPanel.IsVisible = false;
        CheckButton.IsEnabled = false;
        CheckStatus.Text = T("Checking {0}...", repository);
        try
        {
            GitHubBindingPreview preview = await Task.Run(() => Manager.Preview(draft, forceRefresh: true));
            if (sequence != _checkSequence)
                return; // a newer check, edit or option change superseded this answer
            _preview = preview;
            _previewRule = CurrentRuleKey();
            _previewSignature = PreviewSignature(draft);
            ShowPreview(preview);
        }
        catch (Exception ex)
        {
            if (sequence == _checkSequence)
                CheckStatus.Text = GitHubErrorText(ex);
        }
        finally
        {
            // The button is re-enabled by whichever check is still relevant, or as soon as no
            // check is in flight any more: an invalidated check never leaves it disabled.
            _inFlightChecks = Math.Max(0, _inFlightChecks - 1);
            if (sequence == _checkSequence || _inFlightChecks == 0)
                CheckButton.IsEnabled = true;
        }
    }

    private void ShowPreview(GitHubBindingPreview preview)
    {
        PreviewPanel.IsVisible = true;
        PreviewTitle.Text = preview.Info is { FullName.Length: > 0 } info ? info.FullName : preview.Repository;
        FillAssets(preview);
        UpdatePreviewSummary();
        UpdateAssetHint();
    }

    // Identifies the asset rule a preview was resolved with, so the dialog can tell whether the
    // user has changed the asset picker since.
    private string CurrentRuleKey() => $"{_assetOverride}\u001f{_assetOverrideMode}\u001f{_assetExtension}";

    // The asset the current rule selects from the previewed release, using the same rules the
    // feed applies (an explicit rule is fail-closed, no rule picks the automatic installer).
    private ReleaseAsset? EffectiveAsset(GitHubBindingPreview preview, bool ruleMatchesPreview)
    {
        if (ruleMatchesPreview)
            return preview.SelectedAsset;
        return AssetMatcher.Select(preview.AllAssets, new GitHubBinding
        {
            Repository = preview.Repository,
            Architecture = "auto",
            AssetPattern = _assetOverride,
            AssetPatternMode = _assetOverrideMode,
            AssetExtension = _assetExtension,
            InstallKind = _installKind,
        });
    }

    private void UpdatePreviewSummary()
    {
        if (_preview is not { } preview)
            return;
        List<string> lines = [];
        if (preview.Info?.Description is { Length: > 0 } description)
            lines.Add(description);
        if (preview.Error is { Length: > 0 } error)
        {
            lines.Add(error);
            CheckStatus.Text = error;
            PreviewSummary.Text = string.Join("\n", lines);
            return;
        }
        if (!preview.Ok)
        {
            PreviewSummary.Text = string.Join("\n", lines);
            return;
        }
        if (preview.TagName is { Length: > 0 } tag)
        {
            string published = preview.PublishedAt is { } at ? " · " + at.ToLocalTime().ToString("yyyy-MM-dd") : "";
            lines.Add(T("Latest release: {0} (version {1}){2}", tag, preview.Version ?? "", published));
            if (preview.Prerelease)
                lines.Add(T("This is a pre-release."));
        }

        bool ruleMatchesPreview = _previewRule == CurrentRuleKey();
        ReleaseAsset? selected = EffectiveAsset(preview, ruleMatchesPreview);
        string? problem;
        if (ruleMatchesPreview || preview.TagName is null || preview.AllAssets.Count == 0)
        {
            problem = preview.Problem;
        }
        else if (selected is null)
        {
            problem = !string.IsNullOrWhiteSpace(_assetOverride)
                ? T("No asset matches the pattern \"{0}\". Pick another one in the binding.", _assetOverride!)
                : !string.IsNullOrWhiteSpace(_assetExtension)
                    ? T("No asset with the extension {0} matches this computer. Pick another one in the binding.", _assetExtension!)
                    : T("No asset matches this computer. Pick one in the binding.");
        }
        else if (!AssetMatcher.IsAssetForMode(selected.Name, _installKind))
        {
            problem = GitHubInstallModes.Normalize(_installKind) switch
            {
                GitHubInstallModes.Portable => T("{0} is not a .zip archive. Pick a portable archive or switch how this app is installed.", selected.Name),
                GitHubInstallModes.SingleFile => T("{0} is not a standalone .exe program. Pick another asset or switch how this app is installed.", selected.Name),
                _ => T("{0} is not an .exe or .msi installer. Pick another asset or switch how this app is installed.", selected.Name),
            };
        }
        else
        {
            problem = null;
        }

        if (selected is { } asset)
            lines.Add(T("Selected asset: {0} ({1})", asset.Name, FormatSize(asset.Size)));
        if (preview.CachedFrom is { } cachedAt)
            lines.Add(T("GitHub could not be reached: showing cached data last updated {0}.", cachedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        if (problem is { Length: > 0 })
        {
            lines.Add(problem);
            CheckStatus.Text = problem;
        }
        else if (preview.CachedFrom is not null)
        {
            CheckStatus.Text = T("Offline: showing cached data.");
        }
        else
        {
            CheckStatus.Text = T("Ready to bind.");
        }
        PreviewSummary.Text = string.Join("\n", lines);
    }

    private void FillAssets(GitHubBindingPreview preview)
    {
        _updating = true;
        try
        {
            _previewAssets = preview.WindowsAssets;
            AssetCombo.Items.Clear();
            AssetCombo.Items.Add(T("Automatic (best match for this computer)"));
            string? rule = !string.IsNullOrWhiteSpace(_assetOverride) ? _assetOverride
                : !string.IsNullOrWhiteSpace(_assetExtension) ? _assetExtension
                : null;
            int index = 0;
            if (rule is not null && preview.SelectedAsset is { } selected)
            {
                for (int i = 0; i < _previewAssets.Count; i++)
                {
                    if (_previewAssets[i].Name.Equals(selected.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        index = i + 1;
                        break;
                    }
                }
            }
            _assetOptionOffset = 1;
            if (rule is not null && index == 0)
            {
                // The saved rule matches nothing in this release. Never show "Automatic" as if it
                // were selected: keep the rule visible and refuse to save it silently replaced.
                AssetCombo.Items.Add(T("Current rule (no matching asset in this release): {0}", rule));
                _assetOptionOffset = 2;
                index = 1;
            }
            foreach (ReleaseAsset asset in _previewAssets)
                AssetCombo.Items.Add($"{asset.Name} ({FormatSize(asset.Size)})");
            AssetCombo.SelectedIndex = index;
        }
        finally
        {
            _updating = false;
        }
    }

    private ReleaseAsset? AssetAt(int comboIndex)
    {
        int i = comboIndex - _assetOptionOffset;
        return i >= 0 && i < _previewAssets.Count ? _previewAssets[i] : null;
    }

    private void OnAssetChanged()
    {
        if (_updating)
            return;
        int index = AssetCombo.SelectedIndex;
        if (index == 0)
        {
            // The user explicitly went back to the automatic pick.
            _assetOverride = null;
            _assetOverrideMode = "exact";
            _assetExtension = null;
            _assetSelectionDirty = true;
        }
        else if (AssetAt(index) is { } asset)
        {
            // Remember the chosen variant as a stable rule (version digits become wildcards),
            // so the next release with a new version number keeps picking the same variant.
            _assetOverride = AssetMatcher.BuildStablePattern(asset.Name);
            _assetOverrideMode = "regex";
            _assetExtension = null;
            _assetSelectionDirty = true;
        }
        // Selecting the "current rule" placeholder keeps the existing rule untouched.
        UpdatePreviewSummary();
        UpdateAssetHint();
    }

    private void UpdateAssetHint()
    {
        if (_preview is not { } preview)
        {
            AssetHint.Text = "";
            return;
        }
        ReleaseAsset? selected = EffectiveAsset(preview, _previewRule == CurrentRuleKey());
        bool hasRule = !string.IsNullOrWhiteSpace(_assetOverride) || !string.IsNullOrWhiteSpace(_assetExtension);
        AssetHint.Text = selected is null
            ? hasRule
                ? T("The selected rule matches no asset in this release. Pick another one or check again.")
                : T("No asset is selected yet. Pick one above.")
            : GitHubInstallModes.Normalize(_installKind) switch
            {
                GitHubInstallModes.Portable => T("UniGetUI will download {0} ({1}) and extract it into the install folder.", selected.Name, FormatSize(selected.Size)),
                GitHubInstallModes.SingleFile => T("UniGetUI will download {0} ({1}) and replace the program file with it.", selected.Name, FormatSize(selected.Size)),
                _ => T("UniGetUI will download and run {0} ({1}).", selected.Name, FormatSize(selected.Size)),
            };
    }

    private async Task SearchRepositoriesAsync()
    {
        InstalledAppInfo? app = SelectedApp();
        string filter = AppFilterBox.Text?.Trim() ?? "";
        // Text the user typed in the filter box wins, so it can refine or replace the name of
        // the selected app. Otherwise search the app's name without its version and bitness.
        string query = filter.Length > 0 ? filter : GitHubDiscovery.SearchName(app?.DisplayName);
        if (query.Length == 0)
        {
            SearchStatus.Text = T("Choose an installed app first, or type part of its name in the filter box.");
            return;
        }
        int sequence = ++_searchSequence;
        SearchButton.IsEnabled = false;
        SearchResults.IsVisible = false;
        SearchResults.Children.Clear();
        SearchStatus.Text = T("Searching GitHub for {0}...", query);
        try
        {
            IReadOnlyList<GitHubRepoCandidate> results = await Task.Run(() => GitHubDiscovery.SearchRepositories(query));
            if (sequence != _searchSequence)
                return;
            FillSearchResults(results, query);
        }
        catch (Exception ex)
        {
            if (sequence == _searchSequence)
            {
                SearchResults.IsVisible = false;
                SearchResults.Children.Clear();
                SearchStatus.Text = GitHubErrorText(ex);
            }
        }
        finally
        {
            if (sequence == _searchSequence)
                SearchButton.IsEnabled = true;
        }
    }

    private void FillSearchResults(IReadOnlyList<GitHubRepoCandidate> results, string query)
    {
        SearchResults.Children.Clear();
        SearchResults.IsVisible = results.Count > 0;
        SearchStatus.Text = results.Count == 0
            ? T("No GitHub repositories matched \"{0}\".", query)
            : T("Pick the repository of this app among the {0} results.", results.Count);
        foreach (GitHubRepoCandidate candidate in results)
        {
            GitHubRepoCandidate captured = candidate;
            Button use = new() { Content = T("Use"), Classes = { "secondary-action" }, MinWidth = 70, VerticalAlignment = VerticalAlignment.Center };
            use.Click += async (_, _) =>
            {
                _fromSuggestion = false;
                _suggestedRepository = null;
                SearchResults.IsVisible = false;
                SearchResults.Children.Clear();
                SearchStatus.Text = "";
                SetRepositoryText("https://github.com/" + captured.FullName);
                ShowForm();
                await CheckAsync();
                ShowForm();
            };
            StackPanel text = new() { Spacing = 1 };
            string stars = $"★ {captured.Stars}";
            string summary = captured.Description is { Length: > 0 } description ? $"{stars} · {description}" : stars;
            text.Children.Add(new TextBlock { Text = captured.FullName, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            text.Children.Add(new TextBlock
            {
                Text = summary,
                FontSize = 12,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
            });
            Grid row = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            row.Children.Add(text);
            Grid.SetColumn(use, 1);
            row.Children.Add(use);
            SearchResults.Children.Add(row);
        }
    }

    private void ClearSearch()
    {
        _searchSequence++;
        SearchButton.IsEnabled = true;
        SearchResults.Children.Clear();
        SearchResults.IsVisible = false;
        SearchStatus.Text = "";
    }

    private async Task SaveAsync()
    {
        if (Manager is null)
            return;
        string input = RepoBox.Text?.Trim() ?? "";
        if (!GitHubBinding.TryParseRepository(input, out string repository))
        {
            CheckStatus.Text = T("Enter a GitHub repository address, such as https://github.com/owner/repo.");
            return;
        }
        GitHubBinding draft = BuildDraft(repository);
        if (_preview is null || !_preview.Ok || _preview.Error is not null
            || !string.Equals(_preview.Repository, repository, StringComparison.OrdinalIgnoreCase)
            || _previewSignature != PreviewSignature(draft))
        {
            CheckStatus.Text = T("Check the repository again before saving.");
            return;
        }
        bool sameRepository = _editing is not null
            && string.Equals(_editing.Repository, _preview.Repository, StringComparison.OrdinalIgnoreCase);
        bool localInstall = GitHubInstallModes.IsLocal(_installKind);
        if (localInstall)
        {
            string installPath = InstallPathBox.Text?.Trim() ?? "";
            if (installPath.Length == 0 || !Path.IsPathFullyQualified(installPath))
            {
                CheckStatus.Text = _installKind == GitHubInstallModes.Portable
                    ? T("Enter the full path of the folder the portable app lives in.")
                    : T("Enter the full path of the program's .exe file.");
                return;
            }
            if (_installKind == GitHubInstallModes.SingleFile && !installPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                CheckStatus.Text = T("A single-file program must be an .exe file.");
                return;
            }
        }
        else if (SelectedApp() is null && !(sameRepository && _editing!.UninstallKey is not null))
        {
            CheckStatus.Text = T("Choose the installed app this repository updates.");
            return;
        }

        if (!_assetSelectionDirty && _preview.Problem is { Length: > 0 } unresolved)
        {
            // A saved rule that no longer matches must never be replaced by the automatic pick
            // behind the user's back: choose another asset or Automatic explicitly first.
            CheckStatus.Text = T("{0} Pick another asset or choose Automatic before saving.", unresolved);
            return;
        }

        // Only an explicit change in the asset picker rewrites the rule; otherwise the draft keeps
        // the rule it was loaded with (including a hand-written AssetExtension).
        int selectedIndex = AssetCombo.SelectedIndex;
        ReleaseAsset? chosen = _assetSelectionDirty ? AssetAt(selectedIndex) : null;
        if (_assetSelectionDirty)
        {
            if (chosen is not null)
            {
                draft.AssetPattern = AssetMatcher.BuildStablePattern(chosen.Name);
                draft.AssetPatternMode = "regex";
                draft.AssetExtension = null;
            }
            else
            {
                draft.AssetPattern = null;
                draft.AssetPatternMode = "exact";
                draft.AssetExtension = null;
            }
        }

        // Resolve the final binding once more before saving: the repository must be readable,
        // the selection must still be installable, and a hand-picked asset must still resolve to
        // the exact variant the user chose (never silently fall back to another asset).
        SaveBindingButton.IsEnabled = false;
        try
        {
            GitHubBindingPreview fresh = await Task.Run(() => Manager.Preview(draft, forceRefresh: false));
            if (!fresh.Ok || fresh.Error is not null || fresh.Problem is not null || fresh.SelectedAsset is null)
            {
                _preview = fresh;
                _previewRule = CurrentRuleKey();
                _previewSignature = PreviewSignature(draft);
                ShowPreview(fresh);
                CheckStatus.Text = fresh.Error ?? fresh.Problem ?? T("The repository could not be resolved. Check it again.");
                return;
            }
            if (chosen is not null
                && !string.Equals(fresh.SelectedAsset.Name, chosen.Name, StringComparison.OrdinalIgnoreCase))
            {
                _preview = fresh;
                _previewRule = CurrentRuleKey();
                _previewSignature = PreviewSignature(draft);
                ShowPreview(fresh);
                CheckStatus.Text = T("The selected asset is not available in the latest release. Review the new selection before saving.");
                return;
            }
            GitHubBindingStore.Upsert(draft);
            if (!GitHubInstallModes.IsLocal(draft.InstallKind))
                GitHubLocalInstallStore.Remove(draft.PackageId);
            _bindingsChanged = true;
            Manager.NotifyBindingsChanged();
            ResetForm();
            await RefreshTrackedAsync();
            await RefreshSuggestionsAsync();
        }
        catch (Exception ex)
        {
            CheckStatus.Text = GitHubErrorText(ex);
        }
        finally
        {
            SaveBindingButton.IsEnabled = true;
        }
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string FormatSize(long bytes) => bytes >= 1048576
        ? $"{bytes / 1048576.0:0.0} MB"
        : $"{Math.Max(1, bytes / 1024)} KB";
}
