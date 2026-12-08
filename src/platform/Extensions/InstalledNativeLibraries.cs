using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class InstalledNativeLibraries : IDisposable
{
    private readonly object _gate = new();
    private readonly ExtensionScope _scope;
    private readonly ImmutableDictionary<string, string> _paths;
    private readonly ImmutableDictionary<string, ImmutableArray<string>> _imports;
    private readonly Dictionary<string, string> _expectedModules = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<nint> _modules = [];
    private readonly InstalledNativeSlot _slot;
    private readonly Dictionary<string, InstalledNativeMapping> _witnesses = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded, _disposed;
    private const DllImportSearchPath Search = DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32;

    internal InstalledNativeLibraries(ImmutableArray<string> declared, ExtensionScope scope, InstalledNativeSlot slot)
    {
        _scope = scope; _slot = slot;
        if (declared.Length > 32 || declared.Distinct(StringComparer.OrdinalIgnoreCase).Count() != declared.Length)
            throw Invalid();
        var paths = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        var imports = ImmutableDictionary.CreateBuilder<string, ImmutableArray<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in declared)
        {
            var name = Path.GetFileName(path);
            if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path ||
                !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !paths.TryAdd(name, path)) throw Invalid();
            imports.Add(name, InstalledNativeImports.Read(path));
        }
        _paths = paths.ToImmutable(); _imports = imports.ToImmutable();
        foreach (var (name, path) in _paths) _expectedModules.Add(name, path);
        BindDependencies();
        RequireDirectories();
    }

    private void BindDependencies()
    {
        foreach (var (name, dependencies) in _imports)
        foreach (var dependency in dependencies)
        {
            if (_paths.TryGetValue(dependency, out var owned))
            {
                if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(owned), Path.GetDirectoryName(_paths[name])))
                    throw Invalid();
                continue;
            }
            if (dependency.StartsWith("api-ms-win-", StringComparison.OrdinalIgnoreCase) ||
                dependency.StartsWith("ext-ms-win-", StringComparison.OrdinalIgnoreCase)) continue;
            var system = Path.Combine(Environment.SystemDirectory, dependency);
            if (!File.Exists(system) || (File.GetAttributes(system) & FileAttributes.ReparsePoint) != 0) throw Invalid();
            _expectedModules.TryAdd(dependency, system);
        }
    }

    internal nint Load(string requested)
    {
        using var use = _scope.IsPublished ? _scope.BeginUse() : _scope.BeginActivationUse();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _scope.Cancellation.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(requested) || Path.GetFullPath(requested) != requested ||
                !_paths.Values.Contains(requested, StringComparer.OrdinalIgnoreCase)) throw Invalid();
            RequireDirectories(); RequireLoadedModules();
            if (!_loaded) LoadDependencies();
            var result = NativeLibrary.Load(PhysicalPathPolicy.NativePath(requested), typeof(InstalledNativeLibraries).Assembly, Search);
            try { _scope.Cancellation.ThrowIfCancellationRequested(); RequireLoadedModules(); return result; }
            catch { NativeLibrary.Free(result); throw; }
        }
    }

    private void LoadDependencies()
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var name in _paths.Keys.Order(StringComparer.OrdinalIgnoreCase)) Load(name);
            RequireLoadedModules(); _loaded = true;
        }
        catch { ReleaseModules(); throw; }

        void Load(string name)
        {
            if (visited.Contains(name)) return;
            if (!visiting.Add(name)) throw Invalid();
            foreach (var dependency in _imports[name].Where(_paths.ContainsKey)) Load(dependency);
            _scope.Cancellation.ThrowIfCancellationRequested();
            var module = NativeLibrary.Load(PhysicalPathPolicy.NativePath(_paths[name]), typeof(InstalledNativeLibraries).Assembly, Search);
            _modules.Add(module); _witnesses[name] = new(_paths[name], module.ToInt64());
            visiting.Remove(name); visited.Add(name);
        }
    }

    private void RequireDirectories()
    {
        foreach (var group in _paths.Values.GroupBy(Path.GetDirectoryName, StringComparer.OrdinalIgnoreCase))
        {
            var actual = Directory.EnumerateFiles(group.Key!).Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!actual.SetEquals(group)) throw new IOException("extension_native_directory_changed");
        }
    }

    private void RequireLoadedModules()
    {
        foreach (var (name, mapping) in Mappings(_expectedModules))
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(mapping.Path, _expectedModules[name]) ||
                _paths.ContainsKey(name) && !Witnesses(name, mapping) && !_slot.Witnesses(name, mapping))
                throw new IOException("extension_native_module_conflict");
        }
    }

    internal ImmutableDictionary<string, InstalledNativeMapping> Residual() =>
        Mappings(_paths).Where(item => Witnesses(item.Name, item.Mapping))
            .ToImmutableDictionary(item => item.Name, item => item.Mapping, StringComparer.OrdinalIgnoreCase);

    internal bool HasUnwitnessedNative() =>
        Mappings(_paths).Any(item => !Witnesses(item.Name, item.Mapping) && !_slot.Witnesses(item.Name, item.Mapping));

    private bool Witnesses(string name, InstalledNativeMapping mapping) =>
        _witnesses.TryGetValue(name, out var own) && own.Matches(mapping);

    private static IEnumerable<(string Name, InstalledNativeMapping Mapping)> Mappings(IReadOnlyDictionary<string, string> relevant)
    {
        using var process = Process.GetCurrentProcess();
        foreach (var module in process.Modules.Cast<ProcessModule>())
        {
            var name = Path.GetFileName(module.FileName);
            if (relevant.ContainsKey(name))
                yield return (name, new(InstalledNativeMapping.NormalizePath(module.FileName), module.BaseAddress.ToInt64()));
        }
    }

    private void ReleaseModules()
    {
        for (var index = _modules.Count - 1; index >= 0; index--) NativeLibrary.Free(_modules[index]);
        _modules.Clear(); _loaded = false;
    }

    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; ReleaseModules(); }
    }

    private static DllNotFoundException Invalid() => new("extension_native_library_not_declared");
}

