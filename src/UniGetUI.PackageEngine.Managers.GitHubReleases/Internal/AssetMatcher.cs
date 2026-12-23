using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

/// <summary>A downloadable file of a GitHub release, reduced to what asset selection needs.</summary>
public sealed record ReleaseAsset(string Name, Uri DownloadUrl, string? Sha256, long Size);

/// <summary>
/// Picks the release asset that fits this computer. The rules are a C# port of Updainium's
/// asset matching (GPL-3.0, github.com/livrasand/Updainium): an asset naming a platform or an
/// architecture other than the one this computer runs is never selected automatically.
/// </summary>
public static class AssetMatcher
{
    public const string Windows = "windows";

    private static readonly string[] WindowsInstallerExtensions = [".msi", ".exe"];

    // Ranked: when a release offers several formats, the earlier one wins.
    private static readonly string[] WindowsFormats = [".msi", ".exe", ".zip"];

    private static readonly Dictionary<string, string[]> ArchAliases = new(StringComparer.Ordinal)
    {
        ["x86_64"] = ["x86_64", "amd64", "x64"],
        ["aarch64"] = ["aarch64", "arm64", "armv8"],
        ["x86"] = ["i386", "i686", "x86"],
        ["arm"] = ["armv7", "armhf", "arm"],
    };

    private static readonly Dictionary<string, string[]> OsKeywords = new(StringComparer.Ordinal)
    {
        ["linux"] = ["linux"],
        ["macos"] = ["macos", "darwin", "osx", "mac"],
        ["windows"] = ["windows", "win32", "win64", "win"],
    };

    private static readonly string[] AllArchitectureAliases = ArchAliases.Values.SelectMany(a => a).ToArray();

    private static readonly Regex UniversalPattern = new(
        @"(^|[^a-z0-9])universal2?($|[^a-z0-9_])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ExtensionPattern = new(@"\.[^./]+$", RegexOptions.CultureInvariant);

    /// <summary>The architecture name used by the matching rules for the computer running UniGetUI.</summary>
    public static string CurrentArchitecture => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => "x86_64",
        Architecture.Arm64 => "aarch64",
        Architecture.X86 => "x86",
        Architecture.Arm => "arm",
        _ => "x86_64",
    };

    public static string ResolveArchitecture(string? configured) =>
        string.IsNullOrWhiteSpace(configured) || configured.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? CurrentArchitecture
            : configured.Trim().ToLowerInvariant();

