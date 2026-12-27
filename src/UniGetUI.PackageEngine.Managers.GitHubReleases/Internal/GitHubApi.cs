using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

public sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")]
    public string TagName { get; set; } = "";

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("assets")]
    public GitHubAsset[] Assets { get; set; } = [];
}

public sealed class GitHubAsset
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("browser_download_url")]
    public string BrowserDownloadUrl { get; set; } = "";

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("digest")]
    public string? Digest { get; set; }

    [JsonPropertyName("content_type")]
    public string? ContentType { get; set; }

    /// <summary>The SHA-256 GitHub computed for the asset, when it publishes one ("sha256:...").</summary>
    [JsonIgnore]
    public string? Sha256 =>
        Digest is { } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? digest["sha256:".Length..].Trim().ToLowerInvariant()
            : null;
}

public sealed class GitHubRepoInfo
{
    [JsonPropertyName("full_name")]
    public string FullName { get; set; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("default_branch")]
    public string? DefaultBranch { get; set; }

    [JsonPropertyName("pushed_at")]
    public DateTimeOffset? PushedAt { get; set; }

    [JsonPropertyName("stargazers_count")]
    public int StargazersCount { get; set; }

    [JsonPropertyName("private")]
    public bool Private { get; set; }

    [JsonPropertyName("owner")]
    public GitHubOwner? Owner { get; set; }
}

public sealed class GitHubOwner
{
    [JsonPropertyName("login")]
    public string? Login { get; set; }

    [JsonPropertyName("avatar_url")]
    public string? AvatarUrl { get; set; }
}

public sealed class GitHubSearchResults
{
    [JsonPropertyName("items")]
    public GitHubRepoInfo[] Items { get; set; } = [];
}

public sealed class GitHubUser
{
    [JsonPropertyName("login")]
    public string? Login { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GitHubBinding[]))]
[JsonSerializable(typeof(GitHubLocalInstall[]))]
[JsonSerializable(typeof(GitHubWinGetEntry[]))]
[JsonSerializable(typeof(GitHubRelease[]))]
[JsonSerializable(typeof(GitHubRepoInfo))]
[JsonSerializable(typeof(GitHubSearchResults))]
[JsonSerializable(typeof(GitHubUser))]
internal partial class GitHubJsonContext : JsonSerializerContext;

public sealed class GitHubNotFoundException(string message) : Exception(message);

public sealed class GitHubAuthenticationException(string message) : Exception(message);

public sealed class GitHubRateLimitException(string message, DateTimeOffset? resetAt, bool authenticated = false) : Exception(message)
{
    public DateTimeOffset? ResetAt { get; } = resetAt;

    /// <summary>Whether the request that hit the limit carried a token.</summary>
    public bool Authenticated { get; } = authenticated;
}

public sealed class GitHubHttpException(int statusCode, string? reason)
    : Exception($"GitHub answered {statusCode} {reason}.")
{
    public int StatusCode { get; } = statusCode;

    public string? Reason { get; } = reason;
}

/// <summary>
/// The releases of a repository together with where they came from: <see cref="Stale"/> is true
/// when GitHub could not be reached and the last known list was reused, and <see cref="FetchedAt"/>
/// is when that list was last fetched from GitHub.
/// </summary>
public sealed record GitHubReleasesSnapshot(IReadOnlyList<GitHubRelease> Releases, bool Stale, DateTimeOffset FetchedAt);

