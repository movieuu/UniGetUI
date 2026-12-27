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

    // Ranked: when a release offers several formats, the earlier one wins. Portable archives
    // (.zip) are intentionally absent: installer bindings only run native Windows installers.
    private static readonly string[] WindowsFormats = [".msi", ".exe"];

    // A portable release archive is a .zip that is not a symbols/debug/source bundle.
    private static readonly Regex PortableExcludedWords = WordBoundary(
        ["symbols", "symbol", "sources", "source", "src", "debug", "pdb", "checksum", "sha256sums"]);

    // An .exe asset that is an installer rather than the standalone program itself.
    private static readonly Regex InstallerWords = WordBoundary(
        ["setup", "installer", "install", "unins", "uninstall", "web", "online"]);

    private static readonly Dictionary<string, string[]> ArchAliases = new(StringComparer.Ordinal)
    {
        ["x86_64"] = ["x86_64", "amd64", "x64"],
        ["aarch64"] = ["aarch64", "arm64", "armv8"],
        ["x86"] = ["i386", "i686", "x86", "ia32"],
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

    private static readonly Regex ForeignOsKeyword = WordBoundary(
        OsKeywords.Where(pair => pair.Key != Windows).SelectMany(pair => pair.Value));

    // Assets built for Windows versions UniGetUI does not run on. Projects that still ship such
    // builds tag them explicitly ("win7", "Windows 7", "win8.1", "winxp"...) while the regular
    // Windows 10/11 build usually carries no version word at all, so these words mark an asset as
    // legacy. "win32", "win64", "win10" and "win11" are not legacy markers.
    private static readonly Regex LegacyWindowsPattern = new(
        @"(?:^|[^a-z0-9])(?:win|windows)[\s._-]?(?:7|8(?:\.1|1)?|xp|vista|2000|98|95|9x|me)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A version-like token inside an asset name: "1.2.3", "0.103.3551.0", "2", "v3.1".
    // Architecture tokens such as "x64", "win64" or "x86_64" are not matched because their digits
    // are preceded by a letter.
    private static readonly Regex VersionToken = new(
        @"(?<![A-Za-z0-9])v?\d+(?:\.\d+)*(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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

    /// <summary>Whether the named asset fits the binding's install mode (installer, portable folder or single file).</summary>
    public static bool IsAssetForMode(string name, string? mode) => GitHubInstallModes.Normalize(mode) switch
    {
        GitHubInstallModes.Portable => name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
        GitHubInstallModes.SingleFile => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !InstallerWords.IsMatch(name),
        _ => IsSupportedInstaller(name),
    };

    /// <summary>
    /// Windows portable archives of a release: .zip files that name neither another platform, nor
    /// an old Windows version, nor a symbols/source bundle, and that fit this computer's
    /// architecture. Archives that name Windows or "portable" come first.
    /// </summary>
    public static IReadOnlyList<ReleaseAsset> PortableArchives(IReadOnlyList<ReleaseAsset> assets, string? architecture = null)
    {
        string resolved = ResolveArchitecture(architecture);
        string[] aliases = ArchAliases.TryGetValue(resolved, out string[]? known) ? known : [resolved];
        Regex windowsKeyword = WordBoundary(OsKeywords[Windows]);
        return assets
            .Where(asset => asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                && !IsForeignPlatform(asset.Name)
                && !IsLegacyWindows(asset.Name)
                && !PortableExcludedWords.IsMatch(asset.Name)
                && ArchitectureMatches(asset.Name.ToLowerInvariant(), aliases))
            .OrderBy(asset => windowsKeyword.IsMatch(asset.Name) ? 0 : 1)
            .ThenBy(asset => Mentions(asset.Name.ToLowerInvariant(), AllArchitectureAliases).Length > 0 ? 0 : 1)
            .ToArray();
    }

    /// <summary>
    /// Standalone Windows .exe assets of a release: not installers (setup/installer/online...),
    /// not another platform or old Windows build, and fitting this computer's architecture.
    /// </summary>
    public static IReadOnlyList<ReleaseAsset> SingleFileExecutables(IReadOnlyList<ReleaseAsset> assets, string? architecture = null)
    {
        string resolved = ResolveArchitecture(architecture);
        string[] aliases = ArchAliases.TryGetValue(resolved, out string[]? known) ? known : [resolved];
        return assets
            .Where(asset => asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && !InstallerWords.IsMatch(asset.Name)
                && !IsForeignPlatform(asset.Name)
                && !IsLegacyWindows(asset.Name)
                && ArchitectureMatches(asset.Name.ToLowerInvariant(), aliases))
            .ToArray();
    }

    private static ReleaseAsset? ForSingleFile(IReadOnlyList<ReleaseAsset> assets, string architecture, GitHubBinding binding)
    {
        string[] aliases = ArchAliases.TryGetValue(architecture, out string[]? known) ? known : [architecture];
        string[] preferredStems = [binding.Name.Trim(), binding.RepoName.Trim()];
        return SingleFileExecutables(assets, architecture)
            .OrderBy(asset => preferredStems.Any(stem => stem.Length > 0
                && string.Equals(Path.GetFileNameWithoutExtension(asset.Name), stem, StringComparison.OrdinalIgnoreCase)) ? 0 : 1)
            .ThenBy(asset => Mentions(asset.Name.ToLowerInvariant(), AllArchitectureAliases).Length > 0 ? 0 : 1)
            .FirstOrDefault();
    }

    /// <summary>The assets the binding dialog offers for the binding's install mode.</summary>
    public static IReadOnlyList<ReleaseAsset> AssetsForMode(IReadOnlyList<ReleaseAsset> assets, string? mode, string? architecture = null) =>
        GitHubInstallModes.Normalize(mode) switch
        {
            GitHubInstallModes.Portable => PortableArchives(assets, architecture),
            GitHubInstallModes.SingleFile => SingleFileExecutables(assets, architecture),
            _ => WindowsInstallers(assets, architecture),
        };

    /// <summary>Whether an asset name states an operating system other than Windows.</summary>
    public static bool IsForeignPlatform(string name) => ForeignOsKeyword.IsMatch(name);

    /// <summary>
    /// Whether an asset name states an old Windows version (Windows 7, 8, 8.1, XP, Vista, 2000...).
    /// The regular Windows 10/11 build of a project is usually just "windows" or has no version
    /// word, so legacy builds are never picked automatically while a modern build exists.
    /// </summary>
    public static bool IsLegacyWindows(string name) => LegacyWindowsPattern.IsMatch(name);

    /// <summary>
    /// Builds a stable regular expression that keeps selecting the same asset variant (same
    /// prefix/suffix/architecture) after the version number in its file name changes. For
    /// example "PowerToysSetup-0.103.3551.0-x64.exe" becomes
    /// "^PowerToysSetup-\d+(?:\.\d+)*-x64\.exe$".
    /// </summary>
    public static string BuildStablePattern(string assetName)
    {
        string name = assetName.Trim();
        if (name.Length == 0)
            return "";
        int extensionAt = name.LastIndexOf('.');
        string stem = extensionAt > 0 ? name[..extensionAt] : name;
        string extension = extensionAt > 0 ? name[extensionAt..] : "";
        MatchCollection versions = VersionToken.Matches(stem);
        if (versions.Count == 0)
            return "^" + Regex.Escape(name) + "$";
        System.Text.StringBuilder pattern = new("^");
        int position = 0;
        foreach (Match version in versions)
        {
            pattern.Append(Regex.Escape(stem[position..version.Index]));
            pattern.Append(@"\d+(?:\.\d+)*");
            position = version.Index + version.Length;
        }
        pattern.Append(Regex.Escape(stem[position..]));
        pattern.Append(Regex.Escape(extension));
        pattern.Append('$');
        return pattern.ToString();
    }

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
        Regex foreignKeyword = ForeignOsKeyword;

        List<(ReleaseAsset Asset, int ExtensionRank, int PreferenceRank, int Specificity)> candidates = [];
        foreach (ReleaseAsset asset in assets)
        {
            string name = asset.Name.ToLowerInvariant();
            int extensionRank = Array.FindIndex(WindowsFormats, extension => name.EndsWith(extension, StringComparison.Ordinal));
            if (extensionRank < 0 || foreignKeyword.IsMatch(name) || IsLegacyWindows(name) || !ArchitectureMatches(name, aliases))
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
            if (!platformKeyword.IsMatch(name) || foreignKeyword.IsMatch(name) || IsLegacyWindows(name) || !ArchitectureMatches(name, aliases))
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
            && !foreignKeyword.IsMatch(assets[0].Name.ToLowerInvariant())
            && !IsLegacyWindows(assets[0].Name))
            return assets[0];

        return null;
    }

    /// <summary>
    /// Picks the release asset with an explicitly chosen extension and architecture. An asset
    /// naming an incompatible architecture or another operating system is rejected.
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
            if (!name.EndsWith(normalized, StringComparison.Ordinal) || IsForeignPlatform(asset.Name) || IsLegacyWindows(asset.Name))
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
            return test.IsMatch(asset.Name) && !IsForeignPlatform(asset.Name)
                && AssetMatchesArchitecture(asset.Name, architecture);
        }).ToArray();

        ReleaseAsset[] matched = Matches(expression);
        if (matched.Length == 0)
        {
            Regex? fallback = FallbackPattern(pattern, mode);
            return fallback is null ? [] : Matches(fallback);
        }
        // A broad rule can match both the regular and a legacy build: keep preferring the regular one.
        if (matched.Length > 1)
        {
            ReleaseAsset[] modern = matched.Where(asset => !IsLegacyWindows(asset.Name)).ToArray();
            if (modern.Length > 0)
                return modern;
        }
        return matched;
    }

    public static ReleaseAsset? ForPattern(
        IReadOnlyList<ReleaseAsset> assets, string pattern, string mode, string architecture, string? extension = null) =>
        MatchingPatternAssets(assets, pattern, mode, architecture, extension).FirstOrDefault();

    /// <summary>
    /// Selects the asset for a binding. An explicit pattern or extension override is fail-closed:
    /// when it matches nothing the result is null, never a silent fall back to the automatic pick.
    /// </summary>
    public static ReleaseAsset? Select(IReadOnlyList<ReleaseAsset> assets, GitHubBinding binding)
    {
        string architecture = ResolveArchitecture(binding.Architecture);
        if (!string.IsNullOrWhiteSpace(binding.AssetPattern))
        {
            if (!IsValidPattern(binding.AssetPattern, binding.AssetPatternMode))
                return null;
            return ForPattern(assets, binding.AssetPattern, binding.AssetPatternMode, architecture, binding.AssetExtension);
        }
        if (!string.IsNullOrWhiteSpace(binding.AssetExtension))
            return ForExtension(assets, binding.AssetExtension, architecture);
        return GitHubInstallModes.Normalize(binding.InstallKind) switch
        {
            GitHubInstallModes.Portable => PortableArchives(assets, architecture).FirstOrDefault(),
            GitHubInstallModes.SingleFile => ForSingleFile(assets, architecture, binding),
            _ => ForPlatform(assets, architecture, PreferredExtensionFor(binding)),
        };
    }

    /// <summary>
    /// The installer format to keep when a release ships both an MSI and an .exe installer.
    /// An MSI product code ("{GUID}") keeps MSI; an Inno Setup ("..._is1") or NSIS entry keeps
    /// the .exe installer, and a binding without an installed app keeps the default ranking.
    /// Installing an MSI over an NSIS/Inno copy (or the other way around) leaves two entries in
    /// Apps and Features, because neither installer knows how to replace the other family.
    /// </summary>
    internal static string? PreferredExtensionFor(GitHubBinding binding)
    {
        string key = binding.UninstallKey?.Trim() ?? "";
        if (key.Length < 3)
            return null;
        bool msiProductCode = key[0] == '{' && key[^1] == '}';
        return msiProductCode ? ".msi" : ".exe";
    }

    /// <summary>
    /// Every Windows installer asset of a release that fits the given architecture and does not
    /// name another operating system or an old Windows version, for the binding dialog's asset
    /// picker.
    /// </summary>
    public static IReadOnlyList<ReleaseAsset> WindowsInstallers(IReadOnlyList<ReleaseAsset> assets, string? architecture = null)
    {
        string resolved = ResolveArchitecture(architecture);
        return assets.Where(asset => IsSupportedInstaller(asset.Name)
            && !IsForeignPlatform(asset.Name)
            && !IsLegacyWindows(asset.Name)
            && AssetMatchesArchitecture(asset.Name, resolved)).ToArray();
    }

    /// <summary>
    /// The Windows installers of a release that are built for an old Windows version (7, 8, 8.1,
    /// XP, Vista...) and fit the given architecture, so callers can explain why nothing was picked.
    /// </summary>
    public static IReadOnlyList<ReleaseAsset> LegacyWindowsInstallers(IReadOnlyList<ReleaseAsset> assets, string? architecture = null)
    {
        string resolved = ResolveArchitecture(architecture);
        return assets.Where(asset => IsSupportedInstaller(asset.Name)
            && IsLegacyWindows(asset.Name)
            && !IsForeignPlatform(asset.Name)
            && AssetMatchesArchitecture(asset.Name, resolved)).ToArray();
    }
}
