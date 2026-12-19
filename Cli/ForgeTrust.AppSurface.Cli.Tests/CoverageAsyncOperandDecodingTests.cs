using System.Buffers.Binary;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageAsyncOperandDecodingTests
{
    [Theory]
    [InlineData(new byte[] { 0xfe })] // Truncated two-byte opcode.
    [InlineData(new byte[] { 0x24 })] // Unassigned opcode.
    [InlineData(new byte[] { 0x2b })] // Short branch with no offset.
    [InlineData(new byte[] { 0x45, 0, 0, 0 })] // Switch with a truncated count.
    [InlineData(new byte[] { 0x45, 0xff, 0xff, 0xff, 0xff })] // Negative switch count.
    [InlineData(new byte[] { 0x45, 1, 0, 0, 0 })] // Switch with a missing destination.
    [InlineData(new byte[] { 0x72, 0, 0, 0, 0 })] // Null string token.
    public void BodyWithMalformedInstructionHasNoIdentity(byte[] il)
    {
        Assert.Null(ReadFixture(il));
    }

    [Theory]
    [InlineData(0x72)] // ldstr expects a user string.
    [InlineData(0x28)] // call expects a method.
    [InlineData(0x29)] // calli expects a standalone signature.
    [InlineData(0x7e)] // ldsfld expects a field.
    [InlineData(0x74)] // castclass expects a type.
    [InlineData(0xd0)] // ldtoken accepts a type or member.
    public void MetadataTokenOfTheWrongKindCannotQualifyAnOperand(byte opcode)
    {
        // This token is valid in the input module. Its kind is incompatible with each instruction.
        Assert.Null(ReadFixture(WithToken(opcode, MetadataTokens.GetToken(MetadataTokens.AssemblyReferenceHandle(1)))));
    }

    [Theory]
    [InlineData(new byte[] { 0xfe, 0x0c, 1, 0 }, new byte[] { 0xfe, 0x0c, 2, 0 })]
    [InlineData(new byte[] { 0x20, 1, 0, 0, 0 }, new byte[] { 0x20, 2, 0, 0, 0 })] // ldc.i4 uses a raw four-byte value.
    [InlineData(new byte[] { 0x21, 1, 0, 0, 0, 0, 0, 0, 0 }, new byte[] { 0x21, 2, 0, 0, 0, 0, 0, 0, 0 })]
    [InlineData(new byte[] { 0x45, 1, 0, 0, 0, 1, 0, 0, 0 }, new byte[] { 0x45, 1, 0, 0, 0, 2, 0, 0, 0 })]
    public void OperandValueChangesTheIdentityOfAWellFormedInstruction(byte[] first, byte[] second)
    {
        // The decoder works on each encoded instruction; this test never executes the IL.
        var left = ReadFixture(first);
        var right = ReadFixture(second);

        Assert.NotNull(left);
        Assert.NotNull(right);
        Assert.NotEqual(left, right);
    }

    [Theory]
    [InlineData(nameof(LiteralOne), nameof(LiteralTwo))]
    [InlineData(nameof(LoadFirstType), nameof(LoadSecondType))]
    [InlineData(nameof(LoadFirstGenericField), nameof(LoadSecondGenericField))]
    [InlineData(nameof(CallFirstGenericMethod), nameof(CallSecondGenericMethod))]
    public void CompiledOperandsWithDifferentMetadataMeaningsCannotShareAnIdentity(string first, string second)
    {
        var left = ReadFixture(methodName: first);
        var right = ReadFixture(methodName: second);

        Assert.NotNull(left);
        Assert.NotNull(right);
        Assert.NotEqual(left, right);
    }

    [Theory]
    [InlineData(nameof(CallIntPointer), nameof(CallLongPointer))]
    [InlineData(nameof(PinnedByte), nameof(PinnedShort))]
    [InlineData(nameof(LoadByteArrayType), nameof(LoadShortArrayType))]
    [InlineData(nameof(RefWritable), nameof(RefReadOnly))]
    public void CompiledSignatureShapesCannotShareAnIdentity(string first, string second)
    {
        var left = ReadFixture(methodName: first);
        var right = ReadFixture(methodName: second);

        Assert.NotNull(left);
        Assert.NotNull(right);
        Assert.NotEqual(left, right);
    }

    [Fact]
    public void ArrayIdentityUsesInvariantBoundsAndDistinguishesDifferentBounds()
    {
        using var pe = new PEReader(File.OpenRead(typeof(CoverageAsyncOperandDecodingTests).Assembly.Location));
        var identity = new CoverageAsyncOperandIdentity(pe.GetMetadataReader());
        var shape = new ArrayShape(2, [3, 4], [-1, 0]);
        var priorCulture = CultureInfo.CurrentCulture;
        var alternateCulture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        alternateCulture.NumberFormat.NegativeSign = "~";

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var expected = identity.GetArrayType("Int32", shape);

            CultureInfo.CurrentCulture = alternateCulture;
            Assert.Equal(expected, identity.GetArrayType("Int32", shape));
            Assert.NotEqual(expected, identity.GetArrayType("Int32", new ArrayShape(2, [3, 4], [-2, 0])));
        }
        finally
        {
            CultureInfo.CurrentCulture = priorCulture;
        }
    }

    private static string? ReadFixture(byte[]? il = null, string methodName = nameof(Probe))
    {
        using var pe = new PEReader(File.OpenRead(typeof(CoverageAsyncOperandDecodingTests).Assembly.Location));
        var metadata = pe.GetMetadataReader();
        var type = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Single(definition =>
            metadata.GetString(definition.Name) == nameof(CoverageAsyncOperandDecodingTests)
            && metadata.GetString(definition.Namespace) == typeof(CoverageAsyncOperandDecodingTests).Namespace);
        var method = type.GetMethods().Select(metadata.GetMethodDefinition)
            .Single(definition => metadata.GetString(definition.Name) == methodName);
        var body = pe.GetMethodBody(method.RelativeVirtualAddress);
        var decoder = new CoverageAsyncOperandIdentity(metadata);
        var identity = il is null
            ? decoder.Read(method, method, body)
            : decoder.ReadWithInstructionBytes(method, method, body, il);
        return identity?.Operands;
    }

    private static byte[] WithToken(byte opcode, int token)
    {
        var il = new byte[5];
        il[0] = opcode;
        BinaryPrimitives.WriteInt32LittleEndian(il.AsSpan(1), token);
        return il;
    }

    private static int Probe(int value) => value + 1;

    private static string LiteralOne() => "first-operand";

    private static string LiteralTwo() => "other-operand";

    private static Type LoadFirstType() => typeof(CoverageAsyncOperandDecodingTests);

    private static Type LoadSecondType() => typeof(PEReader);

    private static int LoadFirstGenericField() => GenericFields<int>.Value;

    private static int LoadSecondGenericField() => GenericFields<decimal>.Value;

    private static Type CallFirstGenericMethod() => TypeOf<int>();

    private static Type CallSecondGenericMethod() => TypeOf<decimal>();

    private static unsafe int CallIntPointer(delegate*<int, int> function) => function(1);

    private static unsafe long CallLongPointer(delegate*<long, long> function) => function(1L);

    private static unsafe byte PinnedByte(byte[] values)
    {
        fixed (byte* pointer = values)
            return *pointer;
    }

    private static unsafe short PinnedShort(short[] values)
    {
        fixed (short* pointer = values)
            return *pointer;
    }

    private static Type LoadByteArrayType() => typeof(byte[]);

    private static Type LoadShortArrayType() => typeof(short[]);

    private static ref int RefWritable(ref int value) => ref value;

    private static ref readonly int RefReadOnly(ref int value) => ref value;

    private static Type TypeOf<T>() => typeof(T);

    private static class GenericFields<T>
    {
        internal static readonly int Value = 1;
    }
}
