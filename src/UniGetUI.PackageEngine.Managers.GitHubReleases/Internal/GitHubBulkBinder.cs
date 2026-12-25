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
    /// <summary>How many failure details the status line lists before summarizing the rest.</summary>
    public const int MaxFailureDetails = 5;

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
    /// is already bound, or appears twice in the run is reported as a failure and does not stop the
    /// rest. A repository only counts as a duplicate once an earlier suggestion for it was actually
    /// saved, so a failed preview does not block a later suggestion for the same repository.
    /// <paramref name="progress"/> receives the 1-based position and total count before each
    /// suggestion; <paramref name="cancelled"/> lets the caller stop between suggestions (for
    /// example when the dialog was closed); <paramref name="isBound"/> is consulted before saving
    /// so an existing binding (for example one saved manually while the run was in progress) is
    /// never overwritten.
    /// </summary>
    public static GitHubBulkOutcome Bind(
        IReadOnlyList<GitHubSuggestion> suggestions,
        bool includePrerelease,
        bool allowUnsigned,
        Func<GitHubBinding, GitHubBindingPreview> preview,
        Action<GitHubBinding> save,
        Action<int, int>? progress = null,
        Func<bool>? cancelled = null,
        Func<string, bool>? isBound = null)
    {
        int bound = 0;
        List<GitHubBulkFailure> failures = [];
        HashSet<string> savedRepositories = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < suggestions.Count; i++)
        {
            if (cancelled?.Invoke() == true)
                break;
            progress?.Invoke(i + 1, suggestions.Count);
            GitHubSuggestion suggestion = suggestions[i];
            if (savedRepositories.Contains(suggestion.Repository))
            {
                failures.Add(new GitHubBulkFailure(
                    suggestion.App,
                    suggestion.Repository,
                    CoreTools.Translate("This repository is already bound to another app.")));
                continue;
            }
            if (isBound?.Invoke(suggestion.Repository) == true)
            {
                failures.Add(new GitHubBulkFailure(
                    suggestion.App,
                    suggestion.Repository,
                    CoreTools.Translate("This repository is already bound.")));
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
                // Check again right before saving: a manual save can land while the preview is running.
                if (isBound?.Invoke(suggestion.Repository) == true)
                {
                    failures.Add(new GitHubBulkFailure(
                        suggestion.App,
                        suggestion.Repository,
                        CoreTools.Translate("This repository is already bound.")));
                    continue;
                }
                save(draft);
                savedRepositories.Add(suggestion.Repository);
                bound++;
            }
            catch (Exception ex)
            {
                failures.Add(new GitHubBulkFailure(suggestion.App, suggestion.Repository, GitHubErrors.Describe(ex)));
            }
        }
        return new GitHubBulkOutcome(bound, failures);
    }

    /// <summary>
    /// Builds the localized status line shown after a bulk bind run. Up to
    /// <see cref="MaxFailureDetails"/> failures are listed in full; any remaining failures are
    /// summarized by count and their most common reason so the list stays readable.
    /// </summary>
    public static string Summarize(GitHubBulkOutcome outcome, int maxDetails = MaxFailureDetails)
    {
        if (outcome.Failures.Count == 0)
            return CoreTools.Translate("Bound {0} repositories.", outcome.Bound);
        string details = string.Join("; ", outcome.Failures.Take(maxDetails).Select(failure =>
            $"{failure.App.DisplayName} ({failure.Repository}): {failure.Reason}"));
        if (outcome.Failures.Count <= maxDetails)
        {
            return CoreTools.Translate("Bound {0} repositories. {1} could not be bound: {2}",
                outcome.Bound, outcome.Failures.Count, details);
        }
        string mainReason = outcome.Failures.Skip(maxDetails)
            .GroupBy(failure => failure.Reason, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count())
            .First().Key;
        return CoreTools.Translate(
            "Bound {0} repositories. {1} could not be bound: {2}; and {3} more, mostly: {4}",
            outcome.Bound,
            outcome.Failures.Count,
            details,
            outcome.Failures.Count - maxDetails,
            mainReason);
    }
}
