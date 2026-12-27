using System.Text.Json.Serialization;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.Managers.InstallerFeeds;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

/// <summary>
/// How a binding installs its asset. An installer runs the release's .msi/.exe installer and the
/// app shows up in Apps and Features; a portable folder is a .zip archive extracted into a folder
/// the user picked; a single-file program is a standalone .exe copied over the user's own copy.
/// Portable folders and single-file programs are not registered with Windows, so their version is
/// remembered by UniGetUI itself.
/// </summary>
public static class GitHubInstallModes
{
    public const string Installer = "installer";
    public const string Portable = "portable";
    public const string SingleFile = "single-file";

    /// <summary>Maps null/unknown values to the default installer mode.</summary>
    public static string Normalize(string? mode) => (mode ?? "").Trim().ToLowerInvariant() switch
    {
        Portable => Portable,
        SingleFile => SingleFile,
        _ => Installer,
    };

    public static bool IsLocal(string? mode) => Normalize(mode) != Installer;
}

/// <summary>An installed portable folder or single-file program a binding tracks, as the manager sees it.</summary>
internal sealed record GitHubLocalInstallState(string InstalledVersion, string Path, string Mode);

/// <summary>
/// What UniGetUI installed for a portable folder or a single-file program: where it lives, which
/// file inside that folder is the program, and the release version it came from. Apps installed
/// this way have no Apps and Features entry to read a version from.
/// </summary>
public sealed class GitHubLocalInstall
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = GitHubInstallModes.Portable;

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    /// <summary>For a portable folder, the program's .exe relative to <see cref="Path"/>; for a single file, its file name.</summary>
    [JsonPropertyName("entry")]
    public string? Entry { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = "";
}

/// <summary>Reads and writes the local (non-installer) installs UniGetUI manages, in the GitHub Releases data folder.</summary>
public static class GitHubLocalInstallStore
{
    private static readonly Lock Gate = new();
    private static GitHubLocalInstall[]? _cache;

    internal static string? TestPathOverride { get; set; }

    public static string FilePath =>
        TestPathOverride ?? Path.Combine(CoreData.UniGetUIDataDirectory, "GitHubReleases", "local-installs.json");

    public static void Reload()
    {
        lock (Gate)
            _cache = null;
    }

    public static GitHubLocalInstall? Find(string packageId)
    {
        string id = packageId.Trim();
        lock (Gate)
            return Load().FirstOrDefault(install => string.Equals(install.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public static void Record(GitHubLocalInstall install)
    {
        lock (Gate)
        {
            List<GitHubLocalInstall> installs = Load().Where(existing =>
                !string.Equals(existing.Id, install.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            installs.Add(install);
            Write(installs);
        }
    }

    public static bool Remove(string packageId)
    {
        lock (Gate)
        {
            List<GitHubLocalInstall> installs = Load().ToList();
            int removed = installs.RemoveAll(existing =>
                string.Equals(existing.Id, packageId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
                return false;
            Write(installs);
            return true;
        }
    }

    private static GitHubLocalInstall[] Load()
    {
        lock (Gate)
            return _cache ??= Read();
    }

    private static GitHubLocalInstall[] Read()
    {
        try
        {
            if (!File.Exists(FilePath))
                return [];
            return FeedJson.Deserialize(File.ReadAllBytes(FilePath), GitHubJsonContext.Default.GitHubLocalInstallArray) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Logger.Warn($"Could not read the local GitHub installs at {FilePath}: {ex.Message}");
            return [];
        }
    }

    private static void Write(List<GitHubLocalInstall> installs)
    {
        byte[] json = FeedJson.SerializeToUtf8Bytes(
            installs.OrderBy(install => install.Id, StringComparer.OrdinalIgnoreCase).ToArray(),
            GitHubJsonContext.Default.GitHubLocalInstallArray);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temporary, json);
        File.Move(temporary, FilePath, overwrite: true);
        _cache = installs.ToArray();
    }
}
