using System.ComponentModel;
using System.Diagnostics;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Managers.InstallerFeeds;

namespace UniGetUI.PackageEngine.Managers.WinInstallerManager.Internal;

internal sealed record InstallerProcess(string FileName, string Arguments, bool Elevated);

internal static class WinInstallerRunner
{
    private const int ErrorCancelled = 1223;
    private const int ErrorElevationRequired = 740;
    private const int MsiUserExit = 1602;
    private const int RestartRequired = 3010;
    private const int RestartInitiated = 1641;

    /// <summary>Start of the error thrown when an installer is not validly signed.</summary>
    internal const string UntrustedInstallerMessagePrefix = "Windows does not trust this installer";

    /// <summary>Start of the error thrown when the silent switches of an installer cannot be read.</summary>
    internal const string UnreadableInstallerMessagePrefix = "The downloaded installer could not be read";

    internal static string MsiExecPath => Path.Combine(Environment.SystemDirectory, "msiexec.exe");

    internal static Func<InstallerProcess, Task<int>> RunProcess { get; set; } = RunProcessAsync;

    internal static Func<bool> IsAdministrator { get; set; } = CoreTools.IsAdministrator;

    internal static TimeSpan UninstallSettleTime { get; set; } = TimeSpan.FromMinutes(5);

