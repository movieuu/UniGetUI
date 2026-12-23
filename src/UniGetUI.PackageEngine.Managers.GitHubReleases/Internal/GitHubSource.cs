using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

/// <summary>One tracked repository, shown as the source of the packages bound to it.</summary>
public sealed class GitHubSource : ManagerSource
{
    public GitHubBinding Binding { get; }

    public GitHubSource(IPackageManager manager, GitHubBinding binding)
        : base(manager, binding.Repository, new Uri("https://github.com/" + binding.Repository))
    {
        Binding = binding;
    }
}
