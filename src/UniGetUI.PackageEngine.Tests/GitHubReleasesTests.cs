#if WINDOWS
using System.Text;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;

namespace UniGetUI.PackageEngine.Tests;

public sealed class GitHubReleasesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), nameof(GitHubReleasesTests), Guid.NewGuid().ToString("N"));

    public GitHubReleasesTests()
    {
        Directory.CreateDirectory(_directory);
        GitHubBindingStore.TestPathOverride = Path.Combine(_directory, "bindings.json");
        GitHubBindingStore.Reload();
    }

    public void Dispose()
    {
        GitHubBindingStore.TestPathOverride = null;
        GitHubBindingStore.Reload();
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
    }

    private static ReleaseAsset Asset(string name) => new(name, new Uri("https://github.com/owner/repo/releases/download/v1.0.0/" + name), null, 1000);

    private static GitHubBinding Binding(Action<GitHubBinding>? configure = null)
    {
        var binding = new GitHubBinding { Repository = "owner/repo", Name = "Tool", Architecture = "x86_64" };
        configure?.Invoke(binding);
        return binding;
    }

    private static GitHubRelease Release(string tag, bool prerelease = false, bool draft = false, params string[] assets) => new()
    {
        TagName = tag,
        Prerelease = prerelease,
        Draft = draft,
        Assets = assets.Select(name => new GitHubAsset { Name = name, BrowserDownloadUrl = "https://github.com/owner/repo/releases/download/" + tag + "/" + name, Size = 1000 }).ToArray(),
    };

    [Fact]
    public void PicksTheWindowsInstallerForThisArchitecture()
    {
        ReleaseAsset? asset = AssetMatcher.ForPlatform(
            [Asset("Tool-1.0-macOS.dmg"), Asset("Tool-1.0-linux.AppImage"), Asset("Tool-1.0-arm64.exe"), Asset("Tool-1.0-x64.exe"), Asset("Tool-1.0-x86.exe")],
            "x86_64");

        Assert.NotNull(asset);
        Assert.Equal("Tool-1.0-x64.exe", asset!.Name);
    }

    [Fact]
    public void NeverAutoSelectsAnAssetOfAnotherArchitectureOrPlatform()
    {
        Assert.Null(AssetMatcher.ForPlatform([Asset("Tool-1.0-arm64.exe"), Asset("Tool-1.0.dmg")], "x86_64"));
        Assert.Null(AssetMatcher.ForPlatform([Asset("Tool-1.0-linux-x64.tar.gz"), Asset("Tool-1.0-mac-x64.zip")], "x86_64"));
    }

    [Fact]
    public void PrefersAnAssetThatNamesThisArchitectureOverAGenericOne()
    {
        ReleaseAsset? asset = AssetMatcher.ForPlatform([Asset("Tool-1.0-setup.exe"), Asset("Tool-1.0-x64-setup.exe")], "x86_64");
        Assert.Equal("Tool-1.0-x64-setup.exe", asset!.Name);
    }

    [Fact]
    public void AcceptsUniversalAndUnversionedAssets()
    {
        Assert.Equal("Tool-1.0-universal.exe", AssetMatcher.ForPlatform([Asset("Tool-1.0-universal.exe"), Asset("Tool-1.0-arm64.exe")], "x86_64")!.Name);
        Assert.Equal("Tool-windows-x64", AssetMatcher.ForPlatform([Asset("Tool-windows-x64"), Asset("Tool-linux-x64")], "x86_64")!.Name);
    }

    [Fact]
    public void PrefersMsiOverExeOverZip()
    {
        Assert.Equal("Tool.msi", AssetMatcher.ForPlatform([Asset("Tool.zip"), Asset("Tool.exe"), Asset("Tool.msi")], "x86_64")!.Name);
        Assert.Equal("Tool.exe", AssetMatcher.ForPlatform([Asset("Tool.zip"), Asset("Tool.exe")], "x86_64")!.Name);
        Assert.Equal("Tool.zip", AssetMatcher.ForPlatform([Asset("Tool.zip")], "x86_64")!.Name);
    }

    [Fact]
    public void ExactPatternSelectsTheNamedAsset()
    {
        ReleaseAsset[] assets = [Asset("Tool-1.0-x64.exe"), Asset("Tool-1.0-portable.exe")];
        GitHubBinding binding = Binding(b => { b.AssetPattern = "Tool-1.0-portable.exe"; b.AssetPatternMode = "exact"; });
        Assert.Equal("Tool-1.0-portable.exe", AssetMatcher.Select(assets, binding)!.Name);
    }

    [Fact]
    public void RegexPatternSelectsTheMatchingAsset()
    {
        ReleaseAsset[] assets = [Asset("Tool-1.0-x64.exe"), Asset("Tool-1.0-portable.exe")];
        GitHubBinding binding = Binding(b => { b.AssetPattern = "portable\\.exe$"; b.AssetPatternMode = "regex"; });
        Assert.Equal("Tool-1.0-portable.exe", AssetMatcher.Select(assets, binding)!.Name);
    }

    [Fact]
    public void PreferredExtensionOverridesTheDefaultFormatRank()
    {
        ReleaseAsset[] assets = [Asset("Tool.msi"), Asset("Tool-setup.exe")];
        GitHubBinding binding = Binding(b => b.AssetExtension = ".exe");
        Assert.Equal("Tool-setup.exe", AssetMatcher.Select(assets, binding)!.Name);
    }

    [Fact]
    public void ExtensionChoiceStillRejectsAnotherArchitecture()
    {
        ReleaseAsset[] assets = [Asset("Tool-arm64.exe"), Asset("Tool-x64.exe")];
        Assert.Equal("Tool-x64.exe", AssetMatcher.ForExtension(assets, ".exe", "x86_64")!.Name);
        Assert.Null(AssetMatcher.ForExtension(assets, ".msi", "x86_64"));
    }

    [Fact]
    public void RecognizesSupportedInstallers()
    {
        Assert.True(AssetMatcher.IsSupportedInstaller("Tool-Setup.EXE"));
        Assert.True(AssetMatcher.IsSupportedInstaller("Tool.msi"));
        Assert.False(AssetMatcher.IsSupportedInstaller("Tool-portable.zip"));
    }

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("app-v2.0.1", "2.0.1")]
    [InlineData("release-2024.1", "2024.1")]
    [InlineData("v1.2.3-beta.1", "1.2.3")]
    [InlineData("nightly", "nightly")]
    public void NormalizesReleaseTags(string tag, string expected) =>
        Assert.Equal(expected, GitHubVersion.FromTag(tag));

    [Fact]
    public void ComparesVersionsIgnoringTrailingZeroSegments()
    {
        Assert.True(GitHubVersion.Compare("1.2.3", "1.2.3.0") == 0);
        Assert.True(GitHubVersion.Compare("1.10.0", "1.9.9") > 0);
        Assert.True(GitHubVersion.Compare("1.2.2", "1.2.3") < 0);
    }

    [Theory]
    [InlineData("owner/repo", "owner/repo")]
    [InlineData("https://github.com/owner/repo", "owner/repo")]
    [InlineData("https://github.com/owner/repo.git", "owner/repo")]
    [InlineData("https://github.com/owner/repo/releases/latest", "owner/repo")]
    [InlineData("github.com/owner/repo", "owner/repo")]
    public void ParsesRepositoryAddresses(string input, string expected)
    {
        Assert.True(GitHubBinding.TryParseRepository(input, out string repository));
        Assert.Equal(expected, repository);
    }

    [Theory]
    [InlineData("")]
    [InlineData("owner")]
    [InlineData("https://gitlab.com/owner/repo")]
    [InlineData("https://github.com/owner")]
    public void RejectsAddressesThatAreNotRepositories(string input) =>
        Assert.False(GitHubBinding.TryParseRepository(input, out _));

    [Fact]
    public void ExtractsRepositoryFromPublisherLinks()
    {
        Assert.True(GitHubDiscovery.TryExtractRepository("https://github.com/owner/repo", out string repository));
        Assert.Equal("owner/repo", repository);
        Assert.False(GitHubDiscovery.TryExtractRepository("https://example.com/owner/repo", out _));
        Assert.False(GitHubDiscovery.TryExtractRepository(null, out _));
    }

    [Fact]
    public void StoresAndReloadsBindings()
    {
        GitHubBindingStore.Upsert(Binding(b => { b.UninstallKey = "{KEY}"; b.Channel = "pre-release"; b.AllowUnsigned = true; }));
        GitHubBindingStore.Reload();

        GitHubBinding? loaded = GitHubBindingStore.FindByRepository("owner/repo");
        Assert.NotNull(loaded);
        Assert.Equal("{KEY}", loaded!.UninstallKey);
        Assert.Equal("pre-release", loaded.Channel);
        Assert.True(loaded.AllowUnsigned);
        Assert.Equal("owner/repo", loaded.PackageId);

        Assert.True(GitHubBindingStore.Remove("OWNER/REPO"));
        Assert.Empty(GitHubBindingStore.Load());
    }

    [Fact]
    public void FollowsTheStableChannelByDefaultAndSkipsDrafts()
    {
        GitHubRelease[] releases = [Release("v2.0.0", prerelease: true, assets: ["Tool-x64.exe"]), Release("v1.5.0", draft: true, assets: ["Tool-x64.exe"]), Release("v1.2.0", assets: ["Tool-x64.exe"])];

        GitHubFeedEntry stable = GitHubFeed.Resolve(Binding(), releases);
        Assert.Equal("1.2.0", stable.Version);
        Assert.True(stable.Installable);
        Assert.Equal("Tool-x64.exe", stable.Asset!.Name);

        GitHubFeedEntry pre = GitHubFeed.Resolve(Binding(b => b.Channel = "pre-release"), releases);
        Assert.Equal("2.0.0", pre.Version);
    }

    [Fact]
    public void ResolvesASpecificallyRequestedVersion()
    {
        GitHubRelease[] releases = [Release("v2.0.0", assets: ["Tool-x64.exe"]), Release("v1.2.0", assets: ["Tool-x64.exe"])];
        GitHubFeedEntry entry = GitHubFeed.Resolve(Binding(), releases, "1.2.0");
        Assert.Equal("1.2.0", entry.Version);
        Assert.Equal("v1.2.0", entry.Release!.TagName);
    }

    [Fact]
    public void ReportsAProblemWhenNoAssetMatches()
    {
        GitHubRelease[] releases = [Release("v1.2.0", assets: ["Tool-arm64.exe"])];
        GitHubFeedEntry entry = GitHubFeed.Resolve(Binding(), releases);
        Assert.False(entry.Installable);
        Assert.NotNull(entry.Problem);
    }

    [Fact]
    public void RejectsPortableArchivesAsInstallers()
    {
        GitHubRelease[] releases = [Release("v1.2.0", assets: ["Tool-portable.zip"])];
        GitHubFeedEntry entry = GitHubFeed.Resolve(Binding(), releases);
        Assert.False(entry.Installable);
        Assert.Contains(".zip", entry.Problem);
    }

    [Fact]
    public void ReportsWhenNoReleaseMatchesTheChannel()
    {
        GitHubRelease[] releases = [Release("v2.0.0", prerelease: true, assets: ["Tool-x64.exe"])];
        GitHubFeedEntry entry = GitHubFeed.Resolve(Binding(), releases);
        Assert.False(entry.Installable);
        Assert.NotNull(entry.Problem);
    }

    [Fact]
    public void ReadsInstallerTechnologyAndSilentSwitchesFromADownloadedFile()
    {
        string staged = Path.Combine(_directory, "Tool-Setup-1.0.exe");
        File.WriteAllBytes(staged, [.. File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "cmd.exe")),
            .. Encoding.ASCII.GetBytes("Inno Setup Setup Data (6.3.0)")]);
        WinFeedItem item = new("owner/repo", "Tool", "1.0", new Uri("https://github.com/owner/repo/releases/download/v1.0/Tool-Setup-1.0.exe"),
            null, 0, [], null, new InstallerDetails(InstallerKind.Exe, Publisher: "Vendor Inc."));

        List<string> log = [];
        WinFeedItem adopted = WinInstallerRunner.AdoptStagedIdentity(item, staged, log.Add);

        Assert.Equal(InstallerKind.Inno, adopted.Details.Kind);
        Assert.Equal(InstallerKinds.InstallArguments(InstallerKind.Inno), adopted.Details.InstallArguments);
        Assert.Equal("Vendor Inc.", adopted.Details.Publisher);
        Assert.Equal("1.0", adopted.Version);
    }

    [Fact]
    public void UsesDeclaredSilentSwitchesWhenTheInstallerTechnologyIsUnknown()
    {
        string staged = Path.Combine(_directory, "Tool-Setup-1.0.exe");
        File.WriteAllBytes(staged, File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "cmd.exe")));
        WinFeedItem withoutArguments = new("owner/repo", "Tool", "1.0", new Uri("https://github.com/owner/repo/releases/download/v1.0/Tool-Setup-1.0.exe"),
            null, 0, [], null, new InstallerDetails(InstallerKind.Exe));
        Assert.Throws<InvalidDataException>(() => WinInstallerRunner.AdoptStagedIdentity(withoutArguments, staged, _ => { }));

        WinFeedItem withArguments = withoutArguments with
        {
            Details = withoutArguments.Details with { InstallArguments = "/S", UninstallArguments = "/S" },
        };
        List<string> log = [];
        WinFeedItem adopted = WinInstallerRunner.AdoptStagedIdentity(withArguments, staged, log.Add);
        Assert.Equal(InstallerKind.Exe, adopted.Details.Kind);
        Assert.Equal("/S", adopted.Details.InstallArguments);
        Assert.Equal("/S", adopted.Details.UninstallArguments);
    }
}
#endif
