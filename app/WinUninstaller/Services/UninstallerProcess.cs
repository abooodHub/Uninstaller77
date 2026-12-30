using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinUninstaller.Services;

/// <summary>A suspended launch assigned to a Windows job before its first instruction.
/// The job has no termination flag: disposal never kills an external installer.</summary>
internal sealed class UninstallerProcess : IDisposable
{
    private readonly SafeFileHandle? _job;
    private readonly UninstallBroker.Session? _broker;
    private readonly BrowserHandoffContext? _handoffContext;
    private (int[] Members, Task<bool> Verified)? _handoffProbe;
    internal int[] BrowserHandoffProcessIds { get; private set; } = [];
    internal bool IsRemovalBoundaryComplete => _broker?.CompletionVerified ?? (BrowserHandoffProcessIds.Length > 0 || IsTreeComplete);
    public Process Root { get; }
    public int ExecutionId => _broker?.ChildId ?? Root.Id;
    public bool HasReliableTree => _job is not null || _broker?.TrackingStarted == true;
    public int? ObservedExitCode
    {
        get
        {
            if (_broker is not null) return _broker.ExitCode;
            try { return Root.HasExited ? Root.ExitCode : null; }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return null; }
        }
    }
    private UninstallerProcess(Process root, SafeFileHandle? job, BrowserHandoffContext? context = null) { Root = root; _job = job; _handoffContext = context; }

    // Elevate our small native worker, not the third-party launcher. The worker
    // creates the same suspended/job-tracked launch after independently validating
    // the current registration. No descendant can run before job assignment.
    public static async Task<UninstallerProcess> StartRegisteredAsync(ProcessStartInfo info,
        string registryPath, bool quiet, BrowserHandoffContext? context = null, long? generation = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!info.UseShellExecute) return Start(info, context);
        var broker = await UninstallBroker.StartAsync(registryPath, quiet, info.FileName, info.Arguments, generation: generation, cancellation: cancellation);
        return new UninstallerProcess(broker.Process, broker);
    }

    private UninstallerProcess(Process root, UninstallBroker.Session broker) { Root = root; _broker = broker; }

    public static UninstallerProcess Start(ProcessStartInfo info, BrowserHandoffContext? context = null, Action<Process>? beforeResume = null)
    {
        if (info.UseShellExecute)
        {
            var elevated = Process.Start(info) ?? throw new InvalidOperationException("Process.Start returned null.");
            // UAC brokered launches cannot be assigned before execution. Treat tree evidence
            // as incomplete even if a later snapshot happens to find some children.
            return new(elevated, (SafeFileHandle?)null);
        }
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        var command = new StringBuilder($"\"{info.FileName}\" {info.Arguments}");
        var flags = 4u | (info.CreateNoWindow ? 0x08000000u : 0u);
        if (!CreateProcess(info.FileName, command, IntPtr.Zero, IntPtr.Zero, false, flags,
                IntPtr.Zero, string.IsNullOrEmpty(info.WorkingDirectory) ? null : info.WorkingDirectory, ref startup, out var pi))
        { var error = Marshal.GetLastPInvokeError(); job.Dispose(); throw new Win32Exception(error); }
        try
        {
            if (!AssignProcessToJobObject(job, pi.Process))
            {
                // It is still suspended, so no destructive instructions have run.
                var error = Marshal.GetLastWin32Error();
                TerminateProcess(pi.Process, 1);
                throw new Win32Exception(error, "Cannot establish reliable process-tree tracking; uninstaller was not launched.");
            }
            var process = PrepareSuspended(
                () => Process.GetProcessById((int)pi.ProcessId),
                child =>
                {
                    _ = child.Handle;
                    beforeResume?.Invoke(child);
                    if (ResumeThread(pi.Thread) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastPInvokeError());
                },
                () => TerminateProcess(pi.Process, 1));
            return new(process, job, context);
        }
        catch { job.Dispose(); throw; }
        finally { CloseHandle(pi.Thread); CloseHandle(pi.Process); }
    }

    internal static T PrepareSuspended<T>(Func<T> open, Action<T> prepareAndResume, Action terminate) where T : class, IDisposable
    {
        T? child = null;
        try
        {
            child = open();
            prepareAndResume(child);
            return child;
        }
        catch
        {
            try { terminate(); }
            finally { child?.Dispose(); }
            throw;
        }
    }

    public bool IsTreeComplete
    {
        get
        {
            if (_broker is not null) return _broker.TreeComplete;
            if (_job is null) return false;
            if (!QueryInformationJobObject(_job, 1, out var accounting, Marshal.SizeOf<JobAccounting>(), IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return accounting.ActiveProcesses == 0;
        }
    }

    internal sealed record Observation(int MonitorPid, int? LauncherPid, int? LauncherExitCode, int[]? JobMembers, string TrackingError);

    internal Observation Snapshot() => _broker is { } broker ? new(Root.Id, broker.ChildId, broker.ObservedChildExit,
        broker.JobMembers, broker.Error) : new(Root.Id, Root.Id, ObservedExitCode, ReadJobProcessIds(), "");

    public async Task<bool> WaitAsync(TimeSpan timeout, IProgress<string>? progress, bool checkHandoffImmediately = false,
        bool msiClientOnly = false, Action<Observation>? observe = null, CancellationToken stopWaiting = default)
    {
        if (msiClientOnly && _broker is null)
        {
            observe?.Invoke(Snapshot());
            try { await Root.WaitForExitAsync(stopWaiting).WaitAsync(timeout, stopWaiting); return true; }
            catch (OperationCanceledException) when (stopWaiting.IsCancellationRequested) { return false; }
            catch (TimeoutException) { return false; }
        }
        if (_broker is null && _job is null) return false;
        var clock = Stopwatch.StartNew();
        var reported = false;
        var nextObservation = TimeSpan.Zero;
        // The initial launch gets a short settling period before querying process
        // metadata. A later read-only retry has already paid that delay and must
        // use its whole timeout for verification rather than waiting again.
        var nextHandoffCheck = checkHandoffImmediately ? TimeSpan.Zero : TimeSpan.FromSeconds(2);
        while (!stopWaiting.IsCancellationRequested)
        {
            if (observe is not null && clock.Elapsed >= nextObservation)
            {
                observe(Snapshot());
                nextObservation = clock.Elapsed + TimeSpan.FromSeconds(2);
            }
            if (_broker is { } broker)
            {
                if (broker.CompletionReceived) return broker.CompletionVerified;
            }
            else if (IsTreeComplete && ObservedExitCode.HasValue) return true;
            if (clock.Elapsed >= timeout) return false;

            if (SnapshotExit() is not null && !reported)
            { progress?.Report("The uninstall launcher exited; waiting for related processes to finish..."); reported = true; }
            if (_handoffProbe is { } probe && probe.Verified.IsCompleted)
            {
                _handoffProbe = null;
                if (probe.Verified.IsCompletedSuccessfully && probe.Verified.Result && ReadJobProcessIds() is { } current &&
                    probe.Members.AsSpan().SequenceEqual(current))
                {
                    BrowserHandoffProcessIds = probe.Members;
                    progress?.Report("External browser handoff was verified; the browser can remain open.");
                    return true;
                }
            }
            if (_handoffProbe is null && _handoffContext is { } context && ObservedExitCode == 0 && clock.Elapsed >= nextHandoffCheck)
            {
                nextHandoffCheck = clock.Elapsed + TimeSpan.FromSeconds(2);
                if (ReadJobProcessIds() is { Length: > 0 } members && Array.IndexOf(members, Root.Id) < 0)
                    _handoffProbe = (members, Task.Run(() => PostUninstallBrowserHandoff.VerifyAsync(members, context)));
            }
            try { await Task.Delay(TimeSpan.FromMilliseconds(100), stopWaiting).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stopWaiting.IsCancellationRequested) { return false; }
        }
        return false;

        int? SnapshotExit() => _broker?.ObservedChildExit ?? (_broker is null ? ObservedExitCode : null);
    }

    private int[]? ReadJobProcessIds()
    {
        if (_job is null) return null;
        const int maximum = 128;
        var bytes = 8 + maximum * IntPtr.Size;
        var buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            if (!QueryJobProcesses(_job, 3, buffer, bytes, out _)) return null;
            var count = Marshal.ReadInt32(buffer, 4);
            if (!IsCompleteJobList(Marshal.ReadInt32(buffer), count, maximum)) return null;
            var ids = Enumerable.Range(0, count).Select(index => checked((int)Marshal.ReadIntPtr(buffer, 8 + index * IntPtr.Size).ToInt64())).ToArray();
            Array.Sort(ids);
            return ids;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static bool IsCompleteJobList(int assigned, int returned, int capacity) =>
        assigned == returned && returned >= 0 && returned <= capacity;

    public void Dispose()
    {
        if (_broker is not null) _broker.Dispose();
        else Root.Dispose();
        _job?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct JobAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodUserTime, ThisPeriodKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct StartupInfo
    {
        public int Size; public string? Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2; public IntPtr Reserved2Ptr, StdInput, StdOutput, StdError;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo
    { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, out JobAccounting info, int size, IntPtr returned);
    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryJobProcesses(SafeFileHandle job, int infoClass, IntPtr info, int size, out int returned);
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1838:Avoid StringBuilder parameters for P/Invokes",
        Justification = "CreateProcessW is documented to mutate its command-line buffer; the builder supplies the required writable UTF-16 storage.")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string? directory,
        ref StartupInfo startup, out ProcessInfo info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
}