    internal static TimeSpan UninstallPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    public static async Task<OperationVeredict> InstallAsync(WinFeedItem item, bool allowUnsigned, Action<string> log,
        Action<OperationProgress> progress, CancellationToken cancellationToken, bool adoptStagedIdentity = false,
        bool manualFallback = false)
    {
        string staging = Directory.CreateTempSubdirectory("UniGetUI-installer-").FullName;
        try
        {
            string staged = Path.Combine(staging, StagedName(item));
            await FeedStaging.StageAsync(item.Location, item.Size, staged, log, progress, cancellationToken);
            using var held = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read);
            FeedStaging.VerifyHash(item.Sha256, staged);
            try
            {
                if (item.Location.IsFile)
                    VerifyIdentity(item, staged);
                else if (adoptStagedIdentity)
                    item = AdoptStagedIdentity(item, staged, log);
                VerifySignature(staged, allowUnsigned, log);
            }
            catch (InvalidDataException ex) when (manualFallback && IsUntrustedInstaller(ex))
            {
                // An installer whose signature is rejected is never started, not even interactively.
                throw;
            }
            catch (InvalidDataException ex) when (manualFallback)
            {
                // The installer is authentic (its hash matched) but UniGetUI cannot run it silently.
                return await RunManuallyAsync(item, staged, staging, log, progress, ex.Message, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress(OperationProgress.ForStage(OperationProgressStage.Installing));
            string logFile = Path.Combine(staging, "install.log");
            var process = InstallProcess(item, staged, logFile);
            log($"Installing {item.Name} {item.Version}: {Path.GetFileName(process.FileName)} {process.Arguments}");
            if (await RunAsync(process, log) is not { } code)
                return OperationVeredict.Canceled;
            var verdict = Verdict(code, log);
            if (verdict == OperationVeredict.Failure)
            {
                if (File.Exists(logFile))
                    LogMsiErrors(logFile, log);
                if (manualFallback)
                    return await RunManuallyAsync(item, staged, staging, log, progress,
                        $"The silent installation failed with exit code {code}.", cancellationToken);
            }
            return verdict;
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsUntrustedInstaller(InvalidDataException ex) =>
        ex.Message.StartsWith(UntrustedInstallerMessagePrefix, StringComparison.Ordinal);

    /// <summary>
    /// Runs the already staged (hash-checked, signature-accepted) installer with its regular
    /// wizard instead of the silent switches, so the user can finish the installation by hand
    /// when the automatic installation could not run.
    /// </summary>
    private static async Task<OperationVeredict> RunManuallyAsync(WinFeedItem item, string staged, string staging,
        Action<string> log, Action<OperationProgress> progress, string reason, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress(OperationProgress.ForStage(OperationProgressStage.Installing));
        InstallerProcess process = ManualProcess(item, staged);
        log($"{reason} Opening the installer so it can be completed manually: {Path.GetFileName(process.FileName)}");
        if (await RunAsync(process, log) is not { } code)
            return OperationVeredict.Canceled;
        OperationVeredict verdict = Verdict(code, log);
        if (verdict == OperationVeredict.Success)
            log($"The manual installation of {item.Name} finished.");
        return verdict;
    }

    internal static InstallerProcess ManualProcess(WinFeedItem item, string staged)
    {
        bool elevated = !IsAdministrator() && (item.Details.Kind == InstallerKind.Msi ? !item.Details.PerUser : item.Details.PerMachine);
        return item.Details.Kind == InstallerKind.Msi
            ? new InstallerProcess(MsiExecPath, $"/i \"{staged}\"", elevated)
            : new InstallerProcess(staged, "", elevated);
    }

    internal static string StagedName(WinFeedItem item)
    {
        string name = Uri.UnescapeDataString(Path.GetFileName(item.Location.AbsolutePath));
        string extension = item.Details.Kind == InstallerKind.Msi ? ".msi" : ".exe";
        bool safe = name.Length is > 4 and < 120 && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '_' or '-' or '(' or ')' or '+');
        return safe ? name : "setup" + extension;
    }

    internal static void VerifyIdentity(WinFeedItem item, string staged)
    {
        if (!item.Location.IsFile)
            return;
        string original = item.Location.LocalPath;
        var manifest = InstallerFile.ReadManifest(original);
        string stem = Path.GetFileNameWithoutExtension(original);
        var metadata = InstallerFile.IsMsi(staged)
            ? InstallerFile.FromMsi(MsiDatabase.Read(staged), manifest, stem)
            : InstallerFile.FromExe(PeReader.Read(staged), manifest, stem);
        if (!string.Equals(metadata.Id, item.Id, StringComparison.OrdinalIgnoreCase) || metadata.Version != item.Version)
            throw new InvalidDataException(
                $"The installer is {metadata.Id} {metadata.Version}, but the feed announced {item.Id} {item.Version}. Reload the feed, then try again.");
    }

    /// <summary>
    /// A package downloaded from a remote feed (such as a GitHub release) announces no installer
    /// technology or silent switches: read them from the downloaded file, keeping the identity
    /// and overrides the feed already stated.
    /// </summary>
    internal static WinFeedItem AdoptStagedIdentity(WinFeedItem item, string staged, Action<string> log)
    {
        InstallerMetadata? metadata = null;
        Exception? failure = null;
        // First let the file state its own version; when it states none, fall back to the version
        // the feed announced, so an installer without a version resource can still be installed.
        foreach (string? version in new[] { (string?)null, item.Version })
        {
            try
            {
                metadata = ReadStaged(staged, item, version);
                break;
            }
            catch (Exception ex) when (WinFeed.IsUnreadable(ex) || ex is InvalidDataException or BadImageFormatException or ArgumentException or System.Runtime.InteropServices.COMException)
            {
                failure ??= ex;
            }
        }
        if (metadata is null)
        {
            if (item.Details.InstallArguments is null)
                throw new InvalidDataException(
                    $"{UnreadableInstallerMessagePrefix} ({failure?.Message}), and no silent switches are known for it. "
                    + "Set its silent switches as installArguments for this package.");
            log($"The downloaded installer could not be read ({failure?.Message}); installing it with the details declared for this package.");
            return item;
        }

        CoreTools.Version found = CoreTools.VersionStringToStruct(metadata.Version);
        CoreTools.Version announced = CoreTools.VersionStringToStruct(item.Version);
        if (found != CoreTools.Version.Null && announced != CoreTools.Version.Null && found.CompareTo(announced) != 0)
            log($"The installer reports version {metadata.Version}, while the release announces {item.Version}.");
        return item with
        {
            Details = metadata.Details,
            Architectures = item.Architectures.Count > 0 ? item.Architectures : metadata.Architectures,
        };
    }

    private static InstallerMetadata ReadStaged(string staged, WinFeedItem item, string? version)
    {
        InstallerDetails declared = item.Details;
        var manifest = new InstallerManifest
        {
            Id = item.Id,
            Version = version,
            Publisher = declared.Publisher,
            UpgradeCode = declared.UpgradeCode,
            UninstallKey = declared.UninstallKey,
            DisplayName = declared.DisplayName,
            InstallArguments = declared.InstallArguments,
            UninstallArguments = declared.UninstallArguments,
            Scope = declared.Scope,
        };
        string stem = Path.GetFileNameWithoutExtension(staged);
        return InstallerFile.IsMsi(staged)
            ? InstallerFile.FromMsi(MsiDatabase.Read(staged), manifest, stem)
            : InstallerFile.FromExe(PeReader.Read(staged), manifest, stem);
    }

    internal static void VerifySignature(string staged, bool allowUnsigned, Action<string> log)
    {
        var check = Authenticode.Verify(staged);
        if (check.IsValid)
            log($"The installer is {check.Describe()}.");
        else if (allowUnsigned)
            log($"The installer is {check.Describe()}, but its catalog allows unsigned packages.");
        else
            throw new InvalidDataException($"{UntrustedInstallerMessagePrefix}: it is {check.Describe()}. "
                + "Publish an installer with a valid Authenticode signature, or set allowUnsignedPackages on its catalog.");
    }

    internal static InstallerProcess InstallProcess(WinFeedItem item, string staged, string logFile)
    {
        bool elevated = !IsAdministrator() && (item.Details.Kind == InstallerKind.Msi ? !item.Details.PerUser : item.Details.PerMachine);
        string arguments = item.Details.InstallArguments ?? InstallerKinds.InstallArguments(item.Details.Kind)
            ?? throw new InvalidDataException($"No silent switches are known for {item.Name}.");
        return item.Details.Kind == InstallerKind.Msi
            ? new InstallerProcess(MsiExecPath, $"/i \"{staged}\" {arguments} /l*v \"{logFile}\"", elevated)
            : new InstallerProcess(staged, arguments, elevated);
    }

    public static async Task<OperationVeredict> UninstallAsync(string name, InstallerDetails? details, ArpEntry entry,
        Action<string> log, Action<OperationProgress> progress)
    {
        if (UninstallProcess(details, entry) is not { } process)
        {
            log($"UniGetUI does not know how to uninstall {name} silently. Uninstall it from Apps and Features, "
                + "or ask your administrator to give its uninstallArguments in the feed.");
            return OperationVeredict.Failure;
        }
        progress(OperationProgress.ForStage(OperationProgressStage.Uninstalling));
        log($"Uninstalling {name}: {Path.GetFileName(process.FileName)} {process.Arguments}");
        if (await RunAsync(process, log) is not { } code)
            return OperationVeredict.Canceled;
        var verdict = Verdict(code, log);
        if (verdict != OperationVeredict.Success || string.Equals(process.FileName, MsiExecPath, StringComparison.OrdinalIgnoreCase))
            return verdict;

        var deadline = DateTime.UtcNow + UninstallSettleTime;
        while (true)
        {
            if (!ArpEntries.Read().Any(e => e.PerMachine == entry.PerMachine && string.Equals(e.Key, entry.Key, StringComparison.OrdinalIgnoreCase)))
                return OperationVeredict.Success;
            if (DateTime.UtcNow >= deadline)
                break;
            await Task.Delay(UninstallPollInterval);
        }
        log($"The uninstaller finished, but {name} is still listed in Apps and Features.");
        return OperationVeredict.Failure;
    }

    internal static InstallerProcess? UninstallProcess(InstallerDetails? details, ArpEntry entry)
    {
        bool elevated = entry.PerMachine && !IsAdministrator();
        string? extra = details?.UninstallArguments;
        if (entry.WindowsInstaller && InstallerDetails.Guid(entry.Key) is { } productCode)
            return new InstallerProcess(MsiExecPath, $"/x {productCode} {extra ?? "/qn /norestart"}", elevated);

        var kind = details?.Kind is { } known && known != InstallerKind.Msi ? known
            : entry.Key.EndsWith("_is1", StringComparison.OrdinalIgnoreCase) ? InstallerKind.Inno
            : entry.BundleUpgradeCodes.Count > 0 ? InstallerKind.Burn
            : InstallerKind.Exe;
        if (extra is null && entry.QuietUninstallString is { } quiet && SplitCommandLine(quiet) is { } quietCommand)
            return quietCommand with { Elevated = elevated };
        if (entry.UninstallString is null || SplitCommandLine(entry.UninstallString) is not { } command)
            return null;
        // An entry that names no technology (such as one installed from a GitHub release) leaves the
        // uninstaller's own format as the only evidence of how to run it silently.
        string? silent = extra ?? InstallerKinds.UninstallArguments(kind)
            ?? (kind == InstallerKind.Exe ? InstallerKinds.UninstallArguments(DetectUninstaller(command.FileName)) : null);
        if (silent is null)
            return null;
        return command with { Arguments = $"{command.Arguments} {silent}".Trim(), Elevated = elevated };
    }

    private static InstallerKind DetectUninstaller(string path)
    {
        try
        {
            return InstallerKinds.Detect(PeReader.Read(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or BadImageFormatException or ArgumentException)
        {
            return InstallerKind.Exe;
        }
    }

    internal static InstallerProcess? SplitCommandLine(string commandLine)
    {
        string text = Environment.ExpandEnvironmentVariables(commandLine).Trim();
        string file, arguments;
        if (text.StartsWith('"'))
        {
            int end = text.IndexOf('"', 1);
            if (end < 0)
                return null;
            file = text[1..end];
            arguments = text[(end + 1)..];
        }
        else
        {
            int end = -1;
            for (int at = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); at >= 0;
                at = text.IndexOf(".exe", at + 1, StringComparison.OrdinalIgnoreCase))
            {
                if (at + 4 == text.Length || char.IsWhiteSpace(text[at + 4]) || text[at + 4] == '/')
                {
                    end = at + 4;
                    break;
                }
            }
            if (end < 0)
                return null;
            file = text[..end];
            arguments = text[end..];
        }
        if (!Path.IsPathFullyQualified(file))
            file = Path.Combine(Environment.SystemDirectory, file);
        return File.Exists(file) ? new InstallerProcess(file, arguments.Trim(), false) : null;
    }

    private static async Task<int?> RunAsync(InstallerProcess process, Action<string> log)
    {
        if (process.Elevated && Settings.Get(Settings.K.ProhibitElevation))
            throw new InvalidOperationException("This package installs for every user, which needs administrator rights, "
                + "and elevation is prohibited in UniGetUI's settings.");
        try
        {
            return await RunProcess(process);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorElevationRequired && !process.Elevated)
        {
            log("The installer asks for administrator rights.");
            return await RunAsync(process with { Elevated = true }, log);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            log("The administrator prompt was canceled.");
            return null;
        }
    }

    internal static async Task<int> RunProcessAsync(InstallerProcess process)
    {
        var startInfo = new ProcessStartInfo(process.FileName, process.Arguments)
        {
            WorkingDirectory = Path.GetDirectoryName(process.FileName)!,
        };
        if (process.Elevated)
        {
            startInfo.UseShellExecute = true;
            startInfo.Verb = "runas";
            CoreTools.PrepareForegroundForElevation();
        }
        else
        {
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;
        }
        using var started = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {process.FileName}.");
        await started.WaitForExitAsync(CancellationToken.None);
        return started.ExitCode;
    }

    internal static OperationVeredict Verdict(int code, Action<string> log)
    {
        switch (code)
        {
            case 0:
                return OperationVeredict.Success;
            case RestartRequired:
            case RestartInitiated:
                log("Windows must restart to finish.");
                return OperationVeredict.Success;
            case MsiUserExit:
                log("The installation was canceled.");
                return OperationVeredict.Canceled;
            default:
                log($"The installer exited with code {code}.");
                return OperationVeredict.Failure;
        }
    }

    private static void LogMsiErrors(string logFile, Action<string> log)
    {
        try
        {
            foreach (string line in File.ReadLines(logFile).Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)
                && !l.Contains("ErrorDialog", StringComparison.Ordinal) && !l.Contains("Note: 1: 2205", StringComparison.Ordinal)
                && !l.Contains("FROM `Error`", StringComparison.Ordinal)).TakeLast(15))
                log(line.Trim());
        }
        catch (IOException) { }
    }
}