internal sealed class InstalledNativeLifetime
{
    private readonly IDisposable _files;
    private readonly Action _unload;
    private int _released;

    internal InstalledNativeLifetime(IDisposable files, Action unload)
    {
        _files = files; _unload = unload;
        // A failed resource destructor can retain native code even after its instance inventory becomes unreachable.
        AppDomain.CurrentDomain.ProcessExit += KeepInputsAlive;
    }

    internal void Transfer()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
            AppDomain.CurrentDomain.ProcessExit -= KeepInputsAlive;
    }

    internal void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        try { _unload(); }
        finally
        {
            _files.Dispose();
            AppDomain.CurrentDomain.ProcessExit -= KeepInputsAlive;
        }
    }

    private void KeepInputsAlive(object? sender, EventArgs args)
    { GC.KeepAlive(_files); GC.KeepAlive(_unload); }
}

internal sealed record InstalledNativeSource(string ExtensionId, Guid InstallationJournalId, string ArchiveSha256,
    string ManifestSha256, string TreeSha256, string TargetPath, PhysicalObjectIdentity TargetIdentity);
internal sealed record InstalledNativeMapping(string Path, long BaseAddress)
{
    internal static string NormalizePath(string path)
    {
        // LoadLibrary preserves the extended filename spelling; authorization uses the original package path.
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length > 6 && char.IsAsciiLetter(path[4]) &&
            path[5] == ':' && path[6] == '\\') path = path[4..];
        return PhysicalPathPolicy.NormalizeSyntax(path);
    }

    internal bool Matches(InstalledNativeMapping other) => BaseAddress == other.BaseAddress &&
        StringComparer.OrdinalIgnoreCase.Equals(Path, other.Path);
}

internal sealed class InstalledNativeSlot
{
    private readonly object _gate = new();
    private Residency? _resident;

    internal void RequireSource(InstalledNativeSource source)
    {
        lock (_gate)
            if (_resident is { } current && current.Source != source) throw Restart();
    }

    internal bool Witnesses(string name, InstalledNativeMapping mapping)
    {
        lock (_gate) return _resident is { } resident && resident.Mappings.TryGetValue(name, out var original) && original.Matches(mapping);
    }

    internal void Retain(InstalledNativeSource source, ImmutableDictionary<string, InstalledNativeMapping> mappings,
        IDisposable files, Action unload)
    {
        if (mappings.IsEmpty) throw new IOException("extension_native_residency_empty");
        lock (_gate)
        {
            if (_resident is null) _resident = new(source, mappings, files, unload);
            else
            {
                if (_resident.Source != source || mappings.Any(pair => _resident.Mappings.TryGetValue(pair.Key, out var old) && !old.Matches(pair.Value)))
                    throw Restart();
                _resident.Mappings = _resident.Mappings.SetItems(mappings);
                unload(); files.Dispose();
            }
        }
    }

    internal void RequireNoResidency()
    {
        lock (_gate) if (_resident is not null) throw Restart();
    }

