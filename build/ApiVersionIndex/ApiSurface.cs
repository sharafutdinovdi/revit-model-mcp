using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

/// <summary>One public type or member of a single Revit year.</summary>
/// <param name="Shape">Everything callers depend on that the documentation ID leaves out: return type, accessors, static and out.</param>
internal sealed record ApiEntry(string Shape, bool Obsolete);

internal sealed class ApiType(ApiEntry entry, IReadOnlyList<string> bases)
{
    public ApiEntry Entry { get; } = entry;

    /// <summary>Documentation names of the base type, then of the interfaces when this type is an interface.</summary>
    public IReadOnlyList<string> Bases { get; } = bases;

    /// <summary>Declared members by documentation ID without the type name, for example <c>M:Create(System.Int32)</c>.</summary>
    public Dictionary<string, ApiEntry> Members { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Reads the public API of one Revit year from assembly metadata. Nothing is loaded for execution.
/// Names follow the C# documentation ID format, so they match Roslyn symbols.
/// </summary>
internal sealed class ApiSurface
{
    /// <summary>Public types by documentation name, plus non-public ones that public types inherit from.</summary>
    public Dictionary<string, ApiType> Types { get; } = new(StringComparer.Ordinal);

    public HashSet<string> PublicTypes { get; } = new(StringComparer.Ordinal);

    public static ApiSurface Read(IEnumerable<string> assemblies)
    {
        var surface = new ApiSurface();
        foreach (var path in assemblies)
        {
            using var stream = File.OpenRead(path);
            using var image = new PEReader(stream);
            surface.Add(image.GetMetadataReader());
        }
        return surface;
    }

    /// <summary>Finds a member on the type or on what it inherits, the way a C# call binds.</summary>
    public ApiEntry? Find(string type, string member)
    {
        if (!Types.TryGetValue(type, out var declaring)) return null;
        if (declaring.Members.TryGetValue(member, out var entry)) return entry;
        // Constructors are never inherited.
        if (member.StartsWith("M:#", StringComparison.Ordinal)) return null;
        return declaring.Bases.Select(item => Find(item, member)).FirstOrDefault(item => item is not null);
    }

    private void Add(MetadataReader reader)
    {
        var names = new TypeNames(reader);
        foreach (var handle in reader.TypeDefinitions)
        {
            var definition = reader.GetTypeDefinition(handle);
            var name = names.Definition(handle);
            if (name.Contains('<') || name.Contains('$')) continue;
            var isPublic = IsPublic(reader, definition);
            var isInterface = (definition.Attributes & TypeAttributes.Interface) != 0;
            var bases = new List<string>();
            if (!definition.BaseType.IsNil) bases.Add(names.Open(definition.BaseType));
            if (isInterface)
                bases.AddRange(definition.GetInterfaceImplementations().Select(item => names.Open(reader.GetInterfaceImplementation(item).Interface)));
            var baseName = bases.FirstOrDefault();
            var kind = isInterface ? "interface" : baseName switch
            {
                "System.Enum" => "enum",
                "System.ValueType" => "struct",
                "System.MulticastDelegate" => "delegate",
                _ => (definition.Attributes & (TypeAttributes.Abstract | TypeAttributes.Sealed)) == (TypeAttributes.Abstract | TypeAttributes.Sealed)
                    ? "static class" : "class"
            };
            var type = new ApiType(new ApiEntry(kind, IsObsolete(reader, definition.GetCustomAttributes())), bases);
            if (!Types.TryAdd(name, type)) continue;
            if (isPublic) PublicTypes.Add(name);
            AddMembers(reader, definition, type, kind == "enum");
        }
    }

    private static void AddMembers(MetadataReader reader, TypeDefinition definition, ApiType type, bool isEnum)
    {
        var decoder = new TypeNames(reader);
        var accessors = new HashSet<MethodDefinitionHandle>();
        foreach (var handle in definition.GetProperties())
        {
            var property = reader.GetPropertyDefinition(handle);
            var pair = property.GetAccessors();
            accessors.Add(pair.Getter);
            accessors.Add(pair.Setter);
            var readable = IsPublic(reader, pair.Getter);
            var writable = IsPublic(reader, pair.Setter);
            if (!readable && !writable) continue;
            var signature = property.DecodeSignature(decoder, null);
            var isStatic = !signature.Header.IsInstance;
            type.Members["P:" + MemberName(reader.GetString(property.Name)) + Parameters(signature.ParameterTypes)] = new ApiEntry(
                (isStatic ? "static " : "") + signature.ReturnType + " {" + (readable ? " get;" : "") + (writable ? " set;" : "") + " }",
                IsObsolete(reader, property.GetCustomAttributes()));
        }
        foreach (var handle in definition.GetEvents())
        {
            var item = reader.GetEventDefinition(handle);
            var pair = item.GetAccessors();
            accessors.Add(pair.Adder);
            accessors.Add(pair.Remover);
            accessors.Add(pair.Raiser);
            if (IsPublic(reader, pair.Adder))
                type.Members["E:" + reader.GetString(item.Name)] = new ApiEntry(decoder.Open(item.Type), IsObsolete(reader, item.GetCustomAttributes()));
        }
        foreach (var handle in definition.GetFields())
        {
            var field = reader.GetFieldDefinition(handle);
            if ((field.Attributes & FieldAttributes.FieldAccessMask) != FieldAttributes.Public ||
                (field.Attributes & FieldAttributes.SpecialName) != 0) continue;
            var isStatic = (field.Attributes & FieldAttributes.Static) != 0;
            type.Members["F:" + reader.GetString(field.Name)] = new ApiEntry(
                isEnum ? "" : (isStatic ? "static " : "") + field.DecodeSignature(decoder, null), IsObsolete(reader, field.GetCustomAttributes()));
        }
        foreach (var handle in definition.GetMethods())
        {
            if (accessors.Contains(handle) || !IsPublic(reader, handle)) continue;
            var method = reader.GetMethodDefinition(handle);
            var name = reader.GetString(method.Name);
            if (name == ".cctor") continue;
            var signature = method.DecodeSignature(decoder, null);
            var arity = method.GetGenericParameters().Count;
            var id = "M:" + MemberName(name) + (arity > 0 ? "``" + arity : "") + Parameters(signature.ParameterTypes) +
                (name is "op_Implicit" or "op_Explicit" ? "~" + signature.ReturnType : "");
            var outs = method.GetParameters().Select(reader.GetParameter)
                .Where(item => (item.Attributes & (ParameterAttributes.Out | ParameterAttributes.In)) == ParameterAttributes.Out &&
                    item.SequenceNumber > 0 && signature.ParameterTypes[item.SequenceNumber - 1].EndsWith('@'))
                .Select(item => item.SequenceNumber).Order().ToArray();
            type.Members[id] = new ApiEntry(((method.Attributes & MethodAttributes.Static) != 0 ? "static " : "") + signature.ReturnType +
                (outs.Length > 0 ? " out:" + string.Join(",", outs) : ""), IsObsolete(reader, method.GetCustomAttributes()));
        }
    }

    private static string MemberName(string name) => name.Replace('.', '#').Replace('<', '{').Replace('>', '}').Replace(',', '@');

    private static string Parameters(ImmutableArray<string> types) => types.Length == 0 ? "" : "(" + string.Join(",", types) + ")";

    private static bool IsPublic(MetadataReader reader, MethodDefinitionHandle handle) => !handle.IsNil &&
        (reader.GetMethodDefinition(handle).Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public;

    private static bool IsPublic(MetadataReader reader, TypeDefinition definition)
    {
        var visibility = definition.Attributes & TypeAttributes.VisibilityMask;
        return visibility == TypeAttributes.Public || visibility == TypeAttributes.NestedPublic &&
            IsPublic(reader, reader.GetTypeDefinition(definition.GetDeclaringType()));
    }

    private static bool IsObsolete(MetadataReader reader, CustomAttributeHandleCollection attributes)
    {
        foreach (var handle in attributes)
        {
            var constructor = reader.GetCustomAttribute(handle).Constructor;
            if (constructor.Kind != HandleKind.MemberReference) continue;
            var parent = reader.GetMemberReference((MemberReferenceHandle)constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference) continue;
            var type = reader.GetTypeReference((TypeReferenceHandle)parent);
            if (reader.StringComparer.Equals(type.Name, "ObsoleteAttribute") && reader.StringComparer.Equals(type.Namespace, "System")) return true;
        }
        return false;
    }
}

/// <summary>Writes type names the way C# documentation IDs do.</summary>
internal sealed class TypeNames(MetadataReader metadata) : ISignatureTypeProvider<string, object?>
{
    public string Definition(TypeDefinitionHandle handle)
    {
        var definition = metadata.GetTypeDefinition(handle);
        var name = metadata.GetString(definition.Name);
        if (!definition.GetDeclaringType().IsNil) return Definition(definition.GetDeclaringType()) + "." + name;
        return definition.Namespace.IsNil ? name : metadata.GetString(definition.Namespace) + "." + name;
    }

    private string Reference(TypeReferenceHandle handle)
    {
        var reference = metadata.GetTypeReference(handle);
        var name = metadata.GetString(reference.Name);
        if (reference.ResolutionScope.Kind == HandleKind.TypeReference) return Reference((TypeReferenceHandle)reference.ResolutionScope) + "." + name;
        return reference.Namespace.IsNil ? name : metadata.GetString(reference.Namespace) + "." + name;
    }

    /// <summary>The generic definition behind a type handle, such as <c>System.Collections.Generic.IList`1</c>.</summary>
    public string Open(EntityHandle handle)
    {
        if (handle.IsNil) return "";
        if (handle.Kind == HandleKind.TypeDefinition) return Definition((TypeDefinitionHandle)handle);
        if (handle.Kind == HandleKind.TypeReference) return Reference((TypeReferenceHandle)handle);
        var blob = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
        if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return "";
        blob.ReadCompressedInteger();
        return Open(blob.ReadTypeHandle());
    }

    public string GetGenericInstantiation(string genericType, ImmutableArray<string> arguments)
    {
        var tick = genericType.LastIndexOf('`');
        return (tick < 0 ? genericType : genericType[..tick]) + "{" + string.Join(",", arguments) + "}";
    }

    public string GetArrayType(string elementType, ArrayShape shape) =>
        elementType + "[" + string.Join(",", Enumerable.Repeat("0:", shape.Rank)) + "]";

    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => "System." + typeCode;
    public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => Definition(handle);
    public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => Reference(handle);
    public string GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind) =>
        reader.GetTypeSpecification(handle).DecodeSignature(this, context);
    public string GetByReferenceType(string elementType) => elementType + "@";
    public string GetPointerType(string elementType) => elementType + "*";
    public string GetSZArrayType(string elementType) => elementType + "[]";
    public string GetPinnedType(string elementType) => elementType;
    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
    public string GetGenericTypeParameter(object? context, int index) => "`" + index;
    public string GetGenericMethodParameter(object? context, int index) => "``" + index;
    public string GetFunctionPointerType(MethodSignature<string> signature) => "=FUNC:" + signature.ReturnType;
}
