using System.Globalization;
using System.Text.Json.Serialization;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.Managers.InstallerFeeds;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

/// <summary>What the WinGet manifest of one installed package said about its GitHub repository.</summary>
public sealed class GitHubWinGetEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>The GitHub repository its installer URL points at, or null when it points elsewhere.</summary>
    [JsonPropertyName("repository")]
    public string? Repository { get; set; }

    [JsonPropertyName("checkedAt")]
    public string CheckedAt { get; set; } = "";
}

/// <summary>
/// Remembers, per WinGet package, which GitHub repository its manifest's installer URL names.
/// Reading WinGet manifests takes a moment, so the answer is kept on disk and only refreshed
/// once it is older than <see cref="Lifetime"/>.
/// </summary>
public static class GitHubWinGetCache
{
    private static readonly Lock Gate = new();

    public static TimeSpan Lifetime { get; set; } = TimeSpan.FromDays(7);

    internal static string? TestPathOverride { get; set; }

    public static string FilePath =>
        TestPathOverride ?? Path.Combine(CoreData.UniGetUIDataDirectory, "GitHubReleases", "winget-manifests.json");

    public static bool IsFresh(GitHubWinGetEntry entry, DateTimeOffset now) =>
        DateTimeOffset.TryParse(entry.CheckedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset checkedAt)
        && now - checkedAt <= Lifetime;

    public static IReadOnlyList<GitHubWinGetEntry> Load()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(FilePath))
                    return [];
                return FeedJson.Deserialize(File.ReadAllBytes(FilePath), GitHubJsonContext.Default.GitHubWinGetEntryArray) ?? [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                Logger.Warn($"Could not read the WinGet manifest cache at {FilePath}: {ex.Message}");
                return [];
            }
        }
    }

    public static void Save(IEnumerable<GitHubWinGetEntry> entries)
    {
        lock (Gate)
        {
            try
            {
                byte[] json = FeedJson.SerializeToUtf8Bytes(
                    entries.OrderBy(entry => entry.Id, StringComparer.OrdinalIgnoreCase).ToArray(),
                    GitHubJsonContext.Default.GitHubWinGetEntryArray);
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temporary, json);
                File.Move(temporary, FilePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warn($"Could not write the WinGet manifest cache at {FilePath}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Saves the given entries over the latest cache on disk, keeping the entries of other
    /// packages that were written after this scan read the cache.
    /// </summary>
    public static void Merge(IEnumerable<GitHubWinGetEntry> updates)
    {
        lock (Gate)
        {
            Dictionary<string, GitHubWinGetEntry> merged = Load()
                .ToDictionary(entry => entry.Id, StringComparer.OrdinalIgnoreCase);
            foreach (GitHubWinGetEntry entry in updates)
                merged[entry.Id] = entry;
            Save(merged.Values);
        }
    }
}
