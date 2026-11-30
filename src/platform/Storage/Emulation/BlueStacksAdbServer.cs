using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage.Execution;

namespace NexusPipeline.Platform.Storage.Emulation;

internal sealed record BlueStacksAdbTransport(int Port, Guid Identity);

[SupportedOSPlatform("windows")]
internal sealed class BlueStacksAdbServer : IDisposable
{
    private sealed record Server(BlueStacksAdbTransport Transport, ExecutionPlanInterpreterImage Tool,
        OwnedWorkerJob Job, OwnedWorkerIdentity Process);
    private sealed record Reservation(BlueStacksAdbTransport Transport, ExecutionPlanInterpreterImage Tool,
        Guid InstanceId, Socket Socket);

    private readonly object _gate = new();
    private (string Endpoint, BlueStacksAttachProcess Player)? _attached;
    private Reservation? _reservation;
    private Server? _current;
    private bool _disposed;

    internal BlueStacksAdbTransport Reserve(ExecutionPlanInterpreterImage tool, Guid instanceId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_current is { } server)
            {
                if (server.Process.InstanceId != instanceId || !EmulatorTargetProof.Same(server.Tool, tool))
                    throw new IOException("emulator_desktop_adb_server_tool_changed");
                RequireListener(server);
                return server.Transport;
            }

            if (_reservation is { } existing)
            {
                if (existing.InstanceId != instanceId || !EmulatorTargetProof.Same(existing.Tool, tool))
                    throw new IOException("emulator_desktop_adb_server_tool_changed");
                return existing.Transport;
            }
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
            try
            {
                // Planning reserves an address without opening a listener or contacting the guest.
                socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
                if (port == 5037) throw new IOException("emulator_desktop_adb_private_port_unavailable");
                return (_reservation = new(new(port, Guid.NewGuid()), tool, instanceId, socket)).Transport;
            }
            catch { socket.Dispose(); throw; }
        }
    }

    internal void Attach(BlueStacksAdbTransport transport, ExecutionPlanInterpreterImage tool, string endpoint,
        BlueStacksAttachProcess player, CancellationToken cancellation)
    {
        const string loopback = "127.0.0.1:";
        if (!endpoint.StartsWith(loopback, StringComparison.Ordinal) ||
            !int.TryParse(endpoint.AsSpan(loopback.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535 or 5037 || port == transport.Port)
            throw new IOException("emulator_desktop_endpoint_invalid");

        lock (_gate)
        {
            cancellation.ThrowIfCancellationRequested();
            var server = Current(transport, tool, cancellation);
            if (_attached == (endpoint, player)) return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                AttachAsync(server, endpoint, deadline.Token).GetAwaiter().GetResult();
                _attached = (endpoint, player);
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested &&
                (error is OperationCanceledException or SocketException or EndOfStreamException))
            { throw new IOException("emulator_desktop_adb_attach_failed", error); }
        }
    }

    private Server Current(BlueStacksAdbTransport transport, ExecutionPlanInterpreterImage tool, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_current is null && _reservation is { } pending && pending.Transport == transport && EmulatorTargetProof.Same(pending.Tool, tool))
        {
            _reservation = null;
            using var socket = pending.Socket;
            var held = new List<IDisposable>();
            try
            {
                PlanInputLease.AcquireImage(tool, held);
                _current = Start(pending, cancellation);
            }
            finally { foreach (var lease in held) lease.Dispose(); }
        }
        if (_current is not { } server || server.Transport != transport || !EmulatorTargetProof.Same(server.Tool, tool))
            throw new IOException("emulator_desktop_adb_server_unbound");
        RequireListener(server);
        return server;
    }

    private static async Task AttachAsync(Server server, string endpoint, CancellationToken cancellation)
    {
        if (await RequestAsync(server, "host:connect:" + endpoint, cancellation).ConfigureAwait(false) is null)
            throw new IOException("emulator_desktop_adb_attach_failed");
        while (true)
        {
            var state = await RequestAsync(server, "host-serial:" + endpoint + ":get-state", cancellation).ConfigureAwait(false);
            if (state == "device") return;
            if (state == "unauthorized") throw new IOException("emulator_adb_unauthorized");
            await Task.Delay(50, cancellation).ConfigureAwait(false);
        }
    }

    private static async Task<string?> RequestAsync(Server server, string command, CancellationToken cancellation)
    {
        RequireListener(server);
        var address = new IPEndPoint(IPAddress.Loopback, server.Transport.Port);
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, address.Port, cancellation).ConfigureAwait(false);
        if (client.Client.LocalEndPoint is not IPEndPoint origin ||
            LoopbackTcpPeer.Observe(address, origin) != new TcpOwnerObservation(TcpOwnerStatus.Matched, server.Process.ProcessId))
            throw new IOException("emulator_desktop_adb_server_unbound");

        using var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes(command.Length.ToString("x4", CultureInfo.InvariantCulture) + command);
        await stream.WriteAsync(request, cancellation).ConfigureAwait(false);
        var header = new byte[8];
        await stream.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual("OKAY"u8)) return null;
        if (!int.TryParse(Encoding.ASCII.GetString(header, 4, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var length) ||
            length > 4096) throw new IOException("emulator_desktop_adb_reply_invalid");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellation).ConfigureAwait(false);
        return Encoding.ASCII.GetString(payload);
    }

    private static Server Start(Reservation pending, CancellationToken cancellation)
    {
        var tool = pending.Tool;
        var transport = pending.Transport;
        var port = transport.Port;
        var job = new OwnedWorkerJob();
        try
        {
            var process = job.Start(tool.Path, ["-P", port.ToString(CultureInfo.InvariantCulture), "nodaemon", "server"],
                Path.GetDirectoryName(tool.Path)!, pending.InstanceId, transport.Identity, started =>
                {
                    if (!string.Equals(started.ImagePath, tool.Path, StringComparison.OrdinalIgnoreCase) || started.ImageSha256 != tool.Sha256)
                        throw new IOException("emulator_desktop_adb_server_tool_changed");
                    // Release the port just before the job resumes the verified executable.
                    pending.Socket.Dispose();
                });
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(5) && job.ReadExitCode(process) is null)
            {
                cancellation.ThrowIfCancellationRequested();
                var listener = LoopbackTcpPeer.ObserveListener(port);
                if (listener.Status == TcpOwnerStatus.Matched)
                {
                    if (listener.ProcessId != process.ProcessId) break;
                    var server = new Server(transport, tool, job, process);
                    RequireListener(server);
                    return server;
                }
                Thread.Sleep(20);
            }
            throw new IOException("emulator_desktop_adb_server_start_failed");
        }
        catch { job.Dispose(); throw; }
    }

    private static void RequireListener(Server server)
    {
        if (server.Job.ReadExitCode(server.Process) is not null ||
            LoopbackTcpPeer.ObserveListener(server.Transport.Port) != new TcpOwnerObservation(TcpOwnerStatus.Matched, server.Process.ProcessId))
            throw new IOException("emulator_desktop_adb_server_unbound");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _current?.Job.Dispose();
            _current = null;
            _reservation?.Socket.Dispose();
            _reservation = null;
        }
    }
}
