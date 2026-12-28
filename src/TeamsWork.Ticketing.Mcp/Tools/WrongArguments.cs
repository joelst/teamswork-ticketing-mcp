using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TeamsWork.Ticketing.Mcp.Tools;

/// <summary>
/// An argument of the wrong type (text where a number goes, one tag where a list goes) fails to bind with an exception
/// that names neither the argument nor what it takes, which the client sees as a generic error and the log as a fault.
/// Only once a call has failed that way are its arguments compared with the tool's input schema, so nothing that binds is
/// ever refused here; the first that doesn't fit is named, and when all of them fit, the exception is the fault it looks
/// like and is left alone.
/// </summary>
internal static class WrongArguments
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (request, cancellationToken) => request.MatchedPrimitive is McpServerTool tool
            ? GuardAsync(() => next(request, cancellationToken), tool.ProtocolTool.Name, tool.ProtocolTool.InputSchema, request.Params?.Arguments)
            : next(request, cancellationToken);

    internal static async ValueTask<CallToolResult> GuardAsync(
        Func<ValueTask<CallToolResult>> call, string tool, JsonElement schema, IDictionary<string, JsonElement>? arguments)
    {
        try
        {
            return await call();
        }
        catch (JsonException) when (Describe(schema, arguments) is string wrong)
        {
            // The message names the argument and its type but never its value, and the binding failed before the tool ran.
            throw ExpectedToolErrors.Refusal("an argument has the wrong type", $"{wrong} Nothing was done; call {tool} again with that corrected.");
        }
    }

    private static string? Describe(JsonElement schema, IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out JsonElement parameters))
        {
            return null;
        }

        return arguments
            .Select(a => parameters.TryGetProperty(a.Key, out JsonElement parameter) ? Mismatch(parameter, a.Value, a.Key) : null)
            .FirstOrDefault(m => m is not null);
    }

    /// <summary>What is wrong with the first value that can't be what <paramref name="schema"/> asks for, or null.</summary>
    private static string? Mismatch(JsonElement schema, JsonElement value, string path)
    {
        if (!schema.TryGetProperty("type", out JsonElement declared))
        {
            return null;   // anything goes
        }

        List<string?> types = declared.ValueKind == JsonValueKind.Array ? declared.EnumerateArray().Select(t => t.GetString()).ToList() : [declared.GetString()];
        if (!types.Exists(t => Fits(t, value)))
        {
            return $"'{path}' takes {Expected(schema, types, path)}, not {Given(value, types)}.";
        }

        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out JsonElement items))
        {
            return value.EnumerateArray().Select((entry, i) => Mismatch(items, entry, string.Create(CultureInfo.InvariantCulture, $"{path}[{i}]"))).FirstOrDefault(m => m is not null);
        }

        if (value.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out JsonElement properties))
        {
            return null;
        }

        if (schema.TryGetProperty("required", out JsonElement required) &&
            required.EnumerateArray().Select(r => r.GetString()!).FirstOrDefault(name => !InputShapes.TryGetMember(value, name, out _)) is string missing)
        {
            return $"'{path}.{missing}' is missing.";
        }

        return value.EnumerateObject()
            .Select(member => InputShapes.TryGetMember(properties, member.Name, out JsonElement property) ? Mismatch(property, member.Value, $"{path}.{member.Name}") : null)
            .FirstOrDefault(m => m is not null);
    }

    /// <summary>Whether a value binds to a schema type; digits in a string do bind to a number.</summary>
    private static bool Fits(string? type, JsonElement value) => type switch
    {
        "null" => value.ValueKind == JsonValueKind.Null,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "integer" => value.ValueKind == JsonValueKind.Number
            ? value.TryGetInt32(out _)
            : value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
        "array" => value.ValueKind == JsonValueKind.Array,
        "object" => value.ValueKind == JsonValueKind.Object,
        _ => true,
    };

    private static string Expected(JsonElement schema, List<string?> types, string path) =>
        InputShapes.IsTag(schema) ? "a tag's text"
        : InputShapes.IsPerson(schema) ? path == "assignee" ? "an email or name" : "an email or name, or {id, name, email}"
        : types.Find(t => t != "null") switch
        {
            "string" => "text",
            "boolean" => "true or false",
            "integer" => "a whole number",
            "array" => "a list",
            "object" => "an object",
            _ => "another type",
        };

    private static string Given(JsonElement value, List<string?> types) => value.ValueKind switch
    {
        JsonValueKind.String => "text",
        JsonValueKind.Number => types.Contains("integer") ? "a number with decimals or out of range" : "a number",
        JsonValueKind.True or JsonValueKind.False => "true or false",
        JsonValueKind.Array => "a list",
        JsonValueKind.Object => "an object",
        _ => "nothing",
    };
}
