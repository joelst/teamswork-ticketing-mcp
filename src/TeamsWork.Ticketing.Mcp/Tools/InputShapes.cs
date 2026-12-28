using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace TeamsWork.Ticketing.Mcp.Tools;

/// <summary>
/// The inputs of the tools as they are listed. The SDK writes a schema from each tool's parameters, and binds calls by
/// it; clients are given a plainer one, which is about a fifth smaller and says the same:
/// <list type="bullet">
///   <item>every type is a single one. An optional input is generated as ["string","null"], and Copilot Studio cuts a
///   schema short at a list of types (https://learn.microsoft.com/microsoft-copilot-studio/mcp-troubleshooting). Not being
///   required already says it can be left out;</item>
///   <item>defaults of null are left out, for the same reason;</item>
///   <item>tags and the assignee are text (see <see cref="TicketArguments"/>). The requestor stays an object, because it
///   can be someone outside the assignee list, who takes an ID, a name and an email.</item>
/// </list>
/// </summary>
internal static class InputShapes
{
    public static bool IsPerson(JsonElement schema) => HasExactly(schema, "id", "name", "email");

    public static bool IsTag(JsonElement schema) => HasExactly(schema, "tagCategoryId", "text");

    private static bool HasExactly(JsonElement schema, params ReadOnlySpan<string> names)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out JsonElement properties) ||
            properties.EnumerateObject().Count() != names.Length)
        {
            return false;
        }

        foreach (string name in names)
        {
            if (!properties.TryGetProperty(name, out _))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A member of <paramref name="of"/> by name, whatever its case: that is how the members of an object argument are bound.</summary>
    public static bool TryGetMember(JsonElement of, string name, out JsonElement value)
    {
        if (of.TryGetProperty(name, out value))
        {
            return true;
        }

        value = of.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value;
        return value.ValueKind != JsonValueKind.Undefined;
    }

    public static IMcpServerBuilder WithPlainInputs(this IMcpServerBuilder mcp) =>
        mcp.WithRequestFilters(filters => filters.AddListToolsFilter(next => async (request, cancellationToken) =>
        {
            ListToolsResult result = await next(request, cancellationToken);
            for (int i = 0; i < result.Tools.Count; i++)
            {
                Tool tool = result.Tools[i];
                result.Tools[i] = WithInputs(tool, Plain(tool.InputSchema));
            }

            return result;
        }));

    /// <summary>A copy of <paramref name="tool"/> with other inputs: the one listed is the one calls are bound by, so it isn't changed.</summary>
    public static Tool WithInputs(Tool tool, JsonNode inputs) => new()
    {
        Name = tool.Name,
        Title = tool.Title,
        Description = tool.Description,
        InputSchema = JsonSerializer.SerializeToElement(inputs),
        OutputSchema = tool.OutputSchema,
        Annotations = tool.Annotations,
        Icons = tool.Icons,
        Meta = tool.Meta,
    };

    internal static JsonNode Plain(JsonElement schema, string? name = null)
    {
        JsonObject plain = JsonObject.Create(schema) ?? [];
        if (plain.TryGetPropertyValue("default", out JsonNode? value) && value is null)
        {
            plain.Remove("default");
        }

        if (plain["type"] is JsonArray types && types.Select(t => (string?)t).Where(t => t != "null").ToList() is [string only])
        {
            plain["type"] = only;
        }

        if (IsTag(schema) || (IsPerson(schema) && name == "assignee"))
        {
            plain["type"] = "string";
            plain.Remove("properties");
            plain.Remove("required");
            return plain;
        }

        if (schema.TryGetProperty("items", out JsonElement items))
        {
            plain["items"] = Plain(items);
        }

        if (schema.TryGetProperty("properties", out JsonElement properties))
        {
            var members = new JsonObject();
            foreach (JsonProperty property in properties.EnumerateObject())
            {
                JsonNode member = Plain(property.Value, property.Name);
                if (IsPerson(schema))
                {
                    member.AsObject().Remove("description");   // the parameter's own description says when each is needed
                }

                members[property.Name] = member;
            }

            plain["properties"] = members;
        }

        return plain;
    }
}
