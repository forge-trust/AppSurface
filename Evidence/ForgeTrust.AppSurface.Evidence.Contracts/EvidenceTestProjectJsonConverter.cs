using System.Text.Json;
using System.Text.Json.Serialization;

namespace ForgeTrust.AppSurface.Evidence.Contracts;

/// <summary>
/// Reads and writes <see cref="EvidenceTestProject"/>, whose <c>Filter</c> JSON property holds either a filter
/// string or a test group object.
/// </summary>
/// <remarks>
/// <para>
/// Wire shape: <c>Path</c> (required string), <c>Filter</c> (optional: a string, or <c>{ "Group": "&lt;id&gt;" }</c>)
/// and <c>MinimumTests</c> (optional integer). Property names are matched without regard to case and unknown
/// properties of the project entry are ignored, as for every other Evidence contract.
/// </para>
/// <para>
/// The <c>Filter</c> object is strict where the entry is not: it must hold exactly one property, <c>Group</c>,
/// with a string value. A later selection kind added beside <c>Group</c> must not be dropped by this reader, because
/// dropping it would widen the selection without any error.
/// </para>
/// <para>
/// A group is written as an object instead of a new sibling property so that readers released before groups fail to
/// load it. An entry without a group is written exactly as before, so existing policy and plan digests do not change. That
/// includes the serializer's <see cref="JsonSerializerOptions.PropertyNamingPolicy"/>: callers such as the producer
/// identity hash serialize with camelCase names, and their hashes would change if the names were fixed.
/// An entry that sets both <see cref="EvidenceTestProject.Filter"/> and <see cref="EvidenceTestProject.Group"/> is
/// invalid; it is written with both values in the object, which no reader accepts, so neither value is lost from a
/// digest.
/// </para>
/// </remarks>
internal sealed class EvidenceTestProjectJsonConverter : JsonConverter<EvidenceTestProject>
{
    private const string PathName = nameof(EvidenceTestProject.Path);
    private const string FilterName = nameof(EvidenceTestProject.Filter);
    private const string GroupName = nameof(EvidenceTestProject.Group);
    private const string MinimumTestsName = nameof(EvidenceTestProject.MinimumTests);
    private const string ExpressionName = "Expression";

    /// <inheritdoc />
    public override EvidenceTestProject Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException();
        }

        string? path = null;
        string? filter = null;
        string? group = null;
        int? minimumTests = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString()!;
            reader.Read();
            if (Is(name, PathName))
            {
                path = reader.TokenType == JsonTokenType.String ? reader.GetString() : throw new JsonException();
            }
            else if (Is(name, FilterName))
            {
                (filter, group) = ReadSelection(ref reader);
            }
            else if (Is(name, MinimumTestsName))
            {
                minimumTests = ReadMinimumTests(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return new EvidenceTestProject(path ?? throw new JsonException()) { Filter = filter, Group = group, MinimumTests = minimumTests };
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, EvidenceTestProject value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString(Name(PathName), value.Path);
        if (value.Group is { } group)
        {
            writer.WriteStartObject(Name(FilterName));
            if (value.Filter is { } conflictingFilter)
            {
                writer.WriteString(Name(ExpressionName), conflictingFilter);
            }

            writer.WriteString(Name(GroupName), group);
            writer.WriteEndObject();
        }
        else if (value.Filter is { } filter)
        {
            writer.WriteString(Name(FilterName), filter);
        }

        if (value.MinimumTests is { } minimumTests)
        {
            writer.WriteNumber(Name(MinimumTestsName), minimumTests);
        }

        writer.WriteEndObject();

        // Applies the caller's naming policy, as the serializer would for an ordinary property.
        string Name(string name) => options.PropertyNamingPolicy?.ConvertName(name) ?? name;
    }

    private static (string? Filter, string? Group) ReadSelection(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return (null, null);
            case JsonTokenType.String:
                return (reader.GetString(), null);
            case JsonTokenType.StartObject:
                // Exactly one property, Group, with a string value.
                if (!reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !Is(reader.GetString()!, GroupName)
                    || !reader.Read() || reader.TokenType != JsonTokenType.String)
                {
                    throw new JsonException();
                }

                var group = reader.GetString();
                if (!reader.Read() || reader.TokenType != JsonTokenType.EndObject)
                {
                    throw new JsonException();
                }

                return (null, group);
            default:
                throw new JsonException();
        }
    }

    private static int? ReadMinimumTests(ref Utf8JsonReader reader) => reader.TokenType switch
    {
        JsonTokenType.Null => null,
        JsonTokenType.Number when reader.TryGetInt32(out var value) => value,
        _ => throw new JsonException(),
    };

    private static bool Is(string name, string expected) => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);
}
