using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using NexusPipeline.Core.Settings;
using NexusPipeline.Core.Operations;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ControlAdmissionTests
{
    [Theory]
    [InlineData(200, "succeeded")]
    [InlineData(503, "failed")]
    public async Task ReadsSavedDeliveryOverHttp(int status, string outcome)
    {
        const string marker = "private-fixture-marker";
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(status, marker)));
        await using var fixture = new SavedTaskFixture();
        await fixture.Save(new(sink.Address, marker));
        var source = fixture.Base.Source;
        var secrets = new NexusPipeline.Platform.Security.SecretFieldService(source.Instance, source.Database, source.Lease,
            fixture.Base.Resources, fixture.Base.Index, new());
        await using var runtime = new NotificationRuntime(source.Instance, source.Database, new(), source.Lease,
            fixture.Base.Resources, fixture.Base.Index, secrets);
        runtime.InitializeStartup(null);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var authority = new ControlAuthentication(source.Instance.InstanceId, false, null,
            () => new(0, HostSettings.Default), null!, TimeProvider.System, null, default);
        app.Use(ControlExceptionBoundary.InvokeAsync);
        app.Use((context, next) => authority.InvokeAsync(context, next));
        new NotificationControl(authority, new(source.Instance.InstanceId, fixture.Catalog, runtime, secrets), new()).Map(app);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        var operationId = Guid.Parse("0a112233-4455-4677-8899-aabbccddeeff");
        const string route = "/control/v1/notifications/test";
        using var accepted = await client.PostAsJsonAsync(route, new
        {
            format = "nexus.control.notification-command", version = 1, action = "test", operationId,
            taskId = fixture.TaskId, expectedCatalogRevision = 1, expectedTaskRevision = 1
        });
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var resultRoute = $"{route}/{operationId:D}";
        await Verify("queued", null);
        await runtime.RunPassAsync(default);
        await Verify(outcome, status);
        await Verify(outcome, status);
        Assert.Single(sink.Requests);
        using var foreign = await client.GetAsync($"{route}/{Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        var foreignOperation = Guid.NewGuid();
        runtime.EnqueueTaskTest(foreignOperation, "remote:foreign", 1, fixture.TaskId, 1);
        using var denied = await client.GetAsync($"{route}/{foreignOperation:D}");
        Assert.Equal(foreign.StatusCode, denied.StatusCode);
        Assert.Equal(await foreign.Content.ReadAsStringAsync(), await denied.Content.ReadAsStringAsync());
        string deliveryId;
        using (var connection = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true, allowPooling: true))
        using (var delivery = DatabaseConnections.Command(connection, null,
            "SELECT delivery_operation_id FROM main.notification_saved_tests WHERE operation_id=$0;", operationId.ToString("D")))
            deliveryId = Assert.IsType<string>(delivery.ExecuteScalar());
        using var wrongKind = await client.GetAsync($"{route}/{deliveryId}");
        Assert.Equal(foreign.StatusCode, wrongKind.StatusCode);
        Assert.Equal(await foreign.Content.ReadAsStringAsync(), await wrongKind.Content.ReadAsStringAsync());
        using var noncanonical = await client.GetAsync($"{route}/{operationId.ToString("D").ToUpperInvariant()}");
        Assert.Equal(HttpStatusCode.BadRequest, noncanonical.StatusCode);
        using var invalid = JsonDocument.Parse(await noncanonical.Content.ReadAsStringAsync());
        Assert.Equal("request_identity_invalid", invalid.RootElement.GetProperty("code").GetString());
        using var query = await client.GetAsync(resultRoute + "?unexpected=1");
        Assert.Equal(HttpStatusCode.BadRequest, query.StatusCode);

        async Task Verify(string state, int? protocolStatus)
        {
            var json = await client.GetStringAsync(resultRoute);
            Assert.DoesNotContain(marker, json);
            using var document = JsonDocument.Parse(json);
            var result = document.RootElement;
            Assert.Equal(["operationId", "protocolStatusCode", "state", "taskId"],
                result.EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal));
            Assert.Equal(operationId, result.GetProperty("operationId").GetGuid());
            Assert.Equal(fixture.TaskId, result.GetProperty("taskId").GetGuid());
            Assert.Equal(state, result.GetProperty("state").GetString());
            Assert.Equal(protocolStatus, result.GetProperty("protocolStatusCode").Deserialize<int?>());
        }
    }

    [Fact]
    public async Task ReadsUnavailableDestination()
    {
        using var unserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        unserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)unserved.LocalEndPoint!).Port;
        await using var fixture = new SavedTaskFixture();
        await fixture.Save(new Uri($"http://127.0.0.1:{port}/fixture"));
        var source = fixture.Base.Source;
        await using var runtime = new NotificationRuntime(source.Instance, source.Database, new(), source.Lease,
            fixture.Base.Resources, fixture.Base.Index,
            new(source.Instance, source.Database, source.Lease, fixture.Base.Resources, fixture.Base.Index, new()));
        runtime.InitializeStartup(null);
        const string subject = "local:unavailable";
        var id = Guid.NewGuid();
        runtime.EnqueueTaskTest(id, subject, 1, fixture.TaskId, 1);
        await runtime.RunPassAsync(default);
        var result = Assert.IsType<NexusPipeline.Core.Notifications.NotificationTestResult>(runtime.ReadTaskTestResult(id, subject));
        Assert.Equal("unknown", result.State);
        Assert.Null(result.ProtocolStatusCode);
        await runtime.RunPassAsync(default);
        Assert.Equal(result, runtime.ReadTaskTestResult(id, subject));
    }

    [Theory(DisplayName = "The Public Saved Test Entry Registers The Actual Queue And Delivers Exactly Once Without A Caller Root")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeliversAcceptedQueue(bool enabled)
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new SavedTaskFixture();
        await fixture.Save(new(sink.Address, "public"), enabled);
        var source = fixture.Base.Source;
        await using var runtime = new NotificationRuntime(source.Instance, source.Database, new(), source.Lease,
            fixture.Base.Resources, fixture.Base.Index,
            new(source.Instance, source.Database, source.Lease, fixture.Base.Resources, fixture.Base.Index, new()));
        runtime.InitializeStartup(null);
        var operation = Guid.NewGuid();
        var first = runtime.EnqueueTaskTest(operation, "local:control-test", 1, fixture.TaskId, 1);
        var replay = runtime.EnqueueTaskTest(operation, "local:control-test", 1, fixture.TaskId, 1);
        Assert.True(first.IsNew); Assert.False(replay.IsNew);
        Assert.Equal(operation, replay.OperationId); Assert.Equal(fixture.TaskId, replay.TaskId);
        Assert.True(runtime.HasPendingActivity); Assert.Empty(sink.Requests);
        await runtime.RunPassAsync(default);
        Assert.Equal("/public", Assert.Single(sink.Requests).Target);
        await runtime.RunPassAsync(default);
        Assert.Single(sink.Requests); Assert.False(runtime.HasPendingActivity);
        Assert.Equal(0, fixture.Base.Count("attempt_receipts")); Assert.Equal(0, fixture.Base.Count("run_records"));
        Assert.False(runtime.EnqueueTaskTest(operation, "local:control-test", 1, fixture.TaskId, 1).IsNew);
        Assert.Single(sink.Requests);
    }

    [Fact(DisplayName = "The Public Saved Test Entry Rejects Another Subject Or Task For The Same Durable Operation")]
    public async Task BindsSavedOperation()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new SavedTaskFixture();
        await fixture.Save(sink.Address);
        var source = fixture.Base.Source;
        await using var runtime = new NotificationRuntime(source.Instance, source.Database, new(), source.Lease,
            fixture.Base.Resources, fixture.Base.Index,
            new(source.Instance, source.Database, source.Lease, fixture.Base.Resources, fixture.Base.Index, new()));
        runtime.InitializeStartup(null);
        var operation = Guid.NewGuid();
        _ = runtime.EnqueueTaskTest(operation, "local:control-test", 1, fixture.TaskId, 1);
        var rows = fixture.Base.Count("operations");
        Assert.Throws<OperationConflictException>(() =>
            runtime.EnqueueTaskTest(operation, "remote:other", 1, fixture.TaskId, 1));
        Assert.Throws<OperationConflictException>(() =>
            runtime.EnqueueTaskTest(operation, "local:control-test", 1, Guid.NewGuid(), 1));
        Assert.Equal(rows, fixture.Base.Count("operations"));
        Assert.Equal(1, fixture.Base.Count("notification_deliveries")); Assert.Empty(sink.Requests);
    }
}
