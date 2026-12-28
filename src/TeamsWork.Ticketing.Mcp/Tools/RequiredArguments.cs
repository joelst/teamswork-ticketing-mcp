using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TeamsWork.Ticketing.Mcp.Tools;

/// <summary>
/// A call that leaves out a required argument would fail to bind with an exception the client sees only as a generic
/// error, which a model can take for the server being unreachable. So before a tool call is bound, the arguments are
/// checked against the tool's input schema, and a missing one is answered as a tool error that names it, says what it
/// takes, and lists the names the call did send (often the same value under another name, such as ticketId).
/// </summary>
internal static class RequiredArguments
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (request, cancellationToken) =>
        {
            if (request.MatchedPrimitive is McpServerTool tool && Missing(tool.ProtocolTool, request.Params?.Arguments) is { } message)
            {
                ExpectedToolErrors.LogRefusal(ExpectedToolErrors.Logger(request.Services), tool.ProtocolTool.Name, "a required argument is missing");
                return ValueTask.FromResult(new CallToolResult
                {
                    IsError = true,
                    Content = [new TextContentBlock { Text = message }],
                });
            }

            return next(request, cancellationToken);
        };

    /// <summary>The error for the first required argument <paramref name="arguments"/> lacks, or null when none is.</summary>
    internal static string? Missing(Tool tool, IDictionary<string, JsonElement>? arguments)
    {
        JsonElement schema = tool.InputSchema;

        // Not in the schema, which can't say "one of the two" in a form every client reads.
        bool Sent(string name) => arguments is not null && arguments.TryGetValue(name, out JsonElement sent) && sent.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        if (tool.Name == "get_ticket_brief" && !Sent("ticket") && !(Sent("tickets") && !(arguments!["tickets"] is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() == 0)))
        {
            return Needs(tool, "ticket", schema, arguments);
        }

        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("required", out JsonElement required) ||
            required.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement entry in required.EnumerateArray())
        {
            string? name = entry.GetString();
            if (name is not null && !Sent(name))
            {
                return Needs(tool, name, schema, arguments);
            }
        }

        return null;
    }

    private static string Needs(Tool tool, string name, JsonElement schema, IDictionary<string, JsonElement>? arguments)
    {
        string described = schema.TryGetProperty("properties", out JsonElement properties) &&
                           properties.TryGetProperty(name, out JsonElement property) &&
                           property.TryGetProperty("description", out JsonElement description) &&
                           description.GetString() is { Length: > 0 } text
            ? $" ({text.TrimEnd('.')})"
            : "";
        string sent = arguments is { Count: > 0 }
            ? $" The call sent {string.Join(", ", arguments.Keys.Order(StringComparer.Ordinal))}."
            : " The call sent no arguments.";
        return $"{tool.Name} needs '{name}'{described}.{sent} Call it again with '{name}'.";
    }
}
