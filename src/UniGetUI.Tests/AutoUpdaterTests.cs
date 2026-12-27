using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Core.Data;
using UniGetUI.Shared;

namespace UniGetUI.Tests;

public sealed class AutoUpdaterTests
{
    [Fact]
    public void InstallerArguments_LeaveARegularInstallToTheInstallersOwnDirectoryLogic()
    {
        string arguments = AutoUpdaterInstallerArguments.ForWindows(
            false,
            @"C:\Program Files\UniGetUI",
            WindowsInstallScope.Unknown
        );

        Assert.DoesNotContain("/DIR=", arguments);
        Assert.DoesNotContain("/TASKS=", arguments);
        Assert.Contains("/SILENT", arguments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InstallerArguments_AskForABackgroundRelaunchOnlyWhenRequested(bool launchInBackground)
    {
        string arguments = AutoUpdaterInstallerArguments.ForWindows(
            true,
            @"E:\Portable Apps\UniGetUI",
            WindowsInstallScope.CurrentUser,
            launchInBackground
        );

        Assert.Equal(launchInBackground, arguments.Contains("/LaunchInBackground"));
        Assert.Contains("/CURRENTUSER", arguments);
        Assert.Contains(@"/TASKS=""portableinstall""", arguments);
    }

    [Fact]
    public void InstallerArguments_PinAPortableInstallToItsOwnDirectory()
    {
        string arguments = AutoUpdaterInstallerArguments.ForWindows(
            true,
            @"E:\Portable Apps\UniGetUI",
            WindowsInstallScope.Unknown
        );

        Assert.Contains(@"/DIR=""E:\Portable Apps\UniGetUI""", arguments);
        Assert.Contains(@"/TASKS=""portableinstall""", arguments);
        Assert.Contains("/SILENT", arguments);
    }

    [Fact]
    public void InstallerArguments_DoNotLeaveATrailingSeparatorBeforeTheClosingQuote()
    {
        string arguments = AutoUpdaterInstallerArguments.ForWindows(
            true,
            @"E:\UniGetUI\",
            WindowsInstallScope.Unknown
        );

        Assert.Contains(@"/DIR=""E:\UniGetUI""", arguments);
        Assert.DoesNotContain(@"\""", arguments);
    }

    [Fact]
    public void InstallerArguments_KeepTheSeparatorForAVolumeRoot()
    {
        string arguments = AutoUpdaterInstallerArguments.ForWindows(
            true,
            @"E:\",
            WindowsInstallScope.Unknown
        );

        Assert.Contains(@"/DIR=""E:\""", arguments);
        Assert.DoesNotContain(@"/DIR=""E:""", arguments);
    }

    [Fact]
    public void InstallerArguments_FallBackToDefaultsWhenTheDirectoryIsUnknown()
    {
        Assert.DoesNotContain("/DIR=", AutoUpdaterInstallerArguments.ForWindows(true, "", WindowsInstallScope.Unknown));
    }

    [Fact]
    public void InstallerArguments_RequestAnAllUsersInstallForASystemWideCopy()
    {
        string arguments = AutoUpdaterInstallerArguments.ForWindows(
            false,
            @"C:\Program Files\UniGetUI",
            WindowsInstallScope.AllUsers
        );

        Assert.Contains("/ALLUSERS", arguments);
        Assert.DoesNotContain("/CURRENTUSER", arguments);
    }

    [Fact]
    public void InstallerArguments_RequestAPerUserInstallForAPerUserCopy()
    {
        string arguments = AutoUpdaterInstallerArguments.ForWindows(
            false,
            @"C:\Users\someone\AppData\Local\Programs\UniGetUI",
            WindowsInstallScope.CurrentUser
        );

        Assert.Contains("/CURRENTUSER", arguments);
        Assert.DoesNotContain("/ALLUSERS", arguments);
    }

    [Fact]
    public void InstallerArguments_LeaveTheInstallModeToTheInstallerWhenTheScopeIsUnknown()
    {
        string arguments = AutoUpdaterInstallerArguments.ForWindows(
            false,
            @"D:\Builds\UniGetUI",
            WindowsInstallScope.Unknown
        );

        Assert.DoesNotContain("/ALLUSERS", arguments);
        Assert.DoesNotContain("/CURRENTUSER", arguments);
    }

    [Fact]
    public void InstallerArguments_KeepTheInstallModeAlongsideThePortableArguments()
    {
        string arguments = AutoUpdaterInstallerArguments.ForWindows(
            true,
            @"C:\Program Files\UniGetUI Portable",
            WindowsInstallScope.AllUsers
        );

        Assert.Contains("/ALLUSERS", arguments);
        Assert.Contains(@"/DIR=""C:\Program Files\UniGetUI Portable""", arguments);
        Assert.Contains(@"/TASKS=""portableinstall""", arguments);
    }

    [Fact]
    public void ResolveInstallScope_PrefersTheSystemWideEntryOverAStalePerUserOne()
    {
        WindowsInstallScope scope = AutoUpdaterInstallerArguments.ResolveInstallScope(
            @"C:\Program Files\UniGetUI",
            @"C:\Program Files\UniGetUI",
            @"C:\Users\someone\AppData\Local\Programs\UniGetUI",
            [@"C:\Program Files"]
        );

        Assert.Equal(WindowsInstallScope.AllUsers, scope);
    }

    [Fact]
    public void ResolveInstallScope_MatchesThePerUserEntryWhenTheCopyLivesThere()
    {
        WindowsInstallScope scope = AutoUpdaterInstallerArguments.ResolveInstallScope(
            @"C:\Users\someone\AppData\Local\Programs\UniGetUI",
            @"C:\Program Files\UniGetUI",
            @"C:\Users\someone\AppData\Local\Programs\UniGetUI",
            [@"C:\Program Files"]
        );

        Assert.Equal(WindowsInstallScope.CurrentUser, scope);
    }

    [Fact]
    public void ResolveInstallScope_IgnoresCasingAndTrailingSeparators()
    {
        WindowsInstallScope scope = AutoUpdaterInstallerArguments.ResolveInstallScope(
            @"c:\program files\unigetui\",
            @"C:\Program Files\UniGetUI",
            null,
            []
        );

        Assert.Equal(WindowsInstallScope.AllUsers, scope);
    }

    [Fact]
    public void ResolveInstallScope_FallsBackToTheProgramFilesRootsWhenNoEntryMatches()
    {
        WindowsInstallScope scope = AutoUpdaterInstallerArguments.ResolveInstallScope(
            @"C:\Program Files\UniGetUI",
            null,
            null,
            [@"C:\Program Files", @"C:\Program Files (x86)"]
        );

        Assert.Equal(WindowsInstallScope.AllUsers, scope);
    }

    [Fact]
    public void ResolveInstallScope_DoesNotMatchASiblingOfAProgramFilesRoot()
    {
        WindowsInstallScope scope = AutoUpdaterInstallerArguments.ResolveInstallScope(
            @"C:\Program Files Custom\UniGetUI",
            null,
            null,
            [@"C:\Program Files"]
        );

        Assert.Equal(WindowsInstallScope.Unknown, scope);
    }

    [Fact]
    public void ResolveInstallScope_ReturnsUnknownForAnUnrecognizedDirectory()
    {
        Assert.Equal(
            WindowsInstallScope.Unknown,
            AutoUpdaterInstallerArguments.ResolveInstallScope(@"D:\Builds\UniGetUI", null, null, [])
        );
        Assert.Equal(
            WindowsInstallScope.Unknown,
            AutoUpdaterInstallerArguments.ResolveInstallScope("", @"C:\Program Files\UniGetUI", null, [])
        );
    }

    [Fact]
    public void PreferMatchingPath_PicksTheRegistryViewThatMatchesTheRunningCopy()
    {
        Assert.Equal(
            @"C:\Program Files\UniGetUI",
            AutoUpdaterInstallerArguments.PreferMatchingPath(
                @"C:\Program Files\UniGetUI",
                @"C:\Stale\UniGetUI",
                @"C:\Program Files\UniGetUI"
            )
        );
    }

    [Fact]
    public void PreferMatchingPath_FallsBackToTheFirstRecordedPath()
    {
        Assert.Equal(
            @"C:\Stale\UniGetUI",
            AutoUpdaterInstallerArguments.PreferMatchingPath(
                @"C:\Program Files\Elsewhere",
                @"C:\Stale\UniGetUI",
                @"C:\Other\UniGetUI"
            )
        );

        Assert.Equal(
            @"C:\Other\UniGetUI",
            AutoUpdaterInstallerArguments.PreferMatchingPath(@"", null, @"C:\Other\UniGetUI")
        );

        Assert.Null(AutoUpdaterInstallerArguments.PreferMatchingPath(@"C:\Any", null, null));
    }

    [Fact]
    public void DetectInstallScope_ReturnsUnknownForADirectoryThatIsNotAnInstallation()
    {
        string unrelated = Path.Combine(Path.GetTempPath(), "UniGetUI.ScopeProbe.NotAnInstall");

        Assert.Equal(
            WindowsInstallScope.Unknown,
            AutoUpdaterInstallerArguments.DetectInstallScope(unrelated)
        );
        Assert.Equal(
            WindowsInstallScope.Unknown,
            AutoUpdaterInstallerArguments.DetectInstallScope("")
        );
    }

    [Theory]
    [InlineData("https://devolutions.net/productinfo.json", false, true)]
    [InlineData("https://updates.devolutions.net/productinfo.json", false, true)]
    [InlineData("https://notdevolutions.net/productinfo.json", false, false)]
    [InlineData("https://github.com/Devolutions/UniGetUI/releases", false, true)]
    [InlineData("http://devolutions.net/productinfo.json", false, false)]
    [InlineData("http://contoso.invalid/file.exe", true, true)]
    public void IsSourceUrlAllowed_RestrictsUnsafeOrUnexpectedHosts(
        string url,
        bool allowUnsafeUrls,
        bool expected
    )
    {
        Assert.Equal(expected, AutoUpdaterHelpers.IsSourceUrlAllowed(url, allowUnsafeUrls));
    }

    [Fact]
    public void SelectInstallerFile_PrefersExecutableForCurrentArchitecture()
    {
        string targetArch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            _ => "x64",
        };
        var preferred = new AutoUpdaterHelpers.ProductInfoFile
        {
            Arch = targetArch,
            Type = "exe",
            Url = "https://example.test/app.exe",
            Hash = "hash-exe",
        };

        var selected = AutoUpdaterHelpers.SelectInstallerFile(
            [
                new AutoUpdaterHelpers.ProductInfoFile
                {
                    Arch = "Any",
                    Type = "exe",
                    Url = "https://example.test/any.exe",
                    Hash = "hash-any",
                },
                new AutoUpdaterHelpers.ProductInfoFile
                {
                    Arch = targetArch,
                    Type = "msi",
                    Url = "https://example.test/app.msi",
                    Hash = "hash-msi",
                },
                preferred,
            ]
        );

        Assert.Same(preferred, selected);
    }

    [Fact]
    public void ParseVersionOrFallback_ParsesTrimmedVersionsAndFallsBackForInvalidInput()
    {
        Version fallback = new(9, 9, 9, 9);

        Assert.Equal(new Version(1, 2, 3), AutoUpdaterHelpers.ParseVersionOrFallback("v1.2.3", fallback));
        Assert.Equal(new Version(2026, 3, 2), AutoUpdaterHelpers.ParseVersionOrFallback("2026.3.2-beta1", fallback));
        Assert.Equal(new Version(2026, 3, 2), AutoUpdaterHelpers.ParseVersionOrFallback("2026.3.2.0-beta1", fallback));
        Assert.Equal(new Version(2026, 3, 2, 1), AutoUpdaterHelpers.ParseVersionOrFallback("2026.3.2.1-beta1", fallback));
        Assert.Equal(fallback, AutoUpdaterHelpers.ParseVersionOrFallback("not-a-version", fallback));
    }

    [Theory]
    [InlineData("2026.3.1", "2026.3.2-beta1", true)]
    [InlineData("2026.3.2-beta1", "2026.3.2-beta2", true)]
    [InlineData("2026.3.2-beta2", "2026.3.2-beta3", true)]
    [InlineData("2026.3.2-beta2", "2026.3.2-beta10", true)]
    [InlineData("2026.3.2-beta3", "2026.3.2", true)]
    [InlineData("2026.3.2-beta3", "2026.3.2.0", true)]
    [InlineData("2026.3.2.0", "2026.3.2.1-beta1", true)]
    [InlineData("2026.3.2.1-beta1", "2026.3.2.1-beta2", true)]
    [InlineData("2026.3.2.1-beta2", "2026.3.2.1", true)]
    [InlineData("2026.3.2.0", "2026.3.2.1", true)]
    [InlineData("2026.3.2", "2026.3.3-beta1", true)]
    [InlineData("2026.3.2-beta1", "2026.3.2-beta1", false)]
    [InlineData("2026.3.2-beta1", "2026.3.2.0-beta1", false)]
    [InlineData("2026.3.2.1-beta1", "2026.3.2.1-beta1", false)]
    [InlineData("2026.3.2.1", "2026.3.2.1-beta1", false)]
    [InlineData("2026.3.2-beta2", "2026.3.2-beta1", false)]
    [InlineData("2026.3.2", "2026.3.2.0", false)]
    [InlineData("2026.3.2", "2026.3.2-beta3", false)]
    [InlineData("2026.3.2.0", "2026.3.2-beta3", false)]
    public void IsUpdateAvailable_OrdersBetaProgressionAndFinalReleaseCorrectly(
        string currentVersion,
        string availableVersion,
        bool expectedUpgradable
    )
    {
        Assert.Equal(
            expectedUpgradable,
            AutoUpdaterHelpers.IsUpdateAvailable(currentVersion, availableVersion)
        );
    }

    [Theory]
    [InlineData("2026.3.2", "2026.3.2.0", true)]
    [InlineData("v2026.3.2", "2026.3.2.0", true)]
    [InlineData("2026.3.2-beta1", "2026.3.2-beta1", true)]
    [InlineData("2026.3.2-beta1", "2026.3.2.0-beta1", true)]
    [InlineData("2026.3.2.1-beta1", "2026.3.2.1-beta1", true)]
    [InlineData("2026.3.2.0", "2026.3.2.1", false)]
    [InlineData("2026.3.2.1-beta1", "2026.3.2-beta1", false)]
    [InlineData("2026.3.2-beta1", "2026.3.2-beta2", false)]
    [InlineData("2026.3.2-beta1", "2026.3.2", false)]
    [InlineData("2026.3.2-beta1", "2026.3.2.0", false)]
    public void VersionsMatch_DistinguishesPrereleaseAndNormalizesFourPartVersions(
        string left,
        string right,
        bool expectedMatch
    )
    {
        Assert.Equal(expectedMatch, AutoUpdaterHelpers.VersionsMatch(left, right));
        Assert.Equal(expectedMatch, AvaloniaAutoUpdater.VersionsMatch(left, right));
    }

    [Theory]
    [InlineData("2026.3.3", "2026.3.3", true)]
    [InlineData("2026.3.3", "2026.3.3-beta1", true)]
    [InlineData("2026.3.3", "v2026.3.3.0", true)]
    [InlineData("2026.3.2", "2026.3.3", false)]
    [InlineData("2026.3.3", "2026.4.3", false)]
    [InlineData("2026.3.3-beta1", "2026.3.3-beta1", false)]
    [InlineData(null, "2026.3.3", false)]
    [InlineData("2026.3.3", "not-a-version", false)]
    public void BundleVersionMatchesRelease_ComparesOnlyTheCoreVersionOfTheRelease(
        string? bundleVersion,
        string releaseVersion,
        bool expected
    )
    {
        Assert.Equal(expected, AutoUpdaterHelpers.BundleVersionMatchesRelease(bundleVersion, releaseVersion));
    }

    [Theory]
    [InlineData("2026.3.2-beta1", true)]
    [InlineData("2026.3.2-beta2", true)]
    [InlineData("2026.3.2.0-rc1", true)]
    [InlineData("2026.3.2", false)]
    [InlineData("2026.3.2.0", false)]
    [InlineData("not-a-version", false)]
    public void IsPreReleaseVersion_DetectsPreReleaseStrings(string? rawVersion, bool expected)
    {
        Assert.Equal(expected, AutoUpdaterHelpers.IsPreReleaseVersion(rawVersion));
    }

    [Fact]
    public void SelectChannel_ChoosesExpectedChannelAcrossStableAndBetaCycles()
    {
        var stableOld = new AutoUpdaterHelpers.ProductInfoChannel { Version = "2026.3.1.0" };
        var betaNew = new AutoUpdaterHelpers.ProductInfoChannel { Version = "2026.3.2-beta2" };
        var stableFinal = new AutoUpdaterHelpers.ProductInfoChannel { Version = "2026.3.2.0" };
        var betaRevision = new AutoUpdaterHelpers.ProductInfoChannel { Version = "2026.3.2.1-beta1" };
        var stableRevision = new AutoUpdaterHelpers.ProductInfoChannel { Version = "2026.3.2.1" };

        // Stable user always gets Current
        Assert.Same(
            stableOld,
            AutoUpdaterHelpers.SelectChannel(stableOld, betaNew, useBeta: false)
        );

        // Beta user gets Beta when Beta is ahead of Current (2026.3.2-beta2 > 2026.3.1.0)
        Assert.Same(
            betaNew,
            AutoUpdaterHelpers.SelectChannel(stableOld, betaNew, useBeta: true)
        );

        // Beta user gets Current when stable final ships (2026.3.2.0 > 2026.3.2-beta2)
        Assert.Same(
            stableFinal,
            AutoUpdaterHelpers.SelectChannel(stableFinal, betaNew, useBeta: true)
        );

        // Beta user gets Beta when a 4-part revision beta is ahead of Current (2026.3.2.1-beta1 > 2026.3.2.0)
        Assert.Same(
            betaRevision,
            AutoUpdaterHelpers.SelectChannel(stableFinal, betaRevision, useBeta: true)
        );

        // Beta user gets Current when the 4-part revision stable ships (2026.3.2.1 > 2026.3.2.1-beta1)
        Assert.Same(
            stableRevision,
            AutoUpdaterHelpers.SelectChannel(stableRevision, betaRevision, useBeta: true)
        );

        // Beta user falls back to Current if Beta channel is absent
        Assert.Same(
            stableFinal,
            AutoUpdaterHelpers.SelectChannel(stableFinal, beta: null, useBeta: true)
        );
    }

    [Fact]
    public void CompareUpdaterVersions_MaintainsTransitiveOrderAcrossNumericAndAlphanumericLabels()
    {
        const string beta2 = "2026.3.2-beta2";
        const string beta10 = "2026.3.2-beta10";
        const string beta1a = "2026.3.2-beta1a";

        Assert.True(AutoUpdaterHelpers.CompareUpdaterVersions(beta2, beta10) < 0);
        Assert.True(AutoUpdaterHelpers.CompareUpdaterVersions(beta10, beta1a) < 0);
        Assert.True(AutoUpdaterHelpers.CompareUpdaterVersions(beta2, beta1a) < 0);

        Assert.True(AutoUpdaterHelpers.CompareUpdaterVersions(beta10, beta2) > 0);
        Assert.True(AutoUpdaterHelpers.CompareUpdaterVersions(beta1a, beta10) > 0);
        Assert.True(AutoUpdaterHelpers.CompareUpdaterVersions(beta1a, beta2) > 0);
    }

    [Fact]
    public async Task UpdaterAttemptCoordinator_CoalescesConcurrentRequestsThroughConsentAndCompletion()
    {
        var coordinator = new AutoUpdaterHelpers.UpdaterAttemptCoordinator();
        var attemptGate = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        AutoUpdaterHelpers.UpdaterAttemptCoordinator.AttemptScope? capturedScope = null;
        int attemptInvocations = 0;
        int joinedCount = 0;
        int busyNotificationCount = 0;
        string? consentNotifiedVersion = null;

        Task<bool> firstAttempt = coordinator.RunOrJoinAsync(
            manualCheck: false,
            useBeta: false,
            scope =>
            {
                capturedScope = scope;
                Interlocked.Increment(ref attemptInvocations);
                return attemptGate.Task;
            }
        );

        Assert.True(coordinator.IsActive);
        Assert.False(coordinator.IsManualCheck);
        Assert.Equal(false, coordinator.ActiveUseBeta);
        Assert.NotNull(capturedScope);

        // A manual check on the same channel while busy reuses the in-flight attempt and promotes it to manual.
        Task<bool> secondAttempt = coordinator.RunOrJoinAsync(
            manualCheck: true,
            useBeta: false,
            _ =>
            {
                Interlocked.Increment(ref attemptInvocations);
                return Task.FromResult(false);
            },
            onJoinedActiveAttempt: () => Interlocked.Increment(ref joinedCount),
            onManualJoinWhileAwaitingConsent: version => consentNotifiedVersion = version,
            onManualJoinWhileBusy: () => Interlocked.Increment(ref busyNotificationCount)
        );

        Assert.Same(firstAttempt, secondAttempt);
        Assert.Equal(1, attemptInvocations);
        Assert.Equal(1, joinedCount);
        Assert.Equal(1, busyNotificationCount);
        Assert.Null(consentNotifiedVersion);
        Assert.True(coordinator.IsManualCheck);

        // Transition the active attempt into awaiting installation consent.
        capturedScope!.MarkAwaitingConsent("2026.3.2-beta1");

        Task<bool> thirdAttempt = coordinator.RunOrJoinAsync(
            manualCheck: true,
            useBeta: false,
            _ =>
            {
                Interlocked.Increment(ref attemptInvocations);
                return Task.FromResult(false);
            },
            onJoinedActiveAttempt: () => Interlocked.Increment(ref joinedCount),
            onManualJoinWhileAwaitingConsent: version => consentNotifiedVersion = version,
            onManualJoinWhileBusy: () => Interlocked.Increment(ref busyNotificationCount)
        );

        Assert.Same(firstAttempt, thirdAttempt);
        Assert.Equal(1, attemptInvocations);
        Assert.Equal(2, joinedCount);
        Assert.Equal(1, busyNotificationCount);
        Assert.Equal("2026.3.2-beta1", consentNotifiedVersion);

        capturedScope.ClearAwaitingConsent();
        attemptGate.SetResult(true);

        Assert.True(await firstAttempt);
        Assert.True(await secondAttempt);
        Assert.True(await thirdAttempt);
        Assert.False(coordinator.IsActive);
        Assert.False(coordinator.IsManualCheck);
        Assert.Null(coordinator.ActiveUseBeta);

        // After completion, a new request starts a new attempt.
        Task<bool> nextAttempt = coordinator.RunOrJoinAsync(
            manualCheck: false,
            useBeta: false,
            _ =>
            {
                Interlocked.Increment(ref attemptInvocations);
                return Task.FromResult(true);
            }
        );

        Assert.True(await nextAttempt);
        Assert.Equal(2, attemptInvocations);
    }

    [Fact]
    public async Task UpdaterAttemptCoordinator_EndsPendingConsentAndRechecksWhenChannelChangesWithoutOverlappingDownloads()
    {
        var coordinator = new AutoUpdaterHelpers.UpdaterAttemptCoordinator();
        var currentAwaitingConsent = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var betaDownloadGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var betaAwaitingConsent = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var betaInstallConsent = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        int concurrentAttempts = 0;
        int maxConcurrentAttempts = 0;
        bool currentInstallerLaunched = false;
        bool betaInstallerLaunched = false;

        void EnterAttempt()
        {
            int current = Interlocked.Increment(ref concurrentAttempts);
            int observedMax;
            do
            {
                observedMax = Volatile.Read(ref maxConcurrentAttempts);
                if (current <= observedMax)
                {
                    break;
                }
            } while (
                Interlocked.CompareExchange(ref maxConcurrentAttempts, current, observedMax)
                != observedMax
            );
        }

        // 1. Start a Current-channel attempt that reaches the pending-consent stage.
        Task<bool> currentAttempt = coordinator.RunOrJoinAsync(
            manualCheck: false,
            useBeta: false,
            async scope =>
            {
                EnterAttempt();
                try
                {
                    scope.MarkAwaitingConsent("2026.3.1.0");
                    currentAwaitingConsent.SetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, scope.ConsentCancellationToken);
                    }
                    catch (OperationCanceledException) when (scope.IsSuperseded)
                    {
                        return true;
                    }
                    finally
                    {
                        scope.ClearAwaitingConsent();
                    }

                    currentInstallerLaunched = true;
                    return true;
                }
                finally
                {
                    Interlocked.Decrement(ref concurrentAttempts);
                }
            }
        );

        await currentAwaitingConsent.Task;
        Assert.Equal(false, coordinator.ActiveUseBeta);

        // 2. Enabling beta while Current is awaiting consent ends the obsolete consent wait
        // and starts a Beta-channel attempt only after Current has exited.
        Task<bool> betaAttempt = coordinator.RunOrJoinAsync(
            manualCheck: false,
            useBeta: true,
            async scope =>
            {
                EnterAttempt();
                try
                {
                    await betaDownloadGate.Task;
                    if (scope.IsSuperseded)
                    {
                        return true;
                    }

                    scope.MarkAwaitingConsent("2026.3.2-beta1");
                    betaAwaitingConsent.SetResult();
                    try
                    {
                        await betaInstallConsent.Task.WaitAsync(scope.ConsentCancellationToken);
                    }
                    finally
                    {
                        scope.ClearAwaitingConsent();
                    }

                    betaInstallerLaunched = true;
                    return true;
                }
                finally
                {
                    Interlocked.Decrement(ref concurrentAttempts);
                }
            }
        );

        Assert.NotSame(currentAttempt, betaAttempt);
        Assert.True(await currentAttempt);
        Assert.False(currentInstallerLaunched);
        Assert.Equal(true, coordinator.ActiveUseBeta);

        // While Beta is still downloading, a manual check on Beta joins it and marks it manual.
        int manualBusyNotifications = 0;
        string? manualConsentVersion = null;
        Task<bool> manualJoinWhileDownloading = coordinator.RunOrJoinAsync(
            manualCheck: true,
            useBeta: true,
            _ => Task.FromResult(false),
            onManualJoinWhileAwaitingConsent: version => manualConsentVersion = version,
            onManualJoinWhileBusy: () => Interlocked.Increment(ref manualBusyNotifications)
        );

        Assert.Same(betaAttempt, manualJoinWhileDownloading);
        Assert.Equal(1, manualBusyNotifications);
        Assert.Null(manualConsentVersion);

        // Allow Beta download to finish and enter consent.
        betaDownloadGate.SetResult();
        await betaAwaitingConsent.Task;

        // A subsequent manual check on Beta re-surfaces the Beta candidate ("2026.3.2-beta1"), not Current.
        Task<bool> manualJoinWhileAwaitingBetaConsent = coordinator.RunOrJoinAsync(
            manualCheck: true,
            useBeta: true,
            _ => Task.FromResult(false),
            onManualJoinWhileAwaitingConsent: version => manualConsentVersion = version,
            onManualJoinWhileBusy: () => Interlocked.Increment(ref manualBusyNotifications)
        );

        Assert.Same(betaAttempt, manualJoinWhileAwaitingBetaConsent);
        Assert.Equal("2026.3.2-beta1", manualConsentVersion);

        betaInstallConsent.SetResult();
        Assert.True(await betaAttempt);
        Assert.True(betaInstallerLaunched);
        Assert.Equal(1, maxConcurrentAttempts);
    }

    [Theory]
    [InlineData("1.0", true)]
    [InlineData("1.0.0", true)]
    [InlineData("1.0.0.0", true)]
    [InlineData("v1.0", true)]
    [InlineData("v1.0.0", true)]
    [InlineData("v1.0.0.0", true)]
    [InlineData("1.0.1", false)]
    [InlineData("1.0.0.1", false)]
    [InlineData("1.1.0", false)]
    [InlineData("2026.1.0", false)]
    [InlineData("2026.1.1", false)]
    [InlineData("2026.2.0", false)]
    [InlineData("2026.3.2", false)]
    [InlineData("3.3.7", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("not-a-version", false)]
    public void IsDefaultDevVersion_IdentifiesDefaultDevVersionsOnly(
        string? rawVersion,
        bool expected
    )
    {
        Assert.Equal(expected, AutoUpdaterHelpers.IsDefaultDevVersion(rawVersion));
        Assert.Equal(expected, AvaloniaAutoUpdater.IsDefaultDevVersion(rawVersion));
    }

    [Fact]
    public async Task CheckAndInstallUpdatesAsync_SkipsWhenRunningDefaultDevVersion()
    {
        if (!AvaloniaAutoUpdater.IsDefaultDevVersion(CoreData.VersionName))
        {
            return;
        }

        Assert.True(await AvaloniaAutoUpdater.CheckAndInstallUpdatesAsync());
    }

    [Fact]
    public void NormalizeThumbprint_RemovesNonHexCharactersAndLowercases()
    {
        Assert.Equal("abcdef1234", AutoUpdaterHelpers.NormalizeThumbprint("AB:CD ef-12_34"));
    }

    [Fact]
    public async Task ForkUpdateCheck_ReadsTheLatestForkReleaseAndItsInstallerDigest()
    {
        try
        {
            AvaloniaAutoUpdater.ForkReleaseJsonSource = () => Task.FromResult("""
            {
              "tag_name": "v2026.12.1",
              "assets": [
                { "name": "UniGetUI.x64.zip", "browser_download_url": "https://github.com/movieuu/UniGetUI/releases/download/v2026.12.1/UniGetUI.x64.zip", "digest": "sha256:aaaa" },
                { "name": "UniGetUI.Installer.x64.exe", "browser_download_url": "https://github.com/movieuu/UniGetUI/releases/download/v2026.12.1/UniGetUI.Installer.x64.exe", "digest": "sha256:ABCDEF" }
              ]
            }
            """);

            AvaloniaAutoUpdater.UpdateCandidate candidate = await AvaloniaAutoUpdater.CheckForkReleasesForTestAsync();

            Assert.Equal("2026.12.1", candidate.VersionName);
            Assert.Equal("ABCDEF", candidate.InstallerHash);
            Assert.Equal("https://github.com/movieuu/UniGetUI/releases/download/v2026.12.1/UniGetUI.Installer.x64.exe", candidate.InstallerDownloadUrl);
            Assert.Equal("GitHubReleases", candidate.SourceName);
            Assert.True(candidate.IsUpgradable);
        }
        finally
        {
            AvaloniaAutoUpdater.ForkReleaseJsonSource = null;
        }
    }

    [Fact]
    public async Task ForkUpdateCheck_OffersNothingWhenTheForkReleaseIsNotNewer()
    {
        try
        {
            AvaloniaAutoUpdater.ForkReleaseJsonSource = () => Task.FromResult("""
            {
              "tag_name": "v0.0.1",
              "assets": [
                { "name": "UniGetUI.Installer.x64.exe", "browser_download_url": "https://github.com/movieuu/UniGetUI/releases/download/v0.0.1/UniGetUI.Installer.x64.exe", "digest": "sha256:ABCDEF" }
              ]
            }
            """);

            AvaloniaAutoUpdater.UpdateCandidate candidate = await AvaloniaAutoUpdater.CheckForkReleasesForTestAsync();

            Assert.False(candidate.IsUpgradable);
            Assert.Equal("0.0.1", candidate.VersionName);
        }
        finally
        {
            AvaloniaAutoUpdater.ForkReleaseJsonSource = null;
        }
    }

    [Fact]
    public async Task ForkUpdateCheck_ReportsAReleaseWithoutTheWindowsInstaller()
    {
        try
        {
            AvaloniaAutoUpdater.ForkReleaseJsonSource = () => Task.FromResult("""
            { "tag_name": "v2026.12.1", "assets": [] }
            """);

            Exception error = await Assert.ThrowsAnyAsync<Exception>(() => AvaloniaAutoUpdater.CheckForkReleasesForTestAsync());

            Assert.Contains("UniGetUI.Installer.x64.exe", error.Message);
        }
        finally
        {
            AvaloniaAutoUpdater.ForkReleaseJsonSource = null;
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task ForkUpdateCheck_UsesTheStoredTokenAndFallsBackToTheReleasePageWhenTheApiIsRateLimited()
    {
        const string hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        StubHttpHandler handler = new(request =>
        {
            string url = request.RequestUri!.ToString();
            if (url == "https://api.github.com/repos/movieuu/UniGetUI/releases/latest")
                return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"message\":\"API rate limit exceeded\"}") };
            if (url == "https://github.com/movieuu/UniGetUI/releases/latest")
            {
                HttpResponseMessage redirect = new(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://github.com/movieuu/UniGetUI/releases/tag/v2026.12.3");
                return redirect;
            }
            if (url == "https://github.com/movieuu/UniGetUI/releases/download/v2026.12.3/UniGetUI.Installer.x64.exe.sha256")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(hash + "\n") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        try
        {
            AvaloniaAutoUpdater.GitHubTokenSource = () => "test-token";
            AvaloniaAutoUpdater.ForkHttpHandlerFactory = () => handler;
            AvaloniaAutoUpdater.ForkReleaseJsonSource = null;

            AvaloniaAutoUpdater.UpdateCandidate candidate = await AvaloniaAutoUpdater.CheckForkReleasesForTestAsync();

            Assert.Equal("2026.12.3", candidate.VersionName);
            Assert.Equal(hash, candidate.InstallerHash);
            Assert.Equal("https://github.com/movieuu/UniGetUI/releases/download/v2026.12.3/UniGetUI.Installer.x64.exe", candidate.InstallerDownloadUrl);
            Assert.Equal("GitHubReleases", candidate.SourceName);
            HttpRequestMessage apiRequest = Assert.Single(handler.Requests, r => r.RequestUri!.Host == "api.github.com");
            Assert.Equal("Bearer", apiRequest.Headers.Authorization?.Scheme);
            Assert.Equal("test-token", apiRequest.Headers.Authorization?.Parameter);
            Assert.Contains(handler.Requests, r => r.RequestUri!.AbsolutePath == "/movieuu/UniGetUI/releases/latest");
            Assert.Contains(handler.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("UniGetUI.Installer.x64.exe.sha256", StringComparison.Ordinal));
        }
        finally
        {
            AvaloniaAutoUpdater.GitHubTokenSource = null;
            AvaloniaAutoUpdater.ForkHttpHandlerFactory = null;
            AvaloniaAutoUpdater.ForkReleaseJsonSource = null;
        }
    }

    [Fact]
    public async Task ForkUpdateCheck_ExplainsTheRateLimitWhenBothTheApiAndTheReleasePageFail()
    {
        StubHttpHandler handler = new(request =>
            request.RequestUri!.Host == "api.github.com"
                ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"message\":\"API rate limit exceeded\"}") }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        try
        {
            AvaloniaAutoUpdater.GitHubTokenSource = () => null;
            AvaloniaAutoUpdater.ForkHttpHandlerFactory = () => handler;
            AvaloniaAutoUpdater.ForkReleaseJsonSource = null;

            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AvaloniaAutoUpdater.CheckForkReleasesForTestAsync());

            Assert.Contains("anonymous API limit", error.Message);
            Assert.Contains("https://github.com/movieuu/UniGetUI/releases", error.Message);
            Assert.All(handler.Requests, request => Assert.Null(request.Headers.Authorization));
        }
        finally
        {
            AvaloniaAutoUpdater.GitHubTokenSource = null;
            AvaloniaAutoUpdater.ForkHttpHandlerFactory = null;
            AvaloniaAutoUpdater.ForkReleaseJsonSource = null;
        }
    }

    [Fact]
    public async Task ForkUpdateCheck_RequiresThePublishedChecksumOnTheReleasePageFallback()
    {
        StubHttpHandler handler = new(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (request.RequestUri.AbsolutePath == "/movieuu/UniGetUI/releases/latest")
            {
                HttpResponseMessage redirect = new(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://github.com/movieuu/UniGetUI/releases/tag/v2026.12.3");
                return redirect;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        try
        {
            AvaloniaAutoUpdater.GitHubTokenSource = () => null;
            AvaloniaAutoUpdater.ForkHttpHandlerFactory = () => handler;
            AvaloniaAutoUpdater.ForkReleaseJsonSource = null;

            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AvaloniaAutoUpdater.CheckForkReleasesForTestAsync());

            Assert.Contains("UniGetUI.Installer.x64.exe.sha256", error.Message);
        }
        finally
        {
            AvaloniaAutoUpdater.GitHubTokenSource = null;
            AvaloniaAutoUpdater.ForkHttpHandlerFactory = null;
            AvaloniaAutoUpdater.ForkReleaseJsonSource = null;
        }
    }

#if DEBUG
    [Fact]
    public void RegistryHelpers_ParseTrimmedStringsAndTruthyValues()
    {
        string keyPath = $@"Software\Devolutions\UniGetUI.Tests\{Guid.NewGuid():N}";
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath)!;
        key.SetValue("ProductInfoUrl", " https://devolutions.net/custom.json ");
        key.SetValue("AllowUnsafe", "yes");

        try
        {
            Assert.Equal("https://devolutions.net/custom.json", AutoUpdaterHelpers.GetRegistryString(key, "ProductInfoUrl"));
            Assert.True(AutoUpdaterHelpers.GetRegistryBool(key, "AllowUnsafe"));
            Assert.Null(AutoUpdaterHelpers.GetRegistryString(key, "Missing"));
            Assert.False(AutoUpdaterHelpers.GetRegistryBool(key, "Missing"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
        }
    }
#endif
}
