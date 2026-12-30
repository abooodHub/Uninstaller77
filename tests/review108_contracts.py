"""Read-only integration contracts for paths that normally call Windows or WPF.
Companion to the executable, in-memory --regression-108 behavioral suite.
"""
from pathlib import Path
import re
import unittest

APP = Path(__file__).resolve().parents[1] / "app" / "WinUninstaller"


def source(path):
    return (APP / path).read_text(encoding="utf-8-sig")


class ProductionContracts(unittest.TestCase):
    def ordered(self, text, *steps):
        position = 0
        for step in steps:
            found = text.find(step, position)
            self.assertGreaterEqual(found, 0, step)
            position = found + len(step)

    def test_job_and_pipe_preserve_error_before_cleanup(self):
        for file, handle in [("UninstallerProcess", "job"), ("UninstallBroker", "handle")]:
            self.ordered(source(f"Services/{file}.cs"), "var error = Marshal.GetLastPInvokeError();",
                         handle + ".Dispose();", "throw new Win32Exception(error)")

    def test_worker_rollback_covers_lookup_handle_and_resume(self):
        self.ordered(source("Services/UninstallerProcess.cs"), "var process = PrepareSuspended(",
                     "Process.GetProcessById", "child.Handle", "beforeResume?.Invoke", "ResumeThread",
                     "TerminateProcess(pi.Process", "return new(process, job")

    def test_msi_cancellation_exits_before_verification(self):
        self.ordered(source("Services/UninstallService.cs"), "WaitingForMsiRetry", "Task.Delay(MsiBusyRetryDelay",
                     "return CancelledMsiRetry();", "return CancelledMsiRetry();", "retriedMsi = true", "var exitCode = observedExitCode")

    def test_worker_authentication_precedes_command_commit(self):
        broker = source("Services/UninstallBroker.cs")
        self.ordered(broker, "WaitForConnectionAsync", "GetNamedPipeClientProcessId", "client != process.Id",
                     "CreateLinkedTokenSource(deadline.Token, cancellation)", 'ready.State != "Ready"',
                     "cancellation.ThrowIfCancellationRequested()", "sent = true", "await WriteBytesAsync")
        self.ordered(broker, "SameExecutable(parent)", "GetNamedPipeServerProcessId", "server != parentId",
                     "ValidateRequest(request)", "UninstallerProcess.Start(")
        self.assertNotIn(";;;BA)", broker)

    def test_broker_resource_ownership(self):
        self.assertIn("pipe.Dispose(); Process.Dispose();", source("Services/UninstallBroker.cs"))
        self.ordered(source("Services/UninstallerProcess.cs"), "if (_broker is not null) _broker.Dispose();", "else Root.Dispose()")

    def test_restore_marker_and_worker_completion(self):
        self.ordered(source("Services/QueueProtectionService.cs"), "ReadAllText($marker)", "RestoreMarkerPattern}}",
                     "if ($observed.Count -eq 0)", "[IO.File]::Delete($marker)", "$stream.Flush($true)",
                     "Checkpoint-Computer -Description", "$points = @", "'Created:' + $points[0].SequenceNumber")
        self.ordered(source("Services/QueueProtectionService.cs"), "Task.WhenAll(exit, output)", "catch (TimeoutException)",
                     "terminateHelper();", "await exit;", 'return new("Failed", "Unverified");')

    def test_report_rejected_before_creating_a_directory(self):
        self.ordered(source("Services/InstallationJournal.cs"), "internal void Save(", 'Guid.TryParseExact(report.Id, "N"',
                     "EnsureBackupDirectory(Folder)", "LocalPathWithoutLinks(Folder)", "FileMode.CreateNew", "output.Flush", "File.Move")

    def test_historical_receipts_do_not_consume_active_directory_budget(self):
        src = source("Services/UnregisteredAppService.cs")
        self.ordered(src, "private Plan PrepareStored", "Directory.EnumerateDirectories(_store)", "Guid.TryParseExact(",
                     "++inspected", "ReadReceipt(path)", "AmbiguousBackup")
        self.assertIn("CryptographicOperations.FixedTimeEquals", src)

    def test_queue_access_and_recovery(self):
        src = source("ViewModels/AppListViewModel.Queue.cs")
        self.assertIn("_dispatcher.Invoke(() => BatchResults.Add", src)
        self.assertIn("_dispatcher.Invoke(() => { _allApps.Remove", src)
        self.assertNotIn("RecoverInterruptedQueue", source("ViewModels/AppListViewModel.cs"))
        self.ordered(src, "internal async Task RecoverInterruptedQueueAsync", "await VerifyRestartOnRecoveryAsync",
                     "await ObserveRecoveredRegistrationAsync", "catch (Exception ex)")
        self.ordered(source("App.xaml.cs"), "new AppListViewModel(", "RecoverInterruptedQueueAsync();", "window.Show();")

    def test_ui_startup_lifetime_and_single_instance(self):
        src = source("App.xaml.cs")
        self.ordered(src, "new Mutex(false, lifetimeName)", "catch (UnauthorizedAccessException)", "OpenMutexW(0x00100000",
                     "new Mutex(true, mutexName", "catch (UnauthorizedAccessException)", "if (!firstDesktopInstance)",
                     "Shutdown(forwarded ? 0 : 1)", "DatabaseService.OpenWithRecovery(")
        self.ordered(src, "new DesktopActivationService(", "Dispatcher.HasShutdownStarted", "IsLoaded: true", "BringDesktopWindowToFront(activeWindow)")

    def test_window_switch_and_navigation_guards(self):
        src = source("Views/WebMainWindow.xaml.cs")
        self.ordered(src, "core.NavigationCompleted +=", "try", "if (_closed || !ReferenceEquals",
                     "await core.ExecuteScriptAsync", "if (_closed || !ReferenceEquals", "Navigation callback failed")
        self.ordered(src, "private void OpenLegacy_Click", "App.WindowOperationActive(_apps)", "return;",
                     "_apps.UseWebUi = false", "Application.Current.MainWindow = window", "window.Show()")
        self.assertIn("apps.IsInstallationRecording", source("App.xaml.cs"))

    def test_sql_commands_are_scoped(self):
        rows = [line for line in source("Services/DatabaseService.cs").splitlines() if ".CreateCommand()" in line]
        self.assertGreaterEqual(len(rows), 12)
        self.assertTrue(all("using " in line or "using (" in line for line in rows), rows)

    def test_msix_query_bounds_both_pipes_and_exit(self):
        src = source("Services/RegistryDiscoveryService.cs")
        self.ordered(src, "CreateLinkedTokenSource(cancellationToken)", "deadline.CancelAfter", "StandardOutput.ReadToEndAsync(deadline.Token)",
                     "StandardError.ReadToEndAsync(deadline.Token)", "Task.WhenAll(proc.WaitForExitAsync(deadline.Token), outputTask, errorTask)",
                     "scan.TimedOut", "if (!proc.HasExited) proc.Kill")
        self.assertIn("PackageArchitecture(fullName)", src)

    def test_cache_writer_and_history_writer_share_the_same_lock(self):
        src = source("Services/IconCacheService.cs")
        self.assertEqual(src.count("lock (DiskLock(appId))"), 2)
        self.assertNotIn("Task.Run(() =>", src)
        self.ordered(src, "if (!SavePng(icon, pngPath)) return string.Empty", "WriteOrigin")
        self.assertIn("_memCache.Count >= 1024", src)
        self.assertIn("FileShare.ReadWrite | FileShare.Delete", source("Services/IconExtractionService.cs"))

    def test_fresh_inventory_and_diagnostics_are_paired_at_authorization(self):
        inventory = source("ViewModels/AppListViewModel.Inventory.cs")
        self.ordered(inventory, "DiscoverSnapshot(true, progress, token)", "return (discovered, observedSources)",
                     "if (generation != _scanGeneration) return", "_inventoryDiagnostics = diagnostics")
        self.ordered(source("ViewModels/AppListViewModel.Unregistered.cs"), "AcquireExecutionLease", "DiscoverSnapshot(includeMsix: true)",
                     "if (diagnostics.Any(", 'UnregisteredState = "Deleting"')
        cleanup = source("Services/RegistryResidualCleanupService.cs")
        self.ordered(cleanup, "DurableWrite(manifestPath", "!StillEligible(", "if (!Delete(")
        self.ordered(cleanup, "Discovery.DiscoverSnapshot(includeMsix: true)", "diagnostics.Count > 0 && diagnostics.All", "return new(apps, complete)")
        self.assertIn("previewInventory ?? ReadOwnershipInventory()", cleanup)
        clean = cleanup.split("BackupPath) Clean(", 1)[1].split("Restore(", 1)[0]
        self.assertEqual(clean.count("StillEligible(app, queue, evidence)"), 2)
        self.assertNotIn("previewInventory", clean)
        self.assertNotIn("discovery.LastDiagnostics", cleanup)

    def test_pending_state_has_one_serialized_writer_and_atomic_publication(self):
        service = source("Services/UninstallService.cs")
        self.assertIn("volatile CompletedEvidence? _completedEvidence", service)
        self.assertIn("volatile UninstallerProcess? _pendingProcess", service)
        self.ordered(service, "_lock.WaitAsync(100, ct)", "await Msix.RemoveAsync(", "_lock.Release()")
        self.ordered(service, "Task<UninstallResult> RetryVerificationAsync", "_lock.Wait(0)", "await Msix.RetryAsync(", "_lock.Release()")
        self.ordered(service, "bool TryReleaseCompletedReview", "_lock.Wait(0)", "Msix.TryReleaseCompletedReview(", "_lock.Release()")
        self.assertIn("volatile Pending? _pending", source("Services/MsixDeploymentService.cs"))

    def test_group_scan_errors_and_refresh_are_observed(self):
        src = source("ViewModels/AppListViewModel.ResidualReview.cs")
        self.ordered(src, "await Parallel.ForAsync", "scans[index] = await ObserveQueueScanAsync", "SaveResidualHistory(recordId, scan.StorageStatus", "scans.Sum")
        self.ordered(src, "foreach (var group in ResidualReviewGroups)", "refreshInventory |= removed", "SaveResidualHistory(group.RecordId",
                     "if (refreshInventory) await LoadAppsAsync()")
        self.assertNotIn("_ = LoadAppsAsync()", src)

    def test_desktop_diagnostics_and_null_state(self):
        host = source("Views/WebMainWindow.State.cs")
        self.assertIn("ResidualStatus?.StartsWith", host)
        self.assertIn("?.Messages.Take(3)", host)
        self.assertIn("_icons.Add(source, new(null))", host)
        self.assertIn("lock (WebLogLock) File.AppendAllText", source("Views/WebMainWindow.Bridge.cs"))
        self.ordered(source("Views/WebMainWindow.xaml.cs"), "async void OnBrowserProcessFailed", "try", "e.ProcessFailedKind", "await InitializeBrowserAsync()", "catch")

    def test_related_resource_error_paths(self):
        self.assertIn("finally { foreach (var process in processes) process.Dispose(); }", source("Services/UnregisteredAppService.cs"))
        self.assertIn("oldValue.CollectionChanged -= BatchResultsChanged", source("ViewModels/AppListViewModel.Presentation.cs"))
        self.assertIn('!token.EndsWith("__"', source("Services/BrowserExtensionInventoryService.cs"))
        self.assertIn("count is > 0 and < uint.MaxValue", source("Services/IconExtractionService.cs"))
        self.assertNotIn("if (itemState != BatchItemState.Skipped) BatchCompleted++", source("ViewModels/AppListViewModel.Queue.cs"))

    def test_migration_reuses_verified_source_and_preserves_primary_failure(self):
        db = source("Services/DatabaseService.cs")
        self.ordered(db, "inspection.Open()", "ReadSchemaVersion(inspection)", "CreateMigrationBackup(inspection, version)")
        self.ordered(db, "CreateMigrationBackup(SqliteConnection source", "source.BackupDatabase(destination)",
                     "durable.Flush(flushToDisk: true)", "File.Move(temporary, backup)", "catch (IOException)")

    def test_selection_summary_and_hidden_projection(self):
        self.ordered(source("ViewModels/AppListViewModel.Presentation.cs"), "_updatingAllSelections = true;",
                     "foreach (var app in Apps)", "finally", "_updatingAllSelections = false;", "nameof(SelectedCount)")
        self.assertIn("if (!_updatingAllSelections &&", source("ViewModels/AppListViewModel.cs"))
        self.assertIn("items = _apps.IsResidualOpen ? _apps.ResidualItems.Select", source("Views/WebMainWindow.State.cs"))

    def test_read_only_verification_cannot_queue_behind_a_stalled_worker(self):
        self.ordered(source("Services/UninstallService.cs"), "Task<UninstallResult> RetryVerificationAsync", "if (!_lock.Wait(0))",
                     'return new(false, -3, VerificationStatus.Unknown, "Another operation', "await Msix.RetryAsync")



if __name__ == "__main__":
    unittest.main(verbosity=2)
