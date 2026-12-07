using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
internal sealed class RecordRetirementFixture : IDisposable
{
    internal ExecutionHooksFixture Hooks { get; } = new(false);
    internal PlanBuilderFixture Source => Hooks.Source;
    internal AttemptReceipt Receipt { get; private set; } = null!;
    internal RunRetentionService Retirement => new(Source.Instance, Source.Database, new(), Source.Lease, Hooks.Base.Resources, Hooks.Base.Index);
    internal ExecutionLogReader Logs => new(Source.Instance, Source.Database, new());
    internal LogCatalogReader Catalog => new(Source.Instance, Source.Database);
    internal IReadOnlyList<LogCatalogItem> Items => Catalog.ReadPage(new(Receipt.Facts.RunId, Receipt.Facts.AttemptId, -1, 50)).Items;

    internal static async Task<RecordRetirementFixture> CreateAsync(bool publishRecord = true)
    {
        var result = new RecordRetirementFixture();
        try
        {
            result.Receipt = Assert.IsType<AttemptReceipt>(await result.Hooks.Consumer.RunNextAsync(default));
            if (publishRecord)
                new ExecutionRecordProjection(result.Source.Instance, result.Source.Database, new(), result.Source.Lease,
                    new(result.Source.Instance, result.Source.Database, new())).OnCommitted(result.Receipt);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal void RequireOriginalMetadata(byte[] journal)
    {
        Assert.Equal(journal, new OperationStateStore(Source.Instance, new()).Read(Receipt.JournalId).Export());
        Assert.Equal(Receipt, new AttemptReceiptStore(Source.Database).Read(Receipt.Facts.AttemptId));
        Assert.Equal(1, Hooks.Base.Count("run_records"));
    }

    public void Dispose() => Hooks.Dispose();
}
