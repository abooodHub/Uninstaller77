using System.IO;
using System.Text;
using System.Text.Json;
using WinUninstaller.Services;

internal static class AppxDiagnosticsChecks
{
    internal static async Task<int> RunAsync(string directory)
    {
        var passed = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
            Console.WriteLine($"PASS {name}");
            passed++;
        }

        const string package = "Microsoft.Copilot_1.2.3.4_x64__8wekyb3d8bbwe";
        const string bundle = "Microsoft.Copilot_1.2.3.4_neutral_~_8wekyb3d8bbwe";
        const string unrelated = "OtherProduct_1.2.3.4_x64__1234567890abc";
        const string privateText = @"C:\Users\PrivatePerson\secret-token.txt";
        var id = Guid.NewGuid().ToString("N");
        var log = new AppxAttemptLog(id, package, directory);
        log.Requested(TimeSpan.FromSeconds(15));
        log.Launched(1234);
        var receiptLine = "U77_RESULT:" + JsonSerializer.Serialize(new { operationId = id, package, state = "Removed", error = privateText });
        var payload = string.Join('\n', privateText, "U77_BEFORE:" + package + "," + bundle, "U77_TARGET:" + bundle,
            "U77_TARGET:" + unrelated, receiptLine);
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(payload)));
        var receipt = MsixDeploymentService.ParseReceipt(await log.ReadWorkerOutputAsync(reader), id, package);
        var previouslyOpened = AppxAttemptLog.ExistingPath(id, directory);
        Check(previouslyOpened is not null && File.ReadAllText(previouslyOpened).Contains("\"stage\":\"Command\"", StringComparison.Ordinal),
            "The actual bundle command is persisted before process completion");
        Check(AppxAttemptLog.ExistingPath("..\\secret", directory) is null && AppxAttemptLog.ExistingPath(Guid.NewGuid().ToString("N"), directory) is null,
            "Only a known attempt identifier resolves to its local log");

        var present = new MsixDeploymentService.PackageState(VerificationStatus.StillPresent, "", "None", 4) { Registered = [bundle] };
        var absent = new MsixDeploymentService.PackageState(VerificationStatus.VerifiedRemoved, "", "None", 5) { Registered = [] };
        var unknown = new MsixDeploymentService.PackageState(VerificationStatus.Unknown, privateText, "MsixQueryTimeout", 7);
        Check(!MsixDeploymentService.Evaluate(0, receipt, present, "").Success &&
            !MsixDeploymentService.Evaluate(0, receipt, unknown, "").Success &&
            !MsixDeploymentService.Evaluate(0, null, absent, "").Success &&
            !MsixDeploymentService.Evaluate(1, receipt, absent, "").Success,
            "Exit zero, missing receipts, and unknown or present registration cannot prove removal");
        var actual = MsixDeploymentService.Evaluate(0, receipt, absent, "");
        Check(actual.Success && actual.Verification == VerificationStatus.VerifiedRemoved, "Matching receipt and confirmed absence verify removal");

        log.WaitEnded("MsixDeploymentTimeout", 1234, 15012);
        log.Observation(present, observationOnly: true);
        log.Result(new(false, -3, VerificationStatus.Unknown, privateText, privateText, "MsixDeploymentTimeout"));
        log.Exception("WorkerException", new IOException(privateText));
        log.WorkerExited(1234, 0, receipt! with { HResult = "-2147009286", DeploymentHResult = "0x80073CFA" }, hadStderr: true, receiptReadFailed: false);
        log.Observation(absent, observationOnly: false);
        log.Result(actual, retry: true);
        var output = File.ReadAllText(previouslyOpened!);
        Check(!output.Contains("PrivatePerson", StringComparison.Ordinal) && !output.Contains("secret-token", StringComparison.Ordinal) &&
            !output.Contains("OtherProduct", StringComparison.Ordinal), "Raw output, exception messages, and unrelated registrations stay out of the log");
        using var rows = JsonDocument.Parse("[" + string.Join(',', File.ReadLines(previouslyOpened!)) + "]");
        var entries = rows.RootElement.EnumerateArray().ToArray();
        JsonElement Details(string stage) => entries.First(row => row.GetProperty("stage").GetString() == stage).GetProperty("details");
        Check(entries.All(row => row.GetProperty("operationId").GetString() == id && row.GetProperty("scope").GetString() == "CurrentUser") &&
            Details("Before").GetProperty("registrations").GetArrayLength() == 2 &&
            Details("Command").GetProperty("command").GetString()!.Contains(bundle, StringComparison.Ordinal) &&
            Details("WorkerExited").GetProperty("deploymentHResult").GetString() == "0x80073CFA",
            "Structured events preserve scope, before-state, actual command, and numeric Windows errors");
        Check(Details("WaitEnded").GetProperty("elapsedMs").GetInt32() == 15012 &&
            Details("After").GetProperty("observationOnly").GetBoolean() &&
            Details("Result").GetProperty("observedExitCode").ValueKind == JsonValueKind.Null &&
            !Details("Result").GetProperty("success").GetBoolean() && Details("RetryResult").GetProperty("success").GetBoolean(),
            "Timeout is durable and unsuccessful; any later verified result is a distinct event");
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
            new AppxAttemptLog(id, package, directory).Observation(present, observationOnly: true))));
        Check(File.ReadLines(previouslyOpened!).Count() == entries.Length + 12,
            "Worker and review writers can share the same attempt log without losing records");
        Console.WriteLine($"RESULT {passed} passed; no PowerShell, deployment, or uninstall process was started.");
        return 0;
    }
}
