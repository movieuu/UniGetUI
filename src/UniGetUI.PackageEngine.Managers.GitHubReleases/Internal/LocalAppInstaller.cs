using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Managers.InstallerFeeds;
using UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;

namespace UniGetUI.PackageEngine.Managers.GitHubReleasesManager.Internal;

/// <summary>
/// Downloads and applies a GitHub release asset for a binding that does not run an installer:
/// a portable .zip archive extracted into the folder the user chose, or a standalone .exe copied
/// over the user's own copy. The download and its SHA-256 check are the same ones installer
/// packages use; portable apps have no installer and no signature requirement.
/// </summary>
internal static class LocalAppInstaller
{
    /// <summary>Test seam: the files of the processes currently running, used to refuse an update that would hit locked files.</summary>
    internal static Func<IReadOnlyList<string>> RunningProcessPaths { get; set; } = ReadRunningProcessPaths;

    /// <summary>Test seam: called after each file is copied into a portable folder, so a test can cancel mid-update.</summary>
    internal static Action? OnPortableFileCopied { get; set; }

    public static async Task<OperationVeredict> ApplyAsync(GitHubFeedEntry entry, Action<string> log,
        Action<OperationProgress> progress, CancellationToken cancellationToken)
    {
        GitHubBinding binding = entry.Binding;
        ReleaseAsset asset = entry.Asset ?? throw new InvalidOperationException(
            entry.Problem ?? $"No asset is available for {binding.Repository}.");
        string mode = GitHubInstallModes.Normalize(binding.InstallKind);
        string target = ResolveTarget(binding, mode);
        EnsureNotRunning(binding, mode, target);

        string staging = Directory.CreateTempSubdirectory("UniGetUI-local-").FullName;
        try
        {
            string staged = Path.Combine(staging, SafeFileName(asset.Name, mode));
            await FeedStaging.StageAsync(asset.DownloadUrl, asset.Size, staged, log, progress, cancellationToken);
            if (asset.Sha256 is null)
                log($"GitHub did not publish a SHA-256 digest for {asset.Name}; the download could not be hash-checked.");
            FeedStaging.VerifyHash(asset.Sha256, staged);
            cancellationToken.ThrowIfCancellationRequested();
            progress(OperationProgress.ForStage(OperationProgressStage.Installing));
            return mode == GitHubInstallModes.Portable
                ? ApplyPortable(binding, asset, staged, staging, target, entry.Version, log, cancellationToken)
                : ApplySingleFile(binding, asset, staged, target, entry.Version, log);
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    internal static string ResolveTarget(GitHubBinding binding, string mode)
    {
        string raw = binding.InstallPath?.Trim() ?? "";
        if (raw.Length == 0 || !Path.IsPathFullyQualified(raw))
            throw new InvalidOperationException(mode == GitHubInstallModes.Portable
                ? $"Set the install folder of {binding.Name} in the GitHub Releases dialog, then try again."
                : $"Set the full path of {binding.Name}'s .exe in the GitHub Releases dialog, then try again.");
        string target = Path.GetFullPath(raw);
        if (mode == GitHubInstallModes.SingleFile)
        {
            if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"A single-file program must be an .exe file; {target} is not.");
        }
        else if (File.Exists(target))
        {
            throw new InvalidOperationException($"The portable install folder {target} is a file. Choose a folder instead.");
        }
        return target;
    }

    private static void EnsureNotRunning(GitHubBinding binding, string mode, string target)
    {
        string folderPrefix = target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        foreach (string processPath in RunningProcessPaths())
        {
            if (string.IsNullOrWhiteSpace(processPath))
                continue;
            string running;
            try { running = Path.GetFullPath(processPath); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            bool blocks = mode == GitHubInstallModes.SingleFile
                ? string.Equals(running, target, StringComparison.OrdinalIgnoreCase)
                : string.Equals(running, target, StringComparison.OrdinalIgnoreCase)
                    || running.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase);
            if (blocks)
                throw new InvalidOperationException(
                    $"{binding.Name} is running from {running}. Close it, then try the update again.");
        }
    }

    private static OperationVeredict ApplySingleFile(GitHubBinding binding, ReleaseAsset asset, string staged,
        string target, string version, Action<string> log)
    {
        string? directory = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        string temporary = target + ".ug-new";
        try
        {
            File.Copy(staged, temporary, overwrite: true);
            File.Move(temporary, target, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(temporary);
            throw new InvalidOperationException(
                $"Could not replace {target}: {ex.Message} Close {binding.Name} and try again.", ex);
        }
        GitHubLocalInstallStore.Record(new GitHubLocalInstall
        {
            Id = binding.PackageId,
            Mode = GitHubInstallModes.SingleFile,
            Path = target,
            Entry = Path.GetFileName(target),
            Version = version,
        });
        log($"Updated {binding.Name} to {version}: replaced {target} with {asset.Name}.");
        return OperationVeredict.Success;
    }

    private static OperationVeredict ApplyPortable(GitHubBinding binding, ReleaseAsset asset, string staged,
        string staging, string target, string version, Action<string> log, CancellationToken cancellationToken)
    {
        string extractRoot = Path.Combine(staging, "extracted");
        Directory.CreateDirectory(extractRoot);
        ExtractArchive(asset, staged, extractRoot);
        string entry = FindMainExecutable(extractRoot, binding)
            ?? throw new InvalidDataException($"The archive {asset.Name} contains no .exe program.");

        Directory.CreateDirectory(target);
        string backupRoot = Path.Combine(staging, "backup");
        List<string> created = [];
        List<string> replaced = [];
        try
        {
            foreach (string source in Directory.EnumerateFiles(extractRoot, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relative = Path.GetRelativePath(extractRoot, source);
                string destination = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination))
                {
                    string backup = Path.Combine(backupRoot, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(destination, backup, overwrite: true);
                    replaced.Add(relative);
                }
                else
                {
                    created.Add(relative);
                }
                File.Copy(source, destination, overwrite: true);
                OnPortableFileCopied?.Invoke();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // Cancelling halfway must leave the folder as it was, not a mix of old and new files.
            RollBack(target, backupRoot, created, replaced);
            if (ex is OperationCanceledException)
                throw;
            throw new InvalidOperationException(
                $"Could not update the files in {target}: {ex.Message} Close {binding.Name} and try again.", ex);
        }

        GitHubLocalInstallStore.Record(new GitHubLocalInstall
        {
            Id = binding.PackageId,
            Mode = GitHubInstallModes.Portable,
            Path = target,
            Entry = entry,
            Version = version,
        });
        log($"Updated {binding.Name} to {version}: extracted {asset.Name} into {target} ({entry}).");
        return OperationVeredict.Success;
    }

    private static void ExtractArchive(ReleaseAsset asset, string staged, string extractRoot)
    {
        string root = Path.GetFullPath(extractRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(staged);
            foreach (ZipArchiveEntry zipEntry in archive.Entries)
            {
                if (zipEntry.Name.Length == 0)
                    continue; // a folder entry
                string destination = Path.GetFullPath(Path.Combine(extractRoot, zipEntry.FullName));
                if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The archive {asset.Name} contains an entry outside its folder: {zipEntry.FullName}");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                zipEntry.ExtractToFile(destination, overwrite: true);
            }
        }
        catch (InvalidDataException ex) when (ex.Message.StartsWith("The archive ", StringComparison.Ordinal))
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"The archive {asset.Name} is not a readable .zip file: {ex.Message}", ex);
        }
    }

    /// <summary>The program inside an extracted archive: the .exe named like the binding or its repository, else the shallowest one.</summary>
    internal static string? FindMainExecutable(string extractRoot, GitHubBinding binding)
    {
        string? best = OrderedExecutables(extractRoot, binding).FirstOrDefault();
        return best is null ? null : Path.GetRelativePath(extractRoot, best).Replace('\\', '/');
    }

    private static IEnumerable<string> OrderedExecutables(string root, GitHubBinding binding)
    {
        if (!Directory.Exists(root))
            return [];
        string[] names = [binding.Name.Trim(), binding.RepoName.Trim()];
        return Directory.EnumerateFiles(root, "*.exe", SearchOption.AllDirectories)
            .OrderBy(path => names.Any(name => name.Length > 0
                && string.Equals(Path.GetFileNameWithoutExtension(path), name, StringComparison.OrdinalIgnoreCase)) ? 0 : 1)
            .ThenBy(path => Path.GetRelativePath(root, path).Count(c => c is '\\' or '/'))
            .ThenBy(path => path.Length);
    }

    /// <summary>
    /// The version of an existing portable folder: the first program file that states a real
    /// version resource. A folder can hold a zero-version launcher next to the actual program
    /// (md3Music has one), so unreadable or all-zero version resources are skipped instead of
    /// settling on the launcher.
    /// </summary>
    internal static string? ReadPortableVersion(string root, GitHubBinding binding)
    {
        foreach (string executable in OrderedExecutables(root, binding))
        {
            if (ReadExecutableVersion(executable) is { } version)
                return version;
        }
        return null;
    }

    /// <summary>The version resource of an executable, used when no receipt exists for an existing portable install.</summary>
    internal static string? ReadExecutableVersion(string path)
    {
        try
        {
            PeInfo info = PeReader.Read(path);
            return InstallerFile.CleanVersion(info.String("ProductVersion"))
                ?? InstallerFile.CleanVersion(info.String("FileVersion"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or BadImageFormatException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static void RollBack(string target, string backupRoot, List<string> created, List<string> replaced)
    {
        foreach (string relative in created)
            TryDeleteFile(Path.Combine(target, relative));
        foreach (string relative in replaced)
        {
            string backup = Path.Combine(backupRoot, relative);
            string destination = Path.Combine(target, relative);
            try
            {
                if (File.Exists(backup))
                    File.Copy(backup, destination, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string SafeFileName(string assetName, string mode)
    {
        string extension = mode == GitHubInstallModes.Portable ? ".zip" : ".exe";
        string name = Path.GetFileName(assetName);
        bool safe = name.Length is > 4 and < 120 && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '_' or '-' or '(' or ')' or '+');
        return safe ? name : "download" + extension;
    }

    private static IReadOnlyList<string> ReadRunningProcessPaths()
    {
        List<string> paths = [];
        foreach (Process process in Process.GetProcesses())
        {
            try
            {
                if (process.MainModule?.FileName is { Length: > 0 } file)
                    paths.Add(file);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
            finally
            {
                process.Dispose();
            }
        }
        return paths;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
