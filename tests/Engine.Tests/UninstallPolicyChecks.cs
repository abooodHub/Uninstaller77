using WinUninstaller.Models;
using WinUninstaller.Services;
using System.IO;

internal static class UninstallPolicyChecks
{
    internal static async Task<int> RunAsync()
    {
        var checks = 0;
        void Check(bool passed, string label)
        {
            if (!passed) throw new InvalidOperationException(label);
            checks++;
            Console.WriteLine("PASS " + label);
        }

        var blocked = new InstalledApp { Id = "blocked", Name = "Owned protected fixture", IsRemovalBlocked = true,
            UninstallString = "MsiExec.exe /X{EB123185-40CE-431D-AB98-123456789ABC}" };
        foreach (var quiet in new[] { false, true })
        {
            try
            {
                _ = RegisteredUninstallCommand.PrepareLaunch(blocked, quiet);
                Check(false, "Blocked registration cannot prepare a launch");
            }
            catch (RegisteredUninstallCommand.LaunchValidationException error)
            {
                Check(!blocked.CanUninstall && error.FailureCode == "RemovalBlocked", "NoRemove blocks launch in quiet and interactive modes");
            }
        }

        var supported = new InstalledApp { Id = "supported", Name = "Microsoft fixture", Version = "1",
            UninstallString = blocked.UninstallString };
        Check(RegisteredUninstallCommand.PrepareLaunch(supported, false).IsMsi, "Removable MSI still uses Windows Installer");
        Check(UninstallService.SameMsiRetryIdentity(supported, supported), "Unchanged installation remains eligible for retry");
        var replacement = new InstalledApp { Name = supported.Name, Version = "2" };
        Check(!UninstallService.SameMsiRetryIdentity(supported, replacement), "Version change invalidates the MSI retry");
        Check(UninstallService.SameRegistrationGeneration(111, 111) && !UninstallService.SameRegistrationGeneration(111, 112) &&
            !UninstallService.SameRegistrationGeneration(111, null) && UninstallService.SameRegistrationGeneration(null, 112),
            "Launch revalidation rejects a replaced or unreadable confirmed registration and supports records without a generation");
        Check(UninstallService.ShouldRetryMsi(true, 1618, false, false), "Busy MSI is eligible for one retry");
        Check(!UninstallService.ShouldRetryMsi(true, 1618, true, false), "Busy MSI cannot retry twice");
        Check(!UninstallService.ShouldRetryMsi(true, 1618, false, true), "Stop request prevents retry");
        Check(!UninstallService.ShouldRetryMsi(false, 1618, false, false), "Vendor EXE exit 1618 does not trigger retry");

        var restart = UninstallService.InterpretCompletedProcessResult(1641, VerificationStatus.Unknown, true);
        Check(!restart.Success && restart.FailureCode == "RestartPending" && restart.ObservedExitCode == 1641 &&
            UninstallService.InterpretCompletedProcessResult(1641, VerificationStatus.Unknown, false).FailureCode == "UninstallerExitError",
            "Only Windows Installer gives 1641 the restart-initiated meaning");
        var beforeBoot = DateTimeOffset.UtcNow.AddHours(-2);
        supported.RegistryKeyPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\U77_ReadOnly_" + Guid.NewGuid().ToString("N");
        var journalItem = new QueueJournalItem("operation", supported, UninstallOperationState.Failed,
            beforeBoot.AddMinutes(-5), beforeBoot, ExitCode: 1641, FailureCode: "RestartPending", RegistrationGeneration: 111);
        var snapshot = new QueueJournalSnapshot("queue", beforeBoot, false, true, [journalItem]);
        var journal = new QueueJournal(Path.Combine(Path.GetTempPath(), "U77_RestartPolicy_" + Guid.NewGuid().ToString("N")));
        journal.Save(snapshot);
        var restored = journal.Read()!;
        Check(QueueJournal.NeedsReview(restored) && restored.Items.Single().RegistrationGeneration == 111 &&
            !QueueJournal.NeedsReview(restored with { AcknowledgedUnresolvedAt = beforeBoot }),
            "A completed restart-pending attempt requires review across process restarts");
        Check(QueueReviewVerifier.ObserveAfterRestart(journalItem, beforeBoot.AddMinutes(-1)).State == "NotChecked" &&
            QueueReviewVerifier.ObserveAfterRestart(journalItem, beforeBoot.AddMinutes(1)).State == "Absent" &&
            journal.Read()!.Items.Single().State == UninstallOperationState.Failed,
            "Post-restart observation uses a later boot and leaves historical results untouched");
        var changedRegistration = QueueReviewVerifier.ClassifyPresentAfterRestart(journalItem, new() { RegistrationGeneration = 112 });
        Check(changedRegistration.State == "Unknown" && changedRegistration.Evidence.Contains("different", StringComparison.Ordinal),
            "A replacement registration stays in inventory during post-restart review");
        var pending = journalItem with { State = UninstallOperationState.Idle, StartedAt = null, FinishedAt = null, ExitCode = null, FailureCode = "" };
        supported.RegistrationGeneration = 111;
        Check(QueueReviewVerifier.CanReconfirm(pending, supported) && !QueueReviewVerifier.CanReconfirm(journalItem, supported) &&
            !QueueReviewVerifier.CanReconfirm(pending with { RegistrationGeneration = 110 }, supported) &&
            !QueueReviewVerifier.CanReconfirm(pending with { State = UninstallOperationState.Completed }, supported) &&
            !QueueReviewVerifier.CanReconfirm(pending with { ExitCode = 0 }, supported) &&
            QueueReviewVerifier.CanReconfirm(pending with { State = UninstallOperationState.Cancelled, FinishedAt = beforeBoot, Message = "Not started." }, supported) &&
            !QueueReviewVerifier.CanReconfirm(pending with { State = UninstallOperationState.Cancelled, FinishedAt = beforeBoot, Message = "Cancelled after launch." }, supported),
            "Only never-started items with a current matching registration can be selected for a fresh confirmation");
        Check(QueueProtectionService.ReadRestoreResult(0, "Created:72") is { Status: "Succeeded", RestoreSequence: 72 } &&
            QueueProtectionService.ReadRestoreResult(0, "Created").Status == "Failed" &&
            QueueProtectionService.ReadRestoreResult(1, "Created:72").Status == "Failed",
            "Restore point evidence requires a successful helper and the exact new sequence number");

        var orphan = new InstalledApp { RegistryKeyPath = supported.RegistryKeyPath, Publisher = "Owned vendor" };
        Check(BrokenRegistrationReview.SupportedIdentity(orphan) && BrokenRegistrationReview.Capture(orphan) is null,
            "A catalog record without a live registration cannot authorize forced removal");
        orphan.InstallerType = InstallType.Msi;
        Check(!BrokenRegistrationReview.SupportedIdentity(orphan), "Forced registration review excludes MSI registrations");
        using var exported = new MemoryStream([0xff, 0xfe, .. System.Text.Encoding.Unicode.GetBytes(
            $"Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER{supported.RegistryKeyPath[4..]}]\r\n")]);
        using var unrelatedExport = new MemoryStream(exported.ToArray());
        Check(QueueProtectionService.HasExpectedExportHeader(exported, supported.RegistryKeyPath) &&
            !QueueProtectionService.HasExpectedExportHeader(unrelatedExport, supported.RegistryKeyPath + "_other"),
            "Registry backup verification binds a Unicode export to the exact reviewed key");

        foreach (var (code, diagnostic) in new[] { (1603, "MsiInstallFailure"), (1612, "MsiSourceUnavailable"),
            (1618, "MsiBusy"), (1619, "MsiSourceUnavailable"), (1625, "MsiPolicyBlocked"), (1722, "MsiInstallFailure") })
        {
            var result = UninstallService.InterpretCompletedProcessResult(code, VerificationStatus.StillPresent, true);
            Check(!result.Success && result.ObservedExitCode == code && result.FailureCode == diagnostic &&
                UninstallService.ShouldRetryMsi(true, code, false, false) == (code == 1618), $"MSI exit {code} retains its actual diagnosis");
            Check(UninstallService.InterpretCompletedProcessResult(code, VerificationStatus.StillPresent, false).FailureCode ==
                "UninstallerExitError", $"Vendor EXE exit {code} retains its own meaning");
        }

        var cancelled = await BatchUninstallCoordinator.RunAsync([supported, blocked],
            _ => Task.FromResult(UninstallService.InterpretCompletedProcessResult(1602, VerificationStatus.StillPresent, true)), () => false);
        Check(cancelled.Items[0].State == BatchItemState.Cancelled && cancelled.Items[0].ExitCode == 1602 &&
            cancelled.Items[1].State == BatchItemState.Skipped, "Windows Installer cancellation stops the queue and preserves the observed exit");
        Console.WriteLine($"RESULT {checks} passed / 0 failed; no uninstallers launched");
        return 0;
    }
}
