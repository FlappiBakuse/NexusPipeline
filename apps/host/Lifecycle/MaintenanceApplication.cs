using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Host.Lifecycle;

[SupportedOSPlatform("windows")]
internal static class MaintenanceApplication
{
    internal static async Task<int> RunAsync(string[] args)
    {
        RuntimeInstance? instance = null;
        var operation = Guid.Empty;
        var failure = 11;
        try
        {
            var entry = MaintenanceEntry.Parse(args, "maintenance-apply");
            operation = entry.OperationId;
            var contracts = new ContractReader();
            instance = new InstanceRoot(contracts).OpenExisting(entry.RuntimeRoot);
            var observed = new UpdateOperations(NexusStateDatabase.ObserveMaintenancePeer(instance));
            var update = entry.RequireOperation(observed, HostUpdateState.Starting);
            var helper = PathGuard.Resolve(HostPayloadExchange.WorkerDirectory(entry.InstalledRoot, update), ApplicationTree.HostEntry);
            if (!MaintenanceEntry.SamePath(PhysicalPathPolicy.RuntimeProcessPath(), helper)) throw MaintenanceEntry.Invalid();

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var pipe = entry.Connect();
            failure = 12;
            await pipe.ConnectAsync(deadline.Token);
            using var parent = MaintenanceEntry.BindPeer(UpdateWindowPipe.ServerProcess(pipe),
                PathGuard.Resolve(entry.InstalledRoot, ApplicationTree.HostEntry));
            await MaintenanceEntry.SignalAsync(pipe, deadline.Token);
            await MaintenanceEntry.ExpectSignalAsync(pipe, deadline.Token);
            failure = 13;
            await parent.WaitForExitAsync(deadline.Token);
            parent.Dispose();
            pipe.Dispose();

            failure = 14;
            using var lease = InstanceLease.Acquire(instance, contracts);
            var database = lease.OpenState();
            var operations = new UpdateOperations(database);
            update = entry.RequireOperation(operations, HostUpdateState.Starting);
            if (HostPayloadExchange.HostDisplaced(entry.InstalledRoot, update))
            {
                HostPayloadExchange.RollBack(instance, entry.InstalledRoot, operations, operation, update);
                await StartSuccessorAsync(entry, lease, static () => { });
                return 0;
            }
            var published = false;
            try
            {
                failure = 15;
                var trust = UpdateReleaseTrust.Configured() ?? throw MaintenanceEntry.Invalid();
                var verifier = new UpdateFeedVerifier(contracts, trust.Policy);
                HostPayloadExchange.Apply(instance, entry.InstalledRoot, contracts, database, verifier, update);
                failure = 16;
                await StartSuccessorAsync(entry, lease, () =>
                {
                    HostPayloadExchange.Publish(entry.InstalledRoot, update);
                    operations.Change(operation, update, update with { State = HostUpdateState.Completed, Outcome = HostUpdateOutcome.Updated });
                    published = true;
                });
                return 0;
            }
            catch (Exception error) when (!published && UpdateWindowPipe.IsFailure(error))
            {
                MaintenanceDiagnostic.Record(instance, operation, "helper", "rollback", error, null, failure);
                HostPayloadExchange.RollBack(instance, entry.InstalledRoot, operations, operation, update);
                await StartSuccessorAsync(entry, lease, static () => { });
                return 0;
            }
        }
        catch (Exception error) when (UpdateWindowPipe.IsFailure(error) || error is System.Security.Cryptography.CryptographicException)
        {
            MaintenanceDiagnostic.Record(instance, operation, "helper", "failed", error, null, failure);
            Console.Error.WriteLine(UpdateWindowPipe.Reason(error));
            return failure;
        }
    }

