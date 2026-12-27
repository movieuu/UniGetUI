using System.Text.Json.Serialization;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.Managers.InstallerFeeds;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

/// <summary>
/// One tracked GitHub repository, bound to the app it updates. A binding is the unit the user
/// manages: the repository it follows, the installed app it belongs to, and the optional
/// overrides for asset selection, channel, signature checks and silent switches.
/// </summary>
public sealed class GitHubBinding
{
    [JsonPropertyName("repository")]
    public string Repository { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("uninstallKey")]
    public string? UninstallKey { get; set; }

    [JsonPropertyName("uninstallPerMachine")]
    public bool? UninstallPerMachine { get; set; }

    [JsonPropertyName("publisher")]
    public string? Publisher { get; set; }

    [JsonPropertyName("assetPattern")]
    public string? AssetPattern { get; set; }

    [JsonPropertyName("assetPatternMode")]
    public string AssetPatternMode { get; set; } = "exact";

    [JsonPropertyName("assetExtension")]
    public string? AssetExtension { get; set; }

    [JsonPropertyName("architecture")]
    public string Architecture { get; set; } = "auto";

    [JsonPropertyName("channel")]
    public string Channel { get; set; } = "stable";

    [JsonPropertyName("allowUnsigned")]
    public bool AllowUnsigned { get; set; }

    [JsonPropertyName("installArguments")]
    public string? InstallArguments { get; set; }

    [JsonPropertyName("uninstallArguments")]
    public string? UninstallArguments { get; set; }

    [JsonPropertyName("scope")]
    public string? Scope { get; set; }

    /// <summary>
    /// How the asset is installed: null/"installer" runs the .msi/.exe installer, "portable"
    /// extracts a .zip archive into <see cref="InstallPath"/>, "single-file" copies a standalone
    /// .exe over <see cref="InstallPath"/>.
    /// </summary>
    [JsonPropertyName("installKind")]
    public string? InstallKind { get; set; }

    /// <summary>Target folder (portable) or target .exe path (single-file); ignored for installers.</summary>
    [JsonPropertyName("installPath")]
    public string? InstallPath { get; set; }

    [JsonPropertyName("autoMatched")]
    public bool AutoMatched { get; set; }

    [JsonPropertyName("addedAt")]
    public string? AddedAt { get; set; }

    /// <summary>The package id UniGetUI shows: the repository, lowercased.</summary>
    [JsonIgnore]
    public string PackageId => Repository.Trim().ToLowerInvariant();

    /// <summary>Whether this binding updates a portable folder or a single-file program instead of running an installer.</summary>
    [JsonIgnore]
    public bool IsLocalInstall => GitHubInstallModes.IsLocal(InstallKind);

    [JsonIgnore]
    public string Owner => Repository.Split('/') is [var owner, _, ..] ? owner : "";

    [JsonIgnore]
    public string RepoName => Repository.Split('/') is [_, var name, ..] ? name : "";

    /// <summary>Parses "owner/repo", "https://github.com/owner/repo" and their .git / trailing-path forms.</summary>
    public static bool TryParseRepository(string? input, out string repository)
    {
        repository = "";
        string text = (input ?? "").Trim();
        if (text.Length == 0)
            return false;
        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri))
                return false;
            if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && !uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase))
                return false;
            text = uri.AbsolutePath;
        }
        string[] parts = text.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0 && (parts[0].Equals("github.com", StringComparison.OrdinalIgnoreCase) || parts[0].Equals("www.github.com", StringComparison.OrdinalIgnoreCase)))
            parts = parts[1..];
        if (parts.Length < 2)
            return false;
        string owner = parts[0].Trim();
        string repo = parts[1].Trim();
        if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            repo = repo[..^4];
        if (!IsValidSegment(owner) || !IsValidSegment(repo))
            return false;
        repository = $"{owner}/{repo}";
        return true;
    }

    private static bool IsValidSegment(string value) =>
        value.Length > 0
        && value.Length <= 100
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}

/// <summary>Reads and writes the tracked repositories from a JSON file in UniGetUI's data directory.</summary>
public static class GitHubBindingStore
{
    private static readonly Lock Gate = new();
    private static GitHubBinding[]? _cache;

    internal static string? TestPathOverride { get; set; }

    public static string FilePath =>
        TestPathOverride ?? Path.Combine(CoreData.UniGetUIDataDirectory, "GitHubReleases", "bindings.json");

    public static IReadOnlyList<GitHubBinding> Load()
    {
        lock (Gate)
            return _cache ??= Read();
    }

    public static void Reload()
    {
        lock (Gate)
            _cache = null;
    }

    public static GitHubBinding? FindByPackageId(string packageId)
    {
        string id = packageId.Trim();
        return Load().FirstOrDefault(binding => string.Equals(binding.PackageId, id, StringComparison.OrdinalIgnoreCase));
    }

    public static GitHubBinding? FindByRepository(string repository) =>
        Load().FirstOrDefault(binding => string.Equals(binding.Repository, repository.Trim(), StringComparison.OrdinalIgnoreCase));

    public static void Upsert(GitHubBinding binding)
    {
        lock (Gate)
        {
            List<GitHubBinding> bindings = (Read()).Where(existing =>
                !string.Equals(existing.PackageId, binding.PackageId, StringComparison.OrdinalIgnoreCase)).ToList();
            bindings.Add(binding);
            Write(bindings);
        }
    }

    public static bool Remove(string packageId)
    {
        lock (Gate)
        {
            List<GitHubBinding> bindings = Read().ToList();
            int removed = bindings.RemoveAll(existing =>
                string.Equals(existing.PackageId, packageId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
                return false;
            Write(bindings);
            return true;
        }
    }

    public static void ReplaceAll(IEnumerable<GitHubBinding> bindings)
    {
        lock (Gate)
            Write(bindings.ToList());
    }

    private static GitHubBinding[] Read()
    {
        try
        {
            if (!File.Exists(FilePath))
                return [];
            return FeedJson.Deserialize(File.ReadAllBytes(FilePath), GitHubJsonContext.Default.GitHubBindingArray) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Logger.Warn($"Could not read the GitHub bindings at {FilePath}: {ex.Message}");
            return [];
        }
    }

    private static void Write(List<GitHubBinding> bindings)
    {
        byte[] json = FeedJson.SerializeToUtf8Bytes(
            bindings.OrderBy(binding => binding.Repository, StringComparer.OrdinalIgnoreCase).ToArray(),
            GitHubJsonContext.Default.GitHubBindingArray);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temporary, json);
        File.Move(temporary, FilePath, overwrite: true);
        _cache = bindings.ToArray();
    }
}

/// <summary>
/// The optional GitHub personal access token. It is kept in the Windows Credential Manager under
/// its own resource name, separate from the GitHub sign-in UniGetUI uses for cloud backups.
/// </summary>
public static class GitHubTokenStore
{
    private const string ResourceName = "UniGetUI/GitHubReleasesToken";
    private static readonly string UserName = Environment.UserName;

    public static string? GetToken()
    {
        string? token = CoreCredentialStore.GetSecret(ResourceName, UserName);
        return string.IsNullOrWhiteSpace(token) ? null : token.Trim();
    }

    public static void StoreToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            DeleteToken();
            return;
        }
        CoreCredentialStore.SetSecret(ResourceName, UserName, token.Trim());
    }

    public static void DeleteToken() => CoreCredentialStore.DeleteSecret(ResourceName, UserName);
}
