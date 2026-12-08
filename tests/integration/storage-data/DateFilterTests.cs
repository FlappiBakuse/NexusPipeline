using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class DateFilterTests
{
    [Theory(DisplayName = "Utc Half Open Dates Compose With Filters And Stable Timestamp Tie Cursors")]
    [InlineData("all")]
    [InlineData("automation")]
    [InlineData("user")]
    [InlineData("business")]
    [InlineData("combined")]
    public void PagesUtcFilters(string filter)
    {
        var (_, store) = RecordStoreFixture.NewStore();
        var automation = Guid.NewGuid(); var other = Guid.NewGuid(); var user = Guid.NewGuid();
        var records = Enumerable.Range(0, 140).Select(index =>
        {
            var value = RecordStoreFixture.Record(index, index % 2 == 0 ? automation : other);
            return value with { UserId = index % 3 == 0 ? user : null,
                FinalAttempt = value.FinalAttempt with { Business = index % 2 == 0 ? BusinessOutcome.Succeeded : BusinessOutcome.Failed } };
        }).ToArray();
        store.AppendCompleted(records);
        var from = records.Min(record => record.EndedAt).AddSeconds(5); var until = from.AddSeconds(5);
        var query = new RecordQuery(3, EndedFromInclusive: from, EndedUntilExclusive: until, AutomationId: default, UserId: default, Business: default, After: null, Lifecycle: default, Scope: global::NexusPipeline.Core.Records.RecordScope.All);
        query = filter switch
        {
            "automation" => query with { AutomationId = automation },
            "user" => query with { UserId = user },
            "business" => query with { Business = BusinessOutcome.Succeeded },
            "combined" => query with { AutomationId = automation, UserId = user, Business = BusinessOutcome.Succeeded },
            _ => query
        };
        var expected = records.Where(record => record.EndedAt >= from && record.EndedAt < until &&
            (query.AutomationId is null || record.AutomationId == query.AutomationId) &&
            (query.UserId is null || record.UserId == query.UserId) &&
            (query.Business is null || record.FinalAttempt.Business == query.Business))
            .OrderBy(record => record.EndedAt).ThenBy(record => record.FinalAttempt.RunId.ToString("D"), StringComparer.Ordinal).ToArray();
        var actual = new List<CompletedRunRecord>(); RecordCursor? cursor = null;
        do
        {
            var request = query with { After = cursor };
            var page = store.ReadPage(request); Assert.InRange(page.Items.Count, 1, 3);
            actual.AddRange(page.Items); cursor = page.Next;
        } while (cursor is not null);
        Assert.NotEmpty(expected); Assert.Equal(expected, actual);
        Assert.Contains(actual, record => record.EndedAt == from);
        Assert.DoesNotContain(actual, record => record.EndedAt == until);
        Assert.Equal(actual.Count, actual.Select(record => record.FinalAttempt.RunId).Distinct().Count());
    }

}