    public static bool IsSupportedInstaller(string name) =>
        WindowsInstallerExtensions.Any(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    public static bool IsValidPattern(string pattern, string mode)
    {
        string value = pattern.Trim();
        if (value.Length == 0 || mode == "exact")
            return true;
        try
        {
            _ = new Regex(value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static Regex? BuildPattern(string pattern, string mode)
    {
        string value = pattern.Trim();
        if (value.Length == 0)
            return null;
        try
        {
            return new Regex(
                mode == "exact" ? "^" + Regex.Escape(value) + "$" : value,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static Regex WordBoundary(IEnumerable<string> fragments) => new(
        $@"(^|[^a-z0-9])(?:{string.Join('|', fragments.Select(Regex.Escape))})($|[^a-z0-9_]|_(?![0-9]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string[] Mentions(string name, IEnumerable<string> fragments) =>
        fragments.Where(fragment => WordBoundary([fragment]).IsMatch(name)).ToArray();

    private static bool ArchitectureMatches(string name, string[] aliases)
    {
        string[] mentioned = Mentions(name, AllArchitectureAliases);
        return mentioned.Length == 0 || aliases.Any(mentioned.Contains) || UniversalPattern.IsMatch(name);
    }

    public static bool AssetMatchesArchitecture(string name, string architecture)
    {
        string selected = ResolveArchitecture(architecture);
        string[] aliases = ArchAliases.TryGetValue(selected, out string[]? known) ? known : [selected];
        return ArchitectureMatches(name.ToLowerInvariant(), aliases);
    }

    public static bool AssetMatchesPattern(string name, string pattern, string mode)
    {
        Regex? expression = BuildPattern(pattern, mode);
        return expression is null || expression.IsMatch(name);
    }

    /// <summary>
    /// Picks the release asset whose native installer format matches Windows. An asset naming
    /// another OS, contradicting this computer's architecture, or carrying another platform's
    /// extension is never selected.
    /// </summary>
    public static ReleaseAsset? ForPlatform(IReadOnlyList<ReleaseAsset> assets, string architecture, string? preferredExtension = null)
    {
        string[] aliases = ArchAliases.TryGetValue(architecture, out string[]? known) ? known : [architecture];
        string? preferred = preferredExtension?.Trim().ToLowerInvariant();
        if (preferred is { Length: 0 })
            preferred = null;

        // An asset that names another operating system is never selected, even when its extension
        // is one Windows also uses (a "mac-x64.zip" is not a Windows package).
        Regex foreignKeyword = WordBoundary(OsKeywords.Where(pair => pair.Key != Windows).SelectMany(pair => pair.Value));

        List<(ReleaseAsset Asset, int ExtensionRank, int PreferenceRank, int Specificity)> candidates = [];
        foreach (ReleaseAsset asset in assets)
        {
            string name = asset.Name.ToLowerInvariant();
            int extensionRank = Array.FindIndex(WindowsFormats, extension => name.EndsWith(extension, StringComparison.Ordinal));
            if (extensionRank < 0 || foreignKeyword.IsMatch(name) || !ArchitectureMatches(name, aliases))
                continue;
            int preferenceRank = preferred is not null && name.EndsWith(preferred, StringComparison.Ordinal) ? 0 : 1;
            int specificity = Mentions(name, AllArchitectureAliases).Length > 0 ? 0 : 1;
            candidates.Add((asset, extensionRank, preferenceRank, specificity));
        }
        if (candidates.Count > 0)
        {
            candidates.Sort((left, right) =>
            {
                int order = left.PreferenceRank.CompareTo(right.PreferenceRank);
                if (order != 0)
                    return order;
                order = left.ExtensionRank.CompareTo(right.ExtensionRank);
                return order != 0 ? order : left.Specificity.CompareTo(right.Specificity);
            });
            return candidates[0].Asset;
        }

        // Assets without an extension (for example "tool-windows-x64") are recognized by the
        // platform keyword in their name, as long as they do not name another platform too.
        Regex platformKeyword = WordBoundary(OsKeywords[Windows]);
        List<(ReleaseAsset Asset, int Specificity)> keywordCandidates = [];
        foreach (ReleaseAsset asset in assets)
        {
            string name = asset.Name.ToLowerInvariant();
            if (!platformKeyword.IsMatch(name) || foreignKeyword.IsMatch(name) || !ArchitectureMatches(name, aliases))
                continue;
            keywordCandidates.Add((asset, Mentions(name, AllArchitectureAliases).Length > 0 ? 0 : 1));
        }
        if (keywordCandidates.Count > 0)
        {
            keywordCandidates.Sort((left, right) => left.Specificity.CompareTo(right.Specificity));
            return keywordCandidates[0].Asset;
        }

        if (assets.Count == 1 && !ExtensionPattern.IsMatch(assets[0].Name)
            && ArchitectureMatches(assets[0].Name.ToLowerInvariant(), aliases)
            && !foreignKeyword.IsMatch(assets[0].Name.ToLowerInvariant()))
            return assets[0];

        return null;
    }

    /// <summary>
    /// Picks the release asset with an explicitly chosen extension and architecture. An asset
    /// naming an incompatible architecture stays rejected; another OS is the user's explicit choice.
    /// </summary>
    public static ReleaseAsset? ForExtension(IReadOnlyList<ReleaseAsset> assets, string extension, string architecture)
    {
        string normalized = extension.Trim().ToLowerInvariant();
        if (normalized.Length == 0)
            return null;
        if (!normalized.StartsWith('.'))
            normalized = "." + normalized;
        string[] aliases = ArchAliases.TryGetValue(architecture, out string[]? known) ? known : [architecture];

        List<(ReleaseAsset Asset, int Specificity)> candidates = [];
        foreach (ReleaseAsset asset in assets)
        {
            string name = asset.Name.ToLowerInvariant();
            if (!name.EndsWith(normalized, StringComparison.Ordinal))
                continue;
            string[] mentioned = Mentions(name, AllArchitectureAliases);
            bool matches = aliases.Any(mentioned.Contains);
            bool universal = UniversalPattern.IsMatch(name);
            if (mentioned.Length > 0 && !matches && !universal)
                continue;
            candidates.Add((asset, matches ? 0 : universal ? 1 : 2));
        }
        candidates.Sort((left, right) => left.Specificity.CompareTo(right.Specificity));
        return candidates.Count > 0 ? candidates[0].Asset : null;
    }

    // Recovers from the two common mismatches between what users save and how a pattern is
    // applied: a regular expression saved as "exact", and a regex with double-escaped fragments.
    private static Regex? FallbackPattern(string pattern, string mode)
    {
        string value = pattern.Trim();
        if (value.Length == 0)
            return null;
        string candidate;
        if (mode == "exact")
        {
            if (!value.Any(c => c is '\\' or '^' or '$' or '*' or '+' or '?' or '(' or ')' or '[' or ']' or '{' or '}' or '|'))
                return null;
            candidate = value;
        }
        else
        {
            if (!value.Contains(@"\\", StringComparison.Ordinal))
                return null;
            candidate = value.Replace(@"\\", @"\", StringComparison.Ordinal);
        }
        try
        {
            return new Regex(candidate, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static IReadOnlyList<ReleaseAsset> MatchingPatternAssets(
        IReadOnlyList<ReleaseAsset> assets, string pattern, string mode, string architecture, string? extension = null)
    {
        Regex? expression = BuildPattern(pattern, mode);
        if (expression is null)
            return [];
        string? normalizedExtension = extension?.Trim().ToLowerInvariant();
        if (normalizedExtension is { Length: 0 })
            normalizedExtension = null;
        if (normalizedExtension is not null && !normalizedExtension.StartsWith('.'))
            normalizedExtension = "." + normalizedExtension;

        ReleaseAsset[] Matches(Regex test) => assets.Where(asset =>
        {
            string name = asset.Name.ToLowerInvariant();
            if (normalizedExtension is not null && !name.EndsWith(normalizedExtension, StringComparison.Ordinal))
                return false;
            return test.IsMatch(asset.Name) && AssetMatchesArchitecture(asset.Name, architecture);
        }).ToArray();

        ReleaseAsset[] matched = Matches(expression);
        if (matched.Length > 0)
            return matched;
        Regex? fallback = FallbackPattern(pattern, mode);
        return fallback is null ? [] : Matches(fallback);
    }

    public static ReleaseAsset? ForPattern(
        IReadOnlyList<ReleaseAsset> assets, string pattern, string mode, string architecture, string? extension = null) =>
        MatchingPatternAssets(assets, pattern, mode, architecture, extension).FirstOrDefault();

    /// <summary>Selects the asset for a binding: its pattern or extension override, else the platform rules.</summary>
    public static ReleaseAsset? Select(IReadOnlyList<ReleaseAsset> assets, GitHubBinding binding)
    {
        string architecture = ResolveArchitecture(binding.Architecture);
        if (!string.IsNullOrWhiteSpace(binding.AssetPattern) && IsValidPattern(binding.AssetPattern, binding.AssetPatternMode))
        {
            ReleaseAsset? byPattern = ForPattern(assets, binding.AssetPattern, binding.AssetPatternMode, architecture, binding.AssetExtension);
            if (byPattern is not null)
                return byPattern;
        }
        if (!string.IsNullOrWhiteSpace(binding.AssetExtension))
        {
            ReleaseAsset? byExtension = ForExtension(assets, binding.AssetExtension, architecture);
            if (byExtension is not null)
                return byExtension;
        }
        return ForPlatform(assets, architecture, binding.AssetExtension);
    }

    /// <summary>Every Windows installer asset of a release, for the binding dialog's asset picker.</summary>
    public static IReadOnlyList<ReleaseAsset> WindowsInstallers(IReadOnlyList<ReleaseAsset> assets) =>
        assets.Where(asset => IsSupportedInstaller(asset.Name)).ToArray();
}