    [SupportedOSPlatform("windows")]
    internal static void RequireUnmappedTree(string targetPath)
    {
        var root = PhysicalPathPolicy.NormalizeSyntax(targetPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var process = Process.GetCurrentProcess();
        foreach (var module in process.Modules.Cast<ProcessModule>())
            if (InstalledNativeMapping.NormalizePath(module.FileName).StartsWith(root, StringComparison.OrdinalIgnoreCase) && !IsMappedManaged(process, module))
                throw Restart();
    }

    [SupportedOSPlatform("windows")]
    private static bool IsMappedManaged(Process process, ProcessModule module)
    {
        var bytes = new byte[Math.Min(4096, module.ModuleMemorySize)];
        if (bytes.Length < 256 || !ReadProcessMemory(process.Handle, module.BaseAddress, bytes, (nuint)bytes.Length, out var read) ||
            read != (nuint)bytes.Length || BinaryPrimitives.ReadUInt16LittleEndian(bytes) != 0x5a4d) return false;
        var pe = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0x3c));
        if (pe < 64 || pe > bytes.Length - 256 || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pe)) != 0x4550) return false;
        var optional = pe + 24;
        var magic = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(optional));
        var directory = magic switch { 0x20b => optional + 112, 0x10b => optional + 96, _ => -1 };
        return directory >= 0 && BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(directory + 14 * 8)) != 0;
    }

    private static IOException Restart() => new("extension_native_resident_restart_required");

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(nint process, nint address, [Out] byte[] buffer, nuint size, out nuint read);

    private sealed class Residency
    {
        internal InstalledNativeSource Source { get; }
        internal ImmutableDictionary<string, InstalledNativeMapping> Mappings { get; set; }
        private readonly IDisposable _files;
        private readonly Action _unload;
        internal Residency(InstalledNativeSource source, ImmutableDictionary<string, InstalledNativeMapping> mappings,
            IDisposable files, Action unload)
        {
            Source = source; Mappings = mappings; _files = files; _unload = unload;
            // Vendor references can outlive instance leases; retain the original input handles until this process exits.
            AppDomain.CurrentDomain.ProcessExit += KeepInputsAlive;
        }
        private void KeepInputsAlive(object? sender, EventArgs args)
        { GC.KeepAlive(_files); GC.KeepAlive(_unload); }
    }
}

internal static class InstalledNativeImports
{
    internal static ImmutableArray<string> Read(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var image = new PEReader(input);
        var header = image.PEHeaders.PEHeader ?? throw Invalid();
        if (image.HasMetadata || image.PEHeaders.CoffHeader.Machine != Machine.Amd64 ||
            (image.PEHeaders.CoffHeader.Characteristics & Characteristics.Dll) == 0 ||
            header.Magic != PEMagic.PE32Plus) throw Invalid();
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        ReadTable(header.ImportTableDirectory, 20, 12, delay: false);
        ReadTable(header.DelayImportTableDirectory, 32, 4, delay: true);
        return names.ToImmutableArray();

        void ReadTable(DirectoryEntry directory, int width, int nameOffset, bool delay)
        {
            if (directory.RelativeVirtualAddress == 0 && directory.Size == 0) return;
            if (directory.RelativeVirtualAddress <= 0 || directory.Size < width || directory.Size / width > 256)
                throw Invalid();
            var bytes = ReadRva(input, image.PEHeaders, directory.RelativeVirtualAddress, directory.Size, exact: true);
            var terminated = false;
            for (var offset = 0; offset + width <= bytes.Length; offset += width)
            {
                var descriptor = bytes.AsSpan(offset, width);
                if (descriptor.IndexOfAnyExcept((byte)0) < 0) { terminated = true; break; }
                if (delay && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(descriptor) != 1)
                    throw Invalid();
                var rva = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(descriptor[nameOffset..]);
                if (rva <= 0) throw Invalid();
                var nameBytes = ReadRva(input, image.PEHeaders, rva, 256, exact: false);
                var length = nameBytes.AsSpan().IndexOf((byte)0);
                if (length is < 5 or > 255) throw Invalid();
                var name = Encoding.ASCII.GetString(nameBytes.AsSpan(0, length));
                if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')))
                    throw Invalid();
                names.Add(name);
            }
            if (!terminated) throw Invalid();
        }
    }

    private static byte[] ReadRva(FileStream input, PEHeaders headers, int rva, int maximum, bool exact)
    {
        var sections = headers.SectionHeaders.Where(section => section.VirtualAddress >= 0 && rva >= section.VirtualAddress &&
            (long)rva < (long)section.VirtualAddress + Math.Max(section.VirtualSize, section.SizeOfRawData)).Take(2).ToArray();
        if (sections.Length != 1) throw Invalid();
        var section = sections[0];
        var relative = (long)rva - section.VirtualAddress;
        var available = section.SizeOfRawData - relative;
        if (available <= 0 || exact && maximum > available) throw Invalid();
        var count = checked((int)Math.Min(maximum, available));
        var offset = section.PointerToRawData + relative;
        if (offset < 0 || offset + count > input.Length) throw Invalid();
        // GetSectionData materializes the whole PE image; dependency discovery needs these bounded ranges only.
        var bytes = new byte[count];
        input.Position = offset; input.ReadExactly(bytes);
        return bytes;
    }

    private static IOException Invalid() => new("extension_native_image_invalid");
}
