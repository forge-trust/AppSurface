using System.Text.Json;
using System.Text.Json.Serialization;

namespace ForgeTrust.AppSurface.Evidence.Contracts;

/// <summary>Encodes a scoped exclusive selection and its limit as one indivisible parallelism value.</summary>
/// <remarks>
/// Integer-only readers must fail before running a policy that requires isolation. Keep unrelated options
/// extensible, but reject a sibling selection and require exactly the two members of the structured form.
/// Reads accept contract names and the serializer's naming policy spellings, ignoring case. Supplying
/// both spellings of one member counts as a duplicate.
/// The planner validates bounds, producer kind and scope membership for both JSON and typed declarations.
/// </remarks>
internal sealed class EvidenceCoverageExecutionOptionsJsonConverter : JsonConverter<EvidenceCoverageExecutionOptions>
{
    private const string Configuration = nameof(EvidenceCoverageExecutionOptions.Configuration);
    private const string TestResults = nameof(EvidenceCoverageExecutionOptions.TestResults);
    private const string Parallelism = nameof(EvidenceCoverageExecutionOptions.Parallelism);
    private const string Cooperative = nameof(EvidenceCoverageExecutionOptions.CooperativeChildLifetime);
    private const string Projects = nameof(EvidenceCoverageExecutionOptions.ExclusiveTestProjects);
    private const string Limit = "Limit";

    /// <inheritdoc />
    public override EvidenceCoverageExecutionOptions Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException();
        }

        var defaults = new EvidenceCoverageExecutionOptions();
        var configuration = defaults.Configuration;
        var results = defaults.TestResults;
        var limit = defaults.Parallelism;
        var cooperative = defaults.CooperativeChildLifetime;
        IReadOnlyList<string>? projects = null;
        // Direct JsonSerializer callers do not get EvidenceJsonReader's duplicate-key check.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = ReadName(ref reader, options, Configuration, TestResults, Parallelism, Cooperative, Projects);
            if (!seen.Add(name))
            {
                throw new JsonException();
            }

            reader.Read();

            if (Is(name, Configuration))
            {
                configuration = reader.GetString() ?? throw new JsonException();
            }
            else if (Is(name, TestResults))
            {
                results = JsonSerializer.Deserialize<EvidenceCoverageTestResultFormat>(ref reader, options);
            }
            else if (Is(name, Parallelism))
            {
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    (limit, projects) = ReadSchedule(ref reader, options);
                }
                else
                {
                    limit = ReadLimit(ref reader);
                }
            }
            else if (Is(name, Cooperative))
            {
                cooperative = reader.GetBoolean();
            }
            else if (Is(name, Projects))
            {
                throw new JsonException("ExclusiveTestProjects must be inside Parallelism.");
            }
            else
            {
                reader.Skip();
            }
        }

        return new EvidenceCoverageExecutionOptions(configuration, results, limit)
        {
            CooperativeChildLifetime = cooperative,
            ExclusiveTestProjects = projects,
        };
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, EvidenceCoverageExecutionOptions value, JsonSerializerOptions options)
    {
        // Producer identity hashes use camelCase and numeric enums in declaration order.
        // Canonical Evidence JSON uses sorted names and string enums.
        writer.WriteStartObject();
        writer.WriteString(Name(Configuration), value.Configuration);
        writer.WritePropertyName(Name(TestResults));
        JsonSerializer.Serialize(writer, value.TestResults, options);
        if (value.ExclusiveTestProjects is { } projects)
        {
            writer.WriteStartObject(Name(Parallelism));
            writer.WriteNumber(Name(Limit), value.Parallelism);
            writer.WritePropertyName(Name(Projects));
            JsonSerializer.Serialize(writer, projects, options);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNumber(Name(Parallelism), value.Parallelism);
        }

        if (value.CooperativeChildLifetime)
        {
            writer.WriteBoolean(Name(Cooperative), true);
        }

        writer.WriteEndObject();

        string Name(string name) => options.PropertyNamingPolicy?.ConvertName(name) ?? name;
    }

    private static (int Limit, IReadOnlyList<string> Projects) ReadSchedule(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        int? limit = null;
        string[]? projects = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = ReadName(ref reader, options, Limit, Projects);
            reader.Read();
            if (Is(name, Limit) && limit is null)
            {
                limit = ReadLimit(ref reader);
            }
            else if (Is(name, Projects) && projects is null)
            {
                projects = JsonSerializer.Deserialize<string[]>(ref reader, options) ?? throw new JsonException();
                if (projects.Any(static project => project is null))
                {
                    throw new JsonException();
                }
            }
            else
            {
                throw new JsonException();
            }
        }

        return (limit ?? throw new JsonException(), Array.AsReadOnly(projects ?? throw new JsonException()));
    }

    private static int ReadLimit(ref Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var limit) ? limit : throw new JsonException();

    // Normalize before checking for duplicates. A policy spelling and the original contract spelling
    // both refer to the same member, even when the policy inserts separators.
    private static string ReadName(ref Utf8JsonReader reader, JsonSerializerOptions options, params ReadOnlySpan<string> members)
    {
        var name = reader.GetString()!;
        if (options.PropertyNamingPolicy is { } policy)
        {
            foreach (var member in members)
            {
                if (Is(name, policy.ConvertName(member)))
                {
                    return member;
                }
            }
        }

        return name;
    }

    private static bool Is(string name, string expected) => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);
}
