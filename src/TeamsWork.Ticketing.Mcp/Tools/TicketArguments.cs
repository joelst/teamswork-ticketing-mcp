using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TeamsWork.Ticketing.Mcp.Tools;

/// <summary>
/// Takes arguments in the plain forms an agent has them in, which the SDK would fail to bind:
/// <list type="bullet">
///   <item>a ticket number sent as a JSON number (2213, not "2213"), in 'ticket' or among 'tickets', becomes the same
///   digits as a string;</item>
///   <item>a person or a tag given as text becomes the object the tool takes: "Jane Doe &lt;jane@example.test&gt;", an
///   email or a name is a <see cref="UserRef"/>, and a tag's text a <see cref="TagRef"/>. Where a tool takes one is read
///   from its input schema, at any depth, and an object is left as it is.</item>
/// </list>
/// The form is all that changes. The person or tag is looked up and checked as before, so text can't name anyone or
/// anything an object couldn't.
/// </summary>
internal static class TicketArguments
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (request, cancellationToken) =>
        {
            if (request.Params?.Arguments is { } arguments)
            {
                if (arguments.TryGetValue("ticket", out JsonElement one) && one.ValueKind == JsonValueKind.Number)
                {
                    arguments["ticket"] = AsString(one);
                }

                if (arguments.TryGetValue("tickets", out JsonElement many) && many.ValueKind == JsonValueKind.Array &&
                    many.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Number))
                {
                    arguments["tickets"] = JsonSerializer.SerializeToElement(
                        many.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Number ? (object)e.GetRawText() : e).ToList());
                }

                if (request.MatchedPrimitive is McpServerTool tool && tool.ProtocolTool.InputSchema is { ValueKind: JsonValueKind.Object } schema &&
                    schema.TryGetProperty("properties", out JsonElement parameters))
                {
                    foreach (string name in arguments.Keys.ToList())
                    {
                        if (parameters.TryGetProperty(name, out JsonElement parameter) && FromText(parameter, arguments[name]) is JsonElement filled)
                        {
                            arguments[name] = filled;
                        }
                    }
                }
            }

            return next(request, cancellationToken);
        };

    /// <summary><paramref name="value"/> with each text that stands for a person or a tag made into one, or null when there is none.</summary>
    internal static JsonElement? FromText(JsonElement schema, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String when InputShapes.IsPerson(schema):
                return JsonSerializer.SerializeToElement(UserRef.Parse(value.GetString()!));

            case JsonValueKind.String when InputShapes.IsTag(schema):
                return JsonSerializer.SerializeToElement(new TagRef { Text = value.GetString()! });

            case JsonValueKind.Array when schema.TryGetProperty("items", out JsonElement items):
                List<(JsonElement Before, JsonElement? After)> entries = value.EnumerateArray().Select(e => (e, FromText(items, e))).ToList();
                return entries.Exists(e => e.After is not null)
                    ? JsonSerializer.SerializeToElement(entries.Select(e => e.After ?? e.Before).ToList())
                    : null;

            case JsonValueKind.Object when schema.TryGetProperty("properties", out JsonElement properties):
                var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                bool changed = false;
                foreach (JsonProperty member in value.EnumerateObject())
                {
                    JsonElement? after = InputShapes.TryGetMember(properties, member.Name, out JsonElement property) ? FromText(property, member.Value) : null;
                    changed |= after is not null;
                    members[member.Name] = after ?? member.Value;
                }

                return changed ? JsonSerializer.SerializeToElement(members) : null;

            default:
                return null;
        }
    }

    private static JsonElement AsString(JsonElement number) => JsonSerializer.SerializeToElement(number.GetRawText());
}
