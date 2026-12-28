using System.Net;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TeamsWork.Ticketing.Mcp.Auth;
using TeamsWork.Ticketing.Mcp.Ticketing;

namespace TeamsWork.Ticketing.Mcp.Tools;

/// <summary>
/// Answers a tool failure written for the agent (an <see cref="McpException"/>: a refused argument, an unknown ticket, a
/// used-up quota, an error from the Ticketing API) as a tool error, with the text the SDK would give it. Left to the
/// SDK, each one is also logged as an error, "threw an unhandled exception", with a stack trace, which buries the errors
/// that do need someone to act. Here it is one line: a warning saying what failed when a request to the API did, or the
/// caller's identity couldn't be used, and otherwise information that the call was refused. The message isn't logged
/// above Debug, because it can repeat what the caller sent, names and addresses included. Any other exception is left to
/// the SDK, which logs it as an error. One from an argument of the wrong type isn't left: <see cref="WrongArguments"/> makes
/// it a refused call.
/// </summary>
internal static class ExpectedToolErrors
{
    internal const string LogCategory = "TeamsWork.Ticketing.Mcp.Tools";

    private const string ReasonKey = LogCategory + ".Reason";

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (request, cancellationToken) => GuardAsync(
            () => next(request, cancellationToken),
            request.Params?.Name ?? "",
            Logger(request.Services));

    internal static ILogger? Logger(IServiceProvider? services) => services?.GetService<ILoggerFactory>()?.CreateLogger(LogCategory);

    /// <summary>
    /// A refusal whose reason belongs in the log too: a guard someone runs into, or a limit of this server. The
    /// <paramref name="reason"/> is logged as given, so it is fixed text and never holds anything the caller sent.
    /// </summary>
    internal static McpException Refusal(string reason, string message) => new(message) { Data = { [ReasonKey] = reason } };

    internal static void LogRefusal(ILogger? log, string tool, string? reason) =>
        log?.LogInformation("Tool {Tool} refused the call: {Reason}.", tool, reason ?? "the agent was told why");

    internal static async ValueTask<CallToolResult> GuardAsync(Func<ValueTask<CallToolResult>> call, string tool, ILogger? log)
    {
        try
        {
            return await call();
        }
        // A protocol error is an McpException too, but it is answered as a JSON-RPC error rather than a tool result.
        catch (McpException ex) when (ex is not McpProtocolException)
        {
            if (Cause(ex) is string cause)
            {
                log?.LogWarning("Tool {Tool} failed: {Cause}.", tool, cause);
            }
            else
            {
                LogRefusal(log, tool, ex.Data[ReasonKey] as string);
            }

            log?.LogDebug(ex, "Tool {Tool} error details.", tool);
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = $"An error occurred invoking '{tool}': {ex.Message}" }],
            };
        }
    }

    /// <summary>What failed, in fixed words and a status code; null when the call was refused here instead.</summary>
    private static string? Cause(McpException ex) => ex.InnerException switch
    {
        ActingUserException => "the caller's identity couldn't be used",
        TicketingApiException { InvalidArgument: false } api =>
            Cause(api) + (api.MayHaveBeenCarriedOut ? ", and the change may have been made" : ""),
        _ => null,
    };

    private static string Cause(TicketingApiException api) => api switch
    {
        { Throttled: true } => "held back by a request limit on this server",
        { StatusCode: HttpStatusCode.NotFound } => "the Ticketing API found nothing there",
        { StatusCode: HttpStatusCode.TooManyRequests } => "the Ticketing API is limiting requests (429)",
        { StatusCode: { } status } => $"the Ticketing API answered {(int)status}{((int)status < 400 ? ", but with an error or nothing usable" : "")}",
        { InnerException: not null } => "no answer from the Ticketing API",
        _ => "the request to the Ticketing API couldn't be made",
    };
}
