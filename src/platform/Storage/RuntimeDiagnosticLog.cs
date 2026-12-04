using System.Globalization;
using System.Text;

namespace NexusPipeline.Platform.Storage;

internal sealed class RuntimeDiagnosticLog(RuntimeInstance instance, bool maintenance)
{
    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly string _directory = new RuntimeLayout(instance).HostLogs;
    private readonly string _prefix = maintenance ? "maintenance" : "host";

    internal void Append(ReadOnlySpan<char> text, bool newLine)
    {
        try
        {
            lock (Gate)
            {
                var date = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(_directory, $"{_prefix}-{date}.log"));
                Directory.CreateDirectory(_directory);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 65536);
                using var output = new StreamWriter(stream, Utf8);
                output.NewLine = "\n";
                if (newLine) output.WriteLine(text);
                else output.Write(text);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }
}
