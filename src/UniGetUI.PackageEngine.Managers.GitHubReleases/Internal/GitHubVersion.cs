using System.Text.RegularExpressions;
using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

/// <summary>Version handling for GitHub release tags ("v1.2.3", "app-v2.0.1", "release-2024.1").</summary>
public static partial class GitHubVersion
{
    [GeneratedRegex(@"\d+(?:\.\d+)*", RegexOptions.CultureInvariant)]
    private static partial Regex NumericVersion();

    /// <summary>Turns a release tag into the dotted numeric version the rest of UniGetUI compares.</summary>
    public static string FromTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return "";
        Match match = NumericVersion().Match(tag);
        return match.Success ? match.Value : tag.Trim();
    }

    /// <summary>
    /// Compares two versions, or returns null when either cannot be parsed. Trailing zero
    /// segments are ignored, so "1.2.3" and "1.2.3.0" are the same version.
    /// </summary>
    public static int? Compare(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return null;
        CoreTools.Version a = CoreTools.VersionStringToStruct(left);
        CoreTools.Version b = CoreTools.VersionStringToStruct(right);
        if (a == CoreTools.Version.Null || b == CoreTools.Version.Null)
            return null;
        return a.CompareTo(b);
    }

    /// <summary>Whether a tag or version carries a pre-release marker.</summary>
    public static bool IsPreRelease(string? version) =>
        !string.IsNullOrWhiteSpace(version)
        && (version.Contains('-', StringComparison.Ordinal)
            || Regex.IsMatch(version, @"alpha|beta|rc|pre|dev|nightly|canary|preview", RegexOptions.IgnoreCase));
}
