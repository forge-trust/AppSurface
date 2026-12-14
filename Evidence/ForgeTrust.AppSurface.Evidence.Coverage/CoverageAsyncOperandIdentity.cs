using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Resolves module-local IL tokens against the metadata that gives them meaning.</summary>
internal sealed class CoverageAsyncOperandIdentity(MetadataReader metadata) : ISignatureTypeProvider<string, int>
{
    private const int MaximumMetadataDepth = 32;
    private static readonly IReadOnlyDictionary<ushort, OperandType> OperandTypes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(static field => field.FieldType == typeof(OpCode))
        .Select(static field => (OpCode)field.GetValue(null)!)
        .ToDictionary(static code => unchecked((ushort)code.Value), static code => code.OperandType);

    /// <summary>Encodes resolved operands and exception regions for the method fingerprint.</summary>
    /// <returns>The two fingerprint components, or null when the method body cannot be decoded.</returns>
    internal (string Operands, string ExceptionRegions)? Read(MethodDefinition kickoff, MethodDefinition moveNext,
        MethodBodyBlock body) =>
        body.GetILBytes() is { Length: > 0 } il ? ReadWithInstructionBytes(kickoff, moveNext, body, il) : null;

    /// <summary>Encodes supplied instruction bytes with a fixture method body for decoder tests.</summary>
    /// <returns>The two fingerprint components, or null when the supplied instructions cannot be decoded.</returns>
    internal (string Operands, string ExceptionRegions)? ReadWithInstructionBytes(MethodDefinition kickoff, MethodDefinition moveNext,
        MethodBodyBlock body, ReadOnlySpan<byte> il)
    {
        try
        {
            var shape = new StringBuilder();
            var assembly = metadata.GetAssemblyDefinition();
            Append(shape, Shape("assembly", metadata.GetString(assembly.Name), assembly.Version.ToString(),
                metadata.GetString(assembly.Culture), Convert.ToHexString(metadata.GetBlobBytes(assembly.PublicKey))));
            Append(shape, Signature(kickoff.DecodeSignature(this, 0)));
            Append(shape, Signature(moveNext.DecodeSignature(this, 0)));
            Append(shape, body.LocalVariablesInitialized ? "init" : "no-init");
            if (!body.LocalSignature.IsNil)
                Append(shape, Shape("locals", metadata.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(this, 0)));
            // Collect both components in clause order while preserving their positions in the fingerprint.
            var exceptionRegions = new StringBuilder();
            foreach (var region in body.ExceptionRegions)
            {
                if (!region.CatchType.IsNil)
                    Append(shape, Type(region.CatchType, 0));
                if (exceptionRegions.Length > 0)
                    exceptionRegions.Append(';');
                exceptionRegions.Append(CultureInfo.InvariantCulture,
                    $"{(int)region.Kind}:{region.TryOffset}:{region.TryLength}:{region.HandlerOffset}:{region.HandlerLength}:{region.FilterOffset}");
            }

            while (!il.IsEmpty)
            {
                ushort opcode = il[0];
                il = il[1..];
                if (opcode == 0xfe)
                {
                    if (il.IsEmpty) return null;
                    opcode = (ushort)(0xfe00 | il[0]);
                    il = il[1..];
                }
                if (!OperandTypes.TryGetValue(opcode, out var kind)) return null;
                var length = OperandLength(kind, il);
                if (length < 0 || length > il.Length) return null;
                Append(shape, opcode.ToString("X4", CultureInfo.InvariantCulture));
                if (kind is OperandType.InlineString or OperandType.InlineField or OperandType.InlineMethod
                    or OperandType.InlineType or OperandType.InlineTok or OperandType.InlineSig)
                {
                    var token = MetadataTokens.Handle(BinaryPrimitives.ReadInt32LittleEndian(il));
                    Append(shape, Operand(token, kind));
                }
                else if (length != 0)
                    Append(shape, Convert.ToHexString(il[..length]));
                il = il[length..];
            }
            return (shape.ToString(), exceptionRegions.ToString());
        }
        catch (Exception error) when (error is BadImageFormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static int OperandLength(OperandType kind, ReadOnlySpan<byte> data) => kind switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => SwitchLength(data),
        OperandType.InlineBrTarget or OperandType.InlineI or OperandType.ShortInlineR or OperandType.InlineField
            or OperandType.InlineMethod or OperandType.InlineSig or OperandType.InlineString
            or OperandType.InlineTok or OperandType.InlineType => 4,
        _ => -1
    };

    private static int SwitchLength(ReadOnlySpan<byte> data)
    {
        if (data.Length < sizeof(int)) return -1;
        var count = BinaryPrimitives.ReadInt32LittleEndian(data);
        return count >= 0 && count <= (data.Length - sizeof(int)) / sizeof(int) ? sizeof(int) * (count + 1) : -1;
    }

    private string Operand(Handle token, OperandType kind)
    {
        if (token.IsNil) throw new BadImageFormatException();
        return kind switch
        {
            OperandType.InlineString when token.Kind == HandleKind.UserString =>
                Shape("string", Convert.ToHexString(SHA256.HashData(
                    MemoryMarshal.AsBytes(metadata.GetUserString((UserStringHandle)token).AsSpan())))),
            OperandType.InlineSig when token.Kind == HandleKind.StandaloneSignature =>
                Signature(metadata.GetStandaloneSignature((StandaloneSignatureHandle)token).DecodeMethodSignature(this, 0)),
            OperandType.InlineType => Type((EntityHandle)token, 0),
            OperandType.InlineField => Member((EntityHandle)token, MemberReferenceKind.Field),
            OperandType.InlineMethod => Member((EntityHandle)token, MemberReferenceKind.Method),
            OperandType.InlineTok when token.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference
                or HandleKind.TypeSpecification => Type((EntityHandle)token, 0),
            OperandType.InlineTok => Member((EntityHandle)token, null),
            _ => throw new BadImageFormatException()
        };
    }

    private string Member(EntityHandle handle, MemberReferenceKind? required)
    {
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition when required is not MemberReferenceKind.Field:
                var method = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
                return Shape("method", Type(method.GetDeclaringType(), 0), metadata.GetString(method.Name),
                    Signature(method.DecodeSignature(this, 0)));
            case HandleKind.FieldDefinition when required is not MemberReferenceKind.Method:
                var field = metadata.GetFieldDefinition((FieldDefinitionHandle)handle);
                return Shape("field", Type(field.GetDeclaringType(), 0), metadata.GetString(field.Name), field.DecodeSignature(this, 0));
            case HandleKind.MemberReference:
                var reference = metadata.GetMemberReference((MemberReferenceHandle)handle);
                var kind = reference.GetKind();
                if (required is not null && kind != required) throw new BadImageFormatException();
                var parent = reference.Parent;
                var owner = parent.Kind switch
                {
                    HandleKind.MethodDefinition => Member(parent, MemberReferenceKind.Method),
                    HandleKind.ModuleReference => Scope(parent, 0),
                    _ => Type(parent, 0)
                };
                return kind == MemberReferenceKind.Method
                    ? Shape("method", owner, metadata.GetString(reference.Name), Signature(reference.DecodeMethodSignature(this, 0)))
                    : Shape("field", owner, metadata.GetString(reference.Name), reference.DecodeFieldSignature(this, 0));
            case HandleKind.MethodSpecification when required is not MemberReferenceKind.Field:
                var specification = metadata.GetMethodSpecification((MethodSpecificationHandle)handle);
                if (specification.Method.Kind is not (HandleKind.MethodDefinition or HandleKind.MemberReference))
                    throw new BadImageFormatException();
                return Shape("method-instance", Member(specification.Method, MemberReferenceKind.Method),
                    Shape("arguments", specification.DecodeSignature(this, 0)));
            default:
                throw new BadImageFormatException();
        }
    }

