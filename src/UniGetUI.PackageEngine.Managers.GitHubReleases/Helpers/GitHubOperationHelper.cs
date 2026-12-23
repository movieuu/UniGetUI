using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager;

internal sealed class GitHubOperationHelper : BasePkgOperationHelper, IManagedPackageOperationHelper
{
    private readonly GitHubReleases _manager;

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

        GitHubFeedEntry? entry = _manager.ResolveForInstall(binding, version);
        if (entry is null)
            throw new InvalidOperationException($"Could not read the GitHub releases of {binding.Repository}.");
        if (!entry.Installable)
            throw new InvalidOperationException(entry.Problem ?? $"GitHub does not publish a Windows installer for {binding.Repository}.");

        WinFeedItem item = _manager.BuildFeedItem(entry);
        log($"Using {entry.Asset!.Name} from {binding.Repository} release {entry.Release!.TagName}.");
        var verdict = await WinInstallerRunner.InstallAsync(item, binding.AllowUnsigned, log, progress, cancellationToken);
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
