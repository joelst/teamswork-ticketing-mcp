using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TeamsWork.Ticketing.Mcp.Observability;

/// <summary>
/// Measures how agents use the tools: which are called and how that ends, which arguments they give, and how much text
/// they get back, which is what a call costs the agent. Names only, and only names this server defines: a tool or an
/// argument it doesn't have is counted as <see cref="Other"/>, so nothing a caller sends becomes a dimension. Each argument
/// is counted by itself; which ones came together isn't recorded.
/// </summary>
internal static class ToolUsage
{
    public const string Other = "_other";

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancellationToken) =>
        {
            Tool? tool = (request.MatchedPrimitive as McpServerTool)?.ProtocolTool;
            string name = tool?.Name ?? Other;

            // Read before the call, which can turn arguments into other forms.
            List<string> arguments = ArgumentNames(tool, request.Params?.Arguments);
            CallToolResult? result = null;
            try
            {
                return result = await next(request, cancellationToken);
            }
            finally
            {
                ServiceMetrics.RecordToolCall(name, result is { IsError: not true }, arguments,
                    result?.Content.OfType<TextContentBlock>().Sum(c => (long)Encoding.UTF8.GetByteCount(c.Text)));
            }
        };

    internal static List<string> ArgumentNames(Tool? tool, IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null)
        {
            return [];
        }

        JsonElement known = tool?.InputSchema is { ValueKind: JsonValueKind.Object } schema && schema.TryGetProperty("properties", out JsonElement properties) ? properties : default;
        return arguments
            .Where(a => a.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            .Select(a => known.ValueKind == JsonValueKind.Object && known.TryGetProperty(a.Key, out _) ? a.Key : Other)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }
}
