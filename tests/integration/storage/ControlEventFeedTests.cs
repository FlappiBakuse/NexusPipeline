using System.Text.Json;
using System.Text.Json.Serialization;
using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using NexusPipeline.Core.Settings;
using NexusPipeline.Host.Control.Events;
using NexusPipeline.Host.Control.Http;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed class ControlEventFeedTests
{
    [Fact(DisplayName = "Two Actual SSE Connections Receive One Publication And A 25 Second Idle Heartbeat")]
    [SupportedOSPlatform("windows")]
    public async Task BroadcastsOverHttpWithIdleHeartbeat()
    {
        var instance = Guid.NewGuid();
        long revision = 0;
        var feed = new ControlEventFeed(instance, () => new(Interlocked.Read(ref revision), 0, 0L, 0L, "", false, ""), () => new { revision });
        var authority = new ControlAuthentication(instance, false, null, () => new(0, HostSettings.Default), null!, TimeProvider.System, null, default);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.Use(ControlExceptionBoundary.InvokeAsync);
        app.Use(authority.InvokeAsync);
        new ControlEvents(authority, feed).Map(app);
        await app.StartAsync();
        using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var producer = feed.RunAsync(stopping.Token);
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(url) };
        try
        {
            var initial = JsonSerializer.SerializeToElement(feed.Snapshot());
            var stream = initial.GetProperty("streamId").GetGuid();
            var sequence = initial.GetProperty("sequence").GetInt64();
            var path = $"/control/v1/events?streamId={stream:D}&afterSequence={sequence}";
            using var first = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, stopping.Token);
            using var second = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, stopping.Token);
            first.EnsureSuccessStatusCode(); second.EnsureSuccessStatusCode();
            using var left = new StreamReader(await first.Content.ReadAsStreamAsync(stopping.Token));
            using var right = new StreamReader(await second.Content.ReadAsStreamAsync(stopping.Token));
            foreach (var reader in new[] { left, right })
            {
                Assert.Equal(": connected", await reader.ReadLineAsync(stopping.Token));
                Assert.Equal("", await reader.ReadLineAsync(stopping.Token));
            }
            Interlocked.Increment(ref revision);
            feed.NotifyChanged();
            foreach (var reader in new[] { left, right })
            {
                Assert.Equal($"id: {stream:D}:{sequence + 1}", await reader.ReadLineAsync(stopping.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.StartsWith("data: ", await reader.ReadLineAsync(stopping.Token));
                Assert.Equal("", await reader.ReadLineAsync(stopping.Token));
            }
            var idle = Stopwatch.StartNew();
            Assert.Equal(": keepalive", await left.ReadLineAsync(stopping.Token));
            Assert.InRange(idle.Elapsed, TimeSpan.FromSeconds(24), TimeSpan.FromSeconds(30));
        }
        finally { await stopping.CancelAsync(); await producer; }
    }

    [Fact(DisplayName = "A Published Revision Encodes Its Snapshot Once And The Size Limit Does Not Include The Sse Envelope")]
    public void ReusesPublishedState()
    {
        var payloadLength = 4096 - "{\"label\":\"\"}"u8.Length;
        var first = new Snapshot(new string('x', payloadLength));
        var current = first;
        var revision = 1L;
        var instance = Guid.NewGuid();
        var feed = new ControlEventFeed(instance, () => new(revision, 0, 0L, 0L, "", false, ""), () => current);

        var snapshot = JsonSerializer.SerializeToElement(feed.Snapshot(), JsonSerializerOptions.Web);
        var stream = snapshot.GetProperty("streamId").GetGuid();
        var sequence = snapshot.GetProperty("sequence").GetInt64();
        var state = snapshot.GetProperty("state");
        Assert.Equal(4096, System.Text.Encoding.UTF8.GetByteCount(state.GetRawText()));
        var message = Assert.Single(feed.Read(stream, sequence - 1, true));
        Assert.Equal(sequence, message.Sequence);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(message.Frame) > 4096);
        using (var frame = JsonDocument.Parse(message.Frame.Split('\n')[1][6..]))
        {
            Assert.Equal(state.GetRawText(), frame.RootElement.GetProperty("data").GetRawText());
            Assert.Equal(instance, frame.RootElement.GetProperty("instanceId").GetGuid());
            Assert.Equal("state", frame.RootElement.GetProperty("kind").GetString());
        }
        Assert.Empty(feed.Read(stream, sequence, true));
        Assert.Equal(state.GetRawText(), JsonSerializer.SerializeToElement(feed.Snapshot(), JsonSerializerOptions.Web).GetProperty("state").GetRawText());
        Assert.Equal(1, first.Reads);

        revision++; current = new(new string('x', payloadLength + 1));
        Assert.Equal("control_event_snapshot_limit", Assert.Throws<IOException>(() => feed.Snapshot()).Message);
        revision++; current = new("second\n值");
        var next = Assert.Single(feed.Read(stream, sequence, true));
        Assert.Equal(sequence + 1, next.Sequence);
        using var nextFrame = JsonDocument.Parse(next.Frame.Split('\n')[1][6..]);
        Assert.Equal("second\n值", nextFrame.RootElement.GetProperty("data").GetProperty("label").GetString());
        Assert.Equal(1, current.Reads);
    }

    private sealed class Snapshot(string label)
    {
        internal int Reads { get; private set; }
        [JsonPropertyName("label")]
        public string Label { get { Reads++; return label; } }
    }
}
