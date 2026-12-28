using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TeamsWork.Ticketing.Mcp.Ticketing;
using TeamsWork.Ticketing.Mcp.Ticketing.Models;
using TeamsWork.Ticketing.Mcp.Tools;

namespace TeamsWork.Ticketing.Mcp.Tests;

/// <summary>
/// The hosted server over a made-up help desk, called the way an agent calls it, so what is tested is what a client sends
/// and gets: the tool list, binding, the filters around a call, and the requests that reach the Ticketing API.
/// </summary>
internal sealed class ToolHost : IAsyncDisposable
{
    public const string TicketId = "66666666-6666-6666-6666-666666666666";
    public const string JaneId = "77777777-7777-7777-7777-777777777777";
    public const string SamId = "88888888-8888-8888-8888-888888888888";

    public const string Instance =
        $$$$"""
        {"item":{"id":"i","assignees":{"peoples":[
          {"id":"{{{{JaneId}}}}","name":"Jane Doe","email":"jane@example.test"},
          {"id":"{{{{SamId}}}}","name":"Sam Example","email":"sam@example.test"}]}}}
        """;

    // VPN is a tag in both categories; Network and Badge in one each. "Site: North" is a tag with a colon of its own.
    public const string Tags =
        """
        {"items":[
          {"id":"net","text":"Network","tags":[{"text":"VPN"},{"text":"Wifi"},{"text":"Site: North"}]},
          {"id":"acc","text":"Access","tags":[{"text":"VPN"},{"text":"Badge"}]}]}
        """;

    private readonly McpServerFactory _factory;
    private readonly WebApplicationFactory<Program> _server;

    public LogCollector Log { get; } = new();

    public ConcurrentQueue<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

    public McpClient Client { get; private set; } = null!;

    private ToolHost(Func<HttpRequestMessage, HttpResponseMessage?>? api, Dictionary<string, string>? settings)
    {
        // People from outside.test may be requestors, so refusing one named in text isn't the domain rule's doing.
        _factory = new McpServerFactory { Settings = new(settings ?? []) { ["Ticketing:ExternalEmailDomains"] = "outside.test" } };
        _server = _factory.WithWebHostBuilder(b =>
        {
            b.ConfigureLogging(l => l.AddProvider(Log));
            b.ConfigureTestServices(s => s.AddHttpClient<TicketingClient>().ConfigurePrimaryHttpMessageHandler(() => new Api(this, api)));
        });
    }

    public static async Task<ToolHost> StartAsync(Func<HttpRequestMessage, HttpResponseMessage?>? api = null, Dictionary<string, string>? settings = null)
    {
        var host = new ToolHost(api, settings);
        HttpClient http = host._server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", McpServerFactory.UserToken());
        host.Client = await McpClient.CreateAsync(
            new HttpClientTransport(
                new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "mcp"), Name = "host" }, http, loggerFactory: null, ownsHttpClient: true),
            cancellationToken: TestContext.Current.CancellationToken);
        return host;
    }

    public async Task<(bool Error, string Text)> CallAsync(string tool, string arguments)
    {
        CallToolResult result = await Client.CallToolAsync(
            tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments)!, cancellationToken: TestContext.Current.CancellationToken);
        return (result.IsError == true, string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
    }

    /// <summary>The ticket fields of the one write that reached the API.</summary>
    public JsonElement Written() =>
        JsonDocument.Parse(Assert.Single(Requests, r => r.Method != HttpMethod.Get).Body!).RootElement.GetProperty("ticket");

    public static HttpResponseMessage Ok(string json) => FakeHttpHandler.Json(HttpStatusCode.OK, json);

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _server.DisposeAsync();
        await _factory.DisposeAsync();
    }

    private sealed class Api(ToolHost host, Func<HttpRequestMessage, HttpResponseMessage?>? answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            host.Requests.Enqueue((request.Method, path, request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            return answer?.Invoke(request)
                ?? (path.EndsWith("/instance", StringComparison.Ordinal) ? Ok(Instance)
                    : path.EndsWith("/tags", StringComparison.Ordinal) ? Ok(Tags)
                    : path.EndsWith("/activities", StringComparison.Ordinal) || path.EndsWith("/attachments", StringComparison.Ordinal) ||
                      (request.Method == HttpMethod.Get && path.EndsWith("/tickets", StringComparison.Ordinal)) ? Ok("""{"items":[],"itemCount":0}""")
                    : Ok($$$"""{"item":{"id":"{{{TicketId}}}","ticketNo":2213,"title":"T","status":"Open","tags":["Wifi"]}}"""));
        }
    }
}

