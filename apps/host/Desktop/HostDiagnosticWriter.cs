using System.Text;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Host.Desktop;

internal sealed class HostDiagnosticWriter(RuntimeDiagnosticLog log, TextWriter original) : TextWriter
{
    public override Encoding Encoding => original.Encoding;

    internal static HostDiagnosticWriter Install(RuntimeInstance instance)
    {
        var writer = new HostDiagnosticWriter(new(instance, maintenance: false), Console.Error);
        Console.SetError(writer);
        return writer;
    }

    public override void Write(char value) => Write(value.ToString());
    public override void Write(string? value) => Write(value.AsSpan());

    public override void Write(ReadOnlySpan<char> buffer)
    {
        log.Append(buffer, newLine: false);
        original.Write(buffer);
    }

    public override void WriteLine(string? value)
    {
        log.Append(value.AsSpan(), newLine: true);
        original.WriteLine(value);
    }

    public override void Flush() => original.Flush();

    protected override void Dispose(bool disposing)
    {
        if (disposing) Console.SetError(original);
        base.Dispose(disposing);
    }
}
