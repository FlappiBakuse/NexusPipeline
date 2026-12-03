using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed class PublicSdkSurface
{
    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly MetadataReader _reader;
    private readonly PublicSdkSignatures _signatures;
    private PublicSdkSurface(MetadataReader reader) { _reader = reader; _signatures = new(reader); }

    internal static string Read(string path)
    {
        using var input = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
        return Read(input);
    }

    internal static string Read(Stream input)
    {
        if (input.Length is < 1 or > 33554432) throw new IOException("sdk_api_assembly_size_invalid");
        using var pe = new PEReader(input, PEStreamOptions.LeaveOpen);
        var reader = pe.GetMetadataReader();
        var assembly = reader.GetAssemblyDefinition();
        if (reader.GetString(assembly.Name) != "NexusPipeline.Extensibility" || reader.TypeDefinitions.Count > 4096)
            throw new IOException("sdk_api_assembly_unbound");
        if (reader.ExportedTypes.Count != 0) throw new IOException("sdk_api_type_forwarding_unreviewed");
        var model = new PublicSdkSurface(reader);
        var declarations = reader.TypeDefinitions.Where(model.Visible).Select(model.Describe)
            .OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        var assemblyId = reader.GetString(assembly.Name) + ",Version=" + assembly.Version + ",Culture=" +
            reader.GetString(assembly.Culture) + ",PublicKey=" +
            (assembly.PublicKey.IsNil ? "" : Convert.ToHexStringLower(reader.GetBlobBytes(assembly.PublicKey)));
        var text = FormatDocument(assemblyId, declarations);
        if (text.Length > 4194304) throw new IOException("sdk_api_surface_limit");
        return text;
    }

    internal static void Verify(string assembly, string descriptor)
    {
        using var expected = JsonDocument.Parse(File.ReadAllBytes(descriptor));
        using var actual = JsonDocument.Parse(Read(assembly));
        if (!JsonElement.DeepEquals(expected.RootElement, actual.RootElement))
            throw new IOException("sdk_public_api_descriptor_changed");
    }

    private static string FormatDocument(string assembly, TypeSurface[] declarations)
    {
        var sb = new StringBuilder(declarations.Length * 1024);
        sb.Append("{\n");
        sb.Append("  \"format\": \"nexus.sdk.dotnet-public-api\",\n");
        sb.Append("  \"version\": 1,\n");
        sb.Append("  \"assembly\": ").Append(JsonSerializer.Serialize(assembly, Compact)).Append(",\n");
        sb.Append("  \"declarations\": [\n");
        for (var i = 0; i < declarations.Length; i++)
        {
            var type = declarations[i];
            sb.Append("    {\n");
            sb.Append("      \"name\": ").Append(JsonSerializer.Serialize(type.Name, Compact)).Append(",\n");
            sb.Append("      \"attributes\": ").Append(type.Attributes);
            if (type.BaseType is not null)
                sb.Append(",\n      \"baseType\": ").Append(JsonSerializer.Serialize(type.BaseType, Compact));
            if (type.Size is not null)
                sb.Append(",\n      \"size\": ").Append(type.Size.Value);
            if (type.Packing is not null)
                sb.Append(",\n      \"packing\": ").Append(type.Packing.Value);
            if (type.Interfaces.Length > 0)
            {
                sb.Append(",\n      \"interfaces\": [\n");
                for (var j = 0; j < type.Interfaces.Length; j++)
                    sb.Append("        ").Append(type.Interfaces[j]).Append(j + 1 < type.Interfaces.Length ? ",\n" : "\n");
                sb.Append("      ]");
            }
            if (type.Generic.Length > 0)
            {
                sb.Append(",\n      \"generic\": [\n");
                for (var j = 0; j < type.Generic.Length; j++)
                    sb.Append("        ").Append(type.Generic[j]).Append(j + 1 < type.Generic.Length ? ",\n" : "\n");
                sb.Append("      ]");
            }
            if (type.Custom.Length > 0)
            {
                sb.Append(",\n      \"custom\": [\n");
                for (var j = 0; j < type.Custom.Length; j++)
                    sb.Append("        ").Append(JsonSerializer.Serialize(type.Custom[j], Compact))
                        .Append(j + 1 < type.Custom.Length ? ",\n" : "\n");
                sb.Append("      ]");
            }
            if (type.Members.Length > 0)
            {
                sb.Append(",\n      \"members\": [\n");
                for (var j = 0; j < type.Members.Length; j++)
                    sb.Append("        ").Append(type.Members[j]).Append(j + 1 < type.Members.Length ? ",\n" : "\n");
                sb.Append("      ]");
            }
            sb.Append("\n    }").Append(i + 1 < declarations.Length ? ",\n" : "\n");
        }
        sb.Append("  ]\n}\n");
        return sb.ToString();
    }

    private bool Visible(TypeDefinitionHandle handle)
    {
        var value = _reader.GetTypeDefinition(handle);
        var access = value.Attributes & TypeAttributes.VisibilityMask;
        return access == TypeAttributes.Public || access is TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or
            TypeAttributes.NestedFamORAssem && Visible(value.GetDeclaringType());
    }

    private static bool Visible(MethodAttributes value) =>
        (value & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;
    private static bool Visible(FieldAttributes value) =>
        (value & FieldAttributes.FieldAccessMask) is FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem;
    private static string? NonEmpty(string value) => value.Length == 0 ? null : value;
    private static T[]? NonEmpty<T>(T[] value) => value.Length == 0 ? null : value;

    private TypeSurface Describe(TypeDefinitionHandle handle)
    {
        var value = _reader.GetTypeDefinition(handle);
        var name = _signatures.Type(handle);
        var methods = value.GetMethods().Where(item => Visible(_reader.GetMethodDefinition(item).Attributes)).ToHashSet();
        var members = new List<string>();
        var layoutRelevant = (value.Attributes & TypeAttributes.LayoutMask) is TypeAttributes.SequentialLayout or TypeAttributes.ExplicitLayout;
        var sequential = (value.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.SequentialLayout;
        var fieldIndex = 0;
        foreach (var fieldHandle in value.GetFields())
        {
            var field = _reader.GetFieldDefinition(fieldHandle);
            var instanceField = (field.Attributes & FieldAttributes.Static) == 0;
            var index = instanceField ? fieldIndex++ : -1;
            var publicField = Visible(field.Attributes);
            if (!publicField && (!layoutRelevant || (field.Attributes & FieldAttributes.Static) != 0)) continue;
            var fieldName = publicField ? _reader.GetString(field.Name) : "<layout-storage>";
            var constant = name == "NexusPipeline.Extensibility.SdkIdentity" && fieldName == "ContractFingerprint"
                ? "<public-compatibility-identity>" : Constant(field.GetDefaultValue());
            var offset = field.GetOffset();
            var layoutIndex = sequential && instanceField ? index : -1;
            members.Add(JsonSerializer.Serialize(new
            {
                kind = "field",
                name = fieldName,
                attributes = (int)field.Attributes,
                signature = field.DecodeSignature(_signatures, null),
                constant = NonEmpty(constant),
                offset = offset == -1 ? (int?)null : offset,
                layoutIndex = layoutIndex == -1 ? (int?)null : layoutIndex,
                marshal = NonEmpty(Blob(field.GetMarshallingDescriptor())),
                custom = NonEmpty(Attributes(field.GetCustomAttributes()))
            }, Compact));
        }
        foreach (var methodHandle in methods)
        {
            var method = _reader.GetMethodDefinition(methodHandle);
            if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0) throw new IOException("sdk_api_native_import_unreviewed");
            var impl = (int)(method.ImplAttributes &
                (MethodImplAttributes.CodeTypeMask | MethodImplAttributes.ManagedMask | MethodImplAttributes.PreserveSig));
            var parameters = method.GetParameters().Select(parameterHandle =>
            {
                var parameter = _reader.GetParameter(parameterHandle);
                var pAttr = (int)parameter.Attributes;
                return new
                {
                    index = parameter.SequenceNumber,
                    name = NonEmpty(_reader.GetString(parameter.Name)),
                    attributes = pAttr == 0 ? (int?)null : pAttr,
                    constant = NonEmpty(Constant(parameter.GetDefaultValue())),
                    marshal = NonEmpty(Blob(parameter.GetMarshallingDescriptor())),
                    custom = NonEmpty(Attributes(parameter.GetCustomAttributes()))
                };
            }).OrderBy(item => item.index).ToArray();
            var generic = GenericObjects(method.GetGenericParameters());
            members.Add(JsonSerializer.Serialize(new
            {
                kind = "method",
                name = _reader.GetString(method.Name),
                attributes = (int)method.Attributes,
                impl = impl == 0 ? (int?)null : impl,
                signature = PublicSdkSignatures.Method(method.DecodeSignature(_signatures, null)),
                generic = NonEmpty(generic),
                custom = NonEmpty(Attributes(method.GetCustomAttributes())),
                parameters = NonEmpty(parameters)
            }, Compact));
        }
        foreach (var propertyHandle in value.GetProperties())
        {
            var property = _reader.GetPropertyDefinition(propertyHandle); var accessors = property.GetAccessors();
            if (!methods.Contains(accessors.Getter) && !methods.Contains(accessors.Setter)) continue;
            members.Add(JsonSerializer.Serialize(new
            {
                kind = "property",
                name = _reader.GetString(property.Name),
                attributes = (int)property.Attributes,
                signature = PublicSdkSignatures.Method(property.DecodeSignature(_signatures, null)),
                getter = NonEmpty(Accessor(accessors.Getter, methods)),
                setter = NonEmpty(Accessor(accessors.Setter, methods)),
                constant = NonEmpty(Constant(property.GetDefaultValue())),
                custom = NonEmpty(Attributes(property.GetCustomAttributes()))
            }, Compact));
        }
        foreach (var eventHandle in value.GetEvents())
        {
            var item = _reader.GetEventDefinition(eventHandle); var accessors = item.GetAccessors();
            if (!methods.Contains(accessors.Adder) && !methods.Contains(accessors.Remover)) continue;
            members.Add(JsonSerializer.Serialize(new
            {
                kind = "event",
                name = _reader.GetString(item.Name),
                attributes = (int)item.Attributes,
                type = _signatures.Type(item.Type),
                add = NonEmpty(Accessor(accessors.Adder, methods)),
                remove = NonEmpty(Accessor(accessors.Remover, methods)),
                raise = NonEmpty(Accessor(accessors.Raiser, methods)),
                custom = NonEmpty(Attributes(item.GetCustomAttributes()))
            }, Compact));
        }
        if (members.Count > 65536) throw new IOException("sdk_api_member_limit");
        var layout = value.GetLayout();
        return new(
            name,
            (int)value.Attributes,
            NonEmpty(_signatures.Type(value.BaseType)),
            layout.Size == 0 ? null : layout.Size,
            layout.PackingSize == 0 ? null : layout.PackingSize,
            value.GetInterfaceImplementations().Select(item =>
            {
                var contract = _reader.GetInterfaceImplementation(item);
                return JsonSerializer.Serialize(new
                {
                    type = _signatures.Type(contract.Interface),
                    custom = NonEmpty(Attributes(contract.GetCustomAttributes()))
                }, Compact);
            }).Order(StringComparer.Ordinal).ToArray(),
            GenericJson(value.GetGenericParameters()),
            Attributes(value.GetCustomAttributes()),
            members.Order(StringComparer.Ordinal).ToArray());
    }

    private string Accessor(MethodDefinitionHandle handle, HashSet<MethodDefinitionHandle> visible) => !visible.Contains(handle) ? "" :
        _reader.GetString(_reader.GetMethodDefinition(handle).Name) + ":" +
            PublicSdkSignatures.Method(_reader.GetMethodDefinition(handle).DecodeSignature(_signatures, null));

    private GenericSurface[] GenericObjects(GenericParameterHandleCollection handles) => handles.Select(handle =>
    {
        var value = _reader.GetGenericParameter(handle);
        var attr = (int)value.Attributes;
        var constraints = value.GetConstraints().Select(item =>
        {
            var constraint = _reader.GetGenericParameterConstraint(item);
            return new ConstraintSurface(_signatures.Type(constraint.Type), NonEmpty(Attributes(constraint.GetCustomAttributes())));
        }).OrderBy(item => JsonSerializer.Serialize(item, Compact), StringComparer.Ordinal).ToArray();
        return new GenericSurface(value.Index, _reader.GetString(value.Name), attr == 0 ? null : attr,
            NonEmpty(constraints), NonEmpty(Attributes(value.GetCustomAttributes())));
    }).OrderBy(item => JsonSerializer.Serialize(item, Compact), StringComparer.Ordinal).ToArray();

    private string[] GenericJson(GenericParameterHandleCollection handles) =>
        GenericObjects(handles).Select(item => JsonSerializer.Serialize(item, Compact)).ToArray();

    private string Constant(ConstantHandle handle)
    {
        if (handle.IsNil) return "";
        var value = _reader.GetConstant(handle);
        return value.TypeCode + ":" + Blob(value.Value);
    }
    private string Blob(BlobHandle handle) => handle.IsNil ? "" : Convert.ToHexStringLower(_reader.GetBlobBytes(handle));
    private string[] Attributes(CustomAttributeHandleCollection handles) => handles.Select(handle =>
    {
        var value = _reader.GetCustomAttribute(handle);
        string type, signature;
        if (value.Constructor.Kind == HandleKind.MemberReference)
        {
            var constructor = _reader.GetMemberReference((MemberReferenceHandle)value.Constructor);
            type = _signatures.Type(constructor.Parent);
            signature = PublicSdkSignatures.Method(constructor.DecodeMethodSignature(_signatures, null));
        }
        else if (value.Constructor.Kind == HandleKind.MethodDefinition)
        {
            var constructor = _reader.GetMethodDefinition((MethodDefinitionHandle)value.Constructor);
            type = _signatures.Type(constructor.GetDeclaringType());
            signature = PublicSdkSignatures.Method(constructor.DecodeSignature(_signatures, null));
        }
        else throw new BadImageFormatException("sdk_api_attribute_constructor_invalid");
        if (type.EndsWith("System.Runtime.CompilerServices.CompilerGeneratedAttribute", StringComparison.Ordinal) ||
            type.EndsWith("System.Diagnostics.DebuggerBrowsableAttribute", StringComparison.Ordinal) ||
            type.EndsWith("System.Diagnostics.DebuggerStepThroughAttribute", StringComparison.Ordinal) ||
            type.EndsWith("System.CodeDom.Compiler.GeneratedCodeAttribute", StringComparison.Ordinal))
            return null;
        return type + ":" + signature + ":" + Blob(value.Value);
    }).Where(value => value is not null).Select(value => value!).Order(StringComparer.Ordinal).ToArray();

    private sealed record ConstraintSurface(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("custom")] string[]? Custom);

    private sealed record GenericSurface(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("attributes")] int? Attributes,
        [property: JsonPropertyName("constraints")] ConstraintSurface[]? Constraints,
        [property: JsonPropertyName("custom")] string[]? Custom);

    private sealed record TypeSurface(string Name, int Attributes, string? BaseType, int? Size, int? Packing,
        string[] Interfaces, string[] Generic, string[] Custom, string[] Members);
}

