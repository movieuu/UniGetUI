using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

namespace UniGetUI.Avalonia.Views.DialogPages;

/// <summary>
/// Manages the GitHub repositories UniGetUI follows: binds an installed app to a repository,
/// picks the release asset, adjusts channel and silent switches, and stores the optional token.
/// </summary>
public partial class GitHubReleasesDialog : ImmersiveDialog
{
    private static GitHubReleases? Manager => PEInterface.GitHubReleases;

    private IReadOnlyList<InstalledAppInfo> _apps = [];
    private IReadOnlyList<InstalledAppInfo> _visibleApps = [];
    private GitHubBinding? _editing;
    private GitHubBindingPreview? _preview;
    private IReadOnlyList<ReleaseAsset> _previewAssets = [];
    private string? _assetOverride;
    private bool _updating;
    private bool _loadedOnce;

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

    private void ApplyLabels()
    {
        Title = T("GitHub Releases");
        IntroText.Text = T("Track apps from the GitHub releases of their repositories. Bind an installed app to its repository; UniGetUI then picks the Windows installer of each new release and installs it like any other update.");

        TokenHeading.Text = T("GitHub access token (optional)");
        TokenHint.Text = T("Without a token GitHub allows 60 requests per hour; a fine-grained token with read-only access to public repositories raises the limit to 5000. The token is kept in Windows Credential Manager.");
        SaveTokenButton.Content = T("Save token");
        ClearTokenButton.Content = T("Remove token");

        SuggestedHeading.Text = T("Detected from installed apps");
        SuggestedHint.Text = T("These installed apps link to a GitHub repository in their own publisher information. Review the address before binding.");
        SuggestedEmpty.Text = T("No installed app links to a GitHub repository.");

        TrackedHeading.Text = T("Tracked repositories");
        TrackedEmpty.Text = T("No repositories are tracked yet. Bind one below.");

        AppLabel.Text = T("Installed app");
        AppFilterBox.Watermark = T("Filter installed apps");
        RepoLabel.Text = T("GitHub repository");
        RepoBox.Watermark = "https://github.com/owner/repo";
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
        SaveTokenButton.Click += (_, _) => SaveToken();
        ClearTokenButton.Click += (_, _) => ClearToken();
        AppFilterBox.TextChanged += (_, _) =>
        {
            if (!_updating)
                FillApps();
        };
        RepoBox.TextChanged += (_, _) => OnRepositoryEdited();
        CheckButton.Click += async (_, _) => await CheckAsync();
        AssetCombo.SelectionChanged += (_, _) => OnAssetChanged();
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
        IReadOnlyList<GitHubSuggestion> suggestions;
        try
        {
            suggestions = await Task.Run(GitHubDiscovery.SuggestBindings);
        }
        catch (Exception ex)
        {
            suggestions = [];
            SuggestedEmpty.Text = ex.Message;
        }
        FillSuggestions(suggestions);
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
            statuses = bindings.Select(_ => new GitHubBindingStatus(null, null, false, ex.Message, null)).ToArray();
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
        parts.Add(status.InstalledVersion is { Length: > 0 } installed
            ? T("Installed version: {0}", installed)
            : T("Not found in Apps and Features"));
        if (status.LatestVersion is { Length: > 0 } latest)
            parts.Add(T("Latest release: {0}", latest));
        if (status.HasUpdate)
            parts.Add(T("An update is available"));
        if (status.Problem is { Length: > 0 } problem)
            parts.Add(problem);
        if (binding.AssetPattern is { Length: > 0 } pattern)
            parts.Add(T("Asset: {0}", pattern));
        if (binding.Channel == "pre-release")
            parts.Add(T("Includes pre-releases"));
        if (binding.AllowUnsigned)
            parts.Add(T("Unsigned installers allowed"));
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
            await CheckAsync();
        };
        Button remove = new() { Content = T("Remove"), Classes = { "secondary-action" }, MinWidth = 70 };
        remove.Click += async (_, _) =>
        {
            GitHubBindingStore.Remove(binding.PackageId);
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
        SuggestedList.Children.Clear();
        SuggestedEmpty.IsVisible = suggestions.Count == 0;
        foreach (GitHubSuggestion suggestion in suggestions)
        {
            GitHubSuggestion captured = suggestion;
            Button bind = new() { Content = T("Bind"), Classes = { "secondary-action" }, MinWidth = 80, VerticalAlignment = VerticalAlignment.Center };
            bind.Click += async (_, _) =>
            {
                SelectApp(captured.App);
                RepoBox.Text = "https://github.com/" + captured.Repository;
                await CheckAsync();
            };
            Grid row = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            row.Children.Add(new TextBlock
            {
                Text = $"{captured.App.DisplayName} — {captured.Repository}",
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
            });
            Grid.SetColumn(bind, 1);
            row.Children.Add(bind);
            SuggestedList.Children.Add(row);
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

    private void SelectApp(InstalledAppInfo app)
    {
        AppFilterBox.Text = "";
        FillApps();
        for (int i = 0; i < _visibleApps.Count; i++)
        {
            if (string.Equals(_visibleApps[i].Key, app.Key, StringComparison.OrdinalIgnoreCase))
            {
                AppCombo.SelectedIndex = i;
                return;
            }
        }
    }

    private void LoadIntoForm(GitHubBinding binding)
    {
        _editing = binding;
        _assetOverride = binding.AssetPattern;
        AppFilterBox.Text = "";
        FillApps();
        if (binding.UninstallKey is { Length: > 0 } key)
        {
            for (int i = 0; i < _visibleApps.Count; i++)
            {
                if (string.Equals(_visibleApps[i].Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    AppCombo.SelectedIndex = i;
                    break;
                }
            }
        }
        RepoBox.Text = "https://github.com/" + binding.Repository;
        PreReleaseCheck.IsChecked = binding.Channel == "pre-release";
        UnsignedCheck.IsChecked = binding.AllowUnsigned;
        InstallArgsBox.Text = binding.InstallArguments ?? "";
        UninstallArgsBox.Text = binding.UninstallArguments ?? "";
        FormHeading.Text = T("Edit binding");
        SaveBindingButton.Content = T("Save changes");
    }

    private void ResetForm()
    {
        _editing = null;
        _preview = null;
        _assetOverride = null;
        _updating = true;
        try
        {
            AppFilterBox.Text = "";
            RepoBox.Text = "";
        }
        finally
        {
            _updating = false;
        }
        AppCombo.SelectedIndex = -1;
        PreReleaseCheck.IsChecked = false;
        UnsignedCheck.IsChecked = false;
        InstallArgsBox.Text = "";
        UninstallArgsBox.Text = "";
        PreviewPanel.IsVisible = false;
        CheckStatus.Text = "";
        FormHeading.Text = T("Bind a repository to an installed app");
        SaveBindingButton.Content = T("Save binding");
    }

    private void OnRepositoryEdited()
    {
        if (_updating)
            return;
        string input = RepoBox.Text?.Trim() ?? "";
        bool valid = GitHubBinding.TryParseRepository(input, out string repository);
        if (_preview is not null && (!valid || !string.Equals(repository, _preview.Repository, StringComparison.OrdinalIgnoreCase)))
        {
            _preview = null;
            _assetOverride = null;
            PreviewPanel.IsVisible = false;
            CheckStatus.Text = "";
        }
        if (_editing is not null && (!valid || !string.Equals(repository, _editing.Repository, StringComparison.OrdinalIgnoreCase)))
        {
            _editing = null;
            FormHeading.Text = T("Bind a repository to an installed app");
            SaveBindingButton.Content = T("Save binding");
        }
    }

    private void SaveToken()
    {
        string? token = TokenBox.Text?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            TokenStatus.Text = T("Paste a token first.");
            return;
        }
        GitHubTokenStore.StoreToken(token);
        TokenBox.Text = "";
        GitHubClient.ForgetCached();
        TokenStatus.Text = GitHubTokenStore.GetToken() is null
            ? T("The token could not be stored.")
            : T("Token saved in Windows Credential Manager.");
    }

    private void ClearToken()
    {
        GitHubTokenStore.DeleteToken();
        GitHubClient.ForgetCached();
        TokenStatus.Text = T("No token stored. GitHub requests are limited to 60 per hour.");
    }

    private GitHubBinding BuildDraft(string repository)
    {
        InstalledAppInfo? app = SelectedApp();
        bool sameRepository = _editing is not null
            && string.Equals(_editing.Repository, repository, StringComparison.OrdinalIgnoreCase);
        GitHubBinding? existing = sameRepository ? _editing : null;
        return new GitHubBinding
        {
            Repository = repository,
            Name = existing is { Name.Length: > 0 } ? existing.Name : app?.DisplayName ?? repository,
            UninstallKey = app?.Key ?? existing?.UninstallKey,
            UninstallPerMachine = app?.PerMachine ?? existing?.UninstallPerMachine,
            Publisher = app?.Publisher ?? existing?.Publisher,
            AssetPattern = _assetOverride,
            AssetPatternMode = "exact",
            Channel = PreReleaseCheck.IsChecked == true ? "pre-release" : "stable",
            AllowUnsigned = UnsignedCheck.IsChecked == true,
            InstallArguments = NullIfEmpty(InstallArgsBox.Text),
            UninstallArguments = NullIfEmpty(UninstallArgsBox.Text),
            Scope = existing?.Scope,
            AutoMatched = existing?.AutoMatched ?? false,
            AddedAt = existing?.AddedAt ?? DateTimeOffset.UtcNow.ToString("O"),
        };
    }

    private async Task CheckAsync()
    {
        if (Manager is null)
        {
            CheckStatus.Text = T("GitHub Releases is not available.");
            return;
        }
        string input = RepoBox.Text?.Trim() ?? "";
        if (!GitHubBinding.TryParseRepository(input, out string repository))
        {
            CheckStatus.Text = T("Enter a GitHub repository address, such as https://github.com/owner/repo.");
            PreviewPanel.IsVisible = false;
            _preview = null;
            return;
        }

        GitHubBinding draft = BuildDraft(repository);
        _preview = null;
        PreviewPanel.IsVisible = false;
        CheckButton.IsEnabled = false;
        CheckStatus.Text = T("Checking {0}...", repository);
        try
        {
            GitHubBindingPreview preview = await Task.Run(() => Manager.Preview(draft, forceRefresh: true));
            _preview = preview;
            ShowPreview(preview);
        }
        catch (Exception ex)
        {
            CheckStatus.Text = ex.Message;
        }
        finally
        {
            CheckButton.IsEnabled = true;
        }
    }

    private void ShowPreview(GitHubBindingPreview preview)
    {
        PreviewPanel.IsVisible = true;
        PreviewTitle.Text = preview.Info is { FullName.Length: > 0 } info ? info.FullName : preview.Repository;

        List<string> lines = [];
        if (preview.Info?.Description is { Length: > 0 } description)
            lines.Add(description);
        if (preview.Error is { Length: > 0 } error)
        {
            lines.Add(error);
            CheckStatus.Text = error;
        }
        else if (preview.Ok)
        {
            if (preview.TagName is { Length: > 0 } tag)
            {
                string published = preview.PublishedAt is { } at ? " · " + at.ToLocalTime().ToString("yyyy-MM-dd") : "";
                lines.Add(T("Latest release: {0} (version {1}){2}", tag, preview.Version ?? "", published));
                if (preview.Prerelease)
                    lines.Add(T("This is a pre-release."));
            }
            if (preview.SelectedAsset is { } selected)
                lines.Add(T("Selected asset: {0} ({1})", selected.Name, FormatSize(selected.Size)));
            if (preview.Problem is { Length: > 0 } problem)
            {
                lines.Add(problem);
                CheckStatus.Text = problem;
            }
            else
            {
                CheckStatus.Text = T("Ready to bind.");
            }
        }
        PreviewSummary.Text = string.Join("\n", lines);
        FillAssets(preview);
        UpdateAssetHint();
    }

    private void FillAssets(GitHubBindingPreview preview)
    {
        _updating = true;
        try
        {
            _previewAssets = preview.WindowsAssets;
            AssetCombo.Items.Clear();
            AssetCombo.Items.Add(T("Automatic (best match for this computer)"));
            foreach (ReleaseAsset asset in _previewAssets)
                AssetCombo.Items.Add($"{asset.Name} ({FormatSize(asset.Size)})");
            int index = 0;
            if (_assetOverride is { Length: > 0 } name)
            {
                for (int i = 0; i < _previewAssets.Count; i++)
                {
                    if (_previewAssets[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        index = i + 1;
                        break;
                    }
                }
            }
            AssetCombo.SelectedIndex = index;
        }
        finally
        {
            _updating = false;
        }
    }

    private void OnAssetChanged()
    {
        if (_updating)
            return;
        _assetOverride = AssetCombo.SelectedIndex > 0 && AssetCombo.SelectedIndex - 1 < _previewAssets.Count
            ? _previewAssets[AssetCombo.SelectedIndex - 1].Name
            : null;
        UpdateAssetHint();
    }

    private void UpdateAssetHint()
    {
        if (_preview is null)
        {
            AssetHint.Text = "";
            return;
        }
        ReleaseAsset? selected = _assetOverride is { Length: > 0 } name
            ? _previewAssets.FirstOrDefault(asset => asset.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            : _preview.SelectedAsset;
        AssetHint.Text = selected is null
            ? T("No asset is selected yet. Pick one above.")
            : T("UniGetUI will download and run {0} ({1}).", selected.Name, FormatSize(selected.Size));
    }

    private async Task SaveAsync()
    {
        if (Manager is null)
            return;
        if (_preview is null || !_preview.Ok)
        {
            CheckStatus.Text = T("Check the repository before saving.");
            return;
        }
        bool sameRepository = _editing is not null
            && string.Equals(_editing.Repository, _preview.Repository, StringComparison.OrdinalIgnoreCase);
        if (SelectedApp() is null && !(sameRepository && _editing!.UninstallKey is not null))
        {
            CheckStatus.Text = T("Choose the installed app this repository updates.");
            return;
        }

        GitHubBinding binding = BuildDraft(_preview.Repository);
        binding.AssetPattern = AssetCombo.SelectedIndex > 0 && AssetCombo.SelectedIndex - 1 < _previewAssets.Count
            ? _previewAssets[AssetCombo.SelectedIndex - 1].Name
            : null;
        binding.AssetPatternMode = "exact";
        GitHubBindingStore.Upsert(binding);
        Manager.NotifyBindingsChanged();
        ResetForm();
        await RefreshTrackedAsync();
        await RefreshSuggestionsAsync();
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string FormatSize(long bytes) => bytes >= 1048576
        ? $"{bytes / 1048576.0:0.0} MB"
        : $"{Math.Max(1, bytes / 1024)} KB";
}