/// <summary>People and tags given as plain text, what the tool list says about them, and arguments of the wrong type.</summary>
public sealed class AgentInputTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- People and tags as text ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("\"jane@example.test\"")]
    [InlineData("\"Jane Doe\"")]
    [InlineData("\"jane\"")]
    [InlineData("\"Jane Doe <jane@example.test>\"")]
    [InlineData("\" Jane Doe < JANE@example.test > \"")]
    [InlineData("\"<jane@example.test>\"")]
    [InlineData("{\"email\":\"jane@example.test\"}")]
    [InlineData("{\"name\":\"Jane Doe\",\"email\":\"jane@example.test\"}")]
    public async Task A_person_can_be_given_as_text_or_as_an_object(string person)
    {
        foreach (string field in new[] { "assignee", "requestor" })
        {
            await using ToolHost host = await ToolHost.StartAsync();

            (bool error, string text) = await host.CallAsync("update_ticket", $$"""{"ticket":"{{ToolHost.TicketId}}","{{field}}":{{person}}}""");

            Assert.False(error, text);
            Assert.Equal(ToolHost.JaneId, host.Written().GetProperty(field).GetProperty("id").GetString());
            Assert.Equal("jane@example.test", host.Written().GetProperty(field).GetProperty("email").GetString());
        }
    }

    [Theory]
    [InlineData("assign_ticket", """{"ticket":"66666666-6666-6666-6666-666666666666","assignee":"Jane Doe <jane@example.test>"}""")]
    [InlineData("create_ticket", """{"title":"x","assignee":"Jane Doe <jane@example.test>"}""")]
    public async Task Every_tool_takes_a_person_the_way_results_show_one(string tool, string arguments)
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync(tool, arguments);

        Assert.False(error, text);
        Assert.Equal(ToolHost.JaneId, host.Written().GetProperty("assignee").GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_queue_can_be_asked_for_by_a_person_as_results_show_one()
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync("get_queue", """{"who":"Jane Doe <jane@example.test>"}""");
        (bool outsideError, string outside) = await host.CallAsync("get_queue", """{"who":"Pat Outside <pat@outside.test>","role":"requestor"}""");

        Assert.False(error, text);
        Assert.Contains("Jane Doe <jane@example.test>", text, StringComparison.Ordinal);
        Assert.False(outsideError, outside);   // someone off the list is matched by address, as with the address alone
        Assert.Contains("pat@outside.test", outside, StringComparison.Ordinal);
    }

    // Text is only ever looked up: it can't bring in someone from outside, or put one person's name on another's address.
    [Theory]
    [InlineData("requestor", "\"pat@outside.test\"", "doesn't match anyone")]
    [InlineData("requestor", "\"Pat Outside <pat@outside.test>\"", "doesn't match anyone")]
    [InlineData("requestor", "\"Jane Doe <pat@outside.test>\"", "Jane Doe is jane@example.test in the assignee list, not 'pat@outside.test'")]
    [InlineData("assignee", "\"Pat Outside <pat@outside.test>\"", "doesn't match anyone")]
    [InlineData("assignee", "\"Sam Example <jane@example.test>\"", "jane@example.test is Jane Doe in the assignee list, not 'Sam Example'")]
    [InlineData("assignee", "\"\"", "needs an email, a name")]
    [InlineData("assignee", "{\"id\":\"99999999-9999-9999-9999-999999999999\",\"name\":\"Pat Outside\",\"email\":\"pat@outside.test\"}", "isn't in the instance's assignee list")]
    public async Task A_person_who_is_not_matched_is_refused_and_nothing_is_written(string field, string person, string expected)
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync("update_ticket", $$"""{"ticket":"{{ToolHost.TicketId}}","{{field}}":{{person}}}""");

        Assert.True(error, text);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.Contains($"'{field}'", text, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Requests, r => r.Method != HttpMethod.Get);
    }

    // A bulk filter picks the tickets a change is made to, so a name and an address of two people must not pick either's.
    [Theory]
    [InlineData("Jane Doe <sam@example.test>", "sam@example.test is Sam Example in the assignee list, not 'Jane Doe'")]
    [InlineData("Jane Doe <jane@example.test>, Sam Example <sam@example.test>", "sam@example.test is Sam Example in the assignee list")]
    [InlineData("Jane Doe <pat@outside.test>", "Jane Doe is jane@example.test in the assignee list, not 'pat@outside.test'")]
    [InlineData("Jane <pat@outside.test>", "Jane Doe is jane@example.test in the assignee list, not 'pat@outside.test'")]
    [InlineData("jane  doe <pat@outside.test>", "Jane Doe is jane@example.test in the assignee list")]
    [InlineData("Jane\u200B Doe <pat@outside.test>", "Jane Doe is jane@example.test in the assignee list")]
    [InlineData("J\u0430ne Doe <pat@outside.test>", "Jane Doe is jane@example.test in the assignee list")]   // a Cyrillic letter
    [InlineData("Jane Doe <jane@example.test>, Pat <pat@outside.test>", "must be one plain email address")]
    public async Task Tickets_are_not_picked_by_a_name_and_address_of_two_people(string who, string expected)
    {
        await using ToolHost host = await ToolHost.StartAsync(SamsTicket);

        (bool queueError, string queue) = await host.CallAsync("get_queue", $$"""{"who":"{{who}}"}""");
        (bool bulkError, string bulk) = await host.CallAsync("preview_bulk_update", $$$"""{"filter":{"assignee":"{{{who}}}"},"set":{"priority":"Urgent"}}""");

        Assert.True(queueError, queue);
        Assert.Contains(expected, queue, StringComparison.Ordinal);
        Assert.True(bulkError, bulk);
        Assert.Contains(expected, bulk, StringComparison.Ordinal);
        Assert.Contains("'filter.assignee'", bulk, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sam", "Sam Example <sam@example.test>", 1)]
    [InlineData("Sam Example <sam@example.test>", "Sam Example <sam@example.test>", 1)]
    [InlineData("Pat Outside <pat@outside.test>", "pat@outside.test", 0)]
    [InlineData("pat@outside.test <pat@outside.test>", "pat@outside.test", 0)]
    public async Task A_preview_says_whose_tickets_the_filter_picked(string who, string expected, int count)
    {
        await using ToolHost host = await ToolHost.StartAsync(SamsTicket);

        (bool error, string text) = await host.CallAsync("preview_bulk_update", $$$"""{"filter":{"assignee":"{{{who}}}"},"set":{"priority":"Urgent"}}""");

        Assert.False(error, text);
        JsonElement preview = JsonDocument.Parse(text).RootElement;
        Assert.Equal((expected, count), (preview.GetProperty("filterAssignee").GetString(), preview.GetProperty("count").GetInt32()));
    }

    // Without an assignee list a name can't be checked against the address given with it, so the two aren't taken for one
    // person. An address alone still picks by address.
    [Theory]
    [InlineData("Jane Doe <sam@example.test>", true, "can't be checked")]
    [InlineData("Sam Example <sam@example.test>", true, "Give the email alone")]
    [InlineData("sam@example.test", false, "sam@example.test")]
    [InlineData("<sam@example.test>", false, "sam@example.test")]
    [InlineData("sam@example.test <sam@example.test>", false, "sam@example.test")]
    public async Task Without_an_assignee_list_a_name_and_address_pick_no_tickets(string who, bool refused, string expected)
    {
        await using ToolHost host = await ToolHost.StartAsync(r =>
            r.RequestUri!.AbsolutePath.EndsWith("/instance", StringComparison.Ordinal) ? ToolHost.Ok("""{"item":{"id":"i"}}""") : SamsTicket(r));

        (bool queueError, string queue) = await host.CallAsync("get_queue", $$"""{"who":"{{who}}"}""");
        (bool bulkError, string bulk) = await host.CallAsync("preview_bulk_update", $$$"""{"filter":{"assignee":"{{{who}}}"},"set":{"priority":"Urgent"}}""");

        Assert.Equal((refused, refused), (queueError, bulkError));
        Assert.Contains(expected, bulk, StringComparison.Ordinal);
        Assert.Equal(refused, queue.Contains("'who'", StringComparison.Ordinal) && bulk.Contains("'filter.assignee'", StringComparison.Ordinal));
    }

    // One listed name can be the start of another. The whole name is the one it is, so the address of the longer one isn't its.
    [Theory]
    [InlineData("Jane Doe", "smith@example.test", "smith@example.test is Jane Doe Smith in the assignee list, not 'Jane Doe'")]
    [InlineData("Jane Doe Smith", "smith@example.test", null)]
    [InlineData("Jane", "smith@example.test", null)]
    [InlineData("Jane Doe", "jane@example.test", null)]
    public void A_whole_name_is_not_read_as_the_start_of_another(string name, string email, string? refusal)
    {
        Instance instance = JsonSerializer.Deserialize<Instance>(
            """{"assignees":{"peoples":[{"id":"1","name":"Jane Doe","email":"jane@example.test"},{"id":"2","name":"Jane Doe Smith","email":"smith@example.test"}]}}""")!;

        McpException? ex = Record.Exception(() => InstanceLookup.MatchPerson(new UserRef(Name: name, Email: email), "assignee", instance)) as McpException;

        Assert.Equal(refusal is null, ex is null);
        Assert.Contains(refusal ?? "", ex?.Message ?? "", StringComparison.Ordinal);
    }

    private static HttpResponseMessage? SamsTicket(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal)
            ? ToolHost.Ok($$$"""{"items":[{"id":"{{{ToolHost.TicketId}}}","ticketNo":2213,"title":"Printer","status":"Open","priority":"Low","_ts":1700000000,"assignee":{"id":"{{{ToolHost.SamId}}}","name":"Sam Example","email":"sam@example.test"}}],"itemCount":1}""")
            : null;

    // Part of a name is enough to find someone, so the answer has to say who was written.
    [Theory]
    [InlineData("update_ticket", "\"ticket\":\"66666666-6666-6666-6666-666666666666\"")]
    [InlineData("create_ticket", "\"title\":\"x\"")]
    public async Task A_people_field_is_acknowledged_with_who_was_put_in_it(string tool, string first)
    {
        await using ToolHost host = await ToolHost.StartAsync(r => r.RequestUri!.AbsolutePath.EndsWith("/instance", StringComparison.Ordinal)
            ? ToolHost.Ok(ToolHost.Instance.Replace(
                "\"id\":\"i\",",
                """
                "id":"i","customFields":[
                  {"id":"22222222-2222-2222-2222-222222222222","title":"Approver","type":{"key":"6_peoplepicker"},"isMultiple":true},
                  {"id":"33333333-3333-3333-3333-333333333333","title":"Room","type":{"key":"1_text"}}],
                """,
                StringComparison.Ordinal))
            : null);

        (bool error, string text) = await host.CallAsync(tool, $$$"""{{{{first}}},"customFields":{"Room":"12","Approver":["Sam","jane@example.test"]}}""");

        Assert.False(error, text);
        Assert.Equal(
            ["Room", "Approver: Sam Example <sam@example.test>, Jane Doe <jane@example.test>"],
            JsonDocument.Parse(text).RootElement.GetProperty("changed").GetProperty("customFields").EnumerateArray().Select(f => f.GetString()!));
    }

    // Someone from outside can share a listed person's first name. Told to give the name alone, an agent would write the
    // listed person instead, so the refusal has to lead to the one who has the address.
    [Fact]
    public async Task Someone_outside_the_list_with_a_listed_first_name_is_not_turned_into_the_listed_person()
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync("create_ticket", """{"title":"x","requestor":"Jane <jane@outside.test>"}""");
        (bool emailError, string email) = await host.CallAsync("create_ticket", """{"title":"x","requestor":"jane@outside.test"}""");

        Assert.True(error, text);
        Assert.Contains("give the email alone", text, StringComparison.Ordinal);
        Assert.Contains("id, name, and email together", text, StringComparison.Ordinal);
        Assert.DoesNotContain("just the name", text, StringComparison.Ordinal);
        Assert.True(emailError, email);
        Assert.Contains("id, name, and email together", email, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Requests, r => r.Method != HttpMethod.Get);

        (bool wholeError, string whole) = await host.CallAsync(
            "create_ticket", """{"title":"x","requestor":{"id":"jane@outside.test","name":"Jane","email":"jane@outside.test"}}""");

        Assert.False(wholeError, whole);
        Assert.Equal("jane@outside.test", host.Written().GetProperty("requestor").GetProperty("email").GetString());
    }

    [Fact]
    public async Task Someone_outside_the_list_can_still_be_the_requestor_as_an_object()
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync(
            "create_ticket", """{"title":"x","requestor":{"id":"pat@outside.test","name":"pat@outside.test","email":"pat@outside.test"}}""");

        Assert.False(error, text);
        Assert.Equal("pat@outside.test", host.Written().GetProperty("requestor").GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("""["Badge"]""", "acc/Badge")]
    [InlineData("""["badge",{"text":"Wifi"}]""", "acc/Badge net/Wifi")]
    [InlineData("""["Network: VPN"]""", "net/VPN")]
    [InlineData("""["access:vpn"]""", "acc/VPN")]
    [InlineData("""["acc: VPN"]""", "acc/VPN")]
    [InlineData("""["Site: North"]""", "net/Site: North")]
    [InlineData("""["Network: Site: North"]""", "net/Site: North")]
    [InlineData("""[{"text":"VPN","tagCategoryId":"acc"}]""", "acc/VPN")]
    public async Task Tags_can_be_given_as_text(string tags, string expected)
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync("create_ticket", $$"""{"title":"x","tags":{{tags}}}""");

        Assert.False(error, text);
        Assert.Equal(expected, Tags(host.Written()));
    }

    [Theory]
    [InlineData("""["VPN"]""", "in more than one category. Write it with the category you mean: 'Network: VPN' or 'Access: VPN'.")]
    [InlineData("""["Network: Badge"]""", "'Badge' is not a tag in category 'Network'")]
    [InlineData("""["Printer: Toner"]""", "'Printer: Toner' isn't a tag in any category")]
    public async Task A_tag_that_is_not_certain_is_refused(string tags, string expected)
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync("create_ticket", $$"""{"title":"x","tags":{{tags}}}""");

        Assert.True(error, text);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Requests, r => r.Method != HttpMethod.Get);
    }

    // Adding and removing read a text the same way: one that was a tag, or was in a category, since deleted isn't taken for
    // another category's tag.
    [Theory]
    [InlineData("""{"id":"as","text":"Assets","tags":[{"text":"Hardware: Laptop","deleted":true}]}""")]
    [InlineData("""{"id":"as","text":"Assets","deleted":true,"tags":[{"text":"Hardware: Laptop"}]}""")]
    public async Task A_deleted_tag_is_not_read_as_another_when_added(string assets)
    {
        await using ToolHost host = await ToolHost.StartAsync(r => r.RequestUri!.AbsolutePath.EndsWith("/tags", StringComparison.Ordinal)
            ? ToolHost.Ok($$"""{"items":[{"id":"hw","text":"Hardware","tags":[{"text":"Laptop"}]},{{assets}}]}""")
            : null);

        (bool error, string text) = await host.CallAsync("create_ticket", """{"title":"x","tags":["Hardware: Laptop"]}""");
        (bool otherError, string other) = await host.CallAsync("create_ticket", """{"title":"x","tags":[{"text":"Laptop","tagCategoryId":"Hardware"}]}""");

        Assert.True(error, text);
        Assert.Contains("was deleted", text, StringComparison.Ordinal);
        Assert.False(otherError, other);
        Assert.Equal("hw/Laptop", Tags(host.Written()));
    }

    [Fact]
    public async Task Tags_are_added_and_removed_as_text()
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync(
            "update_ticket", $$"""{"ticket":"{{ToolHost.TicketId}}","addTags":["Network: VPN"],"removeTags":["Network: Wifi"]}""");

        Assert.False(error, text);
        Assert.Equal("net/VPN", Tags(host.Written()));
        Assert.DoesNotContain("didn't have", text, StringComparison.Ordinal);
    }

    // The binding matches the members of an object whatever their case, so text in them is taken the same way.
    [Fact]
    public async Task Members_are_matched_whatever_their_case()
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync("preview_bulk_update", $$$"""{"tickets":["{{{ToolHost.TicketId}}}"],"set":{"AddTags":["Badge"]}}""");

        Assert.False(error, text);
        Assert.Equal("acc", JsonDocument.Parse(text).RootElement.GetProperty("to").GetProperty("addTags")[0].GetProperty("tagCategoryId").GetString());
    }

    [Fact]
    public async Task A_bulk_change_takes_people_and_tags_as_text()
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync(
            "preview_bulk_update",
            $$$"""{"tickets":["{{{ToolHost.TicketId}}}"],"set":{"assignee":"Jane Doe <jane@example.test>","addTags":["Badge"],"removeTags":["Wifi"]}}""");

        Assert.False(error, text);
        JsonElement to = JsonDocument.Parse(text).RootElement.GetProperty("to");
        Assert.Equal("Jane Doe <jane@example.test>", to.GetProperty("assignee").GetString());
        Assert.Equal("acc", to.GetProperty("addTags")[0].GetProperty("tagCategoryId").GetString());
        Assert.Contains("Wifi", to.GetProperty("removeTags").GetRawText(), StringComparison.Ordinal);
    }

    // A tag with a colon of its own can read like a category and a tag. Which it is comes from the help desk's tags, not the
    // ticket's, or one bulk change would take different tags off different tickets.
    [Fact]
    public async Task A_removal_means_the_same_tag_on_every_ticket()
    {
        const string Old = "66666666-6666-6666-6666-000000000001";
        const string Moved = "66666666-6666-6666-6666-000000000002";
        static string Ticket(string id, int number, string tag) =>
            $$$"""{"item":{"id":"{{{id}}}","ticketNo":{{{number}}},"title":"T","status":"Open","_ts":1700000000,"tags":["{{{tag}}}","Desk"]}}""";
        await using ToolHost host = await ToolHost.StartAsync(r => r.RequestUri!.AbsolutePath switch
        {
            string p when p.EndsWith("/tags", StringComparison.Ordinal) => ToolHost.Ok(
                """{"items":[{"id":"hw","text":"Hardware","tags":[{"text":"Laptop"}]},{"id":"as","text":"Assets","tags":[{"text":"Hardware: Laptop"},{"text":"Desk"}]}]}"""),
            string p when p.EndsWith(Old, StringComparison.Ordinal) => ToolHost.Ok(Ticket(Old, 1, "Hardware: Laptop")),
            string p when p.EndsWith(Moved, StringComparison.Ordinal) => ToolHost.Ok(Ticket(Moved, 2, "Laptop")),
            _ => null,
        });

        (bool bulkError, string bulk) = await host.CallAsync(
            "preview_bulk_update", $$$"""{"tickets":["{{{Old}}}","{{{Moved}}}"],"set":{"addTags":["Laptop"],"removeTags":["Hardware: Laptop"]}}""");
        (bool error, string text) = await host.CallAsync("update_ticket", $$"""{"ticket":"{{Moved}}","removeTags":["Hardware: Laptop"]}""");

        Assert.False(bulkError, bulk);
        JsonElement preview = JsonDocument.Parse(bulk).RootElement;
        Assert.Equal(1, Assert.Single(preview.GetProperty("items").EnumerateArray()).GetProperty("ticketNo").GetInt32());
        Assert.Equal(2, Assert.Single(preview.GetProperty("unchanged").EnumerateArray()).GetInt32());
        Assert.False(error, text);
        Assert.Equal("hw/Laptop as/Desk", Tags(host.Written()));
        Assert.Contains("didn't have 'Hardware: Laptop'", JsonDocument.Parse(text).RootElement.GetProperty("warning").GetString(), StringComparison.Ordinal);
    }

    // No category lists the text any more, but a ticket can still have it. Read by the ticket, one bulk change would take that
    // tag off one ticket and Hardware's off another.
    [Fact]
    public async Task A_removal_that_could_be_two_tags_blocks_the_ticket_where_it_could()
    {
        const string Old = "66666666-6666-6666-6666-000000000001";
        const string Moved = "66666666-6666-6666-6666-000000000002";
        static string Ticket(string id, int number, string tag) =>
            $$$"""{"item":{"id":"{{{id}}}","ticketNo":{{{number}}},"title":"T","status":"Open","_ts":1700000000,"tags":[{{{tag}}}]}}""";
        await using ToolHost host = await ToolHost.StartAsync(r => r.RequestUri!.AbsolutePath switch
        {
            string p when p.EndsWith("/tags", StringComparison.Ordinal) => ToolHost.Ok(
                """{"items":[{"id":"hw","text":"Hardware","tags":[{"text":"Laptop"}]},{"id":"as","text":"Assets","tags":[{"text":"Desk"}]}]}"""),
            string p when p.EndsWith(Old, StringComparison.Ordinal) => ToolHost.Ok(Ticket(Old, 1, """{"text":"Hardware: Laptop","tagCategoryId":"as"}""")),
            string p when p.EndsWith(Moved, StringComparison.Ordinal) => ToolHost.Ok(Ticket(Moved, 2, "\"Laptop\"")),
            _ => null,
        });

        (bool bulkError, string bulk) = await host.CallAsync(
            "preview_bulk_update", $$$"""{"tickets":["{{{Old}}}","{{{Moved}}}"],"set":{"removeTags":["Hardware: Laptop"]}}""");
        (bool error, string text) = await host.CallAsync(
            "update_ticket", $$"""{"ticket":"{{Old}}","removeTags":["Assets: Hardware: Laptop"]}""");

        Assert.False(bulkError, bulk);
        JsonElement[] rows = JsonDocument.Parse(bulk).RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal([1, 2], rows.Select(r => r.GetProperty("ticketNo").GetInt32()).Order());
        Assert.Equal([1], rows.Where(r => r.TryGetProperty("blocked", out _)).Select(r => r.GetProperty("ticketNo").GetInt32()));
        string blocked = rows.Single(r => r.TryGetProperty("blocked", out _)).GetProperty("blocked").ToString();
        Assert.Contains("'hw: Laptop'", blocked, StringComparison.Ordinal);
        Assert.Contains("'Assets: Hardware: Laptop'", blocked, StringComparison.Ordinal);   // which works:
        Assert.False(error, text);
        Assert.Equal("", Tags(host.Written()));
    }

    [Fact]
    public void Removing_a_tag_reads_its_text_as_written_first()
    {
        List<TagCategory> categories = JsonSerializer.Deserialize<List<TagCategory>>(
            """[{"id":"a","text":"Site","tags":[{"text":"North"}]},{"id":"b","text":"Other","tags":[{"text":"Site: North"}]}]""")!;
        List<TicketTag> both = [new("a", "North"), new("b", "Site: North")];

        (List<TicketTag> kept, string? warning) = TagEdits.Apply(both, [], [new TagRef { Text = "Site: North" }], categories);
        McpException unlisted = Assert.Throws<McpException>(() => TagEdits.Apply(both, [], [new TagRef { Text = "Site: North" }], [categories[0]]));
        (List<TicketTag> plain, _) = TagEdits.Apply([new("b", "Printer: Toner")], [], [new TagRef { Text = "Printer: Toner" }], [categories[0]]);
        (List<TicketTag> other, _) = TagEdits.Apply([new("a", "North")], [], [new TagRef { Text = "Site: North" }], [categories[0]]);

        Assert.Equal("North", Assert.Single(kept).Text);
        Assert.Null(warning);
        Assert.EndsWith("for the other, pass the tags to keep in 'tags', without it.", unlisted.Message, StringComparison.Ordinal);   // its category is gone too, so it can't be named
        Assert.Contains("could be two tags", unlisted.Message, StringComparison.Ordinal);   // the ticket still has it, though no category lists it now
        Assert.Empty(plain);                                   // starts with no category, so it can only be that tag
        Assert.Empty(other);                                   // no tag has that text, so it is a category and a tag
    }

    // What a refusal says to write has to work, and to be text, which is all the listed input takes: where "Hardware: Laptop" is
    // a tag itself, the category goes by its ID, and where that is one too, without the space. Where every way is another tag,
    // none is offered. Each category is named, as an agent that means the second would copy the way the first is written.
    [Theory]
    [InlineData("", "Hardware: Laptop", "Loans: Laptop")]
    [InlineData("Hardware: Laptop", "hw: Laptop", "Loans: Laptop")]
    [InlineData("Loans: Laptop", "Hardware: Laptop", "lo: Laptop")]
    [InlineData("Hardware: Laptop, hw: Laptop", "Hardware:Laptop", "Loans: Laptop")]
    [InlineData("Hardware: Laptop, hw: Laptop, Hardware:Laptop", "hw:Laptop", "Loans: Laptop")]
    [InlineData("Hardware: Laptop, hw: Laptop, Hardware:Laptop, hw:Laptop, Hardware:  Laptop, hw:  Laptop", null, "Loans: Laptop")]
    public void A_tag_in_two_categories_is_refused_with_a_way_to_write_each(string listed, string? hardware, string loans)
    {
        string literals = string.Join(',', listed.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(t => $$"""{"text":"{{t}}","deleted":true}"""));
        List<TagCategory> categories = JsonSerializer.Deserialize<List<TagCategory>>(
            $$"""[{"id":"hw","text":"Hardware","tags":[{"text":"Laptop"}]},{"id":"lo","text":"Loans","tags":[{"text":"Laptop"}]},{"id":"as","text":"Assets","tags":[{{literals}}]}]""")!;
        List<TicketTag> current = [new("hw", "Laptop"), new("lo", "Laptop")];

        string remove = Assert.Throws<McpException>(() => TagEdits.Apply(current, [], [new TagRef { Text = "Laptop" }], categories)).Message;
        string add = Assert.Throws<McpException>(() => InstanceLookup.MatchTag(new TagRef { Text = "Laptop" }, 0, categories)).Message;

        foreach (string message in new[] { remove, add })
        {
            Assert.Equal(new[] { hardware, loans }.OfType<string>(), Suggested(message));
            Assert.Equal(hardware is null, message.Contains("No text can name the one in Hardware", StringComparison.Ordinal));
        }

        Assert.Equal(hardware is null, remove.Contains("the whole list in 'tags'", StringComparison.Ordinal));
        foreach ((string? way, string id) in new[] { (hardware, "hw"), (loans, "lo") }.Where(w => w.Item1 is not null))
        {
            (List<TicketTag> left, _) = TagEdits.Apply(current, [], [new TagRef { Text = way! }], categories);
            Assert.NotEqual(id, Assert.Single(left).TagCategoryId);
            Assert.Equal(new TicketTag(id, "Laptop"), InstanceLookup.MatchTag(new TagRef { Text = way! }, 0, categories));
        }
    }

    // The same where the text could be a tag the help desk no longer lists, or one it deleted.
    [Fact]
    public void No_text_is_suggested_that_another_tag_has()
    {
        const string Others = """{"text":"hw: Laptop"},{"text":"Hardware:Laptop"},{"text":"hw:Laptop"},{"text":"Hardware:  Laptop"},{"text":"hw:  Laptop"}""";
        static List<TagCategory> With(string tags) => JsonSerializer.Deserialize<List<TagCategory>>(
            $$"""[{"id":"hw","text":"Hardware","tags":[{"text":"Laptop"}]},{"id":"as","text":"Assets","tags":[{{tags}}]}]""")!;
        var text = new TagRef { Text = "Hardware: Laptop" };

        string remove = Assert.Throws<McpException>(() => TagEdits.Apply([new("as", "Hardware: Laptop")], [], [text], With(Others))).Message;
        string add = Assert.Throws<McpException>(() => InstanceLookup.MatchTag(text, 0, With($$"""{{Others}},{"text":"Hardware: Laptop","deleted":true}"""))).Message;

        Assert.Contains("For the category's tag, no text can name it; for the other, write 'Assets: Hardware: Laptop'.", remove, StringComparison.Ordinal);
        Assert.EndsWith("was deleted from the help desk's tags, so it can't be added.", add, StringComparison.Ordinal);
    }

    // The way a refusal gives is used at once, so it has to work while the tags just read are still fresh.
    [Fact]
    public async Task What_a_refusal_says_to_write_works_at_once()
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool refused, string text) = await host.CallAsync("create_ticket", """{"title":"x","tags":["VPN"]}""");
        List<string> ways = Suggested(text);
        foreach (string way in ways)
        {
            (bool error, string reply) = await host.CallAsync("create_ticket", $$"""{"title":"x","tags":["{{way}}"]}""");
            Assert.False(error, reply);
        }

        Assert.True(refused, text);
        Assert.Equal(["Network: VPN", "Access: VPN"], ways);
        Assert.Equal(["net/VPN", "acc/VPN"], host.Requests.Where(r => r.Method != HttpMethod.Get).Select(r => Tags(JsonDocument.Parse(r.Body!).RootElement.GetProperty("ticket"))));
    }

    // The cache answers a re-read with a copy up to 30 seconds old. A tag added since then may have the very text that would
    // otherwise be read as a category and its tag, so the tags are really read before it is.
    [Theory]
    [InlineData("create_ticket", """{"title":"x","tags":["Hardware: Laptop"]}""", "", "as/Hardware: Laptop")]
    [InlineData("update_ticket", """{"ticket":"66666666-6666-6666-6666-666666666666","addTags":["Hardware: Laptop"]}""", "\"Desk\"", "as/Desk as/Hardware: Laptop")]
    [InlineData("update_ticket", """{"ticket":"66666666-6666-6666-6666-666666666666","removeTags":["Hardware: Laptop"]}""", "\"Laptop\",\"Desk\"", "hw/Laptop as/Desk")]
    [InlineData("update_ticket", """{"ticket":"66666666-6666-6666-6666-666666666666","removeTags":["Hardware: Laptop"]}""", "\"Laptop\",\"Hardware: Laptop\"", "hw/Laptop")]
    [InlineData("update_ticket", """{"ticket":"66666666-6666-6666-6666-666666666666","addTags":["Hardware: Laptop"],"removeTags":["Assets: Desk"]}""", "\"Desk\"", "as/Hardware: Laptop")]
    public async Task A_text_is_read_as_a_tag_added_a_moment_ago(string tool, string arguments, string onTicket, string written)
    {
        await using ToolHost host = await NewTagAsync(onTicket);

        (bool error, string text) = await host.CallAsync(tool, arguments);

        Assert.False(error, text);
        Assert.Equal(written, Tags(host.Written()));
        Assert.Equal(2, host.Requests.Count(r => r.Path.EndsWith("/tags", StringComparison.Ordinal)));   // the first by NewTagAsync
    }

    [Fact]
    public async Task A_bulk_removal_is_read_as_a_tag_added_a_moment_ago()
    {
        await using ToolHost host = await NewTagAsync("\"Laptop\"");

        (bool error, string text) = await host.CallAsync("preview_bulk_update", $$$"""{"tickets":["{{{ToolHost.TicketId}}}"],"set":{"removeTags":["Hardware: Laptop"]}}""");

        Assert.False(error, text);
        Assert.Equal(2213, Assert.Single(JsonDocument.Parse(text).RootElement.GetProperty("unchanged").EnumerateArray()).GetInt32());
    }

    [Fact]
    public async Task Nothing_is_written_when_the_tags_cannot_be_read_again()
    {
        await using ToolHost host = await NewTagAsync("", unreadable: true);

        (bool error, string text) = await host.CallAsync("create_ticket", """{"title":"x","tags":["Hardware: Laptop"]}""");

        Assert.True(error, text);
        Assert.DoesNotContain(host.Requests, r => r.Method != HttpMethod.Get);
    }

    // What one entry has read, the others go by: here VPN has moved from Network to Security since the tags were cached.
    [Fact]
    public async Task One_call_reads_every_tag_by_the_same_list()
    {
        int reads = 0;
        await using ToolHost host = await ToolHost.StartAsync(r =>
            r.RequestUri!.AbsolutePath.EndsWith("/tags", StringComparison.Ordinal)
                ? ToolHost.Ok(Interlocked.Increment(ref reads) == 1
                    ? """{"items":[{"id":"hw","text":"Hardware","tags":[{"text":"Laptop"}]},{"id":"net","text":"Network","tags":[{"text":"VPN"}]}]}"""
                    : """{"items":[{"id":"hw","text":"Hardware","tags":[{"text":"Laptop"}]},{"id":"net","text":"Network","tags":[]},{"id":"sec","text":"Security","tags":[{"text":"VPN"}]}]}""")
                : r.Method == HttpMethod.Get && r.RequestUri.AbsolutePath.EndsWith(ToolHost.TicketId, StringComparison.Ordinal)
                    ? ToolHost.Ok($$$"""{"item":{"id":"{{{ToolHost.TicketId}}}","ticketNo":2213,"title":"T","status":"Open","_ts":1700000000,"tags":["Laptop"]}}""")
                    : null);
        await host.CallAsync("list_tag_categories", "{}");

        (bool bulkError, string bulk) = await host.CallAsync(
            "preview_bulk_update", $$$"""{"tickets":["{{{ToolHost.TicketId}}}"],"set":{"addTags":["VPN"],"removeTags":["Hardware: Laptop"]}}""");
        (bool error, string text) = await host.CallAsync("update_ticket", $$"""{"ticket":"{{ToolHost.TicketId}}","addTags":["VPN"],"removeTags":["Hardware: Laptop"]}""");

        Assert.False(bulkError, bulk);
        Assert.Contains("\"sec\"", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("\"net\"", bulk, StringComparison.Ordinal);
        Assert.False(error, text);
        Assert.Equal("sec/VPN", Tags(host.Written()));
    }

    // Tags read for this very call needn't be read again; the hosted server starts with nothing cached.
    [Theory]
    [InlineData("create_ticket", """{"title":"x","tags":["Network: VPN"]}""")]
    [InlineData("update_ticket", """{"ticket":"66666666-6666-6666-6666-666666666666","addTags":["Badge"],"removeTags":["Network: Wifi"]}""")]
    public async Task Tags_not_cached_are_read_once(string tool, string arguments)
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync(tool, arguments);

        Assert.False(error, text);
        Assert.Single(host.Requests, r => r.Path.EndsWith("/tags", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"id":"hw","text":"Hardware","deleted":true,"tags":[{"text":"Laptop"}]},{"id":"hw","text":"Hardware","tags":[{"text":"Laptop"}]}""")]   // one deleted and made again
    [InlineData("""{"id":"hw","text":" Hardware ","tags":[{"text":"Laptop"}]}""")]
    public void A_category_is_found_however_the_help_desk_has_it(string hardware)
    {
        List<TagCategory> categories = JsonSerializer.Deserialize<List<TagCategory>>($$"""[{{hardware}},{"id":"lo","text":"Loans","tags":[{"text":"Laptop"}]}]""")!;
        var text = new TagRef { Text = "Hardware: Laptop" };

        string refused = Assert.Throws<McpException>(() => InstanceLookup.MatchTag(new TagRef { Text = "Laptop" }, 0, categories)).Message;
        (List<TicketTag> left, _) = TagEdits.Apply([new("hw", "Laptop"), new("lo", "Laptop")], [], [text], categories);

        Assert.Equal("hw", InstanceLookup.MatchTag(text, 0, categories).TagCategoryId);
        Assert.Equal("lo", Assert.Single(left).TagCategoryId);
        Assert.Contains("Hardware: Laptop", Suggested(refused));
    }

    // Without its ID a category can't be written, and a tag of it must not become the next category's.
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void A_category_without_an_id_is_never_taken_for_another(string id)
    {
        List<TagCategory> categories = JsonSerializer.Deserialize<List<TagCategory>>(
            $$"""[{"id":"{{id}}","text":"Hardware","tags":[]},{"id":"lo","text":"Loans","tags":[{"text":"Laptop"}]}]""")!;
        var text = new TagRef { Text = "Hardware: Laptop" };

        (List<TicketTag> left, _) = TagEdits.Apply([new("lo", "Laptop")], [], [text], categories);

        Assert.Throws<McpException>(() => InstanceLookup.MatchTag(text, 0, categories));
        Assert.Single(left);
    }

    [Fact]
    public void A_tag_only_a_category_without_an_id_has_is_refused()
    {
        List<TagCategory> categories = JsonSerializer.Deserialize<List<TagCategory>>("""[{"id":"","text":"Hardware","tags":[{"text":"Laptop"}]}]""")!;

        Assert.Throws<McpException>(() => InstanceLookup.MatchTag(new TagRef { Text = "Laptop" }, 0, categories));
        Assert.Throws<McpException>(() => InstanceLookup.MatchTag(new TagRef { TagCategoryId = "Hardware", Text = "Laptop" }, 0, categories));
        Assert.Throws<McpException>(() => TagEdits.Current(JsonDocument.Parse("""["Laptop"]""").RootElement, categories));
    }

    [Fact]
    public async Task A_category_without_an_id_is_not_listed_as_none_of_its_tags_can_be_used()
    {
        await using ToolHost host = await ToolHost.StartAsync(r => r.RequestUri!.AbsolutePath.EndsWith("/tags", StringComparison.Ordinal)
            ? ToolHost.Ok("""{"items":[{"id":"","text":"Hardware","tags":[{"text":"Laptop"}]},{"id":"lo","text":"Loans","tags":[{"text":"Desk"}]}]}""")
            : null);

        (bool error, string text) = await host.CallAsync("list_tag_categories", "{}");

        Assert.False(error, text);
        Assert.Contains("Loans", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Hardware", text, StringComparison.Ordinal);
    }

    // 'tags' can't keep such a tag either, and could read its text as another category's, so the way out has to leave it out.
    [Fact]
    public void A_tag_no_category_lists_is_not_said_to_be_kept_by_the_whole_list()
    {
        List<TagCategory> categories = JsonSerializer.Deserialize<List<TagCategory>>("""[{"id":"hw","text":"Hardware","tags":[{"text":"Laptop"}]}]""")!;

        string message = Assert.Throws<McpException>(() => TagEdits.Current(JsonDocument.Parse("""["Hardware: Laptop"]""").RootElement, categories)).Message;

        Assert.Contains("in 'tags', without it", message, StringComparison.Ordinal);
    }

    // ---- People who are listed only in part ---------------------------------------------------------------------------

    // Whose address it is can't be told where the one of that name is listed without one, so the tickets of neither are picked.
    [Theory]
    [InlineData("Jane Doe <sam@example.test>", true)]
    [InlineData("Jane <sam@example.test>", true)]
    [InlineData("sam@example.test", false)]
    [InlineData("Sam Example <sam@example.test>", false)]
    [InlineData("Kim Lee <kim@example.test>", false)]   // listed as given, though another Kim Lee has no address
    public async Task A_name_listed_without_an_address_is_not_taken_with_another_ones(string who, bool refused)
    {
        await using ToolHost host = await PeopleAsync("""{"id":"77777777-7777-7777-7777-777777777777","name":"Jane Doe","email":""},{"id":"99999999-9999-9999-9999-999999999999","name":"Kim Lee","email":"kim@example.test"},{"id":"88888888-8888-8888-8888-888888888888","name":"Kim Lee","email":""}""");

        (bool error, string text) = await host.CallAsync("preview_bulk_update", $$$"""{"filter":{"assignee":"{{{who}}}"},"set":{"priority":"Urgent"}}""");

        Assert.Equal(refused, error);
        Assert.Contains(refused ? "without an email" : "confirmToken", text, StringComparison.Ordinal);
    }

    // A requestor needn't be in the list, and there an address alone finds no one, so the refusal names the form that works.
    [Fact]
    public async Task A_requestor_listed_without_an_address_can_be_given_in_full()
    {
        await using ToolHost host = await PeopleAsync("""{"id":"77777777-7777-7777-7777-777777777777","name":"Jane Doe","email":""}""");

        (bool refused, string why) = await host.CallAsync("create_ticket", """{"title":"x","requestor":"Jane Doe <sam@outside.test>"}""");
        (bool error, string text) = await host.CallAsync(
            "create_ticket", """{"title":"x","requestor":{"id":"99999999-9999-9999-9999-999999999999","name":"Jane Doe","email":"sam@outside.test"}}""");

        Assert.True(refused, why);
        Assert.Contains("for a requestor or people field, id, name, and email together", why, StringComparison.Ordinal);
        Assert.False(error, text);
        Assert.Equal("sam@outside.test", host.Written().GetProperty("requestor").GetProperty("email").GetString());
    }

    // "me" is who is signed in elsewhere (get_queue), so it is not the start of somebody's name.
    [Theory]
    [InlineData("preview_bulk_update", """{"filter":{"assignee":"me"},"set":{"priority":"Urgent"}}""")]
    [InlineData("preview_bulk_update", """{"tickets":["66666666-6666-6666-6666-666666666666"],"set":{"assignee":"Me"}}""")]
    [InlineData("update_ticket", """{"ticket":"66666666-6666-6666-6666-666666666666","assignee":"me"}""")]
    [InlineData("create_ticket", """{"title":"x","requestor":"me"}""")]
    public async Task Me_is_not_part_of_a_name(string tool, string arguments)
    {
        await using ToolHost host = await PeopleAsync("""{"id":"77777777-7777-7777-7777-777777777777","name":"Megan Doe","email":"megan@example.test"}""");

        (bool error, string text) = await host.CallAsync(tool, arguments);

        Assert.True(error, text);
        Assert.Contains("not 'me'", text, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Requests, r => r.Method != HttpMethod.Get);
    }

    [Fact]
    public void An_id_that_is_not_the_listed_persons_is_named_in_the_refusal()
    {
        Instance instance = JsonSerializer.Deserialize<Instance>(
            """{"id":"i","assignees":{"peoples":[{"id":"1","name":"Jane","email":"jane@example.test"},{"id":"2","name":"Jane Smith","email":"smith@example.test"}]}}""")!;

        string message = Assert.Throws<McpException>(() => InstanceLookup.MatchPerson(new UserRef { Id = "2", Name = "Jane" }, "assignee", instance)).Message;

        Assert.Contains("'Jane' with the ID '2' doesn't match anyone", message, StringComparison.Ordinal);
    }

    /// <summary>A help desk with these people in the assignee list, and one ticket, which is Sam's.</summary>
    private static Task<ToolHost> PeopleAsync(string people) => ToolHost.StartAsync(r =>
        r.RequestUri!.AbsolutePath.EndsWith("/instance", StringComparison.Ordinal) ? ToolHost.Ok($$$$"""{"item":{"id":"i","assignees":{"peoples":[{{{{people}}}}]}}}""")
        : r.Method == HttpMethod.Get && r.RequestUri.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal) ? ToolHost.Ok(
            $$$"""{"items":[{"id":"{{{ToolHost.TicketId}}}","ticketNo":1,"title":"T","status":"Open","_ts":1700000000,"assignee":{"id":"{{{ToolHost.SamId}}}","name":"Sam Example","email":"sam@example.test"}}],"itemCount":1}""")
        : null);

    /// <summary>A help desk whose tags were just read, and where Assets then got a tag that reads like Hardware's "Laptop".</summary>
    private static async Task<ToolHost> NewTagAsync(string onTicket, bool unreadable = false)
    {
        const string Added = ",{\"text\":\"Hardware: Laptop\"}";
        int reads = 0;
        ToolHost host = await ToolHost.StartAsync(r =>
            r.RequestUri!.AbsolutePath.EndsWith("/tags", StringComparison.Ordinal)
                ? Interlocked.Increment(ref reads) > 1 && unreadable ? FakeHttpHandler.Json(HttpStatusCode.Forbidden, "{}")
                    : ToolHost.Ok($$"""{"items":[{"id":"hw","text":"Hardware","tags":[{"text":"Laptop"}]},{"id":"as","text":"Assets","tags":[{"text":"Desk"}{{(reads > 1 ? Added : "")}}]}]}""")
                : r.Method == HttpMethod.Get && r.RequestUri.AbsolutePath.EndsWith(ToolHost.TicketId, StringComparison.Ordinal)
                    ? ToolHost.Ok($$$"""{"item":{"id":"{{{ToolHost.TicketId}}}","ticketNo":2213,"title":"T","status":"Open","_ts":1700000000,"tags":[{{{onTicket}}}]}}""")
                    : null);
        await host.CallAsync("list_tag_categories", "{}");
        return host;
    }

    /// <summary>What an error says to write: the texts in quotes after "you mean:".</summary>
    private static List<string> Suggested(string message) =>
        Regex.Matches(message[(message.IndexOf("you mean:", StringComparison.Ordinal) + 9)..], "'([^']*: ?[^']*)'").Select(m => m.Groups[1].Value).ToList();

    // The category's name can be read as another's too: two of the same name, or one whose name goes on where the tag begins.
    [Theory]
    [InlineData("Hardware", "Laptop", "Hardware", "'second: Laptop'")]
    [InlineData("Hardware: Old", "Old: Laptop", "Hardware", "'second: Old: Laptop'")]
    public void A_suggested_text_is_read_as_the_category_it_was_made_for(string first, string tag, string second, string expected)
    {
        List<TagCategory> categories = JsonSerializer.Deserialize<List<TagCategory>>(
            $$"""[{"id":"first","text":"{{first}}","tags":[]},{"id":"second","text":"{{second}}","tags":[{"text":"{{tag}}"}]}]""")!;

        Assert.Equal(expected, TagEdits.WithCategory(categories[1], tag, categories));
    }

    // Both read it as the longest category name it starts with, a deleted one's too, whatever order the categories come in.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Adding_and_removing_take_a_text_for_the_same_tag(bool deletedFirst)
    {
        TagCategory[] categories = JsonSerializer.Deserialize<TagCategory[]>(
            """[{"id":"hw","text":"Hardware","tags":[{"text":"Old: Laptop"}]},{"id":"old","text":"Hardware: Old","deleted":true,"tags":[{"text":"Laptop"}]}]""")!;
        if (deletedFirst)
        {
            Array.Reverse(categories);
        }

        var text = new TagRef { Text = "Hardware: Old: Laptop" };
        var suggested = new TagRef { Text = "hw: Old: Laptop" };
        List<TicketTag> current = [new("hw", "Old: Laptop"), new("old", "Laptop")];

        McpException add = Assert.Throws<McpException>(() => InstanceLookup.MatchTag(text, 0, categories));
        (List<TicketTag> left, _) = TagEdits.Apply(current, [], [text], categories);
        (List<TicketTag> other, _) = TagEdits.Apply(current, [], [suggested], categories);

        Assert.Contains("deleted", add.Message, StringComparison.Ordinal);
        Assert.Contains($"'{suggested.Text}'", add.Message, StringComparison.Ordinal);
        Assert.Equal("hw", Assert.Single(left).TagCategoryId);
        Assert.Equal("old", Assert.Single(other).TagCategoryId);
        Assert.Equal(new TicketTag("hw", "Old: Laptop"), InstanceLookup.MatchTag(suggested, 0, categories));
    }

    // Of two categories the text could name: the active one before the deleted, and the one with that ID before the one so named.
    [Theory]
    [InlineData("""{"id":"gone","text":"Hardware","deleted":true,""", """{"id":"now","text":"Hardware",""", "now")]
    [InlineData("""{"id":"other","text":"Hardware",""", """{"id":"Hardware","text":"Kit",""", "Hardware")]
    public void Adding_and_removing_choose_the_same_of_two_categories(string first, string second, string expected)
    {
        const string Tags = """ "tags":[{"text":"Laptop"}]}""";
        List<TagCategory> categories = JsonSerializer.Deserialize<List<TagCategory>>($"[{first}{Tags},{second}{Tags}]")!;
        var text = new TagRef { Text = "Hardware: Laptop" };

        (List<TicketTag> left, _) = TagEdits.Apply([.. categories.Select(c => new TicketTag(c.Id!, "Laptop"))], [], [text], categories);

        Assert.Equal(expected, InstanceLookup.MatchTag(text, 0, categories).TagCategoryId);
        Assert.Equal(categories[0].Id, Assert.Single(left).TagCategoryId);
    }

    // The limit is the tag's own, so a long one can still be given with its category.
    [Theory]
    [InlineData("Network: ", 256, false)]
    [InlineData("Network: ", 257, true)]
    [InlineData("", 256, false)]
    [InlineData("", 257, true)]
    [InlineData("Nowhere: ", 256, true)]   // no category, so all of it would be the tag
    public async Task A_long_tag_can_be_given_with_its_category(string category, int length, bool refused)
    {
        string tag = new('x', length);
        await using ToolHost host = await ToolHost.StartAsync(r => r.RequestUri!.AbsolutePath.EndsWith("/tags", StringComparison.Ordinal)
            ? ToolHost.Ok($$"""{"items":[{"id":"net","text":"Network","tags":[{"text":"{{tag}}"}]}]}""")
            : null);

        (bool error, string text) = await host.CallAsync("create_ticket", $$"""{"title":"x","tags":["{{category}}{{tag}}"]}""");

        Assert.Equal(refused, error);
        if (refused)
        {
            Assert.Contains("256", text, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal($"net/{tag}", Tags(host.Written()));
        }
    }

    // A category the help desk no longer has can't be named at all, so no such text is offered.
    [Fact]
    public void A_removal_is_not_told_to_name_a_category_that_is_gone()
    {
        List<TagCategory> categories = JsonSerializer.Deserialize<List<TagCategory>>("""[{"id":"lo","text":"Loans","tags":[{"text":"Laptop"}]}]""")!;

        McpException one = Assert.Throws<McpException>(() => TagEdits.Apply([new("gone", "Laptop"), new("lo", "Laptop")], [], [new TagRef { Text = "Laptop" }], categories));
        McpException none = Assert.Throws<McpException>(() => TagEdits.Apply([new("gone", "Laptop"), new("gone2", "Laptop")], [], [new TagRef { Text = "Laptop" }], categories));

        Assert.Contains("'Loans: Laptop'", one.Message, StringComparison.Ordinal);
        Assert.Contains("whole list in 'tags'", none.Message, StringComparison.Ordinal);
    }

    private static string Tags(JsonElement ticket) =>
        string.Join(' ', ticket.GetProperty("tags").EnumerateArray().Select(t => $"{t.GetProperty("tagCategoryId").GetString()}/{t.GetProperty("text").GetString()}"));

    // ---- The tool list ----------------------------------------------------------------------------------------------

    // Copilot Studio cuts a tool's schema short where a type is a list of types, so every type is a single one:
    // https://learn.microsoft.com/microsoft-copilot-studio/mcp-troubleshooting
    [Fact]
    public async Task Listed_inputs_have_one_type_each_and_no_null_defaults()
    {
        await using ToolHost host = await ToolHost.StartAsync();

        IList<McpClientTool> tools = await host.Client.ListToolsAsync(cancellationToken: Ct);

        int checkedTypes = 0;
        foreach (McpClientTool tool in tools)
        {
            Walk(tool.ProtocolTool.InputSchema, tool.Name);
        }

        Assert.True(checkedTypes > 100, $"only {checkedTypes} types were found");

        void Walk(JsonElement schema, string path)
        {
            Assert.True(schema.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.String, $"{path}: {schema.GetRawText()}");
            checkedTypes++;
            Assert.False(schema.TryGetProperty("default", out JsonElement value) && value.ValueKind == JsonValueKind.Null, $"{path} has a null default");
            if (schema.TryGetProperty("items", out JsonElement items))
            {
                Walk(items, path + "[]");
            }

            if (schema.TryGetProperty("properties", out JsonElement properties))
            {
                foreach (JsonProperty property in properties.EnumerateObject())
                {
                    Walk(property.Value, $"{path}.{property.Name}");
                }
            }
        }
    }

    [Fact]
    public async Task The_list_offers_people_and_tags_as_text()
    {
        await using ToolHost host = await ToolHost.StartAsync();

        IList<McpClientTool> tools = await host.Client.ListToolsAsync(cancellationToken: Ct);
        JsonElement Input(string tool, string name) => tools.Single(t => t.Name == tool).ProtocolTool.InputSchema.GetProperty("properties").GetProperty(name);

        foreach (string tool in new[] { "create_ticket", "update_ticket" })
        {
            Assert.Equal("string", Input(tool, "assignee").GetProperty("type").GetString());
            Assert.NotEqual("", Input(tool, "assignee").GetProperty("description").GetString());
            Assert.Equal("""{"type":"string"}""", Input(tool, "tags").GetProperty("items").GetRawText());

            // The one person who can be someone outside the assignee list, which takes all three.
            Assert.Equal(["id", "name", "email"], Input(tool, "requestor").GetProperty("properties").EnumerateObject().Select(p => p.Name));
        }

        JsonElement set = Input("preview_bulk_update", "set").GetProperty("properties");
        Assert.Equal("string", set.GetProperty("addTags").GetProperty("items").GetProperty("type").GetString());
        Assert.Equal("string", set.GetProperty("removeTags").GetProperty("items").GetProperty("type").GetString());

        // Defaults that say something, and what is required, are kept.
        Assert.True(Input("get_ticket_brief", "includePrivate").GetProperty("default").GetBoolean());
        Assert.Equal("ticket", tools.Single(t => t.Name == "update_ticket").ProtocolTool.InputSchema.GetProperty("required")[0].GetString());
    }

    // Every agent reads the whole list before its first call, and Cowork again and again: growth should be a decision.
    [Fact]
    public async Task The_tool_list_stays_small()
    {
        await using ToolHost host = await ToolHost.StartAsync();

        IList<McpClientTool> tools = await host.Client.ListToolsAsync(cancellationToken: Ct);
        int bytes = tools.Sum(t => Encoding.UTF8.GetByteCount(t.Name + t.Description + t.ProtocolTool.InputSchema.GetRawText()));

        Assert.True(bytes < 22_000, $"the names, descriptions and inputs of the tools take {bytes} bytes");
    }

    // ---- Arguments of the wrong type --------------------------------------------------------------------------------

    [Theory]
    [InlineData("list_tickets", """{"limit":"many"}""", "'limit' takes a whole number, not text")]
    [InlineData("list_tickets", """{"timezoneOffset":"-6","limit":"many"}""", "'limit' takes a whole number, not text")]   // digits in text do bind
    [InlineData("list_tickets", """{"limit":2.5}""", "'limit' takes a whole number, not a number with decimals or out of range")]
    [InlineData("list_tickets", """{"isResolved":"no"}""", "'isResolved' takes true or false, not text")]
    [InlineData("list_tickets", """{"search":["a","b"]}""", "'search' takes text, not a list")]
    [InlineData("create_ticket", """{"title":"x","tags":"Badge"}""", "'tags' takes a list, not text")]
    [InlineData("create_ticket", """{"title":"x","tags":[7]}""", "'tags[0]' takes a tag's text, not a number")]
    [InlineData("create_ticket", """{"title":"x","assignee":["jane@example.test"]}""", "'assignee' takes an email or name, not a list")]
    [InlineData("create_ticket", """{"title":"x","requestor":{"email":5}}""", "'requestor.email' takes text, not a number")]
    [InlineData("create_ticket", """{"title":"x","tags":[{"Text":"Wifi"}],"timezoneOffset":"abc"}""", "'timezoneOffset' takes a whole number, not text")]
    [InlineData("create_ticket", """{"title":"x","requestor":{"Email":5}}""", "'requestor.Email' takes text, not a number")]
    [InlineData("preview_bulk_update", """{"tickets":["1"],"set":{"Priority":5}}""", "'set.Priority' takes text, not a number")]
    [InlineData("preview_bulk_update", """{"tickets":["1"],"comment":{"Text":"Done","isPrivate":"no"}}""", "'comment.isPrivate' takes true or false, not text")]
    [InlineData("preview_bulk_update", """{"tickets":["1"],"set":{"addTags":["Badge",true]}}""", "'set.addTags[1]' takes a tag's text, not true or false")]
    [InlineData("preview_bulk_update", """{"tickets":["1"],"comment":{"isPrivate":true}}""", "'comment.text' is missing")]
    public async Task An_argument_of_the_wrong_type_is_named_with_what_it_takes(string tool, string arguments, string expected)
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync(tool, arguments);

        Assert.True(error, text);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        LogCollector.Entry line = Assert.Single(host.Log.Entries, e => e.Category == ExpectedToolErrors.LogCategory);
        Assert.Equal((LogLevel.Information, $"Tool {tool} refused the call: an argument has the wrong type."), (line.Level, line.Message));
        Assert.DoesNotContain(host.Log.Entries, e => e.Level >= LogLevel.Warning);
    }

    // What the binding accepts is left alone, whatever the schema says: these worked before arguments were checked.
    [Theory]
    [InlineData("""{"limit":"5"}""")]
    [InlineData("""{"limit":null,"search":null}""")]
    [InlineData("""{"noSuchArgument":5}""")]
    public async Task An_argument_that_binds_is_not_refused(string arguments)
    {
        await using ToolHost host = await ToolHost.StartAsync();

        (bool error, string text) = await host.CallAsync("list_tickets", arguments);

        Assert.False(error, text);
    }

    // A fault that only looks like a bad argument must still be logged as one.
    [Fact]
    public async Task A_json_error_that_no_argument_explains_stays_an_error()
    {
        var tool = JsonDocument.Parse("""{"type":"object","properties":{"limit":{"type":["integer","null"]}}}""").RootElement;
        var fine = new Dictionary<string, JsonElement> { ["limit"] = JsonDocument.Parse("5").RootElement };
        var wrong = new Dictionary<string, JsonElement> { ["limit"] = JsonDocument.Parse("\"x\"").RootElement };

        await Assert.ThrowsAsync<JsonException>(async () => await WrongArguments.GuardAsync(() => throw new JsonException("a fault"), "t", tool, fine));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await WrongArguments.GuardAsync(() => throw new InvalidOperationException("a fault"), "t", tool, wrong));
        await Assert.ThrowsAsync<McpException>(async () => await WrongArguments.GuardAsync(() => throw new JsonException("binding"), "t", tool, wrong));
    }
}
