namespace UniGetUI.PackageEngine.Interfaces;

/// <summary>
/// Lets a manager declare that some of its packages are the same app another manager also
/// lists, so the updates list can show that app once. GitHub Releases implements it through
/// the WinGet manifest cache: a bound repository and the WinGet package whose manifest
/// installs from it.
/// </summary>
public interface ICrossManagerPackageAliases
{
    /// <summary>
    /// The (manager id, package id) pairs under which other managers list the same app as
    /// <paramref name="package"/>. An empty list means the package has no known aliases.
    /// </summary>
    IReadOnlyList<(string ManagerId, string PackageId)> GetAliases(IPackage package);
}
