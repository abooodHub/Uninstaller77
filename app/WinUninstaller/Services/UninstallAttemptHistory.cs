using WinUninstaller.Models;

namespace WinUninstaller.Services;

internal static class UninstallAttemptHistory
{
    internal static async Task<(int Id, UninstallService.UninstallResult Result)> RunAsync(DatabaseService db,
        InstalledApp app, string operationId, string? backup, Func<Task<UninstallService.UninstallResult>> execute,
        Func<UninstallOperationState> stage, CancellationToken cancellation)
    {
        var attempt = new UninstallRecord
        {
            OperationId = operationId, AppId = app.Id, AppName = app.Name, Publisher = app.Publisher, Version = app.Version,
            CachedIconPath = app.CachedIconPath, InstallerType = app.TypeDisplay, ExitObserved = false,
            UninstallDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            Outcome = "AttemptPending", ResidualStatus = "ResidualScan:NotScanned",
            Notes = $"Awaiting engine result.\nStage: Preparing\nOperation: {operationId}" + (backup is null ? "" : $"\nBackup: {backup}")
        };
        app.RecordedUpdaterDirectory = ResidualScanService.ReadUpdaterDirectory(app);
        attempt.ResidualIdentity = ResidualHistoryIdentity.Capture(app);
        db.BeginAttempt(attempt);
        UninstallService.UninstallResult result;
        try { result = await execute(); }
        catch (Exception ex) { result = UninstallService.ExceptionResult(ex, cancellation.IsCancellationRequested); }
        var lastStage = stage();
        var evidence = UninstallService.FormatResultEvidence(result);
        var itemState = BatchUninstallCoordinator.Classify(result);
        app.RegistrationLastWrite = result.RegistrationLastWrite;
        attempt.ExitCode = result.ExitCode;
        attempt.ExitObserved = result.ObservedExitCode.HasValue;
        attempt.Success = itemState == BatchItemState.Succeeded;
        attempt.Outcome = itemState == BatchItemState.Skipped ? "NotInstalled" : itemState.ToString();
        attempt.Notes = evidence + $"\nStage: {lastStage}" + (backup is null ? "" : $"\nBackup: {backup}") + "\nOperation: " + operationId;
        if (result.RegistrationLastWrite.HasValue) attempt.ResidualIdentity = ResidualHistoryIdentity.Capture(app);
        try { db.AddRecord(attempt); }
        catch (Exception ex) { throw new BatchHistoryWriteException(app, result, ex); }
        return (attempt.Id, result);
    }
}