    private string Type(EntityHandle handle, int depth)
    {
        if (handle.IsNil || depth >= MaximumMetadataDepth) throw new BadImageFormatException();
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
                var def = metadata.GetTypeDefinition((TypeDefinitionHandle)handle);
                var declaring = def.GetDeclaringType();
                var owner = declaring.IsNil ? "local" : Type(declaring, depth + 1);
                return Shape("type", owner, metadata.GetString(def.Namespace), metadata.GetString(def.Name));
            case HandleKind.TypeReference:
                var reference = metadata.GetTypeReference((TypeReferenceHandle)handle);
                return Shape("type", Scope(reference.ResolutionScope, depth + 1),
                    metadata.GetString(reference.Namespace), metadata.GetString(reference.Name));
            case HandleKind.TypeSpecification:
                return metadata.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, depth + 1);
            default:
                throw new BadImageFormatException();
        }
    }

    private string Scope(EntityHandle handle, int depth)
    {
        switch (handle.Kind)
        {
            case HandleKind.ModuleDefinition:
                return "local";
            case HandleKind.ModuleReference:
                return Shape("module", metadata.GetString(metadata.GetModuleReference((ModuleReferenceHandle)handle).Name));
            case HandleKind.AssemblyReference:
                var assembly = metadata.GetAssemblyReference((AssemblyReferenceHandle)handle);
                return Shape("assembly", metadata.GetString(assembly.Name), assembly.Version.ToString(),
                    metadata.GetString(assembly.Culture), Convert.ToHexString(metadata.GetBlobBytes(assembly.PublicKeyOrToken)),
                    FormattableString.Invariant($"{(int)assembly.Flags}"));
            case HandleKind.TypeReference:
                return Type(handle, depth);
            default:
                throw new BadImageFormatException();
        }
    }

    private static string Signature(MethodSignature<string> method) =>
        Shape("signature", FormattableString.Invariant($"{method.Header.RawValue}:{method.GenericParameterCount}:{method.RequiredParameterCount}"),
            method.ReturnType, Shape("parameters", method.ParameterTypes));

    private static void Append(StringBuilder builder, string value) =>
        builder.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);

    private static string Shape(string name, params string[] parts) => Shape(name, (IEnumerable<string>)parts);

    private static string Shape(string name, IEnumerable<string> parts)
    {
        var result = new StringBuilder();
        Append(result, name);
        foreach (var part in parts) Append(result, part);
        return result.ToString();
    }

    public string GetArrayType(string elementType, ArrayShape shape) =>
        Shape("array", elementType, FormattableString.Invariant($"{shape.Rank}"),
            string.Join(",", shape.Sizes.Select(static size => size.ToString(CultureInfo.InvariantCulture))),
            string.Join(",", shape.LowerBounds.Select(static bound => bound.ToString(CultureInfo.InvariantCulture))));

    public string GetByReferenceType(string elementType) => Shape("byref", elementType);
    public string GetFunctionPointerType(MethodSignature<string> signature) => Shape("pointer", Signature(signature));
    public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
        Shape("type-instance", genericType, Shape("arguments", typeArguments));
    public string GetGenericMethodParameter(int genericContext, int index) => FormattableString.Invariant($"method-arg:{index}");
    public string GetGenericTypeParameter(int genericContext, int index) => FormattableString.Invariant($"type-arg:{index}");
    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) =>
        Shape(isRequired ? "required-modifier" : "optional-modifier", modifier, unmodifiedType);
    public string GetPinnedType(string elementType) => Shape("pinned", elementType);
    public string GetPointerType(string elementType) => Shape("unmanaged-pointer", elementType);
    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
    public string GetSZArrayType(string elementType) => Shape("vector", elementType);
    public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
        Shape("type-encoding", FormattableString.Invariant($"{rawTypeKind}"), Type(handle, 0));
    public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
        Shape("type-encoding", FormattableString.Invariant($"{rawTypeKind}"), Type(handle, 0));
    public string GetTypeFromSpecification(MetadataReader reader, int genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
        Shape("type-encoding", FormattableString.Invariant($"{rawTypeKind}"), Type(handle, genericContext));
}