internal sealed class PublicSdkSignatures(MetadataReader reader) : ISignatureTypeProvider<string, object?>
{
    internal string Type(EntityHandle handle) => handle.Kind switch
    {
        _ when handle.IsNil => "",
        HandleKind.TypeDefinition => GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
        HandleKind.TypeReference => GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
        HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, null),
        _ => throw new BadImageFormatException("sdk_api_type_handle_invalid")
    };

    internal static string Method(MethodSignature<string> value) =>
        value.Header.RawValue + ":" + value.GenericParameterCount + ":" + value.RequiredParameterCount + ":" +
        value.ReturnType + "(" + string.Join(",", value.ParameterTypes) + ")";

    public string GetArrayType(string elementType, ArrayShape shape) =>
        elementType + "[" + shape.Rank + ";" + string.Join(",", shape.Sizes) + ";" + string.Join(",", shape.LowerBounds) + "]";
    public string GetByReferenceType(string elementType) => elementType + "&";
    public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr:" + Method(signature);
    public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
        genericType + "<" + string.Join(",", typeArguments) + ">";
    public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;
    public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;
    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) =>
        (isRequired ? "modreq(" : "modopt(") + modifier + ")" + unmodifiedType;
    public string GetPinnedType(string elementType) => "pinned:" + elementType;
    public string GetPointerType(string elementType) => elementType + "*";
    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
    public string GetSZArrayType(string elementType) => elementType + "[]";
    public string GetTypeFromDefinition(MetadataReader metadata, TypeDefinitionHandle handle, byte rawTypeKind)
    {
        var value = metadata.GetTypeDefinition(handle);
        return value.GetDeclaringType().IsNil ? Join(metadata.GetString(value.Namespace), metadata.GetString(value.Name)) :
            GetTypeFromDefinition(metadata, value.GetDeclaringType(), rawTypeKind) + "+" + metadata.GetString(value.Name);
    }
    public string GetTypeFromReference(MetadataReader metadata, TypeReferenceHandle handle, byte rawTypeKind)
    {
        var value = metadata.GetTypeReference(handle);
        if (value.ResolutionScope.Kind == HandleKind.TypeReference)
            return GetTypeFromReference(metadata, (TypeReferenceHandle)value.ResolutionScope, rawTypeKind) + "+" + metadata.GetString(value.Name);
        var assembly = value.ResolutionScope.Kind == HandleKind.AssemblyReference ?
            metadata.GetString(metadata.GetAssemblyReference((AssemblyReferenceHandle)value.ResolutionScope).Name) : "";
        return "[" + assembly + "]" + Join(metadata.GetString(value.Namespace), metadata.GetString(value.Name));
    }
    public string GetTypeFromSpecification(MetadataReader metadata, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
        metadata.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    private static string Join(string space, string name) => space.Length == 0 ? name : space + "." + name;
}
