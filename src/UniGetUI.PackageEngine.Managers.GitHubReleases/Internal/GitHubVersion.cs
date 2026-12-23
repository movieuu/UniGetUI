using System.Globalization;
using System.Text.RegularExpressions;
using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

/// <summary>Version handling for GitHub release tags ("v1.2.3", "app-v2.0.1", "v1.2.0-beta.1", "release-2024.1").</summary>
public static partial class GitHubVersion
{
    private static readonly string[] PreReleaseWords = ["alpha", "beta", "rc", "pre", "preview", "dev", "nightly", "canary"];

    [GeneratedRegex(@"\d+(?:\.\d+)*", RegexOptions.CultureInvariant)]
    private static partial Regex NumericVersion();

    /// <summary>
    /// Turns a release tag into the version UniGetUI shows. A pre-release suffix that follows the
    /// numeric version ("-beta.1", "-rc.2") is kept, so beta.1 and beta.2 stay distinguishable.
    /// </summary>
    public static string FromTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return "";
        string text = tag.Trim();
        Match match = NumericVersion().Match(text);
        if (!match.Success)
            return text;
        string numeric = match.Value;
        string rest = text[(match.Index + match.Length)..];
        if (rest.StartsWith('-'))
        {
            string candidate = rest[1..];
            int end = candidate.IndexOfAny([' ', '+', '(', '/', ',']);
            if (end >= 0)
                candidate = candidate[..end];
            if (candidate.Length > 0
                && PreReleaseWords.Any(word => candidate.StartsWith(word, StringComparison.OrdinalIgnoreCase)))
                return numeric + "-" + candidate;
        }
        return numeric;
    }

    /// <summary>
    /// Compares two versions, or returns null when either cannot be parsed. Numeric segments are
    /// compared like UniGetUI compares other versions (trailing zero segments ignored); when they
    /// are equal, a pre-release sorts before its stable release and beta.2 sorts after beta.1.
    /// </summary>
    public static int? Compare(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return null;
        (string Numeric, string? PreRelease) a = Split(left);
        (string Numeric, string? PreRelease) b = Split(right);
        CoreTools.Version numericA = CoreTools.VersionStringToStruct(a.Numeric);
        CoreTools.Version numericB = CoreTools.VersionStringToStruct(b.Numeric);
        if (numericA == CoreTools.Version.Null || numericB == CoreTools.Version.Null)
            return null;
        int numeric = numericA.CompareTo(numericB);
        return numeric != 0 ? numeric : ComparePreRelease(a.PreRelease, b.PreRelease);
    }

    private static (string Numeric, string? PreRelease) Split(string version)
    {
        string value = version.Trim();
        int dash = value.IndexOf('-');
        if (dash <= 0)
            return (value, null);
        string numeric = value[..dash];
        string suffix = value[(dash + 1)..].Trim();
        return (numeric, suffix.Length == 0 ? null : suffix);
    }

    private static int ComparePreRelease(string? left, string? right)
    {
        if (left is null && right is null)
            return 0;
        if (left is null)
            return 1; // a stable release is newer than a pre-release of the same version
        if (right is null)
            return -1;

        string[] a = left.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
        string[] b = right.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            bool aNumeric = long.TryParse(a[i], NumberStyles.None, CultureInfo.InvariantCulture, out long aNumber);
            bool bNumeric = long.TryParse(b[i], NumberStyles.None, CultureInfo.InvariantCulture, out long bNumber);
            int order;
            if (aNumeric && bNumeric)
                order = aNumber.CompareTo(bNumber);
            else if (aNumeric)
                order = -1; // numeric identifiers sort before alphanumeric ones
            else if (bNumeric)
                order = 1;
            else
                order = string.Compare(a[i], b[i], StringComparison.OrdinalIgnoreCase);
            if (order != 0)
                return order;
        }
        return a.Length.CompareTo(b.Length);
    }

    /// <summary>Whether a tag or version carries a pre-release marker.</summary>
    public static bool IsPreRelease(string? version) =>
        !string.IsNullOrWhiteSpace(version)
        && (version.Contains('-', StringComparison.Ordinal)
            || Regex.IsMatch(version, @"alpha|beta|rc|pre|dev|nightly|canary|preview", RegexOptions.IgnoreCase));
}
