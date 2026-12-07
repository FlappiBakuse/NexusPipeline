using System.Runtime.Versioning;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ImageRetirementTests
{
    [Fact]
    public async Task RetiresCapturedImageAfterReadersClose()
    {
        await ImageRetirementScenario.RunAsync(fixture =>
        {
            var source = fixture.Source;
            var image = fixture.Image;
            var run = image.Key.RunId;
            var original = new OperationStateStore(source.Instance, new()).Read(fixture.Receipt.JournalId).Export();
            using (var stream = fixture.Images.OpenOriginal(image.Key, image.ResultSha256))
            {
                var error = Assert.Throws<IOException>(() => fixture.Service.RetireImagesPage(Guid.NewGuid(), "fixture", run, "", 128));
                Assert.Equal("record_retirement_media_in_use", error.Message);
                Assert.Equal(image.SizeBytes!.Value, stream.Length);
            }

            Assert.Null(fixture.Service.RetireImagesPage(Guid.NewGuid(), "fixture", run, "", 128));
            Assert.Equal(image with { ContentAvailability = RecordContentAvailability.Retired }, fixture.Image);
            Assert.Throws<RetiredContentException>(() => fixture.Images.OpenOriginal(image.Key, image.ResultSha256));
            fixture.RequireOriginal(original, image);
            return Task.CompletedTask;
        });
    }
}
