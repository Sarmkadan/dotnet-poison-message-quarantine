using System.Text.Json;

namespace PoisonMessageQuarantine;

/// <summary>Kind of mismatch between a payload and a schema.</summary>
public enum SchemaDifferenceKind
{
    /// <summary>The payload is not valid JSON.</summary>
    InvalidJson,

    /// <summary>The value has a different JSON type than the schema requires.</summary>
    TypeMismatch,

    /// <summary>A required property is absent.</summary>
    MissingRequired,

    /// <summary>A property not declared in the schema while additionalProperties is false.</summary>
    UnexpectedProperty,

    /// <summary>A property not declared in the schema (allowed, informational).</summary>
    ExtraProperty,

    /// <summary>The value is not one of the allowed enum values.</summary>
    EnumMismatch,
}

/// <summary>One mismatch found by <see cref="PayloadSchemaDiff"/>.</summary>
public sealed record SchemaDifference(string Path, SchemaDifferenceKind Kind, string Detail)
{
    /// <summary>Gets whether this difference would make the payload invalid.</summary>
    public bool IsError => Kind != SchemaDifferenceKind.ExtraProperty;
}

/// <summary>
/// Compares a JSON payload with a JSON Schema subset (type, properties, required, items, enum,
/// additionalProperties) to explain why a message was rejected.
/// </summary>
public static class PayloadSchemaDiff
{
    /// <summary>Compares raw payload text with schema text.</summary>
    public static IReadOnlyList<SchemaDifference> Compare(string payload, string schema)
    {
        using var schemaDoc = JsonDocument.Parse(schema);
        JsonDocument payloadDoc;
        try
        {
            payloadDoc = JsonDocument.Parse(payload);
        }
        catch (JsonException ex)
        {
            return [new SchemaDifference("$", SchemaDifferenceKind.InvalidJson, ex.Message)];
        }

        using (payloadDoc)
        {
            var result = new List<SchemaDifference>();
            Walk(payloadDoc.RootElement, schemaDoc.RootElement, "$", result);
            return result;
        }
    }

    private static void Walk(JsonElement value, JsonElement schema, string path, List<SchemaDifference> result)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (schema.TryGetProperty("type", out var typeElement) && !MatchesType(value, typeElement))
        {
            result.Add(new SchemaDifference(path, SchemaDifferenceKind.TypeMismatch, $"expected {typeElement.GetRawText().Replace("\"", string.Empty, StringComparison.Ordinal)}, got {Describe(value)}"));
            return;
        }

        if (schema.TryGetProperty("enum", out var enumElement) && enumElement.ValueKind == JsonValueKind.Array
            && !enumElement.EnumerateArray().Any(e => JsonElement.DeepEquals(e, value)))
        {
            result.Add(new SchemaDifference(path, SchemaDifferenceKind.EnumMismatch, $"value {value.GetRawText()} not in {enumElement.GetRawText()}"));
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            var declared = schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object ? props : default;
            if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                foreach (var name in required.EnumerateArray().Select(r => r.GetString()).OfType<string>())
                {
                    if (!value.TryGetProperty(name, out _))
                    {
                        result.Add(new SchemaDifference($"{path}.{name}", SchemaDifferenceKind.MissingRequired, "required property is missing"));
                    }
                }
            }

            var strict = schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.False;
            foreach (var property in value.EnumerateObject())
            {
                var childPath = $"{path}.{property.Name}";
                if (declared.ValueKind == JsonValueKind.Object && declared.TryGetProperty(property.Name, out var childSchema))
                {
                    Walk(property.Value, childSchema, childPath, result);
                }
                else
                {
                    result.Add(new SchemaDifference(
                        childPath,
                        strict ? SchemaDifferenceKind.UnexpectedProperty : SchemaDifferenceKind.ExtraProperty,
                        "property is not declared in the schema"));
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                Walk(item, items, $"{path}[{index}]", result);
                index++;
            }
        }
    }

    private static bool MatchesType(JsonElement value, JsonElement type)
    {
        if (type.ValueKind == JsonValueKind.Array)
        {
            return type.EnumerateArray().Any(t => MatchesType(value, t));
        }

        return type.GetString() switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => IsInteger(value),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => true,
        };
    }

    /// <summary>A JSON number is an integer when its value has no fractional part, so <c>1.0</c> and <c>1e3</c> qualify.</summary>
    private static bool IsInteger(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        return value.TryGetInt64(out _)
            || (value.TryGetDouble(out var number) && double.IsFinite(number) && Math.Floor(number) == number);
    }

    private static string Describe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Number => value.TryGetInt64(out _) ? "integer" : "number",
        _ => value.ValueKind.ToString().ToLowerInvariant(),
    };
}
