using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

/// <summary>
/// Turns a failed GitHub request into a sentence the user can act on, in the app language.
/// The exceptions keep their English messages for logs and tests; only the text shown to the
/// user goes through here.
/// </summary>
public static class GitHubErrors
{
    public const string NotFoundMessage =
        "The GitHub repository was not found. Check the address, and that it is public.";

    public const string AuthenticationMessage =
        "GitHub rejected the access token. Update or remove it on the GitHub Releases page.";

    public const string InvalidTokenMessage =
        "GitHub rejected this token. Check that it is valid and has not expired.";

    public static string Describe(Exception exception)
    {
        switch (exception)
        {
            case GitHubNotFoundException:
                return CoreTools.Translate(NotFoundMessage);
            case GitHubAuthenticationException auth:
                return CoreTools.Translate(auth.Message);
            case GitHubRateLimitException rateLimit:
                return DescribeRateLimit(rateLimit);
            case GitHubHttpException http:
                return CoreTools.Translate("GitHub answered {0} {1}.", http.StatusCode, http.Reason ?? "");
            case TaskCanceledException:
            case TimeoutException:
                return CoreTools.Translate("GitHub did not answer in time. Try again later.");
            case HttpRequestException http:
            {
                string translated = CoreTools.Translate(http.Message);
                if (!string.Equals(translated, http.Message, StringComparison.Ordinal))
                    return translated;
                return CoreTools.Translate("Could not reach GitHub. Check your network connection or proxy. ({0})", http.Message);
            }
            default:
                return exception.Message;
        }
    }

    private static string DescribeRateLimit(GitHubRateLimitException exception)
    {
        string when = exception.ResetAt is { } at
            ? CoreTools.Translate("GitHub's API rate limit was reached. It resets at {0}.", at.ToLocalTime().ToString("HH:mm"))
            : CoreTools.Translate("GitHub's API rate limit was reached.");
        string hint = exception.Authenticated
            ? CoreTools.Translate("The token in use is limited; try again later.")
            : CoreTools.Translate("Add a GitHub access token on the GitHub Releases page to raise the limit from 60 to 5000 requests per hour.");
        return when + " " + hint;
    }
}
