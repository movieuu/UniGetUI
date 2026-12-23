using UniGetUI.PackageEngine.Classes.Manager.Providers;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager;

internal sealed class GitHubSourceHelper : ReadOnlySourceHelper
{
    public GitHubSourceHelper(IPackageManager manager)
        : base(manager, "GitHub repositories are tracked from the GitHub Releases page.") { }

    protected override IReadOnlyList<IManagerSource> GetSources_UnSafe() =>
        GitHubBindingStore.Load().Select(binding => (IManagerSource)new GitHubSource(Manager, binding)).ToArray();
}
