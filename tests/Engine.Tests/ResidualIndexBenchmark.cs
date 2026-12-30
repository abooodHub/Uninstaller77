using System.Diagnostics;
using WinUninstaller.Services;

internal static class ResidualIndexBenchmark
{
    internal static int Run()
    {
        const int pairs = 3000, candidates = 1800, samples = 7;
        var claims = Enumerable.Range(0, pairs).SelectMany(index => new[]
        {
            new ResidualPathOwnership.Claim($@"C:\Fixture\Vendor-{index:00000}\Product", true),
            new ResidualPathOwnership.Claim($@"C:\Fixture\Vendor-{index:00000}\Tools\shared.dll", false)
        }).ToArray();
        var probes = Enumerable.Range(0, candidates).Select(index => (index % 3) switch
        {
            0 => $@"c:\fixture\Vendor-{index:00000}\product\bin",
            1 => $@"C:\Fixture\Vendor-{index:00000}\Tools",
            _ => $@"C:\Fixture\Vendor-{index:00000}\ToolsOther"
        }).ToArray();
        var elapsed = new double[samples];
        var cpu = new double[samples];
        var allocated = new long[samples];
        var hits = 0;
        using var process = Process.GetCurrentProcess();
        _ = Measure();
        for (var sample = 0; sample < samples; sample++)
        {
            GC.Collect();
            var beforeCpu = process.TotalProcessorTime;
            var beforeMemory = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            hits = Measure();
            elapsed[sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocated[sample] = GC.GetAllocatedBytesForCurrentThread() - beforeMemory;
            cpu[sample] = (process.TotalProcessorTime - beforeCpu).TotalMilliseconds;
        }
        if (hits != candidates * 2 / 3 * 8) throw new InvalidOperationException("The ownership results changed.");
        Console.WriteLine(FormattableString.Invariant($"claims={claims.Length} probes={candidates * 8} hits={hits} elapsed_ms={elapsed.Order().ElementAt(samples / 2):F2} cpu_ms={cpu.Order().ElementAt(samples / 2):F2} allocated_bytes={allocated.Order().ElementAt(samples / 2)} peak_working_set_bytes={process.PeakWorkingSet64}"));
        return 0;

        int Measure()
        {
            var matches = 0;
            var match = ResidualPathOwnership.CreateReferenceIndex(claims);
            for (var repeat = 0; repeat < 8; repeat++)
                foreach (var probe in probes)
                    if (match(probe)) matches++;
            return matches;
        }
    }
}
