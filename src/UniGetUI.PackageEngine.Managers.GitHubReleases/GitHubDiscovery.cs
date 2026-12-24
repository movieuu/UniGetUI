using System.Text.Json;
using Microsoft.Win32;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager;

/// <summary>An app in Apps and Features that a GitHub repository can be bound to.</summary>
public sealed record InstalledAppInfo(
    string Key,
    bool PerMachine,
    string DisplayName,
    string? DisplayVersion,
    string? Publisher,
    string? InstallLocation,
    string? InfoUrl,
    string? UpdateUrl);

/// <summary>An installed app whose WinGet manifest or publisher information points at a GitHub repository.</summary>
public sealed record GitHubSuggestion(InstalledAppInfo App, string Repository, string Source = GitHubDiscovery.PublisherSource);

/// <summary>A repository returned by a GitHub search, shown as a candidate to bind.</summary>
public sealed record GitHubRepoCandidate(
    string FullName,
    string? Description,
    int Stars,
    string? Owner,
    string? AvatarUrl,
    string? HtmlUrl,
    DateTimeOffset? PushedAt);

/// <summary>
/// Finds the GitHub repositories of the apps installed on this computer. The automatic
/// suggestions only use links the app itself registered in Apps and Features or that its WinGet
/// manifest declares as installer URL, so they do not guess; a name search against GitHub is
/// offered as a manual step.
/// </summary>
public static class GitHubDiscovery
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>The suggestion came from a github.com link in the app's own publisher information.</summary>
    public const string PublisherSource = "publisher";

    /// <summary>The suggestion came from the installer URL of the app's WinGet manifest.</summary>
    public const string WinGetSource = "winget";

    /// <summary>Identifies an installed app by its uninstall key within its scope.</summary>
    public static string AppId(InstalledAppInfo app) => AppId(app.Key, app.PerMachine);

    public static string AppId(string key, bool perMachine) =>
        $"{(perMachine ? "machine" : "user")}|{key.ToLowerInvariant()}";

    public static IReadOnlyList<InstalledAppInfo> ListInstalledApps()
    {
        List<InstalledAppInfo> apps = [];
        foreach (ArpEntry entry in ArpEntries.Read())
        {
            if (entry.Hidden || string.IsNullOrWhiteSpace(entry.DisplayName))
                continue;
            (string? infoUrl, string? updateUrl) = ReadLinks(entry);
            apps.Add(new InstalledAppInfo(
                entry.Key,
                entry.PerMachine,
                entry.DisplayName.Trim(),
                entry.DisplayVersion,
                entry.Publisher,
                entry.InstallLocation,
                infoUrl,
                updateUrl));
        }
        return apps.OrderBy(app => app.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    /// <summary>
    /// Installed apps that are not bound yet and whose WinGet manifest or publisher information
    /// points at a github.com repository. The manifest's installer URL comes first: it names the
    /// repository the package actually ships from, which is more specific than a homepage link.
    /// </summary>
    public static IReadOnlyList<GitHubSuggestion> SuggestBindings(
        IReadOnlyDictionary<string, string>? manifestRepositories = null)
    {
        IReadOnlyList<GitHubBinding> existing = GitHubBindingStore.Load();
        HashSet<string> boundRepositories = existing
            .Select(binding => binding.PackageId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // An uninstall key only identifies an app within its scope: HKCU and HKLM can hold
        // different apps under the same subkey name.
        HashSet<string> boundKeysAnyScope = existing
            .Where(binding => !string.IsNullOrWhiteSpace(binding.UninstallKey) && binding.UninstallPerMachine is null)
            .Select(binding => binding.UninstallKey!.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
        HashSet<(string Key, bool PerMachine)> boundApps = existing
            .Where(binding => !string.IsNullOrWhiteSpace(binding.UninstallKey) && binding.UninstallPerMachine is not null)
            .Select(binding => (binding.UninstallKey!.ToLowerInvariant(), binding.UninstallPerMachine!.Value))
            .ToHashSet();

        List<GitHubSuggestion> suggestions = [];
        foreach (InstalledAppInfo app in ListInstalledApps())
        {
            string key = app.Key.ToLowerInvariant();
            if (boundKeysAnyScope.Contains(key) || boundApps.Contains((key, app.PerMachine)))
                continue;
            if (manifestRepositories is not null
                && manifestRepositories.TryGetValue(AppId(app), out string? manifestRepository)
                && GitHubBinding.TryParseRepository(manifestRepository, out string manifestRepo))
            {
                if (boundRepositories.Contains(manifestRepo.ToLowerInvariant()))
                    continue;
                suggestions.Add(new GitHubSuggestion(app, manifestRepo, WinGetSource));
                continue;
            }
            foreach (string? url in new[] { app.InfoUrl, app.UpdateUrl })
            {
                if (!TryExtractRepository(url, out string repository))
                    continue;
                if (boundRepositories.Contains(repository.ToLowerInvariant()))
                    break;
                suggestions.Add(new GitHubSuggestion(app, repository, PublisherSource));
                break;
            }
        }
        return suggestions;
    }

    /// <summary>The first GitHub repository named by any of the given URLs, or null.</summary>
    public static string? FindRepository(IEnumerable<string?> urls)
    {
        foreach (string? url in urls)
        {
            if (TryExtractRepository(url, out string repository))
                return repository;
        }
        return null;
    }

    public static bool TryExtractRepository(string? url, out string repository)
    {
        repository = "";
        if (string.IsNullOrWhiteSpace(url) || !url.Contains("github.com/", StringComparison.OrdinalIgnoreCase))
            return false;
        return GitHubBinding.TryParseRepository(url, out repository);
    }

    /// <summary>Searches GitHub repositories by name, most starred first, for the user to pick from.</summary>
    public static IReadOnlyList<GitHubRepoCandidate> SearchRepositories(string appName, int limit = 10)
    {
        string name = appName.Trim();
        if (name.Length == 0)
            return [];
        string query = name.Contains(' ') ? $"\"{name}\" in:name" : $"{name} in:name";
        try
        {
            return GitHubClient.SearchRepositories(query, limit)
                .Select(item => new GitHubRepoCandidate(
                    item.FullName,
                    item.Description,
                    item.StargazersCount,
                    item.Owner?.Login,
                    item.Owner?.AvatarUrl,
                    item.HtmlUrl,
                    item.PushedAt))
                .ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warn($"Could not search GitHub for {name}: {ex.Message}");
            throw;
        }
    }

    private static (string? InfoUrl, string? UpdateUrl) ReadLinks(ArpEntry entry)
    {
        if (entry.Location is not ArpInstalledEntry location)
            return (null, null);
        try
        {
            RegistryHive hive = location.Hive == ArpHive.Machine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
            RegistryView view = location.View == ArpView.Registry64 ? RegistryView.Registry64 : RegistryView.Registry32;
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? key = baseKey.OpenSubKey(UninstallKey + "\\" + location.Key);
            return (Text(key, "URLInfoAbout"), Text(key, "URLUpdateInfo"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return (null, null);
        }
    }

    private static string? Text(RegistryKey? key, string name) =>
        key?.GetValue(name) is string value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
