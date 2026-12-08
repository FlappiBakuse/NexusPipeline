using NexusPipeline.Platform.Serialization;
using System.Text.Json;

namespace NexusPipeline.Platform.Execution;

internal static class ExecutionParticipantText
{
    private const int MaximumEntries = 256;
    private const int MaximumOriginalCharacters = 512 * 1024;
    private readonly record struct TextKey(Type Type, JsonSerializerOptions Options, string Original);
    private static readonly object Gate = new();
    private static readonly Dictionary<TextKey, object> Entries = [];
    private static readonly Queue<TextKey> Order = [];
    private static int _characters;

    internal static bool MatchesFormat(JsonElement participant, string name) =>
        participant.GetProperty("identity").TryGetProperty("format", out var format) && format.GetString() == name;

    internal static T Read<T>(JsonElement identity, JsonSerializerOptions options,
        Func<Exception> invalid) where T : class
    {
        var key = new TextKey(typeof(T), options, identity.GetRawText());
        // Exact owned text and fixed serializer identity reuse only immutable decoding, never a binding or admission decision.
        lock (Gate)
            if (Entries.TryGetValue(key, out var cached)) return (T)cached;
        var value = StrictJson.DecodeExact<T>(identity, options) ?? throw invalid();
        Remember(key, value);
        return value;
    }

    private static void Remember(TextKey key, object value)
    {
        if (key.Original.Length > MaximumOriginalCharacters) return;
        lock (Gate)
        {
            if (Entries.ContainsKey(key)) return;
            while (Entries.Count >= MaximumEntries || _characters + key.Original.Length > MaximumOriginalCharacters)
            {
                var oldest = Order.Dequeue();
                Entries.Remove(oldest); _characters -= oldest.Original.Length;
            }
            Entries.Add(key, value); Order.Enqueue(key); _characters += key.Original.Length;
        }
    }
}
