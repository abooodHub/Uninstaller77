using System.Buffers.Binary;
using System.IO;
using WinUninstaller.Services;

internal static class FeatureCoverageChecks
{
    internal static int Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "U77_FeatureFixture_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var profile = Path.Combine(root, "abc.default-release");
            Directory.CreateDirectory(profile);
            File.WriteAllText(Path.Combine(profile, "extensions.json"),
                """{"addons":[{"type":"extension","id":"test@example.org","version":"1.2","active":true,"location":"app-profile","defaultLocale":{"name":"Fixture"},"userPermissions":{"permissions":["tabs"],"origins":["<all_urls>"]}},{"type":"theme","id":"ignored@example.org"}]}""");
            var items = BrowserExtensionInventoryService.ScanRoots([("Firefox", root)], includeIcons: false);
            Assert(items.Count == 1 && items[0].Name == "Fixture" && items[0].EnabledState == "Enabled" &&
                items[0].HostPermissions.Contains("<all_urls>"), "Firefox inventory");
            Assert(!BrowserExtensionManager.IsSupportedProfile("Firefox", "..\\escape") &&
                !BrowserExtensionManager.IsFirefoxId("../bad"), "Firefox identity validation");
            var bytes = new byte[72];
            var now = DateTimeOffset.UtcNow;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), 100);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(60), now.AddDays(-100).ToFileTime());
            Assert(ObservedUsage.OlderObservedFocus(bytes, now), "Old focus evidence");
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(60), now.ToFileTime());
            Assert(!ObservedUsage.OlderObservedFocus(bytes, now) && !ObservedUsage.OlderObservedFocus(new byte[16], now),
                "Recent and unsupported evidence");
            Assert(ObservedUsage.Decode("Grfg.rkr") == "Test.exe", "ROT13");
            Assert(PackageUpdateCheck.IsListedPackage("Vendor.App", "App  Vendor.App  1.0  2.0  winget") &&
                !PackageUpdateCheck.IsListedPackage("--all", "--all") &&
                !PackageUpdateCheck.IsListedPackage("Other.App", "Vendor.App"), "Package selection validation");
            Assert(PackageUpdateCheck.ParsePackages("App  Vendor.App  1.0  2.0  winget\nApp  Vendor.App  1.0  3.0  winget").Length == 0,
                "Duplicate package IDs are ambiguous");
            Assert(PackageUpdateCheck.ParsePackages("App  Vendor…  1.0  2.0  winget\nApp  Vendor.App  1.0  2.0  other").Length == 0,
                "Truncated and other-source rows are rejected");
            Console.WriteLine("Feature fixture checks passed.");
            return 0;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void Assert(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
    }
}
