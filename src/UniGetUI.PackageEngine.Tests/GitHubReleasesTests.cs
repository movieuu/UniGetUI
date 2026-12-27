#if WINDOWS
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;
using UniGetUI.PackageEngine.Managers.WinInstallerManager;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using WinGetManager = UniGetUI.PackageEngine.Managers.WingetManager.WinGet;

namespace UniGetUI.PackageEngine.Tests;

[Collection("Installer feeds")]
public sealed class GitHubReleasesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), nameof(GitHubReleasesTests), Guid.NewGuid().ToString("N"));
    private readonly Func<bool> _originalGlobalAllowUnsigned;
    private readonly Func<IReadOnlyList<string>> _originalRunningProcessPaths;
    private readonly Action? _originalOnPortableFileCopied;

    public GitHubReleasesTests()
    {
        Directory.CreateDirectory(_directory);
        GitHubBindingStore.TestPathOverride = Path.Combine(_directory, "bindings.json");
        InstallReceipts.TestPathOverride = Path.Combine(_directory, "receipts.json");
        GitHubLocalInstallStore.TestPathOverride = Path.Combine(_directory, "local-installs.json");
        GitHubLocalInstallStore.Reload();
        _originalRunningProcessPaths = LocalAppInstaller.RunningProcessPaths;
        LocalAppInstaller.RunningProcessPaths = () => [];
        _originalOnPortableFileCopied = LocalAppInstaller.OnPortableFileCopied;
        LocalAppInstaller.OnPortableFileCopied = null;
        // The global unsigned switch is stubbed instead of written through Settings.Set: the
        // settings files live in a process-wide directory override shared with parallel test
        // classes, so a test that toggled the real key could delete or recreate the user's own
        // Configuration\GitHubReleasesAllowUnsigned marker.
        _originalGlobalAllowUnsigned = GitHubOperationHelper.GlobalAllowUnsigned;
        GitHubOperationHelper.GlobalAllowUnsigned = () => false;
        GitHubBindingStore.Reload();
        GitHubClient.ForgetCached();
    }

    public void Dispose()
    {
        GitHubBindingStore.TestPathOverride = null;
        InstallReceipts.TestPathOverride = null;
        GitHubLocalInstallStore.TestPathOverride = null;
        GitHubLocalInstallStore.Reload();
        LocalAppInstaller.RunningProcessPaths = _originalRunningProcessPaths;
        LocalAppInstaller.OnPortableFileCopied = _originalOnPortableFileCopied;
        GitHubWinGetCache.TestPathOverride = null;
        GitHubOperationHelper.GlobalAllowUnsigned = _originalGlobalAllowUnsigned;
        GitHubBindingStore.Reload();
        GitHubClient.HandlerFactory = null;
        GitHubClient.ForgetCached();
        WinInstallerRunner.IsAdministrator = UniGetUI.Core.Tools.CoreTools.IsAdministrator;
        WinInstallerRunner.RunProcess = WinInstallerRunner.RunProcessAsync;
        Authenticode.Verify = Authenticode.VerifyFile;
        GitHubOperationHelper.WinGetSilentSwitchesLookup = WinGetManager.TryGetSilentSwitches;
        ArpEntries.Source = ArpEntries.ReadRegistry;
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

    private static ArpEntry Entry(string key, string name, string version, bool perMachine = false) =>
        new(key, perMachine, name, version, "Vendor", null, null, false, false, []);

    private static HttpResponseMessage JsonResponse(IReadOnlyList<GitHubRelease> releases, string? etag = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(releases.ToArray(), GitHubJsonContext.Default.GitHubReleaseArray), Encoding.UTF8, "application/json"),
        };
        if (etag is not null)
            response.Headers.ETag = new EntityTagHeaderValue(etag);
        return response;
    }

    private static HttpResponseMessage StatusResponse(HttpStatusCode status, string? etag = null)
    {
        var response = new HttpResponseMessage(status);
        if (etag is not null)
            response.Headers.ETag = new EntityTagHeaderValue(etag);
        return response;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = respond;

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            try
            {
                return Task.FromResult(Respond(request));
            }
            catch (Exception ex)
            {
                return Task.FromException<HttpResponseMessage>(ex);
            }
        }
    }

    private sealed class StaticFileServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly byte[] _body;

        public StaticFileServer(byte[] body)
        {
            _body = body;
            for (int attempt = 1; ; attempt++)
            {
                int port;
                using (TcpListener probe = new(IPAddress.Loopback, 0))
                {
                    probe.Start();
                    port = ((IPEndPoint)probe.LocalEndpoint).Port;
                }
                Url = $"http://127.0.0.1:{port}/Tool-Setup-2.0.0.exe";
                try
                {
                    _listener.Prefixes.Clear();
                    _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                    _listener.Start();
                    break;
                }
                catch (HttpListenerException) when (attempt < 5)
                {
                }
            }
            _ = Task.Run(ServeAsync);
        }

        public string Url { get; }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception) { return; }
                try
                {
                    context.Response.ContentLength64 = _body.Length;
                    await context.Response.OutputStream.WriteAsync(_body);
                }
                catch (Exception) { }
                finally
                {
                    context.Response.Close();
                }
            }
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch (ObjectDisposedException) { }
            _listener.Close();
        }
    }

    // ── Asset matching ────────────────────────────────────────────────────────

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
    public void PrefersMsiOverExeAndNeverSelectsPortableArchives()
    {
        Assert.Equal("Tool.msi", AssetMatcher.ForPlatform([Asset("Tool.zip"), Asset("Tool.exe"), Asset("Tool.msi")], "x86_64")!.Name);
        Assert.Equal("Tool.exe", AssetMatcher.ForPlatform([Asset("Tool.zip"), Asset("Tool.exe")], "x86_64")!.Name);
        Assert.Null(AssetMatcher.ForPlatform([Asset("Tool.zip")], "x86_64"));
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
    public void StableRuleKeepsTheChosenVariantWhenTheVersionNumberChanges()
    {
        string pattern = AssetMatcher.BuildStablePattern("PowerToysSetup-0.103.3551.0-x64.exe");
        Assert.Equal(@"^PowerToysSetup-\d+(?:\.\d+)*-x64\.exe$", pattern);
        Assert.Equal(@"^npp\.\d+(?:\.\d+)*\.Installer\.x64\.msi$", AssetMatcher.BuildStablePattern("npp.8.9.9.1.Installer.x64.msi"));

        GitHubBinding binding = Binding(b => { b.AssetPattern = pattern; b.AssetPatternMode = "regex"; });
        ReleaseAsset[] nextRelease =
        [
            Asset("PowerToysSetup-0.104.0.0-arm64.exe"),
            Asset("PowerToysSetup-0.104.0.0-x64.msi"),
            Asset("PowerToysSetup-0.104.0.0-x64.exe"),
        ];
        Assert.Equal("PowerToysSetup-0.104.0.0-x64.exe", AssetMatcher.Select(nextRelease, binding)!.Name);
    }

    [Fact]
    public void AnExplicitAssetRuleThatMatchesNothingFailsClosedInsteadOfFallingBack()
    {
        ReleaseAsset[] assets = [Asset("Tool-2.0.0.msi"), Asset("Tool-2.0.0-x64.exe")];
        GitHubBinding binding = Binding(b => { b.AssetPattern = "Tool-1.0.0-portable.exe"; b.AssetPatternMode = "exact"; });
        Assert.Null(AssetMatcher.Select(assets, binding));

        GitHubBinding missingExtension = Binding(b => b.AssetExtension = ".msi");
        Assert.Null(AssetMatcher.Select([Asset("Tool-2.0.0-x64.exe")], missingExtension));

        GitHubFeedEntry entry = GitHubFeed.Resolve(binding, [Release("v2.0.0", assets: ["Tool-2.0.0.msi", "Tool-2.0.0-x64.exe"])]);
        Assert.False(entry.Installable);
        Assert.Contains("Tool-1.0.0-portable.exe", entry.Problem);
    }

    [Fact]
    public void ALinuxExecutableIsNeverAValidWindowsOverrideOrCandidate()
    {
        ReleaseAsset[] assets = [Asset("Tool-linux-x64.exe"), Asset("Tool-windows-x64.exe"), Asset("Tool-arm64.exe"), Asset("Tool-x64.msi")];
        Assert.Equal(["Tool-windows-x64.exe", "Tool-x64.msi"],
            AssetMatcher.WindowsInstallers(assets, "x86_64").Select(asset => asset.Name).ToArray());

        GitHubBinding stableRule = Binding(b =>
        {
            b.AssetPattern = AssetMatcher.BuildStablePattern("Tool-linux-x64.exe");
            b.AssetPatternMode = "regex";
        });
        Assert.Null(AssetMatcher.Select(assets, stableRule));

        GitHubBinding exact = Binding(b => { b.AssetPattern = "Tool-linux-x64.exe"; b.AssetPatternMode = "exact"; });
        Assert.Null(AssetMatcher.Select(assets, exact));
    }

    [Theory]
    [InlineData("clash-party-win7-2.0.6-x64-setup.exe")]
    [InlineData("app-Windows7-x64.exe")]
    [InlineData("app-windows-7-x64.exe")]
    [InlineData("app-win_7_x64.exe")]
    [InlineData("app-win 7 setup.exe")]
    [InlineData("app-win8-x64.exe")]
    [InlineData("app-Windows-8.1-x64.exe")]
    [InlineData("app-win81-x64.exe")]
    [InlineData("app-winxp-x86.exe")]
    [InlineData("app-Windows-XP.exe")]
    [InlineData("app-winvista-x64.exe")]
    [InlineData("app-Windows-Vista-x64.exe")]
    [InlineData("app-win2000.exe")]
    [InlineData("app-win9x.exe")]
    public void RecognizesLegacyWindowsBuilds(string name)
    {
        Assert.True(AssetMatcher.IsLegacyWindows(name), name);
    }

    [Theory]
    [InlineData("clash-party-windows-2.0.6-x64-setup.exe")]
    [InlineData("app-win10-x64.exe")]
    [InlineData("app-win11-x64.exe")]
    [InlineData("app-windows10-x64.exe")]
    [InlineData("app-win32-x64.exe")]
    [InlineData("app-win64-x64.exe")]
    [InlineData("app-windows-x64.exe")]
    [InlineData("app-windows-7zip.exe")]
    [InlineData("app-2018-windows-x64.exe")]
    public void DoesNotTreatModernOrGenericWindowsBuildsAsLegacy(string name)
    {
        Assert.False(AssetMatcher.IsLegacyWindows(name), name);
    }

    [Fact]
    public void ClashPartyStyleReleasePicksTheRegularWindowsBuildNotTheWindows7One()
    {
        // The Windows files of mihomo-party-org/clash-party v2.0.6: the regular build is called
        // "windows", the legacy build is called "win7", and there is no "win10" asset at all.
        ReleaseAsset[] assets =
        [
            Asset("clash-party-win7-2.0.6-ia32-portable.7z"),
            Asset("clash-party-win7-2.0.6-ia32-setup.exe"),
            Asset("clash-party-win7-2.0.6-x64-portable.7z"),
            Asset("clash-party-win7-2.0.6-x64-setup.exe"),
            Asset("clash-party-windows-2.0.6-arm64-portable.7z"),
            Asset("clash-party-windows-2.0.6-arm64-setup.exe"),
            Asset("clash-party-windows-2.0.6-ia32-portable.7z"),
            Asset("clash-party-windows-2.0.6-ia32-setup.exe"),
            Asset("clash-party-windows-2.0.6-x64-portable.7z"),
            Asset("clash-party-windows-2.0.6-x64-setup.exe"),
        ];
        ReleaseAsset[] reversed = assets.Reverse().ToArray();

        Assert.Equal("clash-party-windows-2.0.6-x64-setup.exe", AssetMatcher.ForPlatform(assets, "x86_64")!.Name);
        Assert.Equal("clash-party-windows-2.0.6-x64-setup.exe", AssetMatcher.ForPlatform(reversed, "x86_64")!.Name);
        Assert.Equal("clash-party-windows-2.0.6-ia32-setup.exe", AssetMatcher.ForPlatform(assets, "x86")!.Name);
        Assert.Equal("clash-party-windows-2.0.6-arm64-setup.exe", AssetMatcher.ForPlatform(assets, "aarch64")!.Name);

        Assert.Equal(["clash-party-windows-2.0.6-x64-setup.exe"],
            AssetMatcher.WindowsInstallers(assets, "x86_64").Select(asset => asset.Name).ToArray());
        Assert.Equal(["clash-party-win7-2.0.6-x64-setup.exe"],
            AssetMatcher.LegacyWindowsInstallers(assets, "x86_64").Select(asset => asset.Name).ToArray());

        GitHubBinding binding = Binding(b => b.Repository = "mihomo-party-org/clash-party");
        GitHubFeedEntry entry = GitHubFeed.Resolve(binding, [Release("v2.0.6", assets: assets.Select(asset => asset.Name).ToArray())]);
        Assert.True(entry.Installable);
        Assert.Null(entry.Problem);
        Assert.Equal("clash-party-windows-2.0.6-x64-setup.exe", entry.Asset!.Name);
    }

    [Fact]
    public void PreviewForClashPartySelectsTheRegularWindowsBuildAndHidesTheWindows7One()
    {
        GitHubClient.ForgetCached();
        GitHubClient.HandlerFactory = () => new StubHandler(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("/releases", StringComparison.Ordinal))
            {
                return JsonResponse([Release("v2.0.6", assets:
                [
                    "clash-party-win7-2.0.6-x64-setup.exe",
                    "clash-party-windows-2.0.6-x64-setup.exe",
                    "clash-party-windows-2.0.6-arm64-setup.exe",
                    "clash-party-linux-2.0.6-x64.tar.gz",
                    "clash-party-macos-2.0.6-x64.pkg",
                ])]);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"full_name":"mihomo-party-org/clash-party","default_branch":"main"}""", Encoding.UTF8, "application/json"),
            };
        });
        GitHubReleases manager = new();
        manager.Initialize();

        GitHubBindingPreview preview = manager.Preview(
            Binding(b => b.Repository = "mihomo-party-org/clash-party"), forceRefresh: true);
        Assert.True(preview.Ok);
        Assert.Null(preview.Error);
        Assert.Null(preview.Problem);
        Assert.Equal("clash-party-windows-2.0.6-x64-setup.exe", preview.SelectedAsset!.Name);
        Assert.Equal(["clash-party-windows-2.0.6-x64-setup.exe"],
            preview.WindowsAssets.Select(asset => asset.Name).ToArray());
    }

    [Fact]
    public void ARegexRuleMatchingBothLegacyAndRegularBuildsStillPrefersTheRegularOne()
    {
        ReleaseAsset[] assets =
        [
            Asset("Tool-1.0-win7-x64-setup.exe"),
            Asset("Tool-1.0-windows-x64-setup.exe"),
        ];
        GitHubBinding regex = Binding(b => { b.AssetPattern = "setup\\.exe$"; b.AssetPatternMode = "regex"; });
        Assert.Equal("Tool-1.0-windows-x64-setup.exe", AssetMatcher.Select(assets, regex)!.Name);
        Assert.Equal("Tool-1.0-windows-x64-setup.exe", AssetMatcher.Select(assets.Reverse().ToArray(), regex)!.Name);

        // A rule that names the legacy build explicitly is still honoured.
        GitHubBinding exact = Binding(b => { b.AssetPattern = "Tool-1.0-win7-x64-setup.exe"; b.AssetPatternMode = "exact"; });
        Assert.Equal("Tool-1.0-win7-x64-setup.exe", AssetMatcher.Select(assets, exact)!.Name);
    }

    [Fact]
    public void AReleaseWithOnlyLegacyWindowsBuildsExplainsWhyNothingWasSelected()
    {
        GitHubRelease release = Release("v2.0.0", assets: ["Tool-win7-x64-setup.exe", "Tool-win7-x64-portable.7z"]);
        GitHubFeedEntry entry = GitHubFeed.Resolve(Binding(), [release]);
        Assert.False(entry.Installable);
        Assert.Null(entry.Error);
        Assert.Null(entry.Asset);
        Assert.Equal(
            CoreTools.Translate("This release only offers builds for older Windows versions (such as Windows 7 or 8), which UniGetUI does not support."),
            entry.Problem);

        GitHubFeedEntry extension = GitHubFeed.Resolve(Binding(b => b.AssetExtension = ".exe"), [release]);
        Assert.False(extension.Installable);
        Assert.Equal(entry.Problem, extension.Problem);

        Assert.Null(AssetMatcher.ForExtension([Asset("Tool-win7-x64-setup.exe")], ".exe", "x86_64"));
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

    // ── Versions ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("app-v2.0.1", "2.0.1")]
    [InlineData("release-2024.1", "2024.1")]
    [InlineData("v1.2.3-beta.1", "1.2.3-beta.1")]
    [InlineData("v1.2.0-rc.2", "1.2.0-rc.2")]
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

    [Fact]
    public void OrdersPreReleasesAfterTheirPreviousBetaAndBeforeTheStableRelease()
    {
        Assert.True(GitHubVersion.Compare("1.2.0-beta.1", "1.2.0-beta.2") < 0);
        Assert.True(GitHubVersion.Compare("1.2.0-beta.2", "1.2.0-rc.1") < 0);
        Assert.True(GitHubVersion.Compare("1.2.0-beta.1", "1.2.0") < 0);
        Assert.True(GitHubVersion.Compare("1.2.0", "1.2.0-beta.1") > 0);
        Assert.True(GitHubVersion.Compare("1.2.0-beta.2", "1.2.0-beta.10") < 0);
    }

    [Fact]
    public void DetectsUpdatesBetweenPreReleaseBetas()
    {
        GitHubRelease[] preReleases =
        [
            Release("v1.2.0-beta.2", prerelease: true, assets: ["Tool-x64.exe"]),
            Release("v1.2.0-beta.1", prerelease: true, assets: ["Tool-x64.exe"]),
        ];
        GitHubFeedEntry preRelease = GitHubFeed.Resolve(Binding(b => b.Channel = "pre-release"), preReleases);
        Assert.Equal("1.2.0-beta.2", preRelease.Version);
        Assert.True(preRelease.Installable);
        Assert.True(GitHubVersion.Compare(preRelease.Version, "1.2.0-beta.1") > 0);

        // The stable channel waits for the stable release and never offers a beta.
        GitHubFeedEntry stableWaiting = GitHubFeed.Resolve(Binding(), preReleases);
        Assert.False(stableWaiting.Installable);
        Assert.Null(stableWaiting.Release);

        // Once the stable release is published it is newer than the betas, so both channels
        // pick it (the pre-release channel includes stable releases too).
        GitHubRelease[] withStable = [Release("v1.2.0", assets: ["Tool-x64.exe"]), .. preReleases];
        GitHubFeedEntry stable = GitHubFeed.Resolve(Binding(), withStable);
        Assert.Equal("1.2.0", stable.Version);
        Assert.Equal("v1.2.0", stable.Release!.TagName);
        GitHubFeedEntry latest = GitHubFeed.Resolve(Binding(b => b.Channel = "pre-release"), withStable);
        Assert.Equal("1.2.0", latest.Version);
        Assert.Equal("v1.2.0", latest.Release!.TagName);
    }

    [Fact]
    public void StableChannelNeverSelectsAPreReleaseEvenWhenThatVersionIsRequested()
    {
        GitHubRelease[] releases =
        [
            Release("v1.2.0-beta.1", prerelease: true, assets: ["Tool-x64.exe"]),
            Release("v1.2.0", assets: ["Tool-x64.exe"]),
        ];
        GitHubFeedEntry stable = GitHubFeed.Resolve(Binding(), releases, "1.2.0");
        Assert.Equal("v1.2.0", stable.Release!.TagName);
        Assert.True(stable.Installable);

        GitHubFeedEntry onlyBeta = GitHubFeed.Resolve(Binding(), [Release("v1.2.0-beta.1", prerelease: true, assets: ["Tool-x64.exe"])], "1.2.0");
        Assert.False(onlyBeta.Installable);
        Assert.Null(onlyBeta.Release);
    }

    [Fact]
    public void PicksTheHighestVersionInsteadOfTheFirstReleaseInTheArray()
    {
        var older = Release("v2.0.0", assets: ["Tool-x64.exe"]);
        older.PublishedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var hotfix = Release("v1.4.6", assets: ["Tool-x64.exe"]);
        hotfix.PublishedAt = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);

        GitHubFeedEntry entry = GitHubFeed.Resolve(Binding(), [hotfix, older]);
        Assert.Equal("v2.0.0", entry.Release!.TagName);
        Assert.Equal("2.0.0", entry.Version);
    }

    [Fact]
    public void ResolvesASpecificallyRequestedVersionOrTag()
    {
        GitHubRelease[] releases = [Release("v2.0.0", assets: ["Tool-x64.exe"]), Release("v1.2.0", assets: ["Tool-x64.exe"])];
        GitHubFeedEntry entry = GitHubFeed.Resolve(Binding(), releases, "1.2.0");
        Assert.Equal("1.2.0", entry.Version);
        Assert.Equal("v1.2.0", entry.Release!.TagName);
        Assert.Equal("v2.0.0", GitHubFeed.Resolve(Binding(), releases, "v2.0.0").Release!.TagName);

        GitHubRelease[] preReleases =
        [
            Release("v1.2.0-beta.2", prerelease: true, assets: ["Tool-x64.exe"]),
            Release("v1.2.0-beta.1", prerelease: true, assets: ["Tool-x64.exe"]),
        ];
        Assert.Equal("v1.2.0-beta.1", GitHubFeed.Resolve(Binding(b => b.Channel = "pre-release"), preReleases, "1.2.0-beta.1").Release!.TagName);
    }

    [Fact]
    public void ReportsAProblemWhenNoAssetMatches()
    {
        GitHubRelease[] releases = [Release("v1.2.0", assets: ["Tool-arm64.exe"])];
        GitHubFeedEntry entry = GitHubFeed.Resolve(Binding(), releases);
        Assert.False(entry.Installable);
        Assert.NotNull(entry.Problem);
        Assert.Null(entry.Error);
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

    // ── Repository parsing and storage ────────────────────────────────────────

    [Theory]
    [InlineData("owner/repo", "owner/repo")]
    [InlineData("https://github.com/owner/repo", "owner/repo")]
    [InlineData("https://github.com/owner/repo.git", "owner/repo")]
    [InlineData("https://github.com/owner/repo/releases/latest", "owner/repo")]
    [InlineData("https://github.com/owner/repo/releases/tag/v1.2.3", "owner/repo")]
    [InlineData("https://github.com/owner/repo/releases/download/v1.2.3/Tool-Setup.exe", "owner/repo")]
    [InlineData("https://github.com/owner/repo/releases", "owner/repo")]
    [InlineData("https://github.com/owner/repo/", "owner/repo")]
    [InlineData("github.com/owner/repo", "owner/repo")]
    public void ParsesRepositoryAddresses(string input, string expected)
    {
        Assert.True(GitHubBinding.TryParseRepository(input, out string repository));
        Assert.Equal(expected, repository);
    }

    [Fact]
    public void PrefersTheInstallerFamilyOfTheInstalledApp()
    {
        ReleaseAsset[] assets = [Asset("Tool_1.2.0_x64_en-US.msi"), Asset("Tool_1.2.0_x64-setup.exe")];

        // An app installed by the NSIS/Inno installer keeps getting the .exe installer.
        Assert.Equal("Tool_1.2.0_x64-setup.exe",
            AssetMatcher.Select(assets, Binding(binding => binding.UninstallKey = "Updainium"))?.Name);
        Assert.Equal("Tool_1.2.0_x64-setup.exe",
            AssetMatcher.Select(assets, Binding(binding => binding.UninstallKey = "{F4FEF76C-1AA9-441C-AF7E-D27F58D898D1}_is1"))?.Name);

        // An MSI installation (product code "{GUID}") keeps getting the MSI.
        Assert.Equal("Tool_1.2.0_x64_en-US.msi",
            AssetMatcher.Select(assets, Binding(binding => binding.UninstallKey = "{0ECBD30F-8742-49FB-B29C-7C437FD4472F}"))?.Name);

        // Without an installed app, the default ranking (MSI first) still applies.
        Assert.Equal("Tool_1.2.0_x64_en-US.msi", AssetMatcher.Select(assets, Binding())?.Name);

        // The preference never hides a release that only ships the other family.
        ReleaseAsset[] onlyExe = [Asset("Tool_1.2.0_x64-setup.exe")];
        Assert.Equal("Tool_1.2.0_x64-setup.exe",
            AssetMatcher.Select(onlyExe, Binding(binding => binding.UninstallKey = "{0ECBD30F-8742-49FB-B29C-7C437FD4472F}"))?.Name);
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
        Assert.Equal("ip7z/7zip", GitHubDiscovery.FindRepository(
            ["https://download.example/7z.exe", "https://github.com/ip7z/7zip/releases/download/26.06/7z2606.exe"]));
        Assert.Null(GitHubDiscovery.FindRepository(["https://example.com/setup.exe", null]));
    }

    [Fact]
    public void SuggestsRepositoriesFromWinGetManifests()
    {
        ArpEntries.Source = () => [Entry("Tool_is1", "Tool", "1.0")];
        string appId = GitHubDiscovery.AppId("Tool_is1", false);
        Assert.Equal("user|tool_is1", appId);

        IReadOnlyList<GitHubSuggestion> suggestions = GitHubDiscovery.SuggestBindings(
            new Dictionary<string, string> { [appId] = "https://github.com/owner/tool/releases/download/v1.0.0/Tool-Setup.exe" });
        GitHubSuggestion suggestion = Assert.Single(suggestions);
        Assert.Equal("owner/tool", suggestion.Repository);
        Assert.Equal(GitHubDiscovery.WinGetSource, suggestion.Source);
        Assert.Equal("Tool", suggestion.App.DisplayName);

        // A repository that is already bound is not suggested again.
        GitHubBindingStore.Upsert(Binding(b => b.Repository = "owner/tool"));
        Assert.Empty(GitHubDiscovery.SuggestBindings(new Dictionary<string, string> { [appId] = "owner/tool" }));

        // Without a manifest link the app yields no suggestion: it registered no publisher link.
        GitHubBindingStore.Remove("owner/tool");
        Assert.Empty(GitHubDiscovery.SuggestBindings());
    }

    [Fact]
    public void SuggestsEachRepositoryOnlyOnceWhenSeveralAppsPointAtIt()
    {
        ArpEntries.Source = () => [Entry("Updainium_user", "Updainium", "1.0"), Entry("Updainium_machine", "Updainium", "1.0", perMachine: true)];
        string userApp = GitHubDiscovery.AppId("Updainium_user", false);
        string machineApp = GitHubDiscovery.AppId("Updainium_machine", true);

        IReadOnlyList<GitHubSuggestion> suggestions = GitHubDiscovery.SuggestBindings(
            new Dictionary<string, string>
            {
                [userApp] = "livrasand/Updainium",
                [machineApp] = "livrasand/updainium",
            });

        GitHubSuggestion suggestion = Assert.Single(suggestions);
        Assert.Equal("livrasand/Updainium", suggestion.Repository);
    }

    [Fact]
    public void CachesWinGetManifestLinksUntilTheyExpire()
    {
        GitHubWinGetCache.TestPathOverride = Path.Combine(_directory, "winget-manifests.json");
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            GitHubWinGetCache.Save(
            [
                new GitHubWinGetEntry { Id = "Owner.Tool", Repository = "owner/tool", CheckedAt = now.ToString("O") },
                new GitHubWinGetEntry { Id = "Owner.Other", Repository = null, CheckedAt = now.ToString("O") },
            ]);
            IReadOnlyList<GitHubWinGetEntry> loaded = GitHubWinGetCache.Load();
            Assert.Equal(2, loaded.Count);
            GitHubWinGetEntry tool = loaded.Single(entry => entry.Id == "Owner.Tool");
            Assert.Equal("owner/tool", tool.Repository);
            Assert.True(GitHubWinGetCache.IsFresh(tool, now));
            Assert.False(GitHubWinGetCache.IsFresh(tool, now + GitHubWinGetCache.Lifetime + TimeSpan.FromMinutes(1)));
            Assert.Null(loaded.Single(entry => entry.Id == "Owner.Other").Repository);
        }
        finally
        {
            GitHubWinGetCache.TestPathOverride = null;
        }
    }

    [Fact]
    public void SearchesRepositoriesByName()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"items":[{"full_name":"owner/tool","description":"A tool","stargazers_count":42,"html_url":"https://github.com/owner/tool","pushed_at":"2026-01-02T03:04:05Z","owner":{"login":"owner","avatar_url":"https://avatars/owner"}}]}""",
                Encoding.UTF8, "application/json"),
        });
        GitHubClient.HandlerFactory = () => handler;

        GitHubRepoCandidate candidate = Assert.Single(GitHubDiscovery.SearchRepositories("Tool Name"));
        Assert.Equal("owner/tool", candidate.FullName);
        Assert.Equal("A tool", candidate.Description);
        Assert.Equal(42, candidate.Stars);
        Assert.Equal("owner", candidate.Owner);
        Assert.Equal("https://github.com/owner/tool", candidate.HtmlUrl);
        string searchUrl = handler.Requests[0].RequestUri!.OriginalString;
        Assert.Contains("q=" + Uri.EscapeDataString("\"Tool Name\" in:name"), searchUrl);
        Assert.Contains("sort=stars", searchUrl);
        Assert.Empty(GitHubDiscovery.SearchRepositories("  "));
    }

    [Theory]
    [InlineData("BCUninstaller 6.3.0.0", "BCUninstaller")]
    [InlineData("Gopeed 版本 2.0.0", "Gopeed")]
    [InlineData("Game Cheats Manager 版本 2.5.5", "Game Cheats Manager")]
    [InlineData("PiliPlus 版本 2.2.1+5655", "PiliPlus")]
    [InlineData("Tool (64-bit)", "Tool")]
    [InlineData("Tool（64 位）", "Tool")]
    [InlineData("Python 3.12.4 (64-bit)", "Python")]
    [InlineData("7-Zip 24.09 (x64)", "7-Zip")]
    [InlineData("VoiceStudio 0.5.7", "VoiceStudio")]
    [InlineData("Updainium", "Updainium")]
    [InlineData("  Tool  ", "Tool")]
    [InlineData("", "")]
    public void CleansDisplayNamesForSearch(string displayName, string expected) =>
        Assert.Equal(expected, GitHubDiscovery.SearchName(displayName));

    [Fact]
    public void SearchesRepositoriesWithCleanedDisplayNames()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"items":[]}""", Encoding.UTF8, "application/json"),
        });
        GitHubClient.HandlerFactory = () => handler;

        Assert.Empty(GitHubDiscovery.SearchRepositories(GitHubDiscovery.SearchName("BCUninstaller 6.3.0.0")));
        Assert.Empty(GitHubDiscovery.SearchRepositories(GitHubDiscovery.SearchName("Game Cheats Manager 版本 2.5.5")));
        Assert.Empty(GitHubDiscovery.SearchRepositories(GitHubDiscovery.SearchName("Gopeed 版本 2.0.0")));

        Assert.Equal(3, handler.Requests.Count);
        string versioned = handler.Requests[0].RequestUri!.OriginalString;
        Assert.Contains("q=" + Uri.EscapeDataString("BCUninstaller in:name"), versioned);
        Assert.DoesNotContain("6.3.0.0", versioned);
        string phrase = handler.Requests[1].RequestUri!.OriginalString;
        Assert.Contains("q=" + Uri.EscapeDataString("\"Game Cheats Manager\" in:name"), phrase);
        Assert.DoesNotContain("2.5.5", phrase);
        string single = handler.Requests[2].RequestUri!.OriginalString;
        Assert.Contains("q=" + Uri.EscapeDataString("Gopeed in:name"), single);
        Assert.DoesNotContain("2.0.0", single);
    }

    [Fact]
    public void ValidatesTokensBeforeTheyAreStored()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.EndsWith("/user", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            return request.Headers.Authorization?.Parameter == "good-token"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"login":"octocat"}""", Encoding.UTF8, "application/json"),
                }
                : StatusResponse(HttpStatusCode.Unauthorized);
        });
        GitHubClient.HandlerFactory = () => handler;

        Assert.Equal("octocat", GitHubClient.ValidateToken(" good-token "));
        GitHubAuthenticationException rejected = Assert.Throws<GitHubAuthenticationException>(() => GitHubClient.ValidateToken("bad-token"));
        Assert.Equal(GitHubErrors.InvalidTokenMessage, rejected.Message);
        Assert.Throws<ArgumentException>(() => GitHubClient.ValidateToken("   "));
    }

    [Fact]
    public void RequestsTheNewestHundredReleases()
    {
        var handler = new StubHandler(_ => JsonResponse([Release("v1.0.0", assets: ["Tool-x64.exe"])]));
        GitHubClient.HandlerFactory = () => handler;

        GitHubClient.GetReleases("owner/repo", forceRefresh: true);
        string url = Assert.Single(handler.Requests).RequestUri!.OriginalString;
        Assert.Contains("/repos/owner/repo/releases?per_page=100", url);
    }

    [Fact]
    public void DescribesGitHubErrorsForUsers()
    {
        DateTimeOffset reset = new(2026, 1, 2, 3, 4, 0, TimeSpan.Zero);
        string expectedTime = reset.ToLocalTime().ToString("HH:mm");
        string anonymous = GitHubErrors.Describe(new GitHubRateLimitException("ignored", reset, authenticated: false));
        Assert.Contains(expectedTime, anonymous);
        Assert.DoesNotContain("ignored", anonymous);
        string authenticated = GitHubErrors.Describe(new GitHubRateLimitException("ignored", reset, authenticated: true));
        Assert.Contains(expectedTime, authenticated);
        Assert.NotEqual(anonymous, authenticated);

        string network = GitHubErrors.Describe(new HttpRequestException("The SSL connection could not be established."));
        Assert.Contains("The SSL connection could not be established.", network);
        string http = GitHubErrors.Describe(new GitHubHttpException(502, "Bad Gateway"));
        Assert.Contains("502", http);
        Assert.Contains("Bad Gateway", http);
        Assert.NotEmpty(GitHubErrors.Describe(new GitHubNotFoundException(GitHubErrors.NotFoundMessage)));
        Assert.NotEmpty(GitHubErrors.Describe(new TimeoutException("timed out")));
    }

    private static TaskCanceledException SimulatedTimeout() =>
        new("simulated timeout", new TimeoutException());

    [Fact]
    public void TimeoutsAreReportedAsEntriesInsteadOfEscapingResolve()
    {
        GitHubBinding binding = Binding(b =>
        {
            b.UninstallKey = "{TOOL}";
            b.UninstallPerMachine = false;
            b.Scope = "user";
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [Entry("{TOOL}", "Tool", "1.0")];
        GitHubClient.ForgetCached();
        GitHubClient.HandlerFactory = () => new StubHandler(_ => throw SimulatedTimeout());
        GitHubReleases manager = new();
        manager.Initialize();

        GitHubFeedEntry entry = manager.Resolve(binding, forceRefresh: true);
        Assert.False(entry.Installable);
        Assert.IsType<TaskCanceledException>(entry.Error);
        Assert.Equal(GitHubErrors.Describe(SimulatedTimeout()), entry.Problem);
        Assert.Null(entry.CachedFrom);
    }

    [Fact]
    public void ATimeoutInOneRepositoryDoesNotBreakTheOtherEntries()
    {
        GitHubBinding slow = Binding(b =>
        {
            b.Repository = "owner/slow";
            b.Name = "Slow";
            b.UninstallKey = "{SLOW}";
            b.UninstallPerMachine = false;
            b.Scope = "user";
        });
        GitHubBinding fast = Binding(b =>
        {
            b.Repository = "owner/fast";
            b.Name = "Fast";
            b.UninstallKey = "{FAST}";
            b.UninstallPerMachine = false;
            b.Scope = "user";
        });
        GitHubBindingStore.Upsert(slow);
        GitHubBindingStore.Upsert(fast);
        ArpEntries.Source = () => [Entry("{SLOW}", "Slow", "1.0"), Entry("{FAST}", "Fast", "1.0")];
        GitHubClient.ForgetCached();
        GitHubClient.HandlerFactory = () => new StubHandler(request =>
            request.RequestUri!.AbsoluteUri.Contains("/repos/owner/slow/")
                ? throw SimulatedTimeout()
                : JsonResponse([Release("v2.0.0", assets: ["Fast-x64.exe"])]));
        GitHubReleases manager = new();
        manager.Initialize();

        IReadOnlyList<GitHubFeedEntry> entries = manager.ListEntries();
        Assert.Equal(2, entries.Count);
        GitHubFeedEntry slowEntry = entries.Single(entry => entry.Binding.Repository == "owner/slow");
        Assert.IsType<TaskCanceledException>(slowEntry.Error);
        Assert.Equal(GitHubErrors.Describe(SimulatedTimeout()), slowEntry.Problem);
        GitHubFeedEntry fastEntry = entries.Single(entry => entry.Binding.Repository == "owner/fast");
        Assert.Null(fastEntry.Error);
        Assert.Equal("2.0.0", fastEntry.Version);
        Assert.Equal("Fast-x64.exe", fastEntry.Asset!.Name);
        Assert.True(fastEntry.Installable);
    }

    [Fact]
    public void PreviewReportsTimeoutWithoutThrowing()
    {
        GitHubClient.ForgetCached();
        GitHubClient.HandlerFactory = () => new StubHandler(_ => throw SimulatedTimeout());
        GitHubReleases manager = new();
        manager.Initialize();

        GitHubBindingPreview preview = manager.Preview(Binding(), forceRefresh: true);
        Assert.False(preview.Ok);
        Assert.Equal(GitHubErrors.Describe(SimulatedTimeout()), preview.Error);
        Assert.Null(preview.Problem);
    }

    [Fact]
    public void ValidateTokenPropagatesTimeouts()
    {
        GitHubClient.HandlerFactory = () => new StubHandler(_ => throw SimulatedTimeout());
        Assert.Throws<TaskCanceledException>(() => GitHubClient.ValidateToken("good-token"));
    }

    private static GitHubSuggestion Suggestion(
        string key, string name, string repository, bool perMachine = false, string source = GitHubDiscovery.WinGetSource) =>
        new(new InstalledAppInfo(key, perMachine, name, "1.0", "Vendor", null, null, null), repository, source);

    private static GitHubBindingPreview SuccessfulPreview(string repository, string assetName = "Tool-Setup-2.0.0.exe") =>
        new(true, repository, null, "2.0.0", "v2.0.0", null, null, null, null, false,
            new ReleaseAsset(assetName, new Uri($"https://github.com/{repository}/releases/download/v2.0.0/{assetName}"), null, 1000),
            null, [], [], null);

    [Fact]
    public void BindsSelectedSuggestionsAndReportsFailures()
    {
        IReadOnlyList<GitHubSuggestion> suggestions =
        [
            Suggestion("A_is1", "Alpha", "owner/alpha"),
            Suggestion("B_is1", "Beta", "owner/beta"),
            Suggestion("C_is1", "Gamma", "owner/alpha"),
        ];
        List<GitHubBinding> saved = [];
        List<(int Done, int Total)> progress = [];
        GitHubBulkOutcome outcome = GitHubBulkBinder.Bind(
            suggestions,
            includePrerelease: false,
            allowUnsigned: true,
            preview: draft => draft.Repository == "owner/beta"
                ? new GitHubBindingPreview(false, "owner/beta", null, null, null, null, null, null, null, false,
                    null, null, [], [], "Repository not found.")
                : SuccessfulPreview(draft.Repository),
            save: saved.Add,
            progress: (done, total) => progress.Add((done, total)));

        Assert.Equal(1, outcome.Bound);
        GitHubBinding draft = Assert.Single(saved);
        Assert.Equal("owner/alpha", draft.Repository);
        Assert.Equal("Alpha", draft.Name);
        Assert.Equal("A_is1", draft.UninstallKey);
        Assert.False(draft.UninstallPerMachine);
        Assert.Equal("user", draft.Scope);
        Assert.Equal("stable", draft.Channel);
        Assert.True(draft.AllowUnsigned);
        Assert.True(draft.AutoMatched);
        Assert.Null(draft.AssetPattern);
        Assert.False(string.IsNullOrWhiteSpace(draft.AddedAt));

        Assert.Equal(2, outcome.Failures.Count);
        GitHubBulkFailure beta = outcome.Failures.Single(failure => failure.Repository == "owner/beta");
        Assert.Equal("Beta", beta.App.DisplayName);
        Assert.Equal("Repository not found.", beta.Reason);
        GitHubBulkFailure duplicate = outcome.Failures.Single(failure => failure.App.DisplayName == "Gamma");
        Assert.Equal("owner/alpha", duplicate.Repository);
        Assert.Equal(CoreTools.Translate("This repository is already bound to another app."), duplicate.Reason);
        Assert.Equal(new[] { (1, 3), (2, 3), (3, 3) }, progress);
    }

    [Fact]
    public void BulkDraftHonoursChannelAndScopeOptions()
    {
        GitHubBinding preRelease = GitHubBulkBinder.DraftFor(
            Suggestion("{MACHINE}", "Machine Tool", "owner/machine", perMachine: true, source: GitHubDiscovery.PublisherSource),
            includePrerelease: true,
            allowUnsigned: false);
        Assert.Equal("pre-release", preRelease.Channel);
        Assert.False(preRelease.AllowUnsigned);
        Assert.Equal("machine", preRelease.Scope);
        Assert.True(preRelease.UninstallPerMachine);
        Assert.True(preRelease.AutoMatched);
        Assert.Equal("owner/machine", preRelease.Repository);
    }

    [Fact]
    public void BulkBindRecordsTimeoutsAndStopsWhenCancelled()
    {
        IReadOnlyList<GitHubSuggestion> suggestions =
        [
            Suggestion("A_is1", "Alpha", "owner/alpha"),
            Suggestion("B_is1", "Beta", "owner/beta"),
        ];
        GitHubBulkOutcome timedOut = GitHubBulkBinder.Bind(
            suggestions,
            includePrerelease: false,
            allowUnsigned: false,
            preview: _ => throw SimulatedTimeout(),
            save: _ => { });
        Assert.Equal(0, timedOut.Bound);
        Assert.Equal(2, timedOut.Failures.Count);
        Assert.All(timedOut.Failures, failure => Assert.Equal(GitHubErrors.Describe(SimulatedTimeout()), failure.Reason));

        List<GitHubBinding> saved = [];
        int checks = 0;
        GitHubBulkOutcome cancelled = GitHubBulkBinder.Bind(
            suggestions,
            includePrerelease: false,
            allowUnsigned: false,
            preview: draft => SuccessfulPreview(draft.Repository),
            save: saved.Add,
            cancelled: () => checks++ > 0);
        Assert.Equal(1, cancelled.Bound);
        Assert.Empty(cancelled.Failures);
        Assert.Equal("owner/alpha", Assert.Single(saved).Repository);
    }

    [Fact]
    public void BulkBindUsesTheRealPreviewAndReportsMissingRepositories()
    {
        GitHubClient.ForgetCached();
        GitHubClient.HandlerFactory = () => new StubHandler(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("/repos/owner/missing", StringComparison.Ordinal))
                return StatusResponse(HttpStatusCode.NotFound);
            if (url.Contains("/releases", StringComparison.Ordinal))
                return JsonResponse([Release("v2.0.0", assets: ["Tool-x64.exe"])]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"full_name":"owner/ok","default_branch":"main"}""", Encoding.UTF8, "application/json"),
            };
        });
        GitHubReleases manager = new();
        manager.Initialize();

        List<GitHubBinding> saved = [];
        GitHubBulkOutcome outcome = GitHubBulkBinder.Bind(
            [
                Suggestion("{OK}", "Tool", "owner/ok"),
                Suggestion("{MISSING}", "Missing", "owner/missing"),
            ],
            includePrerelease: false,
            allowUnsigned: false,
            preview: draft => manager.Preview(draft, forceRefresh: false),
            save: saved.Add);

        Assert.Equal(1, outcome.Bound);
        GitHubBinding draft = Assert.Single(saved);
        Assert.Equal("owner/ok", draft.Repository);
        Assert.Equal("{OK}", draft.UninstallKey);
        GitHubBulkFailure failure = Assert.Single(outcome.Failures);
        Assert.Equal("owner/missing", failure.Repository);
        Assert.Equal(GitHubErrors.Describe(new GitHubNotFoundException(GitHubErrors.NotFoundMessage)), failure.Reason);
    }

    [Fact]
    public void BulkBindRetriesARepositoryAfterAFailedPreview()
    {
        IReadOnlyList<GitHubSuggestion> suggestions =
        [
            Suggestion("A1_is1", "Alpha One", "owner/alpha"),
            Suggestion("A2_is1", "Alpha Two", "owner/alpha"),
            Suggestion("A3_is1", "Alpha Three", "owner/alpha"),
        ];
        List<GitHubBinding> saved = [];
        int previews = 0;
        GitHubBulkOutcome outcome = GitHubBulkBinder.Bind(
            suggestions,
            includePrerelease: false,
            allowUnsigned: false,
            preview: draft =>
            {
                previews++;
                return previews == 1
                    ? new GitHubBindingPreview(false, draft.Repository, null, null, null, null, null, null, null, false,
                        null, null, [], [], "Temporary failure.")
                    : SuccessfulPreview(draft.Repository);
            },
            save: saved.Add);

        Assert.Equal(1, outcome.Bound);
        Assert.Equal(2, previews);
        GitHubBinding draft = Assert.Single(saved);
        Assert.Equal("Alpha Two", draft.Name);
        Assert.Equal("A2_is1", draft.UninstallKey);
        Assert.Equal(2, outcome.Failures.Count);
        Assert.Equal("Alpha One", outcome.Failures[0].App.DisplayName);
        Assert.Equal("Temporary failure.", outcome.Failures[0].Reason);
        Assert.Equal("Alpha Three", outcome.Failures[1].App.DisplayName);
        Assert.Equal(CoreTools.Translate("This repository is already bound to another app."), outcome.Failures[1].Reason);
    }

    [Fact]
    public void BulkBindSkipsRepositoriesThatAreAlreadyBound()
    {
        IReadOnlyList<GitHubSuggestion> suggestions =
        [
            Suggestion("A_is1", "Alpha", "owner/alpha"),
            Suggestion("B_is1", "Beta", "owner/beta"),
        ];
        List<GitHubBinding> saved = [];
        List<string> previewed = [];
        GitHubBulkOutcome outcome = GitHubBulkBinder.Bind(
            suggestions,
            includePrerelease: false,
            allowUnsigned: false,
            preview: draft =>
            {
                previewed.Add(draft.Repository);
                return SuccessfulPreview(draft.Repository);
            },
            save: saved.Add,
            isBound: repository => repository == "owner/alpha");

        Assert.Equal(1, outcome.Bound);
        GitHubBinding draft = Assert.Single(saved);
        Assert.Equal("owner/beta", draft.Repository);
        Assert.Equal(new[] { "owner/beta" }, previewed);
        GitHubBulkFailure failure = Assert.Single(outcome.Failures);
        Assert.Equal("owner/alpha", failure.Repository);
        Assert.Equal("Alpha", failure.App.DisplayName);
        Assert.Equal(CoreTools.Translate("This repository is already bound."), failure.Reason);

        // A binding saved while the preview was running must not be overwritten either.
        int checks = 0;
        saved.Clear();
        GitHubBulkOutcome raced = GitHubBulkBinder.Bind(
            [Suggestion("A_is1", "Alpha", "owner/alpha")],
            includePrerelease: false,
            allowUnsigned: false,
            preview: candidate => SuccessfulPreview(candidate.Repository),
            save: saved.Add,
            isBound: _ => checks++ > 0);
        Assert.Equal(0, raced.Bound);
        Assert.Empty(saved);
        Assert.Equal(2, checks);
        Assert.Equal(CoreTools.Translate("This repository is already bound."), Assert.Single(raced.Failures).Reason);
    }

    [Fact]
    public void BulkSummaryListsOnlyTheFirstFailuresAndGroupsTheRest()
    {
        Assert.Equal(
            CoreTools.Translate("Bound {0} repositories.", 3),
            GitHubBulkBinder.Summarize(new GitHubBulkOutcome(3, [])));

        static GitHubBulkFailure Failure(int index, string reason) =>
            new(new InstalledAppInfo($"K{index}", false, $"App{index}", "1.0", "Vendor", null, null, null),
                $"owner/repo{index}",
                reason);

        GitHubBulkOutcome few = new(1, [Failure(1, "Not found."), Failure(2, "Not found.")]);
        Assert.Equal(
            CoreTools.Translate(
                "Bound {0} repositories. {1} could not be bound: {2}",
                1,
                2,
                "App1 (owner/repo1): Not found.; App2 (owner/repo2): Not found."),
            GitHubBulkBinder.Summarize(few));

        GitHubBulkOutcome many = new(0,
        [
            Failure(1, "Not found."),
            Failure(2, "Not found."),
            Failure(3, "Not found."),
            Failure(4, "Not found."),
            Failure(5, "Not found."),
            Failure(6, "Rate limit."),
            Failure(7, "Rate limit."),
            Failure(8, "Not found."),
        ]);
        string details = string.Join("; ", Enumerable.Range(1, 5).Select(i => $"App{i} (owner/repo{i}): Not found."));
        string summary = GitHubBulkBinder.Summarize(many);
        Assert.Equal(
            CoreTools.Translate(
                "Bound {0} repositories. {1} could not be bound: {2}; and {3} more, mostly: {4}",
                0,
                8,
                details,
                3,
                "Rate limit."),
            summary);
        Assert.Contains("App5 (owner/repo5)", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("App6", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("App8", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void MergesWinGetManifestLinksWithoutDroppingOtherPackages()
    {
        GitHubWinGetCache.TestPathOverride = Path.Combine(_directory, "winget-manifests.json");
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            GitHubWinGetCache.Save(
            [
                new GitHubWinGetEntry { Id = "Owner.Kept", Repository = "owner/kept", CheckedAt = now.ToString("O") },
                new GitHubWinGetEntry { Id = "Owner.Updated", Repository = "owner/old", CheckedAt = now.ToString("O") },
            ]);
            GitHubWinGetCache.Merge(
            [
                new GitHubWinGetEntry { Id = "Owner.Updated", Repository = "owner/new", CheckedAt = now.AddMinutes(1).ToString("O") },
                new GitHubWinGetEntry { Id = "Owner.Added", Repository = null, CheckedAt = now.AddMinutes(1).ToString("O") },
            ]);

            IReadOnlyList<GitHubWinGetEntry> loaded = GitHubWinGetCache.Load();
            Assert.Equal(3, loaded.Count);
            Assert.Equal("owner/kept", loaded.Single(entry => entry.Id == "Owner.Kept").Repository);
            Assert.Equal("owner/new", loaded.Single(entry => entry.Id == "Owner.Updated").Repository);
            Assert.Null(loaded.Single(entry => entry.Id == "Owner.Added").Repository);
        }
        finally
        {
            GitHubWinGetCache.TestPathOverride = null;
        }
    }

    [Fact]
    public void MatchesPerUserMsiUnderMachineHiveAcrossBothSides()
    {
        ArpEntry perUserMsi = Entry("{TOOL}", "Tool", "1.0", perMachine: false) with
        {
            Location = new ArpInstalledEntry(ArpHive.Machine, ArpView.Registry64, "{TOOL}"),
        };
        ArpEntries.Source = () => [perUserMsi];

        InstalledAppInfo app = Assert.Single(GitHubDiscovery.ListInstalledApps());
        Assert.False(app.PerMachine);
        Assert.True(app.LocatedInMachineHive);

        // The WinGet row names the same ARP entry through its registry hive, so both sides
        // must produce the same id even though the product is installed per user.
        string appId = GitHubDiscovery.AppId(app);
        Assert.Equal("machine|{tool}", appId);
        Assert.Equal(GitHubDiscovery.AppId("{TOOL}", inMachineHive: true), appId);

        GitHubSuggestion suggestion = Assert.Single(GitHubDiscovery.SuggestBindings(
            new Dictionary<string, string> { [appId] = "https://github.com/owner/tool/releases/download/v1.0.0/Tool-Setup.exe" }));
        Assert.Equal("owner/tool", suggestion.Repository);
        Assert.Equal(GitHubDiscovery.WinGetSource, suggestion.Source);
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

    // ── HTTP cache and failure reporting ──────────────────────────────────────

    [Fact]
    public void RefreshPackageIndexesKeepsTheResponseCacheAndETagRevalidation()
    {
        var handler = new StubHandler(request =>
        {
            string? ifNoneMatch = request.Headers.IfNoneMatch.FirstOrDefault()?.Tag;
            if (ifNoneMatch == "\"etag-1\"")
                return StatusResponse(HttpStatusCode.NotModified, "\"etag-1\"");
            return JsonResponse([Release("v1.2.0", assets: ["Tool-x64.exe"])], "\"etag-1\"");
        });
        GitHubClient.HandlerFactory = () => handler;
        GitHubReleases manager = new();
        manager.Initialize();

        IReadOnlyList<GitHubRelease> first = GitHubClient.GetReleases("owner/repo");
        Assert.Equal("1.2.0", GitHubFeed.VersionOf(first[0]));
        Assert.Single(handler.Requests);

        // Refreshing the package indexes drops parsed entries, not the HTTP cache.
        manager.RefreshPackageIndexes();
        Assert.Single(GitHubClient.GetReleases("owner/repo"));
        Assert.Single(handler.Requests);

        // The next forced check revalidates with If-None-Match and accepts a 304 answer.
        IReadOnlyList<GitHubRelease> revalidated = GitHubClient.GetReleases("owner/repo", forceRefresh: true);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("\"etag-1\"", Assert.Single(handler.Requests[1].Headers.IfNoneMatch).Tag);
        Assert.Equal("1.2.0", GitHubFeed.VersionOf(revalidated[0]));

        // When the network fails, the last successful answer is still used.
        handler.Respond = _ => throw new HttpRequestException("The network is unreachable.");
        IReadOnlyList<GitHubRelease> offline = GitHubClient.GetReleases("owner/repo", forceRefresh: true);
        Assert.Equal("1.2.0", GitHubFeed.VersionOf(offline[0]));
    }

    [Fact]
    public void OfflineFallbackIsReportedAsCachedDataInsteadOfASilentFreshAnswer()
    {
        var handler = new StubHandler(_ => JsonResponse([Release("v1.2.0", assets: ["Tool-x64.exe"])], "\"etag-1\""));
        GitHubClient.HandlerFactory = () => handler;
        GitHubBinding binding = Binding(b =>
        {
            b.UninstallKey = "{TOOL}";
            b.UninstallPerMachine = false;
            b.Scope = "user";
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [Entry("{TOOL}", "Tool", "1.0")];
        GitHubReleases manager = new();
        manager.Initialize();

        GitHubReleasesSnapshot online = GitHubClient.FetchReleases("owner/repo", forceRefresh: true);
        Assert.False(online.Stale);
        Assert.Equal("1.2.0", GitHubFeed.VersionOf(online.Releases[0]));

        // Offline with a previous successful answer: the apps stay usable, and the entry says
        // the data is the cached list fetched at that earlier moment.
        handler.Respond = _ => throw new HttpRequestException("The network is unreachable.");
        GitHubReleasesSnapshot offline = GitHubClient.FetchReleases("owner/repo", forceRefresh: true);
        Assert.True(offline.Stale);
        Assert.Equal(online.FetchedAt, offline.FetchedAt);
        Assert.Equal("1.2.0", GitHubFeed.VersionOf(offline.Releases[0]));

        GitHubFeedEntry staleEntry = manager.Resolve(binding, forceRefresh: true);
        Assert.Null(staleEntry.Error);
        Assert.Equal(online.FetchedAt, staleEntry.CachedFrom);
        Assert.True(staleEntry.Installable);

        // Offline without any cached answer is still a failed request, not cached data.
        GitHubClient.ForgetCached();
        GitHubFeedEntry coldEntry = manager.Resolve(binding, forceRefresh: true);
        Assert.NotNull(coldEntry.Error);
        Assert.Null(coldEntry.CachedFrom);
    }

    [Theory]
    [InlineData("rate-limit")]
    [InlineData("unauthorized")]
    [InlineData("network")]
    [InlineData("timeout")]
    public void AFailedGitHubRequestMakesTheUpdatesListingFailInsteadOfReportingNoUpdates(string failure)
    {
        GitHubBinding binding = Binding(b =>
        {
            b.UninstallKey = "{TOOL}";
            b.UninstallPerMachine = false;
            b.Scope = "user";
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [Entry("{TOOL}", "Tool", "1.0")];
        GitHubClient.HandlerFactory = () => new StubHandler(_ => failure switch
        {
            "rate-limit" => RateLimited(),
            "unauthorized" => StatusResponse(HttpStatusCode.Unauthorized),
            "timeout" => throw new TaskCanceledException("simulated timeout", new TimeoutException()),
            _ => throw new HttpRequestException("The network is unreachable."),
        });
        GitHubReleases manager = new();
        manager.Initialize();

        IReadOnlyList<IPackage> updates = manager.GetAvailableUpdates(out bool failed);
        Assert.True(failed);
        Assert.Empty(updates);

        using (PackageListingScope.EnterListingOnly())
        {
            IReadOnlyList<IPackage> listingOnlyUpdates = manager.GetAvailableUpdates(out bool listingOnlyFailed);
            Assert.True(listingOnlyFailed);
            Assert.Empty(listingOnlyUpdates);
        }

        // The installed app stays visible from the local Apps and Features data, but the
        // listing is still marked as incomplete rather than successful.
        IReadOnlyList<IPackage> installed = manager.GetInstalledPackages(out bool installedFailed);
        Assert.True(installedFailed);
        Assert.Equal(binding.PackageId, Assert.Single(installed).Id);
    }

    [Fact]
    public void ABusinessProblemIsNotReportedAsAFailedRequest()
    {
        GitHubBinding binding = Binding(b =>
        {
            b.UninstallKey = "{TOOL}";
            b.UninstallPerMachine = false;
            b.Scope = "user";
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [Entry("{TOOL}", "Tool", "1.0")];
        GitHubClient.HandlerFactory = () => new StubHandler(_ => JsonResponse([Release("v2.0.0", assets: ["Tool-portable.zip"])]));
        GitHubReleases manager = new();
        manager.Initialize();

        IReadOnlyList<IPackage> updates = manager.GetAvailableUpdates(out bool failed);
        Assert.False(failed);
        Assert.Empty(updates);

        GitHubFeedEntry entry = manager.Resolve(binding);
        Assert.False(entry.Installable);
        Assert.Null(entry.Error);
        Assert.Contains(".zip", entry.Problem);
    }

    [Fact]
    public void AWorkingRequestStillReportsAvailableUpdates()
    {
        GitHubBinding binding = Binding(b =>
        {
            b.UninstallKey = "{TOOL}";
            b.UninstallPerMachine = false;
            b.Scope = "user";
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [Entry("{TOOL}", "Tool", "1.0")];
        GitHubClient.HandlerFactory = () => new StubHandler(_ => JsonResponse([Release("v2.0.0", assets: ["Tool-x64.exe"])]));
        GitHubReleases manager = new();
        manager.Initialize();

        IReadOnlyList<IPackage> updates = manager.GetAvailableUpdates(out bool failed);
        Assert.False(failed);
        IPackage update = Assert.Single(updates);
        Assert.Equal("1.0", update.VersionString);
        Assert.Equal("2.0.0", update.NewVersionString);
    }

    private static HttpResponseMessage RateLimited()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
        response.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
        response.Headers.TryAddWithoutValidation("x-ratelimit-reset", "1893456000");
        return response;
    }

    // ── Installed-app matching ────────────────────────────────────────────────

    [Fact]
    public void AnUninstallKeyOnlyMatchesItsOwnScope()
    {
        GitHubBinding binding = Binding(b =>
        {
            b.UninstallKey = "{SAME}";
            b.UninstallPerMachine = false;
        });
        ArpEntry perMachine = Entry("{SAME}", "Tool", "2.0", perMachine: true);
        ArpEntry perUser = Entry("{SAME}", "Tool", "1.0", perMachine: false);
        GitHubReleases manager = new();
        manager.Initialize();

        var found = manager.FindInstalled(binding, [perMachine, perUser]);
        Assert.NotNull(found);
        Assert.False(found!.Value.Entry.PerMachine);
        Assert.Equal("1.0", found.Value.InstalledVersion);

        binding.UninstallPerMachine = true;
        Assert.True(manager.FindInstalled(binding, [perMachine, perUser])!.Value.Entry.PerMachine);
        Assert.Null(manager.FindInstalled(binding, [perUser]));
    }

    // ── Install pipeline ──────────────────────────────────────────────────────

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

    [Fact]
    public void TheGitHubManagerNamesTheWinGetPackagesBoundToItsRepository()
    {
        GitHubWinGetCache.TestPathOverride = Path.Combine(_directory, "winget-manifests.json");
        GitHubWinGetCache.Save(
        [
            new GitHubWinGetEntry { Id = "KnifeLemon.Filee", Repository = "KnifeLemon/Filee", CheckedAt = DateTimeOffset.UtcNow.ToString("O") },
            new GitHubWinGetEntry { Id = "Other.App", Repository = "Other/App", CheckedAt = DateTimeOffset.UtcNow.ToString("O") },
            new GitHubWinGetEntry { Id = "Elsewhere.Filee", Repository = null, CheckedAt = DateTimeOffset.UtcNow.ToString("O") },
        ]);
        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "KnifeLemon/Filee";
            b.Name = "Filee";
        });
        GitHubBindingStore.Upsert(binding);
        GitHubReleases manager = new();
        manager.Initialize();
        Package package = new("Filee", binding.PackageId, "2.7.0", "2.8.0", manager.SourceFor(binding), manager);

        Assert.Equal([("winget", "KnifeLemon.Filee")], manager.GetAliases(package));

        // A package that is not one of this manager's bindings has no aliases.
        Package other = new("Other", "someone/else", "1.0", "2.0", manager.SourceFor(binding), manager);
        Assert.Empty(manager.GetAliases(other));
    }

    private static byte[] InnoInstaller() =>
        [.. File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "cmd.exe")),
            .. Encoding.ASCII.GetBytes("Inno Setup Setup Data (6.3.0)")];

    private static byte[] CustomInstaller() =>
        File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "cmd.exe"));

    private static GitHubRelease ServerRelease(string tag, string assetName, StaticFileServer server, byte[] installer)
    {
        string sha = Convert.ToHexStringLower(SHA256.HashData(installer));
        return new GitHubRelease
        {
            TagName = tag,
            Assets =
            [
                new GitHubAsset
                {
                    Name = assetName,
                    BrowserDownloadUrl = server.Url,
                    Size = installer.Length,
                    Digest = "sha256:" + sha,
                },
            ],
        };
    }

    [Fact]
    public async Task TheGitHubInstallPipelineUsesTheWinGetManifestSwitchesForACustomInstaller()
    {
        byte[] installer = CustomInstaller();
        using var server = new StaticFileServer(installer);
        GitHubClient.HandlerFactory = () => new StubHandler(_ =>
            JsonResponse([ServerRelease("v2.8.0", "Filee-2.8.0-win-Setup.exe", server, installer)]));
        GitHubWinGetCache.TestPathOverride = Path.Combine(_directory, "winget-manifests.json");
        GitHubWinGetCache.Save(
        [
            new GitHubWinGetEntry
            {
                Id = "KnifeLemon.Filee",
                Repository = "KnifeLemon/Filee",
                CheckedAt = DateTimeOffset.UtcNow.ToString("O"),
            },
        ]);
        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "KnifeLemon/Filee";
            b.Name = "Filee";
            b.UninstallKey = "{FILEE}_is1";
            b.UninstallPerMachine = true;
            b.Scope = "machine";
            b.AutoMatched = true;
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [Entry("{FILEE}_is1", "Filee", "2.8.0", perMachine: true)];
        List<InstallerProcess> started = [];
        WinInstallerRunner.IsAdministrator = () => true;
        WinInstallerRunner.RunProcess = process =>
        {
            started.Add(process);
            return Task.FromResult(0);
        };
        Authenticode.Verify = _ => new SignatureCheck(0, "Open Source Developer");
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("Filee", binding.PackageId, "2.7.0", "2.8.0", manager.SourceFor(binding), manager);

        // Without WinGet switches the custom installer cannot be run silently, so it is opened
        // with its regular wizard for the user to finish by hand.
        GitHubOperationHelper.WinGetSilentSwitchesLookup = (_, _) => null;
        List<string> manualLog = [];
        OperationVeredict? manual = await helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update,
            manualLog.Add, _ => { }, CancellationToken.None);
        Assert.Equal(OperationVeredict.Success, manual);
        InstallerProcess manualProcess = Assert.Single(started);
        Assert.Equal("", manualProcess.Arguments);
        Assert.Contains(manualLog, line => line.Contains("Opening the installer") && line.Contains("completed manually"));
        started.Clear();

        // WinGet's manifest says how to run this installer, so the pipeline uses those switches.
        GitHubOperationHelper.WinGetSilentSwitchesLookup = (id, url) =>
            id == "KnifeLemon.Filee" && url == server.Url ? "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART" : null;
        List<string> log = [];
        OperationVeredict? verdict = await helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update,
            log.Add, _ => { }, CancellationToken.None);

        Assert.Equal(OperationVeredict.Success, verdict);
        InstallerProcess process = Assert.Single(started);
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", process.Arguments);
        Assert.EndsWith("Tool-Setup-2.0.0.exe", process.FileName);
        Assert.Contains(log, line => line.Contains("WinGet manifest") && line.Contains("/VERYSILENT"));
    }

    [Fact]
    public async Task TheGitHubInstallPipelineOpensTheInstallerWhenTheSilentInstallFails()
    {
        byte[] installer = InnoInstaller();
        using var server = new StaticFileServer(installer);
        GitHubClient.HandlerFactory = () => new StubHandler(_ =>
            JsonResponse([ServerRelease("v2.0.0", "Tool-Setup-2.0.0.exe", server, installer)]));
        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "owner/repo";
            b.Name = "Tool";
            b.UninstallKey = "{TOOL}";
            b.UninstallPerMachine = false;
            b.Scope = "user";
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [];
        List<InstallerProcess> started = [];
        WinInstallerRunner.IsAdministrator = () => true;
        WinInstallerRunner.RunProcess = process =>
        {
            started.Add(process);
            return Task.FromResult(started.Count == 1 ? 1 : 0);
        };
        Authenticode.Verify = _ => new SignatureCheck(0, "Example Corp");
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("Tool", binding.PackageId, "1.0", "2.0.0", manager.SourceFor(binding), manager);
        List<string> log = [];

        OperationVeredict? verdict = await helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update,
            log.Add, _ => { }, CancellationToken.None);

        Assert.Equal(OperationVeredict.Success, verdict);
        Assert.Equal(2, started.Count);
        Assert.Equal(InstallerKinds.InstallArguments(InstallerKind.Inno), started[0].Arguments);
        Assert.Equal("", started[1].Arguments);
        Assert.Contains(log, line => line.Contains("exit code 1") && line.Contains("Opening the installer"));
        Assert.Contains(log, line => line.Contains("manual installation of Tool finished"));
    }

    [Fact]
    public async Task ExplicitInstallArgumentsWinOverTheWinGetManifestSwitches()
    {
        byte[] installer = CustomInstaller();
        using var server = new StaticFileServer(installer);
        GitHubClient.HandlerFactory = () => new StubHandler(_ =>
            JsonResponse([ServerRelease("v2.8.0", "Filee-2.8.0-win-Setup.exe", server, installer)]));
        GitHubWinGetCache.TestPathOverride = Path.Combine(_directory, "winget-manifests.json");
        GitHubWinGetCache.Save(
        [
            new GitHubWinGetEntry
            {
                Id = "KnifeLemon.Filee",
                Repository = "KnifeLemon/Filee",
                CheckedAt = DateTimeOffset.UtcNow.ToString("O"),
            },
        ]);
        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "KnifeLemon/Filee";
            b.Name = "Filee";
            b.UninstallKey = "{FILEE}_is1";
            b.UninstallPerMachine = true;
            b.Scope = "machine";
            b.InstallArguments = "/CUSTOM";
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [];
        List<InstallerProcess> started = [];
        int lookups = 0;
        WinInstallerRunner.IsAdministrator = () => true;
        WinInstallerRunner.RunProcess = process =>
        {
            started.Add(process);
            return Task.FromResult(0);
        };
        Authenticode.Verify = _ => new SignatureCheck(0, "Open Source Developer");
        GitHubOperationHelper.WinGetSilentSwitchesLookup = (_, _) =>
        {
            lookups++;
            return "/FROMWINGET";
        };
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("Filee", binding.PackageId, "2.7.0", "2.8.0", manager.SourceFor(binding), manager);

        OperationVeredict? verdict = await helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update,
            _ => { }, _ => { }, CancellationToken.None);

        Assert.Equal(OperationVeredict.Success, verdict);
        Assert.Equal(0, lookups);
        Assert.Equal("/CUSTOM", Assert.Single(started).Arguments);
    }

    [Fact]
    public async Task TheGitHubInstallPipelineExplainsAnUnsignedInstallerAndHonoursTheBindingSwitch()
    {
        byte[] installer = InnoInstaller();
        using var server = new StaticFileServer(installer);
        GitHubClient.HandlerFactory = () => new StubHandler(_ =>
            JsonResponse([ServerRelease("v2.0.0", "Tool-Setup-2.0.0.exe", server, installer)]));
        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "debpalash/VoiceStudio";
            b.Name = "VoiceStudio";
            b.UninstallKey = "{VOICE}";
            b.UninstallPerMachine = true;
            b.Scope = "machine";
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [Entry("{VOICE}", "VoiceStudio", "2.0.0", perMachine: true)];
        List<InstallerProcess> started = [];
        WinInstallerRunner.IsAdministrator = () => true;
        WinInstallerRunner.RunProcess = process =>
        {
            started.Add(process);
            return Task.FromResult(0);
        };
        Authenticode.Verify = _ => new SignatureCheck(unchecked((int)0x800B0100), null);
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("VoiceStudio", binding.PackageId, "1.0.0", "2.0.0", manager.SourceFor(binding), manager);

        InvalidDataException refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
            helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update, _ => { }, _ => { }, CancellationToken.None));
        Assert.Equal(
            CoreTools.Translate(
                "{0} is not signed by a trusted publisher, so UniGetUI will not run it. If you trust this source, allow unsigned installers on the GitHub Releases settings page (or enable \"Allow unsigned installers\" on this binding), then try again.",
                "Tool-Setup-2.0.0.exe"),
            refused.Message);
        Assert.StartsWith("Windows does not trust this installer", refused.InnerException!.Message);
        Assert.Empty(started);

        // Once the binding allows unsigned installers, the same update runs.
        binding.AllowUnsigned = true;
        GitHubBindingStore.Upsert(binding);
        OperationVeredict? verdict = await helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update,
            _ => { }, _ => { }, CancellationToken.None);
        Assert.Equal(OperationVeredict.Success, verdict);
        Assert.Equal(InstallerKinds.InstallArguments(InstallerKind.Inno), Assert.Single(started).Arguments);
    }

    [Fact]
    public async Task TheGitHubGlobalUnsignedSettingAllowsUnsignedInstallers()
    {
        byte[] installer = InnoInstaller();
        using var server = new StaticFileServer(installer);
        GitHubClient.HandlerFactory = () => new StubHandler(_ =>
            JsonResponse([ServerRelease("v2.0.0", "Tool-Setup-2.0.0.exe", server, installer)]));
        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "debpalash/VoiceStudio";
            b.Name = "VoiceStudio";
            b.UninstallKey = "{VOICE}";
            b.UninstallPerMachine = true;
            b.Scope = "machine";
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [Entry("{VOICE}", "VoiceStudio", "2.0.0", perMachine: true)];
        List<InstallerProcess> started = [];
        WinInstallerRunner.IsAdministrator = () => true;
        WinInstallerRunner.RunProcess = process =>
        {
            started.Add(process);
            return Task.FromResult(0);
        };
        Authenticode.Verify = _ => new SignatureCheck(unchecked((int)0x800B0100), null);
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("VoiceStudio", binding.PackageId, "1.0.0", "2.0.0", manager.SourceFor(binding), manager);

        // The global switch is read from Settings.K.GitHubReleasesAllowUnsigned by default; the
        // test stubs that read instead of writing the real user configuration file.
        Assert.Equal("GitHubReleasesAllowUnsigned", Settings.ResolveKey(Settings.K.GitHubReleasesAllowUnsigned));
        GitHubOperationHelper.GlobalAllowUnsigned = () => true;
        try
        {
            OperationVeredict? verdict = await helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update,
                _ => { }, _ => { }, CancellationToken.None);
            Assert.Equal(OperationVeredict.Success, verdict);
            Assert.Equal(InstallerKinds.InstallArguments(InstallerKind.Inno), Assert.Single(started).Arguments);
        }
        finally
        {
            GitHubOperationHelper.GlobalAllowUnsigned = () => false;
        }
    }

    [Fact]
    public async Task AnUnsignedCustomInstallerIsNotOpenedManuallyWhenUnsignedIsNotAllowed()
    {
        byte[] installer = CustomInstaller();
        using var server = new StaticFileServer(installer);
        GitHubClient.HandlerFactory = () => new StubHandler(_ =>
            JsonResponse([ServerRelease("v2.8.0", "Filee-2.8.0-win-Setup.exe", server, installer)]));
        GitHubWinGetCache.TestPathOverride = Path.Combine(_directory, "winget-manifests.json");
        GitHubWinGetCache.Save([]);
        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "KnifeLemon/Filee";
            b.Name = "Filee";
            b.UninstallKey = "{FILEE}_is1";
            b.UninstallPerMachine = true;
            b.Scope = "machine";
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [];
        List<InstallerProcess> started = [];
        WinInstallerRunner.IsAdministrator = () => true;
        WinInstallerRunner.RunProcess = process =>
        {
            started.Add(process);
            return Task.FromResult(0);
        };
        // Unsigned, a custom installer that cannot be read silently, no WinGet switches and both
        // unsigned switches off: the identity failure must not open the wizard before the
        // signature check has run.
        Authenticode.Verify = _ => new SignatureCheck(unchecked((int)0x800B0100), null);
        GitHubOperationHelper.WinGetSilentSwitchesLookup = (_, _) => null;
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("Filee", binding.PackageId, "2.7.0", "2.8.0", manager.SourceFor(binding), manager);

        InvalidDataException refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
            helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update, _ => { }, _ => { }, CancellationToken.None));

        Assert.Equal(
            CoreTools.Translate(
                "{0} is not signed by a trusted publisher, so UniGetUI will not run it. If you trust this source, allow unsigned installers on the GitHub Releases settings page (or enable \"Allow unsigned installers\" on this binding), then try again.",
                "Filee-2.8.0-win-Setup.exe"),
            refused.Message);
        Assert.StartsWith(WinInstallerRunner.UntrustedInstallerMessagePrefix, refused.InnerException!.Message);
        Assert.Empty(started);
    }

    [Fact]
    public async Task AnUnsignedCustomInstallerIsOpenedManuallyOnceUnsignedIsAllowed()
    {
        byte[] installer = CustomInstaller();
        using var server = new StaticFileServer(installer);
        GitHubClient.HandlerFactory = () => new StubHandler(_ =>
            JsonResponse([ServerRelease("v2.8.0", "Filee-2.8.0-win-Setup.exe", server, installer)]));
        GitHubWinGetCache.TestPathOverride = Path.Combine(_directory, "winget-manifests.json");
        GitHubWinGetCache.Save([]);
        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "KnifeLemon/Filee";
            b.Name = "Filee";
            b.UninstallKey = "{FILEE}_is1";
            b.UninstallPerMachine = true;
            b.Scope = "machine";
            b.AllowUnsigned = true;
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [Entry("{FILEE}_is1", "Filee", "2.8.0", perMachine: true)];
        List<InstallerProcess> started = [];
        WinInstallerRunner.IsAdministrator = () => true;
        WinInstallerRunner.RunProcess = process =>
        {
            started.Add(process);
            return Task.FromResult(0);
        };
        Authenticode.Verify = _ => new SignatureCheck(unchecked((int)0x800B0100), null);
        GitHubOperationHelper.WinGetSilentSwitchesLookup = (_, _) => null;
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("Filee", binding.PackageId, "2.7.0", "2.8.0", manager.SourceFor(binding), manager);
        List<string> log = [];

        OperationVeredict? verdict = await helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update,
            log.Add, _ => { }, CancellationToken.None);

        Assert.Equal(OperationVeredict.Success, verdict);
        InstallerProcess process = Assert.Single(started);
        Assert.Equal("", process.Arguments);
        Assert.Contains(log, line => line.Contains("Opening the installer") && line.Contains("completed manually"));
    }

    [Fact]
    public async Task OriginalRemoteFeedItemsKeepTheirDeclaredInstallerAndSwitches()
    {
        byte[] installer = InnoInstaller();
        string sha = Convert.ToHexStringLower(SHA256.HashData(installer));
        using var server = new StaticFileServer(installer);
        List<InstallerProcess> started = [];
        WinInstallerRunner.IsAdministrator = () => true;
        WinInstallerRunner.RunProcess = process =>
        {
            started.Add(process);
            return Task.FromResult(0);
        };
        Authenticode.Verify = _ => new SignatureCheck(0, "Example Corp");

        WinFeedItem item = new("tool", "Tool", "1.0", new Uri(server.Url), sha, installer.Length, [], null,
            new InstallerDetails(InstallerKind.Nsis, InstallArguments: "/CUSTOM", UninstallArguments: "/U"));

        var verdict = await WinInstallerRunner.InstallAsync(item, false, _ => { }, _ => { }, CancellationToken.None);
        Assert.Equal(OperationVeredict.Success, verdict);
        InstallerProcess process = Assert.Single(started);
        Assert.Equal("/CUSTOM", process.Arguments);
        Assert.EndsWith("Tool-Setup-2.0.0.exe", process.FileName);
    }

    [Fact]
    public async Task GitHubRemoteItemsAdoptTheDownloadedInstallerIdentity()
    {
        byte[] installer = InnoInstaller();
        string sha = Convert.ToHexStringLower(SHA256.HashData(installer));
        using var server = new StaticFileServer(installer);
        List<InstallerProcess> started = [];
        WinInstallerRunner.IsAdministrator = () => true;
        WinInstallerRunner.RunProcess = process =>
        {
            started.Add(process);
            return Task.FromResult(0);
        };
        Authenticode.Verify = _ => new SignatureCheck(0, "Example Corp");

        WinFeedItem item = new("tool", "Tool", "1.0", new Uri(server.Url), sha, installer.Length, [], null,
            new InstallerDetails(InstallerKind.Exe));

        var verdict = await WinInstallerRunner.InstallAsync(item, false, _ => { }, _ => { }, CancellationToken.None, adoptStagedIdentity: true);
        Assert.Equal(OperationVeredict.Success, verdict);
        InstallerProcess process = Assert.Single(started);
        Assert.Equal(InstallerKinds.InstallArguments(InstallerKind.Inno), process.Arguments);
        Assert.EndsWith("Tool-Setup-2.0.0.exe", process.FileName);
    }

    [Fact]
    public async Task TheGitHubInstallPipelineDownloadsVerifiesAdoptsIdentityAndRecordsTheReceipt()
    {
        byte[] installer = InnoInstaller();
        string sha = Convert.ToHexStringLower(SHA256.HashData(installer));
        using var server = new StaticFileServer(installer);
        GitHubRelease release = new()
        {
            TagName = "v2.0.0",
            Assets =
            [
                new GitHubAsset
                {
                    Name = "Tool-Setup-2.0.0.exe",
                    BrowserDownloadUrl = server.Url,
                    Size = installer.Length,
                    Digest = "sha256:" + sha,
                },
            ],
        };
        GitHubClient.HandlerFactory = () => new StubHandler(_ => JsonResponse([release]));
        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "owner/repo";
            b.Name = "Tool";
            b.UninstallKey = "{TOOL}";
            b.UninstallPerMachine = false;
            b.Scope = "user";
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntry installedEntry = Entry("{TOOL}", "Tool", "2.0");
        ArpEntries.Source = () => [installedEntry];
        List<InstallerProcess> started = [];
        WinInstallerRunner.IsAdministrator = () => true;
        WinInstallerRunner.RunProcess = process =>
        {
            started.Add(process);
            return Task.FromResult(0);
        };
        Authenticode.Verify = _ => new SignatureCheck(0, "Example Corp");
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("Tool", binding.PackageId, "1.0", "2.0.0", manager.SourceFor(binding), manager);
        List<string> log = [];

        OperationVeredict? verdict = await helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update,
            log.Add, _ => { }, CancellationToken.None);

        Assert.Equal(OperationVeredict.Success, verdict);
        InstallerProcess process = Assert.Single(started);
        Assert.Equal(InstallerKinds.InstallArguments(InstallerKind.Inno), process.Arguments);
        Assert.EndsWith("Tool-Setup-2.0.0.exe", process.FileName);
        Assert.Contains(log, line => line.Contains("Using Tool-Setup-2.0.0.exe"));
        Assert.Equal("2.0.0", InstallReceipts.InstalledVersion(binding.PackageId, installedEntry));
    }

    [Fact]
    public async Task TheGitHubInstallPipelineRefusesADownloadWhoseHashDiffers()
    {
        byte[] installer = InnoInstaller();
        using var server = new StaticFileServer(installer);
        GitHubRelease release = new()
        {
            TagName = "v2.0.0",
            Assets =
            [
                new GitHubAsset
                {
                    Name = "Tool-Setup-2.0.0.exe",
                    BrowserDownloadUrl = server.Url,
                    Size = installer.Length,
                    Digest = "sha256:" + new string('0', 64),
                },
            ],
        };
        GitHubClient.HandlerFactory = () => new StubHandler(_ => JsonResponse([release]));
        GitHubBinding binding = Binding(b => { b.Repository = "owner/repo"; b.Name = "Tool"; b.Scope = "user"; });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [];
        List<InstallerProcess> started = [];
        WinInstallerRunner.IsAdministrator = () => true;
        WinInstallerRunner.RunProcess = process =>
        {
            started.Add(process);
            return Task.FromResult(0);
        };
        Authenticode.Verify = _ => new SignatureCheck(0, "Example Corp");
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("Tool", binding.PackageId, "1.0", "2.0.0", manager.SourceFor(binding), manager);

        await Assert.ThrowsAsync<InvalidDataException>(() => helper.TryPerformAsync(package, new InstallOptions(),
            OperationType.Update, _ => { }, _ => { }, CancellationToken.None));

        Assert.Empty(started);
        Assert.Equal("2.0", InstallReceipts.InstalledVersion(binding.PackageId, Entry("{TOOL}", "Tool", "2.0")));
    }

    // ── Portable folders and single-file programs ─────────────────────────────

    private static byte[] ZipBytes(params (string Name, string Content)[] entries)
    {
        using MemoryStream stream = new();
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name);
                using Stream entryStream = entry.Open();
                entryStream.Write(Encoding.UTF8.GetBytes(content));
            }
        }
        return stream.ToArray();
    }

    [Fact]
    public void PortableAndSingleFileBindingsPickTheirOwnAssets()
    {
        GitHubBinding md3Portable = Binding(b =>
        {
            b.Repository = "zzyoxml/md3Music";
            b.Name = "md3Music";
            b.InstallKind = GitHubInstallModes.Portable;
            b.InstallPath = @"D:\Apps\md3Music";
        });
        GitHubRelease md3Release = Release("v6.5.0", assets:
        [
            "MD3Music-6.5.0-apple-music-arm64-v8a.apk",
            "MD3Music-6.5.0-symbols.zip",
            "md3music-windows-6.5.0.zip",
        ]);
        GitHubFeedEntry portable = GitHubFeed.Resolve(md3Portable, [md3Release]);
        Assert.True(portable.Installable);
        Assert.Equal("md3music-windows-6.5.0.zip", portable.Asset!.Name);

        // The default installer binding still refuses a release that only ships a portable archive.
        GitHubFeedEntry installer = GitHubFeed.Resolve(Binding(b => b.Name = "md3Music"), [md3Release]);
        Assert.False(installer.Installable);
        Assert.Contains(".zip", installer.Problem);

        // No standalone .exe asset in this release: single-file mode reports a problem.
        GitHubFeedEntry singleOnMd3 = GitHubFeed.Resolve(Binding(b =>
        {
            b.Repository = "zzyoxml/md3Music";
            b.Name = "md3Music";
            b.InstallKind = GitHubInstallModes.SingleFile;
            b.InstallPath = @"D:\Apps\md3Music.exe";
        }), [md3Release]);
        Assert.False(singleOnMd3.Installable);
        Assert.NotNull(singleOnMd3.Problem);

        GitHubRelease paviseRelease = Release("v3.4.0.1", assets:
        [
            "Pavise-3.4.0.1.zip",
            "Pavise.exe",
            "RELEASE-NOTES-3.4.0.1.en.md",
            "SHA256SUMS.txt",
            "stable.json",
        ]);
        GitHubBinding paviseSingle = Binding(b =>
        {
            b.Repository = "dulaiduwang003/Pavise-Game";
            b.Name = "Pavise-Game";
            b.InstallKind = GitHubInstallModes.SingleFile;
            b.InstallPath = @"D:\Apps\Pavise.exe";
        });
        GitHubFeedEntry single = GitHubFeed.Resolve(paviseSingle, [paviseRelease]);
        Assert.True(single.Installable);
        Assert.Equal("Pavise.exe", single.Asset!.Name);

        GitHubBinding pavisePortable = Binding(b =>
        {
            b.Repository = "dulaiduwang003/Pavise-Game";
            b.Name = "Pavise-Game";
            b.InstallKind = GitHubInstallModes.Portable;
            b.InstallPath = @"D:\Apps\Pavise";
        });
        GitHubFeedEntry paviseZip = GitHubFeed.Resolve(pavisePortable, [paviseRelease]);
        Assert.True(paviseZip.Installable);
        Assert.Equal("Pavise-3.4.0.1.zip", paviseZip.Asset!.Name);

        // An installer .exe is never taken for a single-file program.
        Assert.Null(AssetMatcher.Select([Asset("Tool-2.0-setup.exe"), Asset("Tool-2.0.msi")], Binding(b => b.InstallKind = GitHubInstallModes.SingleFile)));

        // The new fields survive a save/reload round trip.
        GitHubBindingStore.Upsert(paviseSingle);
        GitHubBindingStore.Reload();
        GitHubBinding reloaded = Assert.Single(GitHubBindingStore.Load());
        Assert.Equal(GitHubInstallModes.SingleFile, reloaded.InstallKind);
        Assert.Equal(@"D:\Apps\Pavise.exe", reloaded.InstallPath);
    }

    [Fact]
    public async Task PortableUpdateExtractsTheArchiveAndRemembersTheInstalledVersion()
    {
        byte[] archive = ZipBytes(
            ("Other.exe", "other-program"),
            ("App/Tool.exe", "new-program"),
            ("App/data/lib.txt", "new-data"));
        using var server = new StaticFileServer(archive);
        GitHubRelease release = ServerRelease("v2.0.0", "Tool-2.0.0-win.zip", server, archive);
        GitHubClient.HandlerFactory = () => new StubHandler(_ => JsonResponse([release]));

        string target = Path.Combine(_directory, "apps", "Tool");
        Directory.CreateDirectory(Path.Combine(target, "App"));
        File.WriteAllText(Path.Combine(target, "App", "Tool.exe"), "old-program");
        File.WriteAllText(Path.Combine(target, "App", "keep.txt"), "keep-me");

        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "owner/repo";
            b.Name = "Tool";
            b.InstallKind = GitHubInstallModes.Portable;
            b.InstallPath = target;
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [];
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);

        // Without a receipt the existing folder still counts as installed (version 0 when the
        // program states none), so the release is offered as an update.
        IPackage offered = Assert.Single(manager.GetAvailableUpdates(out bool failed));
        Assert.False(failed);
        Assert.Equal("2.0.0", offered.NewVersionString);

        Package package = new("Tool", binding.PackageId, "1.0", "2.0.0", manager.SourceFor(binding), manager);
        List<string> log = [];
        OperationVeredict? verdict = await helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update,
            log.Add, _ => { }, CancellationToken.None);

        Assert.Equal(OperationVeredict.Success, verdict);
        Assert.Equal("new-program", File.ReadAllText(Path.Combine(target, "App", "Tool.exe")));
        Assert.Equal("new-data", File.ReadAllText(Path.Combine(target, "App", "data", "lib.txt")));
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(target, "App", "keep.txt")));
        Assert.True(File.Exists(Path.Combine(target, "Other.exe")));

        GitHubLocalInstall receipt = Assert.IsType<GitHubLocalInstall>(GitHubLocalInstallStore.Find(binding.PackageId));
        Assert.Equal(GitHubInstallModes.Portable, receipt.Mode);
        Assert.Equal(target, receipt.Path);
        Assert.Equal("App/Tool.exe", receipt.Entry);
        Assert.Equal("2.0.0", receipt.Version);
        Assert.Equal("2.0.0", manager.FindLocalInstall(binding)!.InstalledVersion);
        Assert.Empty(manager.GetAvailableUpdates(out _));
        Assert.Contains(log, line => line.Contains("extracted Tool-2.0.0-win.zip"));
    }

    [Fact]
    public async Task SingleFileUpdateReplacesTheConfiguredProgramFile()
    {
        byte[] program = Encoding.ASCII.GetBytes("new-program-binary");
        using var server = new StaticFileServer(program);
        GitHubRelease release = ServerRelease("v3.4.0.1", "Tool.exe", server, program);
        GitHubClient.HandlerFactory = () => new StubHandler(_ => JsonResponse([release]));

        string target = Path.Combine(_directory, "apps", "Tool.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "old-program");

        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "owner/repo";
            b.Name = "Tool";
            b.InstallKind = GitHubInstallModes.SingleFile;
            b.InstallPath = target;
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [];
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("Tool", binding.PackageId, "1.0", "3.4.0.1", manager.SourceFor(binding), manager);

        OperationVeredict? verdict = await helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update,
            _ => { }, _ => { }, CancellationToken.None);

        Assert.Equal(OperationVeredict.Success, verdict);
        Assert.Equal("new-program-binary", File.ReadAllText(target));
        GitHubLocalInstall receipt = Assert.IsType<GitHubLocalInstall>(GitHubLocalInstallStore.Find(binding.PackageId));
        Assert.Equal(GitHubInstallModes.SingleFile, receipt.Mode);
        Assert.Equal("Tool.exe", receipt.Entry);
        Assert.Equal("3.4.0.1", receipt.Version);
        Assert.Equal("3.4.0.1", manager.FindLocalInstall(binding)!.InstalledVersion);
        Assert.Empty(manager.GetAvailableUpdates(out _));
    }

    [Fact]
    public async Task RefusesToUpdateAPortableAppThatIsStillRunning()
    {
        byte[] archive = ZipBytes(("App/Tool.exe", "new-program"));
        using var server = new StaticFileServer(archive);
        GitHubRelease release = ServerRelease("v2.0.0", "Tool-2.0.0-win.zip", server, archive);
        GitHubClient.HandlerFactory = () => new StubHandler(_ => JsonResponse([release]));

        string target = Path.Combine(_directory, "apps", "Tool");
        Directory.CreateDirectory(Path.Combine(target, "App"));
        File.WriteAllText(Path.Combine(target, "App", "Tool.exe"), "old-program");
        string running = Path.Combine(target, "App", "Tool.exe");
        LocalAppInstaller.RunningProcessPaths = () => [running];

        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "owner/repo";
            b.Name = "Tool";
            b.InstallKind = GitHubInstallModes.Portable;
            b.InstallPath = target;
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [];
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("Tool", binding.PackageId, "1.0", "2.0.0", manager.SourceFor(binding), manager);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update, _ => { }, _ => { }, CancellationToken.None));

        Assert.Contains("is running", error.Message);
        Assert.Equal("old-program", File.ReadAllText(Path.Combine(target, "App", "Tool.exe")));
        Assert.Null(GitHubLocalInstallStore.Find(binding.PackageId));
    }

    [Fact]
    public async Task AFailedPortableUpdateRemovesNewFilesAndKeepsExistingOnes()
    {
        byte[] archive = ZipBytes(
            ("App/Tool.exe", "new-program"),
            ("App/a-new.txt", "new"),
            ("App/z-locked.txt", "replacement"));
        using var server = new StaticFileServer(archive);
        GitHubRelease release = ServerRelease("v2.0.0", "Tool-2.0.0-win.zip", server, archive);
        GitHubClient.HandlerFactory = () => new StubHandler(_ => JsonResponse([release]));

        string target = Path.Combine(_directory, "apps", "Tool");
        Directory.CreateDirectory(Path.Combine(target, "App"));
        string locked = Path.Combine(target, "App", "z-locked.txt");
        File.WriteAllText(locked, "original");

        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "owner/repo";
            b.Name = "Tool";
            b.InstallKind = GitHubInstallModes.Portable;
            b.InstallPath = target;
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [];
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("Tool", binding.PackageId, "1.0", "2.0.0", manager.SourceFor(binding), manager);

        using (FileStream _ = new(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update, _ => { }, _ => { }, CancellationToken.None));
        }

        Assert.False(File.Exists(Path.Combine(target, "App", "a-new.txt")));
        Assert.Equal("original", File.ReadAllText(locked));
        Assert.Null(GitHubLocalInstallStore.Find(binding.PackageId));
    }

    [Fact]
    public async Task UninstallOfAPortableAppLeavesItsFilesAlone()
    {
        string target = Path.Combine(_directory, "apps", "Tool");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "Tool.exe"), "program");

        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "owner/repo";
            b.Name = "Tool";
            b.InstallKind = GitHubInstallModes.Portable;
            b.InstallPath = target;
        });
        GitHubBindingStore.Upsert(binding);
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("Tool", binding.PackageId, "1.0", "1.0", manager.SourceFor(binding), manager);
        List<string> log = [];

        OperationVeredict? verdict = await helper.TryPerformAsync(package, new InstallOptions(), OperationType.Uninstall,
            log.Add, _ => { }, CancellationToken.None);

        Assert.Equal(OperationVeredict.Failure, verdict);
        Assert.True(File.Exists(Path.Combine(target, "Tool.exe")));
        Assert.Contains(log, line => line.Contains("does not delete portable apps"));
    }

    [Fact]
    public async Task CancellingAPortableUpdateRestoresTheFilesItAlreadyReplaced()
    {
        byte[] archive = ZipBytes(("App/Tool.exe", "new-program"), ("App/a.txt", "new-a"), ("App/b.txt", "new-b"));
        using var server = new StaticFileServer(archive);
        GitHubRelease release = ServerRelease("v2.0.0", "Tool-2.0.0-win.zip", server, archive);
        GitHubClient.HandlerFactory = () => new StubHandler(_ => JsonResponse([release]));

        string target = Path.Combine(_directory, "apps", "Tool");
        Directory.CreateDirectory(Path.Combine(target, "App"));
        File.WriteAllText(Path.Combine(target, "App", "a.txt"), "old-a");
        File.WriteAllText(Path.Combine(target, "App", "b.txt"), "old-b");

        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "owner/repo";
            b.Name = "Tool";
            b.InstallKind = GitHubInstallModes.Portable;
            b.InstallPath = target;
        });
        GitHubBindingStore.Upsert(binding);
        ArpEntries.Source = () => [];
        GitHubReleases manager = new();
        manager.Initialize();
        GitHubOperationHelper helper = new(manager);
        Package package = new("Tool", binding.PackageId, "1.0", "2.0.0", manager.SourceFor(binding), manager);

        // Cancel as soon as the first file has been copied: the files replaced so far must be
        // put back, and no receipt may be written.
        using CancellationTokenSource cancellation = new();
        LocalAppInstaller.OnPortableFileCopied = () => cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            helper.TryPerformAsync(package, new InstallOptions(), OperationType.Update, _ => { }, _ => { }, cancellation.Token));

        Assert.Equal("old-a", File.ReadAllText(Path.Combine(target, "App", "a.txt")));
        Assert.Equal("old-b", File.ReadAllText(Path.Combine(target, "App", "b.txt")));
        Assert.False(File.Exists(Path.Combine(target, "App", "Tool.exe")));
        Assert.Null(GitHubLocalInstallStore.Find(binding.PackageId));
    }

    [Fact]
    public void PortableVersionSkipsAZeroVersionLauncherNextToTheRealProgram()
    {
        string target = Path.Combine(_directory, "apps", "md3Music");
        Directory.CreateDirectory(Path.Combine(target, "App"));
        // A launcher without a usable version resource next to the real program (as md3Music ships).
        File.WriteAllText(Path.Combine(target, "md3Music.exe"), "launcher-shell");
        string realProgram = Path.Combine(target, "App", "md3Music.exe");
        File.WriteAllBytes(realProgram, File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "cmd.exe")));
        string? expected = LocalAppInstaller.ReadExecutableVersion(realProgram);
        Assert.NotNull(expected);

        GitHubBinding binding = Binding(b =>
        {
            b.Repository = "zzyoxml/md3Music";
            b.Name = "md3Music";
            b.InstallKind = GitHubInstallModes.Portable;
            b.InstallPath = target;
        });
        GitHubReleases manager = new();
        manager.Initialize();

        GitHubLocalInstallState installed = Assert.IsType<GitHubLocalInstallState>(manager.FindLocalInstall(binding));
        Assert.Equal(expected, installed.InstalledVersion);
        Assert.NotEqual("0", installed.InstalledVersion);
        // The shallow launcher is still the first candidate, it just cannot state a version.
        Assert.Equal("md3Music.exe", LocalAppInstaller.FindMainExecutable(target, binding));
    }
}
#endif
