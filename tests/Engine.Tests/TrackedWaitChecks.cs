using System.Diagnostics;
using WinUninstaller.Services;

internal static class TrackedWaitChecks
{
    internal static async Task<int> RunAsync()
    {
        var process = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test executable path.");
        using var tracked = UninstallerProcess.Start(new ProcessStartInfo(process, "--fixture-child 3500")
            { UseShellExecute = false, CreateNoWindow = true });
        var clock = Stopwatch.StartNew();
        var timedOut = !await tracked.WaitAsync(TimeSpan.FromMilliseconds(350), null);
        Check(timedOut && clock.Elapsed < TimeSpan.FromSeconds(2) && !tracked.IsTreeComplete,
            "A process-tree deadline returns while the owned worker remains in the job");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        clock.Restart();
        var detached = !await tracked.WaitAsync(TimeSpan.FromSeconds(20), null, stopWaiting: cancel.Token);
        Check(detached && clock.Elapsed < TimeSpan.FromSeconds(2) && !tracked.IsTreeComplete,
            "Cancelling the wait does not terminate the tracked processes");
        Check(await tracked.WaitAsync(TimeSpan.FromSeconds(10), null) && tracked.ObservedExitCode == 0,
            "A later wait observes a true empty job and the original launcher exit");
        using var launcher = UninstallerProcess.Start(new ProcessStartInfo(process, "--fixture-delay 2500")
            { UseShellExecute = false, CreateNoWindow = true });
        Check(!await launcher.WaitAsync(TimeSpan.FromMilliseconds(250), null, msiClientOnly: true) && !launcher.Root.HasExited,
            "Synchronous-client observation treats deadline expiry as incomplete and leaves the client alive");
        Check(await launcher.WaitAsync(TimeSpan.FromSeconds(10), null, msiClientOnly: true) && launcher.ObservedExitCode == 0,
            "Synchronous-client observation retains its actual exit code");
        Console.WriteLine("RESULT 5 passed / 0 failed; only owned delay processes were launched");
        return 0;
    }

    private static void Check(bool value, string text)
    {
        if (!value) throw new InvalidOperationException(text);
        Console.WriteLine("PASS " + text);
    }
}
