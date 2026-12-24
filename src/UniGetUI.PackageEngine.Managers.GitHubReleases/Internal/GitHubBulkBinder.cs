using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

/// <summary>One repository that could not be bound during a bulk bind run.</summary>
public sealed record GitHubBulkFailure(InstalledAppInfo App, string Repository, string Reason);

/// <summary>The result of binding several suggested repositories at once.</summary>
public sealed record GitHubBulkOutcome(int Bound, IReadOnlyList<GitHubBulkFailure> Failures);

/// <summary>
/// Binds several automatic suggestions at once: every repository is checked with the same
/// preview the single-binding form runs, and only repositories that resolve to an installer
/// asset are saved.
/// </summary>
public static class GitHubBulkBinder
{
    /// <summary>The binding a suggestion produces with the default or chosen options.</summary>
    public static GitHubBinding DraftFor(GitHubSuggestion suggestion, bool includePrerelease, bool allowUnsigned)
    {
        InstalledAppInfo app = suggestion.App;
        return new GitHubBinding
        {
            Repository = suggestion.Repository,
            Name = app.DisplayName,
            UninstallKey = app.Key,
            UninstallPerMachine = app.PerMachine,
            Publisher = app.Publisher,
            AssetPattern = null,
            AssetPatternMode = "exact",
            AssetExtension = null,
            Channel = includePrerelease ? "pre-release" : "stable",
            AllowUnsigned = allowUnsigned,
            InstallArguments = null,
            UninstallArguments = null,
            Scope = app.PerMachine ? "machine" : "user",
            AutoMatched = true,
            AddedAt = DateTimeOffset.UtcNow.ToString("O"),
        };
    }

    /// <summary>
    /// Checks and saves every suggestion in order. A repository that cannot be resolved, throws,
    /// or appears twice is reported as a failure and does not stop the rest. <paramref name="progress"/>
    /// receives the 1-based position and total count before each suggestion; <paramref name="cancelled"/>
    /// lets the caller stop between suggestions (for example when the dialog was closed).
    /// </summary>
    public static GitHubBulkOutcome Bind(
        IReadOnlyList<GitHubSuggestion> suggestions,
        bool includePrerelease,
        bool allowUnsigned,
        Func<GitHubBinding, GitHubBindingPreview> preview,
        Action<GitHubBinding> save,
        Action<int, int>? progress = null,
        Func<bool>? cancelled = null)
    {
        int bound = 0;
        List<GitHubBulkFailure> failures = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < suggestions.Count; i++)
        {
            if (cancelled?.Invoke() == true)
                break;
            progress?.Invoke(i + 1, suggestions.Count);
            GitHubSuggestion suggestion = suggestions[i];
            if (!seen.Add(suggestion.Repository))
            {
                failures.Add(new GitHubBulkFailure(
                    suggestion.App,
                    suggestion.Repository,
                    CoreTools.Translate("This repository is already bound to another app.")));
                continue;
            }
            GitHubBinding draft = DraftFor(suggestion, includePrerelease, allowUnsigned);
            try
            {
                GitHubBindingPreview result = preview(draft);
                if (!result.Ok || result.Error is not null || result.Problem is not null || result.SelectedAsset is null)
                {
                    string reason = result.Error ?? result.Problem
                        ?? CoreTools.Translate("The repository could not be resolved. Check it again.");
                    failures.Add(new GitHubBulkFailure(suggestion.App, suggestion.Repository, reason));
                    continue;
                }
                save(draft);
                bound++;
            }
            catch (Exception ex)
            {
                failures.Add(new GitHubBulkFailure(suggestion.App, suggestion.Repository, GitHubErrors.Describe(ex)));
            }
        }
        return new GitHubBulkOutcome(bound, failures);
    }
}
