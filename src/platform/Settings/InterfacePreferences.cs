using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Settings;

[method: JsonConstructor]
public sealed record InterfaceValues(string Theme, IReadOnlyList<string> DashboardCards,
    IReadOnlyList<string> PinnedSettings, IReadOnlyList<string> CollapsedSettings, string Locale,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? DashboardAvailableCards = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? DashboardSizes = null);
public sealed record InterfaceSnapshot(long Revision, InterfaceValues Values, Guid OperationId);
public sealed class InterfaceConflictException() : Exception("interface_revision_conflict");

public sealed class InterfacePreferences
{
    internal const string FileName = "interface.json";
    private sealed record Saved(string Format, int Version, Guid InstanceId, long Revision, InterfaceValues Values,
        Guid OperationId, string Subject, string RequestSha256);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static readonly InterfaceValues Default = new("dark", ["orbit-rings", "rhythm-dial", "quick-memo", "time-saved", "heatmap-90d"],
        [], ["remote", "proxy", "updates", "diagnostics"], "zh-CN", null);
    private readonly InstanceLease _owner;
    private readonly ResourceLeaseManager _resources;
    private readonly RuntimeConfigStore _config;
    private string? _observed;
    private long _observedRevision;
    private long _changeVersion;
    private long _publishedRevision;
    public long ChangeVersion => Interlocked.Read(ref _changeVersion);
    internal event Action? PublishedChanged;
    public long PublishedRevision
    {
        get { _owner.VerifyHeld(_owner.Instance); return Interlocked.Read(ref _publishedRevision); }
    }

    public InterfacePreferences(InstanceLease owner, ResourceLeaseManager resources)
        : this(owner, resources, new RuntimeConfigStore(owner.Instance, watch: false, beforeCapture: null)) { }

    internal InterfacePreferences(InstanceLease owner, ResourceLeaseManager resources, RuntimeConfigStore config)
    {
        owner.VerifyHeld(owner.Instance); _owner = owner; _resources = resources;
        _config = config;
        _ = Read();
    }

    public InterfaceSnapshot Read() => _owner.PublishExecution(() =>
    {
        var document = _config.Read(true);
        if (!document.Files.TryGetValue(FileName, out var value)) return Snapshot(Initial(_owner.Instance.InstanceId));
        return Observe(Parse(value, _owner.Instance.InstanceId), value);
    });

    internal static string DefaultTheme => Default.Theme;
    internal static byte[] InitialBytes(Guid instanceId) => RuntimeDocumentFile.Encode(Initial(instanceId));
    internal static InterfaceSnapshot ParseValues(JsonElement value, Guid instanceId) => Snapshot(Parse(value, instanceId));

