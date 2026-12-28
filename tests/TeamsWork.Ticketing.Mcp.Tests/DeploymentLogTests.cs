using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TeamsWork.Ticketing.Mcp.Auth;
using TeamsWork.Ticketing.Mcp.Configuration;
using TeamsWork.Ticketing.Mcp.Ticketing;
using TeamsWork.Ticketing.Mcp.Ticketing.Models;
using TeamsWork.Ticketing.Mcp.Tools;

namespace TeamsWork.Ticketing.Mcp.Tests;

/// <summary>
/// Keeps the log entries it is given, for tests of what the hosted server writes to its log. Token validation's are left
/// out: that library logs through one logger for the whole process, so its entries can come from a server another test
/// is running at the same time.
/// </summary>
internal sealed class LogCollector : ILoggerProvider
{
    public sealed record Entry(string Category, LogLevel Level, string Message, Exception? Exception);

    public ConcurrentQueue<Entry> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(LogCollector owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!category.StartsWith("Microsoft.IdentityModel", StringComparison.Ordinal))
            {
                owner.Entries.Enqueue(new Entry(category, logLevel, formatter(state, exception), exception));
            }
        }
    }
}

/// <summary>
/// The hosted server's log is read by whoever runs it, so an error there should mean something is wrong with the server:
/// not a mistyped ticket number, a used-up quota or a start-up step the server doesn't need.
/// </summary>
public sealed class DeploymentLogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="everything">True to collect every level; false for what the configured levels let through.</param>
    private static WebApplicationFactory<Program> Server(McpServerFactory factory, LogCollector log, bool everything) =>
        factory.WithWebHostBuilder(b => b.ConfigureLogging(l =>
        {
            l.AddProvider(log);
            if (everything)
            {
                l.AddFilter<LogCollector>(null, LogLevel.Trace);
            }
        }));

    private static async Task<McpClient> ConnectAsync(WebApplicationFactory<Program> server, string? token = null)
    {
        HttpClient http = server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? McpServerFactory.UserToken());
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "mcp"), Name = "log-test" },
            http, loggerFactory: null, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    private static string Text(CallToolResult result) =>
        string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private const string TicketId = "66666666-6666-6666-6666-666666666666";

    /// <summary>Answers every Ticketing API request with what <paramref name="answer"/> gives for it.</summary>
    private sealed class Api(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }

    /// <summary>The hosted server with a Ticketing API that answers as <paramref name="api"/> says.</summary>
    private static WebApplicationFactory<Program> Server(McpServerFactory factory, LogCollector log, Func<HttpRequestMessage, HttpResponseMessage> api) =>
        Server(factory, log, everything: false).WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddHttpClient<TicketingClient>().ConfigurePrimaryHttpMessageHandler(() => new Api(api))));

    /// <summary>Makes one tool call and returns the reply with the one line the server logged about its outcome.</summary>
    private static async Task<(string Reply, LogCollector.Entry Line, LogCollector Log)> CallAsync(
        string tool, Dictionary<string, object?> arguments, Func<HttpRequestMessage, HttpResponseMessage> api, Dictionary<string, string>? settings = null)
    {
        var log = new LogCollector();
        await using var factory = new McpServerFactory { Settings = settings ?? [] };
        await using WebApplicationFactory<Program> server = Server(factory, log, api);
        await using McpClient client = await ConnectAsync(server);
        CallToolResult result = await client.CallToolAsync(tool, arguments, cancellationToken: Ct);
        Assert.True(result.IsError, Text(result));
        return (Text(result), Assert.Single(log.Entries, e => e.Category == ExpectedToolErrors.LogCategory && e.Level > LogLevel.Debug), log);
    }

    private static HttpResponseMessage Ok(string json) => FakeHttpHandler.Json(HttpStatusCode.OK, json);

    /// <summary>A client on its own, with its log.</summary>
    private static async Task<LogCollector> LogOfAsync(HttpMessageHandler handler, Func<TicketingClient, Task> use, TimeProvider? time = null)
    {
        var log = new LogCollector();
        using var logs = LoggerFactory.Create(b => b.AddProvider(log));
        IOptions<TicketingOptions> opts = Options.Create(TestFactory.Options());
        using var limiter = new TicketingRateLimiter(opts);
        using var http = new HttpClient(handler);
        await use(new TicketingClient(http, opts, limiter, new TimeZoneOffsetResolver(opts, TimeProvider.System), logs.CreateLogger<TicketingClient>(), time));
        return log;
    }

    [Fact]
    public async Task A_refused_call_is_a_tool_error_for_the_client_and_not_an_error_in_the_log()
    {
        var log = new LogCollector();
        await using var factory = new McpServerFactory();
        await using WebApplicationFactory<Program> server = Server(factory, log, everything: false);
        await using McpClient client = await ConnectAsync(server);

        CallToolResult result = await client.CallToolAsync(
            "get_ticket_brief", new Dictionary<string, object?> { ["ticket"] = "pat@example.test" }, cancellationToken: Ct);

        Assert.True(result.IsError);
        Assert.Equal(
            "An error occurred invoking 'get_ticket_brief': 'ticket' must be a ticket number (2213 or #2213) or a ticket UUID, not 'pat@example.test'.",
            Text(result));
        Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);
        LogCollector.Entry entry = Assert.Single(log.Entries, e => e.Category == ExpectedToolErrors.LogCategory);
        Assert.Equal("Tool get_ticket_brief refused the call: the agent was told why.", entry.Message);
        // The message repeats what the caller sent, which can name people, so only the client gets it.
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("pat@example.test", StringComparison.Ordinal) || e.Exception is not null);
    }

    [Fact]
    public async Task An_api_failure_is_a_warning_that_says_what_failed()
    {
        var log = new LogCollector();
        await using var factory = new McpServerFactory();
        await using WebApplicationFactory<Program> server = Server(factory, log, everything: false);
        await using McpClient client = await ConnectAsync(server);

        // The API address in these tests doesn't resolve.
        CallToolResult result = await client.CallToolAsync("list_tickets", cancellationToken: Ct);

        Assert.True(result.IsError);
        Assert.StartsWith("An error occurred invoking 'list_tickets': Could not reach the Ticketing API", Text(result), StringComparison.Ordinal);
        Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Error);
        LogCollector.Entry entry = Assert.Single(log.Entries, e => e.Category == ExpectedToolErrors.LogCategory);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal("Tool list_tickets failed: no answer from the Ticketing API.", entry.Message);
    }

    [Fact]
    public async Task Each_kind_of_failure_is_logged_as_what_it_was()
    {
        var lost = new HttpRequestException("lost");
        (Exception? Cause, string Expected)[] cases =
        [
            (new ActingUserException("x"), "failed: the caller's identity couldn't be used."),
            (new TicketingApiException("x") { Throttled = true }, "failed: held back by a request limit on this server."),
            (new TicketingApiException(HttpStatusCode.NotFound, "x"), "failed: the Ticketing API found nothing there."),
            (new TicketingApiException(HttpStatusCode.TooManyRequests, "x"), "failed: the Ticketing API is limiting requests (429)."),
            (new TicketingApiException(HttpStatusCode.InternalServerError, "x"), "failed: the Ticketing API answered 500."),
            (new TicketingApiException(HttpStatusCode.OK, "x"), "failed: the Ticketing API answered 200, but with an error or nothing usable."),
            (new TicketingApiException("x", lost), "failed: no answer from the Ticketing API."),
            (new TicketingApiException("x"), "failed: the request to the Ticketing API couldn't be made."),
            (TicketingApiException.PossiblyApplied(HttpStatusCode.InternalServerError, "x"), "failed: the Ticketing API answered 500, and the change may have been made."),
            (TicketingApiException.Unknown(null, "x", lost), "failed: no answer from the Ticketing API, and the change may have been made."),
            (null, "refused the call: the agent was told why."),
        ];

        foreach ((Exception? cause, string expected) in cases)
        {
            var log = new LogCollector();
            using var logs = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(log));
            var error = new McpException("ticket of pat@example.test", cause);

            CallToolResult result = await ExpectedToolErrors.GuardAsync(() => throw error, "t", logs.CreateLogger("x"));

            Assert.Equal("An error occurred invoking 't': ticket of pat@example.test", Text(result));
            LogCollector.Entry line = Assert.Single(log.Entries, e => e.Level > LogLevel.Debug);
            Assert.Equal($"Tool t {expected}", line.Message);
            Assert.Equal(cause is null ? LogLevel.Information : LogLevel.Warning, line.Level);
            Assert.Null(line.Exception);
            // The message, for whoever turns Debug on to investigate.
            Assert.Same(error, Assert.Single(log.Entries, e => e.Level == LogLevel.Debug).Exception);
        }
    }

    [Fact]
    public async Task A_retry_this_server_holds_back_is_not_put_down_to_the_network()
    {
        // The API answers 503, and the caller's share of the quota is used up when the change is tried again.
        (string reply, LogCollector.Entry line, LogCollector log) = await CallAsync(
            "update_ticket", new() { ["ticket"] = TicketId, ["title"] = "x" }, _ => FakeHttpHandler.Json(HttpStatusCode.ServiceUnavailable, "{}"),
            new() { ["Ticketing:MaxUpstreamRequestsPerCallerPerMinute"] = "1" });

        Assert.Contains("An earlier attempt may have been carried out", reply, StringComparison.Ordinal);
        Assert.Equal("Tool update_ticket failed: held back by a request limit on this server, and the change may have been made.", line.Message);
        Assert.Single(log.Entries, e => e.Level == LogLevel.Warning && e.Message == $"Ticketing API PUT /tickets/{TicketId} held back by a request limit on this server (attempt 2); not retrying.");
    }

    [Fact]
    public async Task A_request_this_server_holds_back_is_logged_when_the_tool_carries_on_without_it()
    {
        var log = new LogCollector();
        await using var factory = new McpServerFactory { Settings = new() { ["Ticketing:MaxUpstreamRequestsPerCallerPerMinute"] = "2" } };
        await using WebApplicationFactory<Program> server = Server(factory, log, r =>
            r.RequestUri!.AbsolutePath.EndsWith("/instance", StringComparison.Ordinal) ? Ok("""{"item":{"id":"i"}}""")
            : Ok($$"""{"items":[{"id":"{{TicketId}}","ticketId":5,"title":"t","status":"Open","priority":"Low"}],"itemCount":1}"""));
        await using McpClient client = await ConnectAsync(server);

        // The settings and the list take the caller's whole share, so the ticket's history is held back; the queue comes back without it.
        CallToolResult result = await client.CallToolAsync("get_queue", new Dictionary<string, object?> { ["who"] = "team" }, cancellationToken: Ct);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal(
            $"Ticketing API GET /tickets/{TicketId}/activities held back by a request limit on this server (attempt 1); not retrying.",
            Assert.Single(log.Entries, e => e.Level >= LogLevel.Warning).Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_rejected_api_key_is_an_error_because_someone_has_to_act(HttpStatusCode status)
    {
        (_, LogCollector.Entry line, LogCollector log) = await CallAsync("list_tickets", [], _ => FakeHttpHandler.Json(status, "{}"));

        Assert.Equal($"Tool list_tickets failed: the Ticketing API answered {(int)status}.", line.Message);
        Assert.Equal(
            $"Ticketing API GET /tickets failed with {(int)status} (client_error) (attempt 1); not retrying.",
            Assert.Single(log.Entries, e => e.Level == LogLevel.Error).Message);
    }

    [Fact]
    public async Task A_ticket_code_the_api_could_not_confirm_is_put_down_to_the_api()
    {
        (string reply, LogCollector.Entry line, _) = await CallAsync(
            "get_ticket_brief", new() { ["ticket"] = "ITH-5" }, _ => FakeHttpHandler.Json(HttpStatusCode.InternalServerError, "{}"));

        Assert.Contains("has a prefix this server can't check", reply, StringComparison.Ordinal);
        Assert.Equal("Tool get_ticket_brief failed: the Ticketing API answered 500.", line.Message);
    }

    [Fact]
    public async Task An_argument_the_client_refuses_is_a_refused_call()
    {
        (string reply, LogCollector.Entry line, _) = await CallAsync(
            "list_ticket_attachments", new() { ["ticket"] = TicketId, ["timezoneOffset"] = -300 }, _ => Ok("""{"items":[]}"""));

        Assert.Contains("timezoneOffset must be between", reply, StringComparison.Ordinal);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Equal("Tool list_ticket_attachments refused the call: the agent was told why.", line.Message);

        // The tools check this one first, so it is reached through the client.
        using var handler = new FakeHttpHandler();
        await LogOfAsync(handler, async client =>
        {
            TicketingApiException ex = await Assert.ThrowsAsync<TicketingApiException>(() =>
                client.ListActivitiesAsync(Guid.Parse(TicketId), false, null, "a\r\nb", Ct));
            var log = new LogCollector();
            using var logs = LoggerFactory.Create(b => b.AddProvider(log));
            await ExpectedToolErrors.GuardAsync(() => throw new McpException(ex.Message, ex), "t", logs.CreateLogger("x"));
            Assert.Equal("Tool t refused the call: the agent was told why.", Assert.Single(log.Entries).Message);
        });
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task The_debug_setting_in_the_operations_guide_shows_the_message()
    {
        (string reply, _, LogCollector log) = await CallAsync(
            "get_ticket_brief", new() { ["ticket"] = "pat@example.test" }, _ => Ok("""{"items":[]}"""),
            new() { ["Logging:LogLevel:TeamsWork"] = "Debug" });

        LogCollector.Entry details = Assert.Single(log.Entries, e => e.Category == ExpectedToolErrors.LogCategory && e.Level == LogLevel.Debug);
        Assert.EndsWith(details.Exception!.Message, reply, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_required_argument_is_logged_as_a_refused_call()
    {
        (string reply, LogCollector.Entry line, _) = await CallAsync(
            "get_ticket_brief", new() { ["ticketId"] = "5" }, _ => Ok("""{"items":[]}"""));

        Assert.StartsWith("get_ticket_brief needs 'ticket'", reply, StringComparison.Ordinal);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Equal("Tool get_ticket_brief refused the call: a required argument is missing.", line.Message);
    }

    [Theory]
    [InlineData("someone@elsewhere.test", "someone@elsewhere.test", "someone@elsewhere.test", "a person outside the allowed email domains")]
    [InlineData("77777777-7777-7777-7777-777777777777", "Someone", "someone@elsewhere.test", "the ID and email of different people")]
    [InlineData("88888888-8888-8888-8888-888888888888", "Jane\u200B Doe", "someone@elsewhere.test", "a person's name with invisible characters")]
    [InlineData("88888888-8888-8888-8888-888888888888", "Jane Doe", "someone@elsewhere.test", "a person outside the assignee list under a listed person's name")]
    [InlineData("88888888-8888-8888-8888-888888888888", "Someone", "s\u043Emeone@elsewhere.test", "a person outside the assignee list whose email could pass for another")]
    public async Task A_guard_someone_runs_into_is_named_in_the_log_without_what_they_sent(string id, string name, string email, string reason)
    {
        (_, LogCollector.Entry line, LogCollector log) = await CallAsync(
            "create_ticket",
            new()
            {
                ["title"] = "x",
                ["description"] = "x",
                ["requestor"] = new Dictionary<string, object?> { ["id"] = id, ["name"] = name, ["email"] = email },
            },
            r => r.RequestUri!.AbsolutePath.EndsWith("/instance", StringComparison.Ordinal)
                ? Ok("""{"item":{"id":"i","assignees":{"peoples":[{"id":"77777777-7777-7777-7777-777777777777","name":"Jane Doe","email":"jane@example.test"}]}}}""")
                : Ok("""{"items":[]}"""));

        Assert.Equal($"Tool create_ticket refused the call: {reason}.", line.Message);
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("elsewhere.test", StringComparison.Ordinal) || e.Message.Contains("Jane", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, 100, "the caller has as many bulk updates as one person may")]
    [InlineData(100, 1, "this server is holding as many bulk updates as it can")]
    public async Task A_full_bulk_update_store_is_named_in_the_log(int perCaller, int max, string reason)
    {
        var store = new BulkStore(TimeProvider.System, perCaller, max);
        BulkPlan plan = new(null, null, null, "Urgent", null, null, false, null);
        BulkStore.Batch Batch() => new("me", DateTimeOffset.UtcNow + BulkStore.Lifetime, "b", plan, []);
        BulkStore.Batch running = Batch();
        store.Add(running);
        Assert.True(running.TryStart());   // being applied, so it isn't dropped to make room
        var log = new LogCollector();
        using var logs = LoggerFactory.Create(b => b.AddProvider(log));

        await ExpectedToolErrors.GuardAsync(
            () =>
            {
                store.Add(Batch());
                return ValueTask.FromResult(new CallToolResult());
            }, "preview_bulk_update", logs.CreateLogger("x"));

        Assert.Equal($"Tool preview_bulk_update refused the call: {reason}.", Assert.Single(log.Entries).Message);
    }

    /// <summary>
    /// A change confirmed by someone other than whoever previewed it is refused, and a change the API fails inside a bulk
    /// update, which the tool reports in its result rather than as an error, still leaves a line naming the ticket.
    /// </summary>
    [Fact]
    public async Task Bulk_updates_log_a_strangers_token_and_each_failed_change()
    {
        var log = new LogCollector();
        await using var factory = new McpServerFactory();
        await using WebApplicationFactory<Program> server = Server(factory, log, r =>
            r.Method == HttpMethod.Put ? FakeHttpHandler.Json(HttpStatusCode.InternalServerError, "{}")
            : r.RequestUri!.AbsolutePath.EndsWith("/instance", StringComparison.Ordinal) ? Ok("""{"item":{"id":"i"}}""")
            : Ok($$"""{"item":{"id":"{{TicketId}}","ticketId":5,"title":"t","status":"Open","priority":"Low","_ts":1700000000} }"""));
        await using McpClient client = await ConnectAsync(server);
        await using McpClient stranger = await ConnectAsync(server, McpServerFactory.CreateToken(new Dictionary<string, object>
        {
            ["scp"] = "access_as_user",
            ["azp"] = "44444444-4444-4444-4444-444444444444",
            ["oid"] = "user-oid-2",
            ["name"] = "Sam Example",
            ["preferred_username"] = "sam@example.test",
            ["tid"] = McpServerFactory.TenantId,
        }));

        CallToolResult preview = await client.CallToolAsync("preview_bulk_update", new Dictionary<string, object?>
        {
            ["tickets"] = new[] { TicketId },
            ["set"] = new Dictionary<string, object?> { ["priority"] = "Urgent" },
        }, cancellationToken: Ct);
        string token = System.Text.Json.JsonDocument.Parse(Text(preview)).RootElement.GetProperty("confirmToken").GetString()!;
        var confirm = new Dictionary<string, object?> { ["confirmToken"] = token };

        Assert.True((await stranger.CallToolAsync("bulk_update", confirm, cancellationToken: Ct)).IsError);
        Assert.Equal("Tool bulk_update refused the call: a confirmToken issued to someone else.", Assert.Single(log.Entries, e => e.Category == ExpectedToolErrors.LogCategory).Message);

        Assert.NotEqual(true, (await client.CallToolAsync("bulk_update", confirm, cancellationToken: Ct)).IsError);
        Assert.Single(log.Entries, e => e.Message == $"Ticketing API PUT /tickets/{TicketId} failed with 500 (server_error) (attempt 1); not retrying.");
    }

    [Fact]
    public async Task Anything_unexpected_is_left_to_the_sdk_which_logs_it_as_an_error()
    {
        static ValueTask<CallToolResult> Throw(Exception ex) => throw ex;

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ExpectedToolErrors.GuardAsync(() => Throw(new InvalidOperationException("internal detail")), "t", null));
        // A protocol error is answered as a JSON-RPC error, and a cancelled call isn't answered at all.
        await Assert.ThrowsAsync<McpProtocolException>(async () =>
            await ExpectedToolErrors.GuardAsync(() => Throw(new McpProtocolException("denied", McpErrorCode.InvalidRequest)), "t", null));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await ExpectedToolErrors.GuardAsync(() => Throw(new OperationCanceledException()), "t", null));
    }

    [Fact]
    public async Task Starting_up_reads_no_data_protection_keys()
    {
        var log = new LogCollector();
        await using var factory = new McpServerFactory();
        await using WebApplicationFactory<Program> server = Server(factory, log, everything: true);
        using HttpClient http = server.CreateClient();
        using HttpResponseMessage r = await http.GetAsync("/healthz", Ct);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        // In a container the key ring warns, at every start, that its keys aren't encrypted and won't outlive the container.
        Assert.DoesNotContain(log.Entries, e => e.Category.StartsWith("Microsoft.AspNetCore.DataProtection", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Token_validation_steps_are_left_out_of_the_log_but_its_warnings_are_kept()
    {
        var log = new LogCollector();
        await using var factory = new McpServerFactory();
        await using WebApplicationFactory<Program> server = Server(factory, log, everything: false);

        // The category the hosted server's token validation logs under: four information lines a request, most of its log.
        ILogger logger = server.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Microsoft.IdentityModel.LoggingExtensions.IdentityLoggerAdapter");

        Assert.False(logger.IsEnabled(LogLevel.Information));
        Assert.True(logger.IsEnabled(LogLevel.Warning));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "failed with 500")]
    [InlineData(HttpStatusCode.BadRequest, "failed with 400")]
    public async Task A_request_the_api_fails_for_good_is_logged_with_the_ticket_and_status(HttpStatusCode status, string expected)
    {
        var log = new LogCollector();
        using var logs = LoggerFactory.Create(b => b.AddProvider(log));
        var id = Guid.Parse("66666666-6666-6666-6666-666666666666");
        using var handler = new FakeHttpHandler();
        handler.Enqueue(status, """{"error":true,"message":"Pat Example's ticket couldn't be updated"}""");
        IOptions<TicketingOptions> opts = Options.Create(TestFactory.Options());
        using var limiter = new TicketingRateLimiter(opts);
        using var http = new HttpClient(handler);
        var client = new TicketingClient(http, opts, limiter, new TimeZoneOffsetResolver(opts, TimeProvider.System), logs.CreateLogger<TicketingClient>());

        await Assert.ThrowsAsync<TicketingApiException>(() =>
            client.UpdateTicketStatusAsync(id, "Closed", null, "done", new TicketUser("a", "b", "c@example.test"), 0, Ct));

        LogCollector.Entry entry = Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains($"PUT /tickets/{id:D}/status {expected}", entry.Message, StringComparison.Ordinal);
        // Neither the key nor the API's own message, which can quote the ticket.
        Assert.DoesNotContain(TestFactory.ApiKey, entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Pat Example", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_request_that_gets_no_answer_is_logged_with_the_ticket()
    {
        // A comment isn't sent twice once it may have arrived, so each of these is final.
        (Exception Thrown, string Expected)[] cases =
        [
            (new HttpRequestException(HttpRequestError.ResponseEnded), "ResponseEnded"),
            (new TaskCanceledException(), "a timeout"),
        ];

        foreach ((Exception thrown, string expected) in cases)
        {
            LogCollector log = await LogOfAsync(new Api(_ => throw thrown), client => Assert.ThrowsAsync<TicketingApiException>(() =>
                client.AddCommentAsync(Guid.Parse(TicketId), "hello", null, false, new TicketUser("a", "b", "c@example.test"), false, Ct)));

            Assert.Equal(
                $"Ticketing API POST /tickets/{TicketId}/activities failed with {expected} (attempt 1); not retrying.",
                Assert.Single(log.Entries, e => e.Level == LogLevel.Warning).Message);
        }
    }

    [Fact]
    public async Task A_success_without_the_item_is_logged_with_the_request_and_says_the_change_may_have_been_made()
    {
        var id = Guid.Parse(TicketId);
        var who = new TicketUser("a", "b", "c@example.test");
        (string Request, bool Write, bool Repeatable, Func<TicketingClient, Task> Send)[] cases =
        [
            ($"GET /tickets/{TicketId}", false, true, c => c.GetTicketAsync(id, false, 0, Ct)),
            ("POST /tickets", true, false, c => c.CreateTicketAsync(new TicketWrite { Title = "x" }, who, false, 0, Ct)),
            ($"PUT /tickets/{TicketId}", true, true, c => c.UpdateTicketAsync(id, new TicketWrite { Title = "x" }, who, false, 0, Ct)),
            ($"PUT /tickets/{TicketId}/status", true, true, c => c.UpdateTicketStatusAsync(id, "Closed", null, null, who, 0, Ct)),
            ($"PUT /tickets/{TicketId}/status", true, false, c => c.UpdateTicketStatusAsync(id, "Closed", null, "a note", who, 0, Ct)),
            ($"POST /tickets/{TicketId}/activities", true, false, c => c.AddCommentAsync(id, "x", null, false, who, false, Ct)),
            ($"POST /tickets/{TicketId}/attachments", true, false, c => c.AddLinkAttachmentsAsync(id, [], "x", null, false, who, false, 0, Ct)),
            ($"POST /tickets/{TicketId}/attachments", true, false, c => c.UploadFilesAsync(id, [], "x", null, false, who, false, 0, Ct)),
            ("GET /instance", false, true, c => c.GetInstanceAsync(0, Ct)),
        ];

        foreach ((string request, bool write, bool repeatable, Func<TicketingClient, Task> send) in cases)
        {
            LogCollector log = await LogOfAsync(new Api(_ => Ok("{}")), async client =>
            {
                TicketingApiException ex = await Assert.ThrowsAsync<TicketingApiException>(() => send(client));
                Assert.Equal(write, ex.MayHaveBeenCarriedOut);
                Assert.Equal(!repeatable, ex.OutcomeUnknown);
                Assert.Equal(request == $"GET /tickets/{TicketId}" ? HttpStatusCode.NotFound : HttpStatusCode.OK, ex.StatusCode);
            });

            Assert.Equal(
                $"Ticketing API {request} failed with a success status but nothing in the answer; not retrying.",
                Assert.Single(log.Entries, e => e.Level == LogLevel.Warning).Message);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_throttled_request_logs_how_long_the_api_asked_to_wait(bool asDate)
    {
        DateTimeOffset now = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);
        LogCollector log = await LogOfAsync(
            new Api(_ =>
            {
                HttpResponseMessage r = FakeHttpHandler.Json(HttpStatusCode.TooManyRequests, "{}");
                r.Headers.RetryAfter = asDate ? new RetryConditionHeaderValue(now.AddSeconds(1)) : new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                return r;
            }),
            client => Assert.ThrowsAsync<TicketingApiException>(() => client.ListTagCategoriesAsync(Ct)),
            new FixedTimeProvider(now));

        Assert.Equal(
            [
                "Ticketing API GET /tags returned 429 (attempt 1, Retry-After 1 s); retrying.",
                "Ticketing API GET /tags returned 429 (attempt 2, Retry-After 1 s); retrying.",
                "Ticketing API GET /tags failed with 429 (client_error) (attempt 3, Retry-After 1 s); not retrying.",
            ],
            log.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message));
    }

    [Theory]
    [InlineData(2, false, ", Retry-After 2 s")]
    [InlineData(2, true, ", Retry-After 2 s")]
    [InlineData(-30, true, "")]   // the clocks differ: the usual short wait applies
    public async Task The_wait_the_api_asked_for_is_kept(int seconds, bool asDate, string logged)
    {
        DateTimeOffset now = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);
        int calls = 0;
        var watch = new System.Diagnostics.Stopwatch();
        LogCollector log = await LogOfAsync(
            new Api(_ =>
            {
                if (++calls > 1)
                {
                    watch.Stop();
                    return Ok("""{"items":[]}""");
                }

                watch.Start();
                HttpResponseMessage r = FakeHttpHandler.Json(HttpStatusCode.TooManyRequests, "{}");
                r.Headers.RetryAfter = asDate ? new RetryConditionHeaderValue(now.AddSeconds(seconds)) : new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
                return r;
            }),
            client => client.ListTagCategoriesAsync(Ct),
            new FixedTimeProvider(now));

        Assert.Equal(2, calls);
        Assert.Equal($"Ticketing API GET /tags returned 429 (attempt 1{logged}); retrying.", Assert.Single(log.Entries, e => e.Level == LogLevel.Warning).Message);
        if (seconds > 0)
        {
            // Without it the first wait is at most 0.65 seconds; a timer may fire slightly early.
            Assert.True(watch.Elapsed > TimeSpan.FromSeconds(1.9), $"waited {watch.Elapsed}");
        }
    }

    // Asking again before the time the API named would only be refused again, and counts against the same limit.
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 60, false, "429 (client_error)")]
    [InlineData(HttpStatusCode.TooManyRequests, 60, true, "429 (client_error)")]
    [InlineData(HttpStatusCode.TooManyRequests, 11, false, "429 (client_error)")]
    [InlineData(HttpStatusCode.ServiceUnavailable, 60, false, "503 (server_error)")]
    public async Task A_longer_wait_than_a_call_can_take_ends_it_at_once(HttpStatusCode status, int seconds, bool asDate, string logged)
    {
        DateTimeOffset now = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);
        int calls = 0;
        TicketingApiException? failure = null;
        LogCollector log = await LogOfAsync(
            new Api(_ =>
            {
                calls++;
                HttpResponseMessage r = FakeHttpHandler.Json(status, "{}");
                r.Headers.RetryAfter = asDate ? new RetryConditionHeaderValue(now.AddSeconds(seconds)) : new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
                return r;
            }),
            async client => failure = await Assert.ThrowsAsync<TicketingApiException>(() => client.ListTagCategoriesAsync(Ct)),
            new FixedTimeProvider(now));

        Assert.Equal(1, calls);
        Assert.Equal((status, status == HttpStatusCode.TooManyRequests), (failure!.StatusCode, failure.IsRateLimited));
        Assert.Equal(
            $"Ticketing API GET /tags failed with {logged} (attempt 1, Retry-After {seconds} s); not retrying.",
            Assert.Single(log.Entries, e => e.Level == LogLevel.Warning).Message);
    }

    [Fact]
    public void The_collector_leaves_out_what_another_server_in_the_process_may_have_logged()
    {
        var log = new LogCollector();

        log.CreateLogger("Microsoft.IdentityModel.LoggingExtensions.IdentityLoggerAdapter").LogError("another server's token");
        log.CreateLogger("Microsoft.AspNetCore").LogError("this server's");

        Assert.Equal("this server's", Assert.Single(log.Entries).Message);
    }
}
