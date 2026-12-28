using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using TeamsWork.Ticketing.Mcp.Configuration;
using TeamsWork.Ticketing.Mcp.Observability;
using TeamsWork.Ticketing.Mcp.Ticketing;
using TeamsWork.Ticketing.Mcp.Ticketing.Models;
using TeamsWork.Ticketing.Mcp.Tools;

namespace TeamsWork.Ticketing.Mcp.Tests;

/// <summary>What agents get back: several briefs in one call, results without what no tool takes, custom fields by title, and how use is measured.</summary>
public sealed class AgentOutputTests
{
    private static string Id(int n) => $"66666666-6666-6666-6666-{n:D12}";

    private static int NumberIn(HttpRequestMessage request) =>
        int.Parse(request.RequestUri!.AbsolutePath.Split("/tickets/")[1].Split('/')[0][^12..], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A help desk with tickets 1 to 9, whose other numbers don't exist.</summary>
    private static HttpResponseMessage? Desk(HttpRequestMessage request) => DeskOf(request, 9, deleted: 0);

    /// <summary>A help desk with tickets 1 to <paramref name="newest"/>, but for one that was deleted.</summary>
    private static HttpResponseMessage? DeskOf(HttpRequestMessage request, int newest, int deleted)
    {
        string path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/tickets", StringComparison.Ordinal))
        {
            // Newest first, a page at a time, as a number lookup reads them.
            Dictionary<string, string> query = TestFactory.Query(request.RequestUri);
            int Given(string name, int otherwise) => query.TryGetValue(name, out string? value) ? int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : otherwise;
            IEnumerable<string> rows = Enumerable.Range(1, newest).Reverse().Where(n => n != deleted && (!query.ContainsKey("search") || Given("search", 0) == n))
                .Skip(Given("offset", 0)).Take(Given("limit", 10)).Select(n => $$"""{"id":"{{Id(n)}}","ticketNo":{{n}},"title":"T{{n}}","status":"Open"}""");
            return ToolHost.Ok($$"""{"items":[{{string.Join(',', rows)}}],"itemCount":{{newest}}}""");
        }

        if (!path.Contains("/tickets/", StringComparison.Ordinal))
        {
            return null;
        }

        int number = NumberIn(request);
        return number > newest || number == deleted ? FakeHttpHandler.Json(HttpStatusCode.NotFound, "{}")
            : path.EndsWith("/activities", StringComparison.Ordinal)
                ? ToolHost.Ok($$"""{"items":[{{string.Join(',', Enumerable.Range(1, 6).Select(n => $$$"""{"id":"a{{{n}}}","action":"commented","comment":"Reply {{{n}}}\nFrom: Pat <pat@example.test>\nSent: Monday, January 5, 2026 9:00 AM\nTo: Help\nSubject: x\n\nolder","createdOn":"2026-01-0{{{n}}}T00:00:00Z","user":{"id":"p","name":"Pat","email":"pat@example.test"}}"""))}}]}""")
            : path.EndsWith("/attachments", StringComparison.Ordinal) ? ToolHost.Ok("""{"items":[{"id":"file-1","filename":"log.txt"}]}""")
            : ToolHost.Ok($$$"""{"item":{"id":"{{{Id(number)}}}","ticketNo":{{{number}}},"title":"T{{{number}}}","status":"Open","expectedDate":""}}""");
    }

    // ---- get_ticket_brief for several tickets -----------------------------------------------------------------------

    [Fact]
    public async Task Several_tickets_are_read_in_one_call()
    {
        await using ToolHost host = await ToolHost.StartAsync(Desk);

        (bool error, string text) = await host.CallAsync("get_ticket_brief", """{"tickets":[2,"#1","3"]}""");

        Assert.False(error, text);
        JsonElement result = JsonDocument.Parse(text).RootElement;
        JsonElement[] items = result.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal([2, 1, 3], items.Select(i => i.GetProperty("ticketNo").GetInt32()));   // in the order asked for
        Assert.All(items, i => Assert.Equal(3, i.GetProperty("activities").GetArrayLength()));
        Assert.False(result.TryGetProperty("errors", out _));
        Assert.False(result.TryGetProperty("notReached", out _));

        // What is true of each is said once, and the settings are read once.
        Assert.All(items, i => Assert.DoesNotContain("Older activity", i.GetRawText(), StringComparison.Ordinal));
        Assert.Contains("Older activity", result.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.Single(host.Requests, r => r.Path.EndsWith("/instance", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_single_ticket_keeps_its_own_shape()
    {
        await using ToolHost host = await ToolHost.StartAsync(Desk);

        (_, string one) = await host.CallAsync("get_ticket_brief", """{"ticket":"1"}""");
        (_, string listed) = await host.CallAsync("get_ticket_brief", """{"tickets":["1"]}""");

        JsonElement brief = JsonDocument.Parse(one).RootElement;
        Assert.Equal(1, brief.GetProperty("ticketNo").GetInt32());
        Assert.Equal(5, brief.GetProperty("activities").GetArrayLength());
        Assert.Contains("Older activity", brief.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.Equal(5, JsonDocument.Parse(listed).RootElement.GetProperty("items")[0].GetProperty("activities").GetArrayLength());
    }

    [Fact]
    public async Task A_ticket_that_cannot_be_read_does_not_cost_the_others()
    {
        await using ToolHost host = await ToolHost.StartAsync(Desk);

        (bool error, string text) = await host.CallAsync("get_ticket_brief", $$"""{"tickets":["1","404","{{Id(77)}}","nonsense","1"]}""");

        Assert.False(error, text);
        JsonElement result = JsonDocument.Parse(text).RootElement;
        Assert.Equal(1, Assert.Single(result.GetProperty("items").EnumerateArray()).GetProperty("ticketNo").GetInt32());   // named twice, read once
        JsonElement[] errors = result.GetProperty("errors").EnumerateArray().ToArray();
        Assert.Equal(["404", Id(77), "nonsense"], errors.Select(e => e.GetProperty("ticket").GetString()));
        Assert.Contains("no ticket number 404", errors[0].GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Contains("must be a ticket number", errors[2].GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.False(result.TryGetProperty("notReached", out _));
    }

    [Fact]
    public async Task An_entry_that_is_no_reference_does_not_cost_the_others()
    {
        await using ToolHost host = await ToolHost.StartAsync(Desk);

        (bool error, string text) = await host.CallAsync("get_ticket_brief", $$"""{"tickets":["","  ","{{new string('9', 5000)}}","1"],"activities":0}""");

        Assert.False(error, text);
        JsonElement result = JsonDocument.Parse(text).RootElement;
        Assert.Equal(1, Assert.Single(result.GetProperty("items").EnumerateArray()).GetProperty("ticketNo").GetInt32());
        JsonElement[] errors = result.GetProperty("errors").EnumerateArray().ToArray();
        Assert.Equal(3, errors.Length);
        Assert.All(errors, e => Assert.Contains("'tickets'", e.GetProperty("error").GetString(), StringComparison.Ordinal));
        Assert.True(text.Length < 1000, text);   // what was too long isn't sent back
    }

    [Fact]
    public async Task Tickets_the_quota_did_not_reach_are_listed()
    {
        // The listing that finds the numbers, then the settings and two tickets of three requests, leave none for the rest.
        await using ToolHost host = await ToolHost.StartAsync(Desk, new() { ["Ticketing:MaxUpstreamRequestsPerCallerPerMinute"] = "8" });

        (bool error, string text) = await host.CallAsync("get_ticket_brief", $$"""{"tickets":["{{Id(1)}}","{{Id(2)}}","{{Id(3)}}","{{Id(4)}}","{{Id(5)}}"]}""");

        Assert.False(error, text);
        JsonElement result = JsonDocument.Parse(text).RootElement;
        int read = result.GetProperty("items").GetArrayLength();
        List<string?> notReached = result.GetProperty("notReached").EnumerateArray().Select(n => n.GetString()).ToList();
        Assert.InRange(read, 1, 2);
        Assert.Equal(5, read + notReached.Count);
        Assert.Contains(Id(5), notReached);
        Assert.False(result.TryGetProperty("errors", out _), text);
        Assert.Contains("after a minute", result.GetProperty("hint").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"tickets":["404","405"]}""", "no ticket number 405", "refused the call")]
    [InlineData("""{"ticket":"1","tickets":["2"]}""", "not both", "refused the call")]
    [InlineData("""{"ticket":"","tickets":["404"]}""", "no ticket number 404", "refused the call")]   // a blank 'ticket' is none
    [InlineData("""{"tickets":["1","2","3","4","5","6"]}""", "'tickets'", "refused the call")]
    [InlineData("""{"tickets":[]}""", "needs 'ticket'", "a required argument is missing")]
    [InlineData("""{"tickets":["66666666-6666-6666-6666-000000000077"]}""", "", "the Ticketing API found nothing there")]
    public async Task Briefs_that_all_fail_are_a_failed_call(string arguments, string expected, string logged)
    {
        await using ToolHost host = await ToolHost.StartAsync(Desk);

        (bool error, string text) = await host.CallAsync("get_ticket_brief", arguments);

        Assert.True(error, text);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.Contains(logged, Assert.Single(host.Log.Entries, e => e.Category == ExpectedToolErrors.LogCategory).Message, StringComparison.Ordinal);
    }

    // The HTML of several long threads at once could take more memory than a small container has.
    [Fact]
    public async Task Html_is_for_one_ticket_at_a_time()
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync("get_ticket_brief", $$"""{"tickets":["{{ToolHost.TicketId}}","{{ToolHost.JaneId}}"],"includeHtml":true}""");
        (bool oneError, string one) = await host.CallAsync("get_ticket_brief", $$"""{"tickets":["{{ToolHost.TicketId}}"],"includeHtml":true}""");

        Assert.True(error, text);
        Assert.Contains("'includeHtml' is for one ticket at a time", text, StringComparison.Ordinal);
        Assert.False(oneError, one);
    }

    // Looking up a number can take many requests, so several numbers share what one may take.
    [Fact]
    public async Task Number_lookups_share_one_budget()
    {
        await using ToolHost host = await ToolHost.StartAsync(Desk, new() { ["Ticketing:MaxScanTickets"] = "100" });

        (bool error, string text) = await host.CallAsync("get_ticket_brief", """{"tickets":["401","402","403","404","405"]}""");

        Assert.True(error, text);
        Assert.Contains("before the lookups for this batch", text, StringComparison.Ordinal);
        Assert.Equal(5, host.Requests.Count);   // an even part of the 100 rows is one search each
    }

    [Fact]
    public async Task A_missing_number_does_not_use_up_the_lookups_of_the_others()
    {
        await using ToolHost host = await ToolHost.StartAsync(r => DeskOf(r, 5000, deleted: 1500));

        (bool error, string text) = await host.CallAsync("get_ticket_brief", """{"tickets":["1500","4000","20"],"activities":0}""");

        Assert.False(error, text);
        JsonElement result = JsonDocument.Parse(text).RootElement;
        Assert.Equal([4000, 20], result.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("ticketNo").GetInt32()));
        Assert.Contains("no ticket number 1500", Assert.Single(result.GetProperty("errors").EnumerateArray()).GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    // Only a number that has to be looked up takes part of what the lookups may read.
    [Theory]
    [InlineData("\"66666666-6666-6666-6666-000000000001\",\"66666666-6666-6666-6666-000000000002\",\"66666666-6666-6666-6666-000000000003\"")]
    [InlineData("\"\",\" \",\"nonsense\",\"bad\"")]
    [InlineData("\"#                                                                    1\"")]   // longer than a reference may be
    [InlineData("\"OPS-1\",\"OPS-2\"")]   // may be another system's, so refused
    [InlineData("\"#4000\",\"4000\"")]
    public async Task Tickets_that_need_no_lookup_leave_it_all_to_the_one_that_does(string others)
    {
        int[] pages = await PagesAsync($$"""{"tickets":["4000",{{others}}],"activities":0}""");
        int[] alone = await PagesAsync("""{"ticket":"4000","activities":0}""");

        Assert.NotEmpty(pages);
        Assert.Equal(alone, pages);

        // The sizes of the pages read by number: this desk's search finds nothing.
        static async Task<int[]> PagesAsync(string arguments)
        {
            var sizes = new ConcurrentQueue<int>();
            await using ToolHost host = await ToolHost.StartAsync(r =>
            {
                if (!r.RequestUri!.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal))
                {
                    return DeskOf(r, 5000, deleted: 0);
                }

                Dictionary<string, string> query = TestFactory.Query(r.RequestUri);
                if (query.ContainsKey("search"))
                {
                    return ToolHost.Ok("""{"items":[],"itemCount":0}""");
                }

                sizes.Enqueue(int.Parse(query["limit"], System.Globalization.CultureInfo.InvariantCulture));
                return DeskOf(r, 5000, deleted: 0);
            });
            (bool error, string text) = await host.CallAsync("get_ticket_brief", arguments);
            Assert.False(error, text);
            return [.. sizes];
        }
    }

    [Fact]
    public async Task A_missing_number_given_twice_is_looked_up_once()
    {
        (int once, _) = await LookupsAsync("""{"tickets":["10","1"],"activities":0}""");
        (int twice, JsonElement result) = await LookupsAsync("""{"tickets":["10","#10","1"],"activities":0}""");

        Assert.Equal(once, twice);
        Assert.Equal(1, Assert.Single(result.GetProperty("items").EnumerateArray()).GetProperty("ticketNo").GetInt32());
        JsonElement[] errors = result.GetProperty("errors").EnumerateArray().ToArray();
        Assert.Equal(["10", "#10"], errors.Select(e => e.GetProperty("ticket").GetString()));
        Assert.All(errors, e => Assert.Contains("no ticket number 10", e.GetProperty("error").GetString(), StringComparison.Ordinal));

        static async Task<(int Requests, JsonElement Result)> LookupsAsync(string arguments)
        {
            await using ToolHost host = await ToolHost.StartAsync(Desk);
            (bool error, string text) = await host.CallAsync("get_ticket_brief", arguments);
            Assert.False(error, text);
            return (host.Requests.Count(r => r.Path.EndsWith("/tickets", StringComparison.Ordinal)), JsonDocument.Parse(text).RootElement);
        }
    }

    // Each entry is answered for, also one that names a ticket given before in another way.
    [Fact]
    public async Task A_ticket_that_cannot_be_read_is_reported_for_each_way_it_was_given()
    {
        await using ToolHost host = await ToolHost.StartAsync(r =>
            r.RequestUri!.AbsolutePath.EndsWith(Id(1), StringComparison.Ordinal) ? FakeHttpHandler.Json(HttpStatusCode.Forbidden, "{}") : Desk(r));

        (bool error, string text) = await host.CallAsync("get_ticket_brief", $$"""{"tickets":["1","{{Id(1)}}","2"],"activities":0}""");

        Assert.False(error, text);
        JsonElement result = JsonDocument.Parse(text).RootElement;
        Assert.Equal(2, Assert.Single(result.GetProperty("items").EnumerateArray()).GetProperty("ticketNo").GetInt32());
        Assert.Equal(["1", Id(1)], result.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("ticket").GetString()));
    }

    // Without quota left the prefix can't be checked, but the number alone, which that refusal asks for, would do no better.
    [Theory]
    [InlineData("""{"ticket":"OPS-5"}""")]
    [InlineData("""{"tickets":["OPS-5","6"]}""")]
    public async Task A_prefix_not_checked_for_lack_of_quota_is_put_down_to_the_quota(string arguments)
    {
        await using ToolHost host = await ToolHost.StartAsync(Desk, new() { ["Ticketing:MaxUpstreamRequestsPerCallerPerMinute"] = "1" });
        await host.CallAsync("list_tickets", "{}");

        (bool error, string text) = await host.CallAsync("get_ticket_brief", arguments);

        Assert.True(error, text);
        Assert.Contains("Wait a minute", text, StringComparison.Ordinal);
        Assert.DoesNotContain("prefix", text, StringComparison.Ordinal);
        Assert.Single(host.Requests);
    }

    // The same for a list, whose filter, state labels and field titles all come from the settings, and for the prefixes of numbers.
    [Theory]
    [InlineData("list_tickets", """{"status":"Open","select":"customFields"}""", 1)]
    [InlineData("list_tickets", """{"select":"customFields"}""", 1)]
    [InlineData("list_tickets", """{"status":"Open","statusId":"s2"}""", 1)]
    [InlineData("list_tickets", """{"title":"plain"}""", 0)]
    [InlineData("get_ticket_brief", """{"tickets":["OPS-1","OPS-2","OPS-3"]}""", 1)]
    public async Task Settings_that_cannot_be_read_are_not_asked_for_again(string tool, string arguments, int reads)
    {
        await using ToolHost host = await ToolHost.StartAsync(r =>
            r.RequestUri!.AbsolutePath.EndsWith("/instance", StringComparison.Ordinal) ? FakeHttpHandler.Json(HttpStatusCode.Forbidden, "{}")
            : !r.RequestUri.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal) ? null
            : TestFactory.Query(r.RequestUri).ContainsKey("title") ? ToolHost.Ok($$"""{"items":[{"id":"{{Id(1)}}","ticketNo":1,"status":"Open"}],"itemCount":1}""")
            : ToolHost.Ok($$$"""{"items":[{"id":"{{{Id(1)}}}","ticketNo":1,"status":"s2","customFields":{"{{{Device}}}":["o1"]}}],"itemCount":1}"""));

        await host.CallAsync(tool, arguments);

        Assert.Equal(reads, host.Requests.Count(r => r.Path.EndsWith("/instance", StringComparison.Ordinal)));
    }

    // A failed read of the settings isn't cached, so tickets read one by one would each repeat it.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Settings_that_cannot_be_read_are_asked_for_once(int activities)
    {
        await using ToolHost host = await ToolHost.StartAsync(r =>
            r.RequestUri!.AbsolutePath.EndsWith("/instance", StringComparison.Ordinal) ? FakeHttpHandler.Json(HttpStatusCode.Forbidden, "{}") : Desk(r));

        (bool error, string text) = await host.CallAsync("get_ticket_brief", $$"""{"tickets":["{{Id(1)}}","{{Id(2)}}","{{Id(3)}}"],"activities":{{activities}}}""");

        Assert.False(error, text);
        Assert.Equal(3, JsonDocument.Parse(text).RootElement.GetProperty("items").GetArrayLength());
        Assert.Single(host.Requests, r => r.Path.EndsWith("/instance", StringComparison.Ordinal));
    }

    // Clients give up on a call after about 30 seconds, and would lose the tickets that were read with it.
    [Theory]
    [InlineData(12, 2)]
    [InlineData(1, 5)]
    public async Task A_slow_api_leaves_the_rest_for_another_call(int secondsEach, int expected)
    {
        var clock = new Clock();
        var handler = new FakeHttpHandler();
        for (int n = 1; n <= 5; n++)
        {
            handler.Enqueue(r =>
            {
                clock.Advance(TimeSpan.FromSeconds(secondsEach));
                return ToolHost.Ok($$$"""{"item":{"id":"{{{Id(NumberIn(r))}}}","ticketNo":{{{NumberIn(r)}}}}}""");
            });
        }

        (TicketingClient client, InstanceCache cache, var options) = NewToolsTests.Build(handler);
        string text = await new LookupTools(client, cache, options, clock).GetTicketBrief(
            tickets: [Id(1), Id(2), Id(3), Id(4), Id(5)], activities: 0, cancellationToken: TestContext.Current.CancellationToken);

        JsonElement result = JsonDocument.Parse(text).RootElement;
        Assert.Equal(expected, result.GetProperty("items").GetArrayLength());
        Assert.Equal(5 - expected, result.TryGetProperty("notReached", out JsonElement rest) ? rest.GetArrayLength() : 0);
        Assert.Equal(expected < 5, result.TryGetProperty("hint", out JsonElement hint) && hint.GetString()!.StartsWith("Time ran out", StringComparison.Ordinal));
    }

    // With one ticket there is nothing read that a late answer would lose, whichever way it is given.
    [Fact]
    public async Task A_list_of_one_is_read_however_long_its_lookup_took()
    {
        var clock = new Clock();
        var handler = new FakeHttpHandler();
        handler.Enqueue(_ =>
        {
            clock.Advance(TimeSpan.FromSeconds(21));
            return ToolHost.Ok($$"""{"items":[{"id":"{{Id(1)}}","ticketNo":1}]}""");
        });
        handler.Enqueue(HttpStatusCode.OK, $$$"""{"item":{"id":"{{{Id(1)}}}","ticketNo":1}}""");

        (TicketingClient client, InstanceCache cache, var options) = NewToolsTests.Build(handler);
        string text = await new LookupTools(client, cache, options, clock).GetTicketBrief(
            tickets: ["1"], activities: 0, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, Assert.Single(JsonDocument.Parse(text).RootElement.GetProperty("items").EnumerateArray()).GetProperty("ticketNo").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_api_too_slow_to_read_any_ticket_is_a_failed_call(bool oneIsMissing)
    {
        var clock = new Clock();
        var handler = new FakeHttpHandler();
        foreach (int n in new[] { 1, 2 })
        {
            handler.Enqueue(_ =>
            {
                clock.Advance(TimeSpan.FromSeconds(12));
                return ToolHost.Ok($$"""{"items":[{"id":"{{Id(n)}}","ticketNo":{{n}}}]}""");
            });
            if (oneIsMissing && n == 1)
            {
                handler.Enqueue(HttpStatusCode.OK, """{"items":[{"id":"66666666-6666-6666-6666-000000000009","ticketNo":9}]}""");   // the newest is 9, so there is no 10
            }
        }

        (TicketingClient client, InstanceCache cache, var options) = NewToolsTests.Build(handler);
        McpException ex = await Assert.ThrowsAsync<McpException>(() => new LookupTools(client, cache, options, clock).GetTicketBrief(
            tickets: [oneIsMissing ? "10" : "1", "2", "3"], activities: 0, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("too slowly", ex.Message, StringComparison.Ordinal);
        Assert.Equal(oneIsMissing, ex.Message.Contains("no ticket number 10", StringComparison.Ordinal));
    }

    // A read already under way when time runs out would keep the call past what a client waits, and lose what was read.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_read_that_hangs_does_not_cost_the_tickets_already_read(bool lookup)
    {
        var clock = new Clock { RunsTimers = true };
        (LookupTools tools, _) = Hanging(clock, hangs: lookup ? "/tickets" : Id(3), after: TimeSpan.FromSeconds(26), others: lookup ? 0 : 2);

        // A number is looked up before any ticket is read, so then none is.
        Task<string> call = tools.GetTicketBrief(tickets: lookup ? ["7", Id(1)] : [Id(1), Id(2), Id(3)], activities: 0, cancellationToken: TestContext.Current.CancellationToken);

        if (lookup)
        {
            McpException ex = await Assert.ThrowsAsync<McpException>(() => call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.StartsWith("The Ticketing API is answering too slowly", ex.Message, StringComparison.Ordinal);
            return;
        }

        JsonElement result = JsonDocument.Parse(await call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal([1, 2], result.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("ticketNo").GetInt32()));
        Assert.Equal([Id(3)], result.GetProperty("notReached").EnumerateArray().Select(i => i.GetString()));
        Assert.StartsWith("Time ran out", result.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.False(result.TryGetProperty("errors", out _));
    }

    // One that is only slow is waited for a little longer than new ones are started.
    [Fact]
    public async Task A_read_under_way_gets_a_few_seconds_more()
    {
        var clock = new Clock { RunsTimers = true };
        (LookupTools tools, HangingHandler handler) = Hanging(clock, hangs: Id(2), after: TimeSpan.FromSeconds(22), others: 1);

        Task<string> call = tools.GetTicketBrief(tickets: [Id(1), Id(2)], activities: 0, cancellationToken: TestContext.Current.CancellationToken);
        await handler.Hung.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        handler.Release.SetResult();

        JsonElement result = JsonDocument.Parse(await call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal([1, 2], result.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("ticketNo").GetInt32()));
        Assert.False(result.TryGetProperty("notReached", out _));
    }

    // The caller's own cancellation ends the call, and a single ticket is waited for as long as in a call of its own.
    [Fact]
    public async Task Only_the_time_for_several_tickets_is_limited_and_a_caller_can_still_cancel()
    {
        using var caller = new CancellationTokenSource();
        (LookupTools cancelled, HangingHandler first) = Hanging(new Clock { RunsTimers = true }, hangs: Id(2), after: TimeSpan.Zero, others: 1);
        Task<string> several = cancelled.GetTicketBrief(tickets: [Id(1), Id(2)], activities: 0, cancellationToken: caller.Token);
        await first.Hung.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => several.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        (LookupTools alone, HangingHandler second) = Hanging(new Clock { RunsTimers = true }, hangs: Id(2), after: TimeSpan.FromSeconds(26), others: 0);
        Task<string> one = alone.GetTicketBrief(tickets: [Id(2)], activities: 0, cancellationToken: TestContext.Current.CancellationToken);
        await second.Hung.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        second.Release.SetResult();
        Assert.Equal(1, JsonDocument.Parse(await one.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).RootElement.GetProperty("items").GetArrayLength());
    }

    private static (LookupTools Tools, HangingHandler Handler) Hanging(Clock clock, string hangs, TimeSpan after, int others)
    {
        var handler = new HangingHandler(clock, hangs, after, others);
        var time = new FixedTimeProvider(new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero));
        TicketingOptions options = TestFactory.Options();
        IOptions<TicketingOptions> wrapped = Options.Create(options);
        var cache = new InstanceCache(wrapped, new TimeZoneOffsetResolver(wrapped, time), time);
        return (new LookupTools(TestFactory.Client(handler, options, time), cache, wrapped, clock), handler);
    }

    /// <summary>
    /// Answers every ticket but the one that hangs. That one, once <paramref name="others"/> have been answered, moves the
    /// clock on and then waits to be released or cancelled.
    /// </summary>
    private sealed class HangingHandler(Clock clock, string hangs, TimeSpan after, int others) : HttpMessageHandler
    {
        private readonly SemaphoreSlim _answered = new(0);

        public TaskCompletionSource Hung { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(hangs, StringComparison.Ordinal))
            {
                for (int i = 0; i < others; i++)
                {
                    await _answered.WaitAsync(cancellationToken);
                }

                await Task.Delay(200, cancellationToken);   // for what was answered to be read
                clock.Advance(after);
                Hung.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            int number = NumberIn(request);
            _answered.Release();
            return ToolHost.Ok($$$"""{"item":{"id":"{{{Id(number)}}}","ticketNo":{{{number}}}}}""");
        }
    }

    private sealed class Clock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private long _ticks;

        /// <summary>Whether timers made from this clock go off as it is moved; otherwise they follow the real time.</summary>
        public bool RunsTimers { get; init; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (!RunsTimers)
            {
                return base.CreateTimer(callback, state, dueTime, period);
            }

            var timer = new ManualTimer(() => callback(state), dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : GetTimestamp() + dueTime.Ticks);
            lock (_timers)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        private sealed class ManualTimer(Action callback, long due) : ITimer
        {
            private int _done;

            public void Run(long now)
            {
                if (now >= due && Interlocked.Exchange(ref _done, 1) == 0)
                {
                    callback();
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() => Interlocked.Exchange(ref _done, 1);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by)
        {
            long now = Interlocked.Add(ref _ticks, by.Ticks);
            ManualTimer[] timers;
            lock (_timers)
            {
                timers = [.. _timers];
            }

            foreach (ManualTimer timer in timers)
            {
                timer.Run(now);
            }
        }
    }

    // ---- Results without what no tool takes -------------------------------------------------------------------------

    [Fact]
    public async Task Results_leave_out_ids_no_tool_takes_and_say_a_cut_reply_once()
    {
        await using ToolHost host = await ToolHost.StartAsync(Desk);

        (_, string activities) = await host.CallAsync("list_ticket_activities", """{"ticket":"1"}""");
        (_, string whole) = await host.CallAsync("list_ticket_activities", """{"ticket":"1","maxChars":20000}""");
        (_, string brief) = await host.CallAsync("get_ticket_brief", """{"ticket":"1"}""");
        (_, string attachments) = await host.CallAsync("list_ticket_attachments", """{"ticket":"1"}""");

        JsonElement first = JsonDocument.Parse(activities).RootElement.GetProperty("items")[0];
        Assert.Equal("Reply 1 [quoted reply cut]", first.GetProperty("text").GetString());
        Assert.False(first.TryGetProperty("id", out _));
        Assert.Contains("maxChars=20000", JsonDocument.Parse(activities).RootElement.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.Single(activities.Split("maxChars=20000")[1..]);
        Assert.Contains("maxChars=20000", JsonDocument.Parse(brief).RootElement.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("maxChars=20000", whole, StringComparison.Ordinal);
        Assert.Contains("older", whole, StringComparison.Ordinal);
        Assert.DoesNotContain("expectedDate", brief, StringComparison.Ordinal);
        Assert.DoesNotContain("file-1", attachments + brief, StringComparison.Ordinal);
        Assert.Contains("log.txt", attachments, StringComparison.Ordinal);
    }

    [Fact]
    public void A_row_shows_tags_by_text_and_a_single_ticket_with_their_categories()
    {
        var ticket = JsonSerializer.Deserialize<Ticket>(
            """{"id":"t","tags":[{"tagCategoryId":"net","text":"Wifi"},{"tagCategoryId":"net","text":"VPN"},{"tagCategoryId":"acc","text":"vpn"}]}""")!;

        Assert.Equal(
            """["Wifi",{"text":"VPN","tagCategoryId":"net"},{"text":"vpn","tagCategoryId":"acc"}]""", TicketViews.Row(ticket)["tags"]!.ToJsonString());
        Assert.Equal("net", (string?)TicketViews.Detail(ticket, includeHtml: false)["tags"]![0]!["tagCategoryId"]);
    }

    // ---- Custom fields by title -------------------------------------------------------------------------------------

    private const string Device = "11111111-1111-1111-1111-111111111111";
    private const string Room = "22222222-2222-2222-2222-222222222222";
    private const string RoomToo = "33333333-3333-3333-3333-333333333333";
    private const string Gone = "44444444-4444-4444-4444-444444444444";
    private const string Hidden = "55555555-5555-5555-5555-555555555555";

    private static Instance Fields => JsonSerializer.Deserialize<Instance>(
        $$"""
        {"id":"i","customFields":[
          {"id":"{{Device}}","title":"Device","type":"list","isMultiple":true,"options":[{"key":"o1","text":"Laptop"},{"key":"o2","text":"o1"},{"key":"o3","text":"Phone"},{"key":"o4","text":"phone"},{"key":"o5"}]},
          {"id":"{{Room}}","title":"Room","type":"text"},
          {"id":"{{RoomToo}}","title":"room","type":"text"},
          {"id":"{{Hidden}}","title":"Device","type":"text","status":"hidden"}]}
        """)!;

    [Fact]
    public void Custom_fields_are_shown_by_title_and_options_by_text()
    {
        JsonElement values = JsonDocument.Parse(
            $$"""{"{{Device.ToUpperInvariant()}}":["o1","o3"],"{{Gone}}":"kept","{{Hidden}}":"x"}""").RootElement;

        JsonNode shown = InstanceLookup.NamedCustomFields(values, Fields)!;

        Assert.Equal($$"""{"Device":["Laptop","Phone"],"{{Gone}}":"kept","{{Hidden}}":"x"}""", shown.ToJsonString());
    }

    // A title may be in use already: by a value the settings know no field for, or by the field's own, sent twice.
    [Theory]
    [InlineData("""{"aaaaaaaa-0000-0000-0000-000000000000":"a","Notes":"b"}""")]
    [InlineData("""{"notes":"b","aaaaaaaa-0000-0000-0000-000000000000":"a"}""")]
    [InlineData("""{"aaaaaaaa-0000-0000-0000-000000000000":"a","AAAAAAAA-0000-0000-0000-000000000000":"b"}""")]
    public void No_custom_field_value_is_lost_to_a_title(string values)
    {
        Instance instance = JsonSerializer.Deserialize<Instance>("""{"id":"i","customFields":[{"id":"aaaaaaaa-0000-0000-0000-000000000000","title":"Notes","type":"text"}]}""")!;

        JsonObject shown = InstanceLookup.NamedCustomFields(JsonDocument.Parse(values).RootElement, instance)!.AsObject();

        Assert.Equal(["a", "b"], shown.Select(p => p.Value!.GetValue<string>()).Order());
        Assert.Equal(2, shown.Select(p => p.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    // An ID or key stays wherever the title or text would be read as something else.
    [Fact]
    public void What_is_shown_can_be_passed_back_and_means_the_same()
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            $$"""{"{{Device}}":["o1","o2","o3","o4","o5"],"{{Room}}":"4.01","{{RoomToo}}":"4.02"}""")!;

        JsonNode shown = InstanceLookup.NamedCustomFields(JsonSerializer.SerializeToElement(values), Fields)!;
        JsonElement written = InstanceLookup.CheckCustomFields(shown.Deserialize<Dictionary<string, JsonElement>>()!, Fields);

        Assert.Equal("""["Laptop","o2","Phone","o4","o5"]""", shown["Device"]!.ToJsonString());
        Assert.NotNull(shown[Room]);
        Assert.NotNull(shown[RoomToo]);
        Assert.Equal(JsonSerializer.Serialize(values), written.GetRawText());
    }

    [Fact]
    public async Task Both_tools_that_return_custom_fields_name_them()
    {
        string instance = JsonSerializer.Serialize(new { item = Fields });
        await using ToolHost host = await ToolHost.StartAsync(r =>
            r.RequestUri!.AbsolutePath.EndsWith("/instance", StringComparison.Ordinal) ? ToolHost.Ok(instance)
            : r.RequestUri.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal) ? ToolHost.Ok($$$"""{"items":[{"id":"{{{Id(1)}}}","ticketNo":1,"status":"Open","customFields":{"{{{Device}}}":["o1"]}}],"itemCount":1}""")
            : r.RequestUri.AbsolutePath.EndsWith(Id(1), StringComparison.Ordinal) ? ToolHost.Ok($$$$"""{"item":{"id":"{{{{Id(1)}}}}","ticketNo":1,"status":"Open","customFields":{"{{{{Device}}}}":["o1"]}}}""")
            : null);

        // The details alone promise one request, so before the settings have been read the ID is all there is.
        (_, string cold) = await host.CallAsync("get_ticket_brief", $$"""{"ticket":"{{Id(1)}}","activities":0}""");
        (_, string list) = await host.CallAsync("list_tickets", """{"select":"customFields"}""");
        (_, string brief) = await host.CallAsync("get_ticket_brief", $$"""{"ticket":"{{Id(1)}}"}""");
        (_, string warm) = await host.CallAsync("get_ticket_brief", $$"""{"ticket":"{{Id(1)}}","activities":0}""");

        Assert.Contains("\"customFields\":{\"Device\":[\"Laptop\"]}", list, StringComparison.Ordinal);
        Assert.Contains("\"customFields\":{\"Device\":[\"Laptop\"]}", brief, StringComparison.Ordinal);
        Assert.Contains("\"customFields\":{\"Device\":[\"Laptop\"]}", warm, StringComparison.Ordinal);
        Assert.Contains("\"customFields\":", cold, StringComparison.Ordinal);
    }

    // ---- How use is measured ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Tool_use_is_counted_by_names_this_server_defines()
    {
        var seen = new ConcurrentQueue<(string Instrument, long Value, string Tags)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == ServiceMetrics.MeterName && instrument.Name.StartsWith("ticketing.mcp.tool.", StringComparison.Ordinal))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            seen.Enqueue((instrument.Name, value, string.Join(' ', tags.ToArray().Select(t => $"{t.Key}={t.Value}")))));
        listener.Start();

        // Other tests' calls are measured in the same process, so only a tool made up for this one is looked at.
        const string Tool = "measured_tool";
        Tool tool = new() { Name = Tool, InputSchema = JsonDocument.Parse("""{"type":"object","properties":{"ticket":{"type":"string"},"limit":{"type":"integer"}}}""").RootElement };
        var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"ticket":"secret-value","secretName":1,"secretToo":2,"limit":null}""")!;
        List<string> names = ToolUsage.ArgumentNames(tool, arguments);
        ServiceMetrics.RecordToolCall(Tool, succeeded: true, names, 1234);
        ServiceMetrics.RecordToolCall(Tool, succeeded: false, [], null);

        await using ToolHost host = await ToolHost.StartAsync(Desk);
        (_, string whoami) = await host.CallAsync("whoami", "{}");
        await host.CallAsync("whoami", """{"user":"secret-value"}""");

        Assert.Equal(["ticket", ToolUsage.Other], names);
        Assert.Equal(
            [
                ("ticketing.mcp.tool.calls", 1, $"mcp.tool={Tool} outcome=ok"),
                ("ticketing.mcp.tool.arguments", 1, $"mcp.tool={Tool} mcp.argument=ticket"),
                ("ticketing.mcp.tool.arguments", 1, $"mcp.tool={Tool} mcp.argument=_other"),
                ("ticketing.mcp.tool.result.size", 1234, $"mcp.tool={Tool} outcome=ok"),
                ("ticketing.mcp.tool.calls", 1, $"mcp.tool={Tool} outcome=error"),
            ],
            seen.Where(s => s.Tags.Contains(Tool, StringComparison.Ordinal)));
        Assert.Contains(("ticketing.mcp.tool.result.size", (long)System.Text.Encoding.UTF8.GetByteCount(whoami), "mcp.tool=whoami outcome=ok"), seen);
        Assert.Contains(("ticketing.mcp.tool.arguments", 1, "mcp.tool=whoami mcp.argument=_other"), seen);
        Assert.DoesNotContain(seen, s => s.Tags.Contains("secret", StringComparison.Ordinal));
        Assert.Empty(ToolUsage.ArgumentNames(null, null));
        Assert.Equal([ToolUsage.Other], ToolUsage.ArgumentNames(null, arguments));
    }
}