    public InterfaceSnapshot Save(Guid operationId, string subject, long expectedRevision, InterfaceValues values)
    {
        if (operationId == Guid.Empty || string.IsNullOrWhiteSpace(subject) || subject.Length > 256 || expectedRevision < 0)
            throw new ArgumentException("interface_request_invalid");
        Validate(values);
        values = values with { DashboardSizes = FreezeSizes(values.DashboardSizes),
            DashboardCards = Array.AsReadOnly(values.DashboardCards.ToArray()),
            DashboardAvailableCards = values.DashboardAvailableCards is null ? null : Array.AsReadOnly(values.DashboardAvailableCards.ToArray()),
            PinnedSettings = Array.AsReadOnly(values.PinnedSettings.ToArray()), CollapsedSettings = Array.AsReadOnly(values.CollapsedSettings.ToArray()) };
        var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { expectedRevision, values }, Json)));
        var admission = _resources.TryAcquire(operationId, [new("settings:interface", ResourceClaimMode.Mutation)]);
        using var lease = admission.Lease ?? throw new InterfaceConflictException();
        return _owner.PublishExecution(() =>
        {
            var directory = new RuntimeLayout(_owner.Instance).Config;
            Directory.CreateDirectory(PhysicalPathPolicy.NormalizeWithoutLinks(directory));
            _config.Initialize();
            var document = _config.Read(true);
            if (!document.Files.TryGetValue(FileName, out var previous)) throw new IOException("interface_preferences_invalid");
            var current = Parse(previous, _owner.Instance.InstanceId);
            if (current.OperationId == operationId)
            {
                if (current.Subject != subject || current.RequestSha256 != digest) throw new InterfaceConflictException();
                return Observe(current, previous);
            }
            if (_observed is not null && _observed != previous.GetRawText() ||
                Math.Max(current.Revision, _observedRevision) != expectedRevision || expectedRevision == long.MaxValue)
                throw new InterfaceConflictException();
            var next = new Saved("nexus.interface.preferences", 1, _owner.Instance.InstanceId, expectedRevision + 1,
                values, operationId, subject, digest);
            var update = JsonSerializer.SerializeToElement(next, RuntimeDocumentFile.Json);
            try
            {
                var published = _config.Save(document.Revision, new Dictionary<string, JsonElement> { [FileName] = update }, false);
                return Observe(next, published.Files[FileName]);
            }
            catch (RuntimeConfigConflictException) { throw new InterfaceConflictException(); }
        });
    }

    private InterfaceSnapshot Observe(Saved saved, JsonElement value)
    {
        var raw = value.GetRawText();
        if (_observed != raw)
        {
            _observedRevision = _observed is null ? saved.Revision : Math.Max(_observedRevision + 1, saved.Revision);
            _observed = raw;
        }
        if (Interlocked.Exchange(ref _publishedRevision, _observedRevision) != _observedRevision)
        {
            Interlocked.Increment(ref _changeVersion);
            PublishedChanged?.Invoke();
        }
        return Snapshot(saved) with { Revision = _observedRevision };
    }

    private static Saved Initial(Guid instanceId) =>
        new("nexus.interface.preferences", 1, instanceId, 0, Default, Guid.Empty, "", "");

    private static Saved Parse(JsonElement value, Guid instanceId)
    {
        var saved = value.Deserialize<Saved>(RuntimeDocumentFile.Json) ?? throw new JsonException("interface_preferences_invalid");
        if (saved.Revision == 0 && saved.OperationId == Guid.Empty && saved.Subject == "" && saved.RequestSha256 == "" &&
            saved.Format == "nexus.interface.preferences" && saved.Version == 1 && saved.InstanceId == instanceId)
        {
            Validate(saved.Values);
            return saved;
        }
        if (saved.Format != "nexus.interface.preferences" || saved.Version != 1 || saved.InstanceId != instanceId ||
            saved.Revision < 1 || saved.OperationId == Guid.Empty || string.IsNullOrWhiteSpace(saved.Subject) ||
            saved.Subject.Length > 256 || saved.RequestSha256 is not { Length: 64 } ||
            saved.RequestSha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new JsonException("interface_preferences_invalid");
        Validate(saved.Values); return saved;
    }

    private static InterfaceSnapshot Snapshot(Saved saved) => new(saved.Revision, saved.Values with
    {
        DashboardSizes = FreezeSizes(saved.Values.DashboardSizes),
        DashboardCards = Array.AsReadOnly(saved.Values.DashboardCards.ToArray()),
        DashboardAvailableCards = saved.Values.DashboardAvailableCards is null ? null : Array.AsReadOnly(saved.Values.DashboardAvailableCards.ToArray()),
        PinnedSettings = Array.AsReadOnly(saved.Values.PinnedSettings.ToArray()),
        CollapsedSettings = Array.AsReadOnly(saved.Values.CollapsedSettings.ToArray())
    }, saved.OperationId);
    private static IReadOnlyDictionary<string, string>? FreezeSizes(IReadOnlyDictionary<string, string>? sizes) =>
        sizes is null ? null : new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(new Dictionary<string, string>(sizes, StringComparer.Ordinal));

    private static void Validate(InterfaceValues values)
    {
        if (values is null || values.Theme is not ("dark" or "light" or "system") || values.Locale is not ("zh-CN" or "en-US"))
            throw new ArgumentException("interface_values_invalid");
        CheckCards(values.DashboardCards);
        if (values.DashboardAvailableCards is not null) CheckCards(values.DashboardAvailableCards);
        if (values.DashboardSizes is { } sizes)
        {
            if (sizes.Count > 128 || sizes.Values.Any(size => size is not ("auto" or "small" or "medium" or "large" or "extra")))
                throw new ArgumentException("interface_values_invalid");
            CheckCards(sizes.Keys.ToArray(), 128);
        }
        Check(values.PinnedSettings, ["service", "remote", "proxy", "advanced", "updates", "diagnostics", "debug"], settings: true);
        Check(values.CollapsedSettings, ["service", "remote", "proxy", "advanced", "updates", "diagnostics", "debug"], settings: true);
    }
    private static void CheckCards(IReadOnlyList<string> cards, int limit = 64)
    {
        if (cards is null || cards.Count > limit || cards.Distinct(StringComparer.Ordinal).Count() != cards.Count ||
            cards.Any(value => value is null || !System.Text.RegularExpressions.Regex.IsMatch(value,
                @"\A[a-z][a-z0-9.-]{0,95}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))))
            throw new ArgumentException("interface_values_invalid");
    }
    private static void Check(IReadOnlyList<string> values, string[] allowed, bool settings)
    {
        if (values is null || values.Count > (settings ? 64 : allowed.Length) || values.Distinct(StringComparer.Ordinal).Count() != values.Count ||
            values.Any(value => !allowed.Contains(value, StringComparer.Ordinal) && !(settings &&
                System.Text.RegularExpressions.Regex.IsMatch(value, "^extension:[a-z0-9-]{1,80}:[a-z0-9-]{1,40}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(100))))) throw new ArgumentException("interface_values_invalid");
    }
}
