"""Read-only checks connecting the tested behavior to the shipping desktop entry points."""
import unittest
from pathlib import Path
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parents[1] / "app/WinUninstaller"


def source(name):
    return (ROOT / name).read_text(encoding="utf-8-sig")


class DesktopContracts(unittest.TestCase):
    def test_native_and_web_use_confirmed_group_review(self):
        page = source("Views/Pages/AppListPage.xaml")
        ElementTree.fromstring(page)
        self.assertIn("{Binding NativeResidualGroups}", page)
        self.assertIn("{Binding ExecuteResidualCleanupCommand}", page)
        native = source("ViewModels/AppListViewModel.ResidualCleanup.cs")
        self.assertLess(native.index("MessageBoxResult.No) != MessageBoxResult.Yes) return"), native.index("await DeleteQueueResidualsAsync(reviewId, version)"))
        self.assertIn("DeleteQueueResidualsAsync(residualReviewId, selectionVersion)", source("Views/WebMainWindow.Bridge.cs"))
        self.assertIn("RequireCurrentResidualReview(reviewId, selectionVersion, true)", source("ViewModels/AppListViewModel.ResidualReview.cs"))
        self.assertIn("UseWebUi || queue.Count > 1", source("ViewModels/AppListViewModel.Queue.cs"))

    def test_owner_exits_and_page_observers(self):
        app = source("App.xaml.cs")
        for name in ("historyVm", "appListVm"):
            self.assertIn(f"Exit += (_, _) => {name}.Dispose()", app)
        page = source("Views/Pages/AppListPage.xaml.cs")
        self.assertIn("Unloaded += (_, _) => Observe(null)", page)
        self.assertIn("_observed.PropertyChanged -= ViewModelChanged", page)
        model = source("ViewModels/AppListViewModel.cs")
        self.assertIn("_queueClock.Tick -= UpdateElapsedTime", model)

    def test_queue_admission_and_commit_order(self):
        src = source("ViewModels/AppListViewModel.Queue.cs").split("async Task RunQueueAsync",1)[1]
        markers = ["AcquireExecutionLease()", "_journal.ReadUnderLease()", "await SaveQueueAsync(_queueSnapshot)",
                   "QueueCheckpointWriter.AfterCheckpointAsync(", "_uninstaller.UninstallAsync", "await _queueWrites.DrainAsync()", "_queueWrites = null"]
        positions = [src.index(marker) for marker in markers]
        self.assertEqual(positions, sorted(positions))
        journal = source("Services/QueueJournal.cs")
        method = journal.split("internal QueueJournalSnapshot? ReadForRecovery()",1)[1].split("private QueueJournalSnapshot RecoverInterruptedWrite",1)[0]
        self.assertIn("return UnavailableRecovery(ex)", method)
        self.assertNotIn("WriteSnapshot(", method)
        self.assertIn("if (InterruptedWriteExists()) return RecoverInterruptedWrite()", journal)

    def test_access_failure_reaches_residual_coverage(self):
        journal = source("Services/InstallationJournal.cs")
        self.assertIn("GetLastPInvokeError()", journal)
        self.assertIn("if (ReadAttributes(current) is not", journal)
        self.assertIn("reportError: unavailable", journal)
        self.assertIn("AddResidualEvidence(app, found, ct, reason =>", source("Services/ResidualScanService.cs"))

    def test_browser_and_restore_use_bounded_reads(self):
        self.assertIn("=> BoundedFile.Read(path, maximumBytes)", source("Services/BrowserExtensionInventoryService.cs"))
        registry = source("Services/RegistryResidualCleanupService.cs").split("Restore(string manifestPath)",1)[1]
        self.assertLess(registry.index("ReadRestoreEvidence(BoundedFile.Read"), registry.index("MatchesRestoreBytes(evidence, BoundedFile.Read"))
        self.assertLess(registry.index("MatchesRestoreBytes(evidence, BoundedFile.Read"), registry.index("RestoreValues(evidence.Evidence)"))

    def test_history_projections_do_not_repeat_identity_io(self):
        state = source("Views/WebMainWindow.State.cs")
        self.assertIn("canRescan = item.CanRescan", state)
        self.assertIn("item.AppxOperationId is not null", state)
        self.assertNotIn("ResidualHistoryIdentity.TryRestore", state)
        page = source("Views/Pages/HistoryPage.xaml")
        ElementTree.fromstring(page)
        self.assertIn("PlacementTarget.Tag.CanClear", page)
        self.assertIn("{Binding PageNotice}", page)

    def test_sql_history_resolves_columns_once(self):
        method = source("Services/DatabaseService.cs").split("private List<UninstallRecord> ReadHistory", 1)[1].split("public void ClearAll()",1)[0]
        before, after = method.split("while (reader.Read())")
        self.assertIn('reader.GetOrdinal("ResidualIdentity")', before)
        self.assertNotIn("GetOrdinal(", after)

    def test_diagnostic_cache_absence_and_cli_failure(self):
        app = source("App.xaml.cs")
        self.assertIn('Directory.EnumerateFiles(iconCache.CacheDir, "*.png").Count()', app)
        self.assertIn("catch (DirectoryNotFoundException) { cachedCount = 0; }", app)
        self.assertIn("db.CountHistory(includeTestRecords: true)", app)
        audit = app.split('if (args.Contains("--icon-audit"))', 1)[1]
        self.assertLess(audit.index("AttachConsole("), audit.index("RunIconAudit("))
        self.assertIn('LogCrash("Icon audit", ex); Shutdown(1);', audit)


if __name__ == "__main__":
    unittest.main(verbosity=2)
