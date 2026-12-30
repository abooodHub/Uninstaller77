using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Security;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

public sealed record QueueReviewObservation(string State, string Evidence);

public static class QueueReviewVerifier
{
    internal static bool IsRestartPending(QueueJournalItem item) => item.FailureCode == "RestartPending" &&
        item.ExitCode is 3010 or 1641 && (item.FinishedAt ?? item.StartedAt) is not null;

    internal static bool IsUnresolved(QueueJournalItem item) => item.State == UninstallOperationState.NeedsUserAttention ||
        item.FinishedAt is null && (item.StartedAt is not null || item.State is
            UninstallOperationState.Preparing or UninstallOperationState.Launching or UninstallOperationState.Running or
            UninstallOperationState.AwaitingCompletion or UninstallOperationState.Verifying or UninstallOperationState.WaitingForMsiRetry);

    internal static DateTimeOffset? LatestBoot()
    {
        try
        {
            const string filter = "*[System[Provider[@Name='Microsoft-Windows-Kernel-General'] and EventID=12]]";
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, filter) { ReverseDirection = true });
            using var entry = reader.ReadEvent(TimeSpan.FromSeconds(1));
            return entry?.TimeCreated is DateTime start ? new DateTimeOffset(start.ToUniversalTime()) : null;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or SecurityException) { return null; }
    }

    internal static bool BootFollowedAttempt(QueueJournalItem item, DateTimeOffset? boot) => IsRestartPending(item) &&
        boot is { } whenBooted && whenBooted <= DateTimeOffset.UtcNow && whenBooted > (item.FinishedAt ?? item.StartedAt);

    internal static QueueReviewObservation ObserveAfterRestart(QueueJournalItem item, DateTimeOffset? boot) =>
        ObserveAfterRestart(item, boot, _ => UninstallRegistration.ReadExpected(item.App), RegistryDiscoveryService.ReadExactRegistration);

    internal static QueueReviewObservation ObserveAfterRestart(QueueJournalItem item, DateTimeOffset? boot,
        Func<string, UninstallRegistration.Observation> observe, Func<string, InstalledApp?> readCurrent)
    {
        if (!BootFollowedAttempt(item, boot)) return new("NotChecked", "A later Windows boot has not been verified.");
        var observed = observe(item.App.RegistryKeyPath);
        if (observed.State != UninstallRegistration.Presence.Present)
            return new(observed.State.ToString(), observed.State == UninstallRegistration.Presence.Absent
                ? "The exact registration is absent after the restart. The original attempt outcome is unchanged." : observed.Error);
        try
        {
            var current = readCurrent(item.App.RegistryKeyPath);
            if (current is null) return new("Unknown", "The post-restart registration could not be read consistently.");
            return ClassifyPresentAfterRestart(item, current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        { return new("Unknown", ex.GetType().Name); }
    }

    internal static QueueReviewObservation ClassifyPresentAfterRestart(QueueJournalItem item, InstalledApp current)
    {
        if (item.RegistrationGeneration is long expected && current.RegistrationGeneration is long actual && expected != actual)
            return new("Unknown", "A different registration generation is present after the restart.");
        var identity = new RegistryRegistrationSnapshot(true, true, false, current.Name, current.Publisher, InstallLocation: current.InstallLocation);
        if (!UninstallRegistration.MatchesIdentity(item.App, identity))
            return new("Unknown", "The post-restart registration belongs to a different product.");
        return new("Present", "The original product registration is still present after the restart.");
    }

    internal static bool CanReconfirm(QueueJournalItem saved, InstalledApp current) =>
        NeverStarted(saved) &&
        current.CanUninstall && current.Source == saved.App.Source &&
        string.Equals(saved.App.Id, current.Id, StringComparison.OrdinalIgnoreCase) &&
        UninstallService.SameMsiRetryIdentity(saved.App, current) &&
        (current.Source == "MSIX" && MsixDeploymentService.ValidIdentity(current.Id) ||
         current.Source == "Registry" && saved.RegistrationGeneration is long generation &&
         current.RegistrationGeneration == generation && UninstallBroker.IsRegistrationPath(current.RegistryKeyPath) &&
         string.Equals(saved.App.RegistryKeyPath, current.RegistryKeyPath, StringComparison.OrdinalIgnoreCase));

    internal static HashSet<string> SelectRemaining(IReadOnlyList<QueueJournalItem> items, IReadOnlyList<InstalledApp> inventory)
    {
        var attemptedTargets = items.Where(item => !NeverStarted(item)).Select(item => Identity(item.App)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = items.Where(NeverStarted).ToLookup(item => Identity(item.App), StringComparer.OrdinalIgnoreCase);
        return inventory.GroupBy(Identity, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1 &&
            !attemptedTargets.Contains(group.Key) && candidates[group.Key] is var matching && matching.Count() == 1 &&
            CanReconfirm(matching.First(), group.First())).Select(group => group.First().Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string Identity(InstalledApp app) => app.Source + "\0" + (app.Source == "Registry" ? app.RegistryKeyPath : app.Id);

    internal static bool NeverStarted(QueueJournalItem saved) => saved is { StartedAt: null, ExitCode: null, FailureCode.Length: 0 } &&
        (saved is { State: UninstallOperationState.Idle, FinishedAt: null } ||
         saved is { State: UninstallOperationState.Cancelled, FinishedAt: not null, Message: "Not started." });

    // Observed absence is not proof that the historical uninstall succeeded.
    public static Task<QueueReviewObservation> ObserveAsync(InstalledApp app, string? operationId = null,
        MsixDeploymentService.PackageState? observedPackage = null) => ObserveAsync(app, operationId, observedPackage, null);

    internal static async Task<QueueReviewObservation> ObserveAsync(InstalledApp app, string? operationId,
        MsixDeploymentService.PackageState? observedPackage, IUninstallRegistrationProvider? provider)
    {
        if (UninstallService.IsAppx(app))
        {
            var query = observedPackage ?? await MsixDeploymentService.QueryAsync(app.Id);
            if (observedPackage is null && operationId is not null && AppxAttemptLog.ExistingPath(operationId) is not null)
                new AppxAttemptLog(operationId, app.Id).Observation(query, observationOnly: true);
            return new(query.Verification == VerificationStatus.Unknown ? "Unknown" :
                query.Verification == VerificationStatus.StillPresent ? "Present" : "Absent", query.FailureCode + " " + query.Error);
        }
        var observed = await Task.Run(() => UninstallRegistration.ReadExpected(app, provider));
        return new(observed.State.ToString(), string.IsNullOrWhiteSpace(observed.Error)
            ? "Read-only Registry observation; historical completion remains unresolved." : observed.Error);
    }
}
