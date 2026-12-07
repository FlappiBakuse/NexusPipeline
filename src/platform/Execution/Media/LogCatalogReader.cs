using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Execution;

public sealed class LogCatalogReader(RuntimeInstance instance, NexusStateDatabase database) : IRunLogCatalog
{
    public LogCatalogPage ReadPage(LogCatalogQuery query)
    {
        LogCatalogPolicy.Validate(query);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw RunLogFile.Invalid();
        using var lease = RunMediaRetention.Hold(instance, query.RunId);
        var rows = RunLogIndex.ReadAttempt(instance, query.RunId, query.AttemptId);
        if (rows.Count == 0 && new AttemptReceiptStore(database).Read(query.AttemptId)?.Facts.RunId != query.RunId)
            throw RunLogFile.Invalid();
        var availability = RunMediaRetention.IsRetired(instance, query.RunId, RetirementContentKind.Logs)
            ? RecordContentAvailability.Retired : RecordContentAvailability.Available;
        var groups = rows.GroupBy(item => item.Position).OrderBy(group => group.Key).ToArray();
        if (groups.Where((group, index) => group.Key != index).Any()) throw RunLogFile.Invalid();
        var selected = groups.Skip(query.AfterPosition + 1).Take(query.Limit).Select(group =>
        {
            var key = group.First().Key;
            if (group.Any(item => item.Key != key)) throw RunLogFile.Invalid();
            var output = ExecutionLogAggregation.Create(key, group.OrderBy(item => item.Ordinal).Select(item =>
                (item.Ordinal, item.Output, RawOutputCodec.ReadDirect(instance, item.Binding, item.Output))).ToArray());
            return new LogCatalogItem(group.Key, key, output.Reference.Sha256, output.ObservedBytes,
                output.ObservedBytes - output.DiscardedBytes, output.DiscardedBytes, output.IsComplete, output.Parts.Length)
                { ContentAvailability = availability };
        }).ToArray();
        return new(selected, groups.Length > query.AfterPosition + 1 + query.Limit ? selected[^1].Position : null);
    }
}