    internal static async Task<Process> LaunchWorkerAsync(RuntimeInstance instance, string root, Guid operation,
        StagedHostUpdate update, bool recovering, CancellationToken cancellation)
    {
        var oldHost = PathGuard.Resolve(root, ApplicationTree.HostEntry);
        if (!MaintenanceEntry.SamePath(PhysicalPathPolicy.RuntimeProcessPath(), oldHost)) throw MaintenanceEntry.Invalid();
        var worker = HostPayloadExchange.WorkerDirectory(root, update);
        if (recovering && Directory.Exists(worker)) OwnedDirectoryTree.DeleteDirectory(worker);
        var helper = PathGuard.Resolve(worker, ApplicationTree.HostEntry);
        ExclusiveDirectory.Create(worker);
        using (var output = new FileStream(helper, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var input = File.OpenRead(oldHost))
            await input.CopyToAsync(output, cancellation);
        using var image = ProcessIdentityLease.HoldImage(helper);
        var entry = new MaintenanceEntry(instance.RuntimeRoot, root, operation, update.HandoffId!.Value, MaintenanceEntry.NewPipeName());
        using var pipe = entry.Listen();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var child = entry.Start(helper, "maintenance-apply");
        try
        {
            await MaintenanceEntry.AwaitPeerAsync(pipe, child, helper, deadline.Token);
            await MaintenanceEntry.ExpectSignalAsync(pipe, deadline.Token);
            await MaintenanceEntry.SignalAsync(pipe, deadline.Token);
            return child;
        }
        catch
        {
            try { await MaintenanceEntry.StopAsync(child); }
            finally { child.Dispose(); }
            throw;
        }
    }

    private static async Task StartSuccessorAsync(MaintenanceEntry entry, InstanceLease lease, Action publish)
    {
        var next = entry with { PipeName = MaintenanceEntry.NewPipeName() };
        using var pipe = next.Listen();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var path = PathGuard.Resolve(entry.InstalledRoot, ApplicationTree.HostEntry);
        using var child = next.Start(path, "maintenance-start");
        var committed = false;
        try
        {
            await MaintenanceEntry.AwaitPeerAsync(pipe, child, path, deadline.Token);
            await MaintenanceEntry.ExpectSignalAsync(pipe, deadline.Token);
            publish();
            committed = true;
            lease.Dispose();
            await MaintenanceEntry.SignalAsync(pipe, deadline.Token);
        }
        catch
        {
            if (!committed) await MaintenanceEntry.StopAsync(child);
            throw;
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed record MaintenanceEntry(string RuntimeRoot, string InstalledRoot, Guid OperationId, Guid HandoffId, string PipeName)
{
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    internal static string NewPipeName() => "NexusMaintenance-" + Guid.NewGuid().ToString("N");

    internal static MaintenanceEntry Parse(string[] args, string command)
    {
        if (args is not [var verb, "--runtime-root", var runtime, "--installed-root", var installed,
            "--operation-id", var operation, "--handoff-id", var handoff, "--pipe", var pipe] || verb != command ||
            !Guid.TryParseExact(operation, "D", out var operationId) || operationId == Guid.Empty ||
            !Guid.TryParseExact(handoff, "D", out var handoffId) || handoffId == Guid.Empty ||
            !pipe.StartsWith("NexusMaintenance-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(pipe.AsSpan("NexusMaintenance-".Length), "N", out _)) throw Invalid();
        return new(PhysicalPathPolicy.NormalizeWithoutLinks(runtime), PhysicalPathPolicy.NormalizeWithoutLinks(installed), operationId, handoffId, pipe);
    }

    internal StagedHostUpdate RequireOperation(UpdateOperations updates, params HostUpdateState[] states)
    {
        var update = updates.Read(OperationId, subject: null);
        if (update is null || update.HandoffId != HandoffId || !states.Contains(update.State) ||
            PhysicalObjectIdentity.Read(InstalledRoot) != update.RootIdentity) throw Invalid();
        return update;
    }

    internal Process Start(string path, string command)
    {
        var arguments = new[] { command, "--runtime-root", RuntimeRoot, "--installed-root", InstalledRoot,
            "--operation-id", OperationId.ToString("D"), "--handoff-id", HandoffId.ToString("D"), "--pipe", PipeName };
        var commandLine = WindowsCommandLine.Build(path, arguments, CommandLineSyntax.ArgumentVector);
        using var environment = OwnedProcessEnvironment.Freeze(desktop: false);
        var startup = new JobNative.StartupInfo { Size = (uint)Marshal.SizeOf<JobNative.StartupInfo>() };
        const uint detachedProcess = 0x00000008, unicodeEnvironment = 0x00000400, breakawayFromJob = 0x01000000;
        if (!JobNative.CreateProcessW(PhysicalPathPolicy.NativePath(path), commandLine, IntPtr.Zero, IntPtr.Zero, false,
                detachedProcess | unicodeEnvironment | breakawayFromJob, environment.Pointer, Path.GetPathRoot(path)!, ref startup, out var created))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        using var process = new SafeKernelHandle(created.Process);
        using var thread = new SafeKernelHandle(created.Thread);
        return Process.GetProcessById(checked((int)created.ProcessId));
    }

    internal NamedPipeServerStream Listen() => new(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);
    internal NamedPipeClientStream Connect() => new(".", PipeName, PipeDirection.InOut, Options);

    internal static NativeClientBinding BindPeer(int pid, string path)
    {
        var self = ProcessIdentityReader.ReadMetadata(Environment.ProcessId);
        var actual = ProcessIdentityReader.ReadMetadata(pid);
        if (actual.UserSid != self.UserSid) throw new IOException("maintenance_peer_user_unbound");
        if (actual.IsElevated != self.IsElevated)
            throw new IOException(self.IsElevated ? "maintenance_peer_elevation_required" : "maintenance_peer_elevation_unexpected");
        if (!SamePath(actual.ImagePath, path)) throw new IOException("maintenance_peer_image_unbound");
        return new NativeClientBinding(pid);
    }

    internal static async Task AwaitPeerAsync(NamedPipeServerStream pipe, Process child, string path, CancellationToken cancellation)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var connection = pipe.WaitForConnectionAsync(wait.Token);
        var exited = child.WaitForExitAsync(wait.Token);
        try
        {
            if (await Task.WhenAny(connection, exited) == exited)
            {
                await exited;
                throw new IOException($"maintenance_peer_exit_{unchecked((uint)child.ExitCode):x8}");
            }
            await connection;
            if (UpdateWindowPipe.ClientProcess(pipe) != child.Id) throw new IOException("maintenance_pipe_client_unbound");
            using var peer = BindPeer(child.Id, path);
        }
        finally { wait.Cancel(); }
    }

    internal static async Task ExpectSignalAsync(Stream pipe, CancellationToken cancellation)
    {
        var signal = new byte[1];
        await pipe.ReadExactlyAsync(signal, cancellation);
        if (signal[0] != 1) throw Invalid();
    }

    internal static async Task SignalAsync(Stream pipe, CancellationToken cancellation)
    {
        await pipe.WriteAsync(new byte[] { 1 }, cancellation);
        await pipe.FlushAsync(cancellation);
    }

    internal static async Task StopAsync(Process child)
    {
        if (!child.HasExited) child.Kill();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await child.WaitForExitAsync(deadline.Token);
    }

    internal static bool SamePath(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    internal static IOException Invalid() => new("maintenance_handoff_unavailable");
}
