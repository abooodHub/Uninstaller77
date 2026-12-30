using System.Text.Json;
using WinUninstaller.Services;

internal static class MsixDiscoveryFormatChecks
{
    internal static int Run()
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            Console.WriteLine("PASS " + message);
        }

        static string Read(string json)
        {
            using var document = JsonDocument.Parse(json);
            return RegistryDiscoveryService.ReadPackageVersion(document.RootElement);
        }

        Check(Read("\"1.2.3.4\"") == "1.2.3.4", "String version is preserved");
        Check(Read("{\"Major\":1,\"Minor\":2,\"Build\":3,\"Revision\":4,\"MajorRevision\":0,\"MinorRevision\":4}") == "1.2.3.4",
            "Windows PowerShell version object is read");
        Check(Read("{\"Major\":1,\"Minor\":2,\"Build\":-1,\"Revision\":-1}") == "1.2", "Unspecified version components are omitted");
        Check(Read("null") == "" && Read("{\"Major\":\"bad\"}") == "", "Invalid versions do not abort inventory");
        var command = RegistryDiscoveryService.CreateMsixQueryStartInfo();
        Check(command.Arguments.Contains("[string]$_.Version", StringComparison.Ordinal), "Query emits a string version");
        var browsers = BrowserExtensionInventoryService.DetectBrowsersFromRoots(
            [("Google Chrome", ""), ("Firefox", ""), ("Opera", ""), ("Firefox", "")],
            name => name is "Google Chrome" or "Firefox");
        Check(browsers.SequenceEqual(["Google Chrome", "Firefox"]),
            "Installed browsers without profiles appear once and absent browsers stay hidden");
        return 0;
    }
}
