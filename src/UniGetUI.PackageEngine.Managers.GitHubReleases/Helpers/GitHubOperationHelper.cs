using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;
using UniGetUI.PackageEngine.Serializable;
using WinGetManager = UniGetUI.PackageEngine.Managers.WingetManager.WinGet;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager;

internal sealed class GitHubOperationHelper : BasePkgOperationHelper, IManagedPackageOperationHelper
{
    private readonly GitHubReleases _manager;

    /// <summary>Test seam for the WinGet manifest silent-switch lookup.</summary>
    internal static Func<string, string, string?> WinGetSilentSwitchesLookup { get; set; } = WinGetManager.TryGetSilentSwitches;

    public GitHubOperationHelper(GitHubReleases manager)
        : base(manager)
    {
        _manager = manager;
    }

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package, InstallOptions options, OperationType operation) =>
        operation == OperationType.Uninstall ? ["/x", package.Id] : ["/i", package.Id];

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package, InstallOptions options, OperationType operation, bool standalone) =>
        standalone
            ? throw new InvalidOperationException("GitHub releases are installed by UniGetUI itself and have no command line of their own.")
            : _getOperationParameters(package, options, operation);

    protected override OperationVeredict _getOperationResult(
        IPackage package, OperationType operation, IReadOnlyList<string> processOutput, int returnCode) =>
        returnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure;

    public async Task<OperationVeredict?> TryPerformAsync(IPackage package, InstallOptions options,
        OperationType operation, Action<string> log, Action<OperationProgress> progress,
        CancellationToken cancellationToken) =>
        await Task.Run(() => operation == OperationType.Uninstall
            ? UninstallAsync(package, log, progress)
            : InstallAsync(package, options, operation, log, progress, cancellationToken), CancellationToken.None);

    private async Task<OperationVeredict?> InstallAsync(IPackage package, InstallOptions options,
        OperationType operation, Action<string> log, Action<OperationProgress> progress,
        CancellationToken cancellationToken)
    {
        GitHubBinding binding = _manager.FindBinding(package.Id)
            ?? throw new InvalidOperationException($"The GitHub binding for {package.Id} no longer exists.");
        string? version = operation == OperationType.Update
            ? (package.NewVersionString.Length > 0 && package.NewVersionString != package.VersionString ? package.NewVersionString : null)
            : (options.Version.Length > 0 ? options.Version : null);

        GitHubFeedEntry entry = _manager.ResolveForInstall(binding, version);
        if (!entry.Installable)
            throw new InvalidOperationException(entry.Problem ?? $"GitHub does not publish a Windows installer for {binding.Repository}.");

        WinFeedItem item = _manager.BuildFeedItem(entry);
        log($"Using {entry.Asset!.Name} from {binding.Repository} release {entry.Release!.TagName}.");
        if (string.IsNullOrWhiteSpace(binding.InstallArguments)
            && WinGetSilentSwitchesFor(binding, entry.Asset) is { Length: > 0 } switches)
        {
            log($"The WinGet manifest of this app runs {entry.Asset.Name} silently with: {switches}");
            item = item with { Details = item.Details with { InstallArguments = switches } };
        }
        OperationVeredict verdict;
        bool allowUnsigned = binding.AllowUnsigned || Settings.Get(Settings.K.GitHubReleasesAllowUnsigned);
        try
        {
            verdict = await WinInstallerRunner.InstallAsync(item, allowUnsigned, log, progress, cancellationToken, adoptStagedIdentity: true);
        }
        catch (InvalidDataException ex) when (!allowUnsigned && IsUntrustedInstaller(ex))
        {
            throw new InvalidDataException(CoreTools.Translate(
                "{0} is not signed by a trusted publisher, so UniGetUI will not run it. If you trust this source, allow unsigned installers on the GitHub Releases settings page (or enable \"Allow unsigned installers\" on this binding), then try again.",
                entry.Asset.Name), ex);
        }
        catch (InvalidDataException ex) when (IsUnreadableInstaller(ex))
        {
            throw new InvalidDataException(CoreTools.Translate(
                "UniGetUI does not know how to run {0} silently. If you trust this source, open Settings → GitHub Releases → Manage repositories, edit this binding and write its silent switches under silent install arguments, then try again.",
                entry.Asset.Name), ex);
        }
        if (verdict == OperationVeredict.Success)
        {
            if (_manager.FindInstalled(binding, ArpEntries.Read()) is { } installed)
                InstallReceipts.Record(item.Id, installed.Entry, item.Version);
            else
                log($"{item.Name} installed, but UniGetUI does not find it in Apps and Features.");
            _manager.InvalidateInstalledPackages();
        }
        return verdict;
    }

    private static bool IsUntrustedInstaller(InvalidDataException ex) =>
        ex.Message.StartsWith(WinInstallerRunner.UntrustedInstallerMessagePrefix, StringComparison.Ordinal);

    private static bool IsUnreadableInstaller(InvalidDataException ex) =>
        ex.Message.StartsWith(WinInstallerRunner.UnreadableInstallerMessagePrefix, StringComparison.Ordinal);

    /// <summary>
    /// The silent switches WinGet's manifest declares for this exact installer, when the app is in
    /// WinGet. Some projects ship custom installers UniGetUI cannot read (no Inno Setup, NSIS or
    /// WiX marker), while their WinGet manifest still states how to run them unattended.
    /// </summary>
    private static string? WinGetSilentSwitchesFor(GitHubBinding binding, ReleaseAsset asset)
    {
        if (!asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return null;
        string installerUrl = asset.DownloadUrl.ToString();
        foreach (GitHubWinGetEntry entry in GitHubWinGetCache.Load())
        {
            if (string.IsNullOrWhiteSpace(entry.Id)
                || !string.Equals(entry.Repository, binding.Repository.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            string? switches = WinGetSilentSwitchesLookup(entry.Id, installerUrl);
            if (!string.IsNullOrWhiteSpace(switches))
                return switches.Trim();
        }
        return null;
    }

    private async Task<OperationVeredict?> UninstallAsync(IPackage package, Action<string> log, Action<OperationProgress> progress)
    {
        GitHubBinding? binding = _manager.FindBinding(package.Id);
        if (binding is null)
        {
            log($"{package.Name} is no longer bound to a GitHub repository.");
            return OperationVeredict.Failure;
        }
        if (_manager.FindInstalled(binding) is not { } installed)
        {
            log($"{package.Name} is not listed in Apps and Features.");
            return OperationVeredict.Failure;
        }
        InstallerDetails? details = string.IsNullOrWhiteSpace(binding.UninstallArguments)
            ? null
            : new InstallerDetails(InstallerKind.Exe, UninstallArguments: binding.UninstallArguments);
        var verdict = await WinInstallerRunner.UninstallAsync(package.Name, details, installed.Entry, log, progress);
        if (verdict == OperationVeredict.Success)
            _manager.InvalidateInstalledPackages();
        return verdict;
    }
}
