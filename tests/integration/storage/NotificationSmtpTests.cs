using System.Runtime.Versioning;
using System.Security.Cryptography;
using MailKit.Net.Smtp;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Execution;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class NotificationSmtpTests
{
    [Theory]
    [InlineData(550, "failed")]
    [InlineData(null, "unknown")]
    public async Task ReadsSavedSmtpOutcomeWithoutResending(int? status, string state)
    {
        await using var sink = new NotificationSmtpSink(false, false, status);
        await using var fixture = new SavedTaskFixture();
        var source = fixture.Base.Source;
        var input = new NotificationTaskInput("smtp test", "", NotificationTaskKind.Smtp, true,
            NotificationChannelConfiguration.Default with { SmtpHost = "127.0.0.1", SmtpPort = sink.Port,
                SmtpSecurity = NotificationSmtpSecurity.None, SmtpUser = "sender@example.invalid",
                SmtpFrom = "sender@example.invalid", SmtpTo = "recipient@example.invalid" });
        const string subject = "local:smtp-result";
        using var password = new SecretValue("fixture-password");
        await fixture.Catalog.SaveAsync(Guid.NewGuid(), subject, 0, fixture.TaskId, 0, input,
            [new(NotificationSecretField.SmtpPassword, 0, SecretDisposition.Set, password)], default);
        await using var runtime = new NotificationRuntime(source.Instance, source.Database, new(), source.Lease,
            fixture.Base.Resources,
            new(source.Instance, source.Database, source.Lease, fixture.Base.Resources, fixture.Base.Index, new()));
        runtime.InitializeStartup();
        var id = Guid.NewGuid();
        runtime.EnqueueTaskTest(id, subject, 1, fixture.TaskId, 1);
        await runtime.RunPassAsync(default);
        var expected = new NotificationTestResult(id, fixture.TaskId, state, status);
        Assert.Equal(expected, runtime.ReadTaskTestResult(id, subject));
        await runtime.RunPassAsync(default);
        Assert.Equal(expected, runtime.ReadTaskTestResult(id, subject));
        Assert.Equal(1, sink.Messages);
    }

}