/// <summary>
/// A small read-only client for the GitHub REST API. Responses are cached in memory per
/// repository and revalidated with ETags; when GitHub cannot be reached the last known answer
/// is reused so installed apps keep their state.
/// </summary>
public static class GitHubClient
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private const string ApiBase = "https://api.github.com";

    private sealed record Cached<T>(T Value, string? ETag, DateTimeOffset FetchedAt);

    private static readonly ConcurrentDictionary<string, Cached<IReadOnlyList<GitHubRelease>>> ReleasesCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Cached<GitHubRepoInfo>> RepoCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Test seam: builds the HTTP handler used for GitHub requests instead of the app's proxy-aware one.</summary>
    internal static Func<HttpMessageHandler>? HandlerFactory { get; set; }

    public static void ForgetCached()
    {
        ReleasesCache.Clear();
        RepoCache.Clear();
    }

    /// <summary>The releases of a repository, newest first, drafts removed.</summary>
    public static IReadOnlyList<GitHubRelease> GetReleases(string repository, bool forceRefresh = false) =>
        FetchReleases(repository, forceRefresh).Releases;

    /// <summary>
    /// The releases of a repository, newest first, drafts removed. When GitHub cannot be reached
    /// the last successful list is returned with <see cref="GitHubReleasesSnapshot.Stale"/> set,
    /// so callers can tell cached data apart from a fresh answer.
    /// </summary>
    public static GitHubReleasesSnapshot FetchReleases(string repository, bool forceRefresh = false)
    {
        if (ReleasesCache.TryGetValue(repository, out Cached<IReadOnlyList<GitHubRelease>>? cached)
            && !forceRefresh && DateTimeOffset.UtcNow - cached.FetchedAt < CacheLifetime)
            return new GitHubReleasesSnapshot(cached.Value, false, cached.FetchedAt);

        try
        {
            (byte[]? json, string? etag) = Get($"{ApiBase}/repos/{repository}/releases?per_page=100", cached?.ETag);
            if (json is null)
            {
                DateTimeOffset revalidatedAt = DateTimeOffset.UtcNow;
                ReleasesCache[repository] = cached! with { FetchedAt = revalidatedAt };
                return new GitHubReleasesSnapshot(cached!.Value, false, revalidatedAt);
            }
            GitHubRelease[] releases = JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubReleaseArray) ?? [];
            IReadOnlyList<GitHubRelease> value = releases.Where(release => !release.Draft).ToArray();
            DateTimeOffset fetchedAt = DateTimeOffset.UtcNow;
            ReleasesCache[repository] = new Cached<IReadOnlyList<GitHubRelease>>(value, etag, fetchedAt);
            return new GitHubReleasesSnapshot(value, false, fetchedAt);
        }
        catch (Exception ex) when (ex is not GitHubNotFoundException and not GitHubAuthenticationException and not GitHubRateLimitException)
        {
            if (cached is not null)
            {
                Logger.Warn($"GitHub releases of {repository} could not be refreshed ({ex.Message}); using the last known list from {cached.FetchedAt:yyyy-MM-dd HH:mm}.");
                return new GitHubReleasesSnapshot(cached.Value, true, cached.FetchedAt);
            }
            throw;
        }
    }

    public static GitHubRepoInfo GetRepo(string repository, bool forceRefresh = false)
    {
        if (RepoCache.TryGetValue(repository, out Cached<GitHubRepoInfo>? cached)
            && !forceRefresh && DateTimeOffset.UtcNow - cached.FetchedAt < CacheLifetime)
            return cached.Value;

        try
        {
            (byte[]? json, string? etag) = Get($"{ApiBase}/repos/{repository}", cached?.ETag);
            if (json is null)
            {
                RepoCache[repository] = cached! with { FetchedAt = DateTimeOffset.UtcNow };
                return cached!.Value;
            }
            GitHubRepoInfo info = JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubRepoInfo)
                ?? throw new InvalidDataException($"GitHub returned an empty repository description for {repository}.");
            RepoCache[repository] = new Cached<GitHubRepoInfo>(info, etag, DateTimeOffset.UtcNow);
            return info;
        }
        catch (Exception ex) when (ex is not GitHubNotFoundException and not GitHubAuthenticationException and not GitHubRateLimitException)
        {
            if (cached is not null)
            {
                Logger.Warn($"GitHub repository {repository} could not be refreshed ({ex.Message}); using the last known details.");
                return cached.Value;
            }
            throw;
        }
    }

    /// <summary>
    /// Checks a token against GitHub before it is stored and returns the login it belongs to.
    /// Throws <see cref="GitHubAuthenticationException"/> when GitHub rejects the token.
    /// </summary>
    public static string? ValidateToken(string token)
    {
        token = token.Trim();
        if (token.Length == 0)
            throw new ArgumentException("The token is empty.", nameof(token));
        try
        {
            (byte[]? json, _) = Get($"{ApiBase}/user", null, tokenOverride: token);
            if (json is null)
                return null;
            return JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubUser)?.Login;
        }
        catch (GitHubAuthenticationException)
        {
            throw new GitHubAuthenticationException(GitHubErrors.InvalidTokenMessage);
        }
    }

    /// <summary>Searches public repositories by name, most starred first.</summary>
    public static IReadOnlyList<GitHubRepoInfo> SearchRepositories(string query, int limit = 10)
    {
        int perPage = Math.Clamp(limit, 1, 30);
        string url = $"{ApiBase}/search/repositories?q={Uri.EscapeDataString(query)}&sort=stars&order=desc&per_page={perPage}";
        (byte[]? json, _) = Get(url, null);
        GitHubSearchResults? results = json is null
            ? null
            : JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubSearchResults);
        return results?.Items ?? [];
    }

    // One client and handler for the whole process, so keep-alive connections to api.github.com
    // are reused instead of opening (and disposing) a handler for every request. Proxy settings
    // are read when it is first used, like the other shared HTTP clients in the app.
    private static readonly Lazy<HttpClient> SharedClient = new(() =>
    {
        HttpClient client = new(CoreTools.GenericHttpClientParameters, disposeHandler: true)
        {
            Timeout = RequestTimeout,
        };
        return client;
    });

    /// <summary>Returns the response body, or null when GitHub answered 304 Not Modified.</summary>
    private static (byte[]? Body, string? ETag) Get(string url, string? etag, string? tokenOverride = null)
    {
        using HttpRequestMessage request = CreateRequest(url, etag, tokenOverride);
        if (HandlerFactory is { } factory)
        {
            using HttpClient testClient = new(factory(), disposeHandler: true) { Timeout = RequestTimeout };
            return Send(testClient, request, etag);
        }
        return Send(SharedClient.Value, request, etag);
    }

    private static HttpRequestMessage CreateRequest(string url, string? etag, string? tokenOverride)
    {
        HttpRequestMessage request = new(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(CoreData.UserAgentString);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        string? token = tokenOverride ?? GitHubTokenStore.GetToken();
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (!string.IsNullOrEmpty(etag))
            request.Headers.IfNoneMatch.ParseAdd(etag);
        return request;
    }

    private static (byte[]? Body, string? ETag) Send(HttpClient client, HttpRequestMessage request, string? etag)
    {
        using HttpResponseMessage response = client.SendAsync(request, HttpCompletionOption.ResponseContentRead).GetAwaiter().GetResult();
        if (response.StatusCode == HttpStatusCode.NotModified)
            return (null, etag);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new GitHubNotFoundException(GitHubErrors.NotFoundMessage);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new GitHubAuthenticationException(GitHubErrors.AuthenticationMessage);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests && IsRateLimited(response))
            throw RateLimited(response);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new HttpRequestException("GitHub refused access (403 Forbidden). The repository may be private, or the token in use may not be allowed to read it.");
        if (!response.IsSuccessStatusCode)
            throw new GitHubHttpException((int)response.StatusCode, response.ReasonPhrase);

        byte[] body = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        string? newETag = response.Headers.ETag?.Tag;
        return (body, newETag);
    }

    private static bool IsRateLimited(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.TooManyRequests
        || (response.Headers.TryGetValues("x-ratelimit-remaining", out IEnumerable<string>? remaining)
            && remaining.FirstOrDefault() == "0");

    private static GitHubRateLimitException RateLimited(HttpResponseMessage response)
    {
        DateTimeOffset? resetAt = null;
        if (response.Headers.TryGetValues("x-ratelimit-reset", out IEnumerable<string>? reset)
            && long.TryParse(reset.FirstOrDefault(), out long seconds))
            resetAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
        bool authenticated = GitHubTokenStore.GetToken() is not null;
        string when = resetAt is { } at ? $" It resets at {at.ToLocalTime():HH:mm}." : "";
        string hint = authenticated
            ? " The token in use is limited; try again later."
            : " Add a GitHub access token on the GitHub Releases page to raise the limit from 60 to 5000 requests per hour.";
        return new GitHubRateLimitException($"GitHub's API rate limit was reached.{when}{hint}", resetAt, authenticated);
    }
}
