using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TeamsWork.Ticketing.Mcp.Auth;
using TeamsWork.Ticketing.Mcp.Configuration;
using TeamsWork.Ticketing.Mcp.Ticketing;
using TeamsWork.Ticketing.Mcp.Ticketing.Models;

namespace TeamsWork.Ticketing.Mcp.Tools;

/// <summary>Reading one ticket's whole story in one call, and finding tickets like a proposed one.</summary>
[McpServerToolType]
public sealed class LookupTools
{
    // Each activity's text in a brief: five long notes at this length keep a brief near 4 KB; maxChars asks for more.
    private const int BriefTextChars = 400;

    private const string SimilarFields = "id,ticketId,title,status,priority,assignee,createdOn";

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "not", "but", "are", "was", "has", "have", "can", "cannot", "can't", "cant", "from",
        "this", "that", "our", "your", "you", "all", "any", "when", "what", "why", "how", "does", "doesn't", "into", "onto",
        "please", "help", "need", "issue", "problem", "request", "ticket", "working", "work", "unable", "error",
    };

    private readonly TicketingClient _client;
    private readonly InstanceCache _cache;
    private readonly TicketingOptions _options;
    private readonly TimeProvider _time;
    private readonly IActingUserProvider? _actingUser;

    public LookupTools(TicketingClient client, InstanceCache cache, IOptions<TicketingOptions> options, TimeProvider? time = null, IActingUserProvider? actingUser = null)
    {
        _client = client;
        _cache = cache;
        _options = options.Value;
        _actingUser = actingUser;
        _time = time ?? TimeProvider.System;
    }

    [McpServerTool(Name = "get_ticket_brief", Title = "Get ticket brief", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Everything needed to act on a ticket, in one call: its details, allowedNextStatuses, who it is waiting on (waitingOn, " +
        "idleDays), its latest activity (quoted email replies removed, long text cut) and attachments. To read several tickets, " +
        "pass up to 5 together in 'tickets' rather than calling this for each. activities=0 returns the details alone, in one " +
        "request a ticket.")]
    public Task<string> GetTicketBrief(
        [Description(TicketRefs.ParamText)] string? ticket = null,
        [Description("Several tickets instead of 'ticket', by number or UUID (max 5).")] IReadOnlyList<string>? tickets = null,
        [Description("Latest activities to include (default 5, or 3 each for several tickets; max 50; 0 for the details alone).")] int? activities = null,
        [Description("Characters of text to keep in each activity and the description (defaults 400 and 1000; 20000 for the whole text, quoted email replies included).")] int? maxChars = null,
        [Description("Include private notes (default true).")] bool includePrivate = true,
        [Description("Include what automation rules did (default false).")] bool includeAutomation = false,
        [Description("Also return description_HTML and comment_HTML (one ticket only).")] bool includeHtml = false,
        [Description(DateFilterText.TimezoneOffset)] int? timezoneOffset = null,
        CancellationToken cancellationToken = default)
    {
        return ToolRunner.RunAsync(async () =>
        {
            if (tickets is { Count: > 0 } && !string.IsNullOrWhiteSpace(ticket))
            {
                throw new McpException("Pass 'ticket' or 'tickets', not both.");
            }

            // 'maxChars' doesn't cut the HTML, and that of several long threads can take more memory than a small container has.
            if (includeHtml && tickets is { Count: > 1 })
            {
                throw new McpException("'includeHtml' is for one ticket at a time: pass that one as 'ticket', or leave it out.");
            }

            int shown = activities is null ? (tickets is { Count: > 1 } ? 3 : 5) : activities < 0 ? throw new McpException("'activities' must be 0 or more.") : Math.Min(activities.Value, 50);
            int chars = maxChars is null ? BriefTextChars : Math.Clamp(maxChars.Value, 100, TicketViews.FullTextChars);
            using var timeUp = new CancellationTokenSource(tickets is { Count: > 1 } ? BriefsDeadline : Timeout.InfiniteTimeSpan, _time);
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeUp.Token);
            var reader = new BriefReader(this, timezoneOffset, reading.Token)
            {
                Shown = shown,
                Chars = chars,
                DetailChars = maxChars is null ? TicketViews.DetailTextChars : chars,
                IncludePrivate = includePrivate,
                IncludeAutomation = includeAutomation,
                IncludeHtml = includeHtml,
            };
            if (tickets is { Count: > 0 })
            {
                return await BriefsAsync(tickets, reader, timezoneOffset, reading.Token, cancellationToken);
            }

            Guid id = await new TicketRefs(_client, _cache, _options).ResolveAsync(ticket, timezoneOffset, reading.Token);
            Brief brief = await reader.ReadAsync(id);
            if (string.Join(" ", new[] { brief.Hint, brief.Older ? OlderHint : null, brief.QuoteHint }.OfType<string>()) is { Length: > 0 } hint)
            {
                brief.Content["hint"] = hint;
            }

            return brief.Content;
        });
    }

    // Each takes three requests, besides looking up its number: five fit well within a minute's share of the quota.
    private const int MaxBriefs = 5;

    // Tickets read at once, three requests each.
    private const int BriefConcurrency = 2;

    // No ticket is started after BulkTools.TimeBudget, and reads still under way then get this long in all: clients give a
    // call about 30 seconds, and would lose the tickets already read with it.
    private static readonly TimeSpan BriefsDeadline = BulkTools.TimeBudget + TimeSpan.FromSeconds(5);

    private const string OlderHint = "Older activity: raise 'activities' (up to 50) or call list_ticket_activities.";

    /// <summary>
    /// Several tickets' briefs. One that can't be read is reported beside the others, so a mistyped number doesn't cost the
    /// rest, and when the request quota or the time a client gives a call runs out, the tickets not read yet are listed for
    /// another call. When none can be read, the call fails like that of a single ticket.
    /// </summary>
    /// <param name="reading">Cancelled when the time is up, and with <paramref name="cancellationToken"/>, which is the caller's own.</param>
    private async Task<JsonObject> BriefsAsync(IReadOnlyList<string> tickets, BriefReader reader, int? timezoneOffset, CancellationToken reading, CancellationToken cancellationToken)
    {
        ToolValidation.MaxCount(tickets, "tickets", MaxBriefs);
        List<string> given = tickets.Select(t => t?.Trim() ?? "").ToList();   // each is checked by itself below
        var read = new Brief?[given.Count];
        var failed = new Exception?[given.Count];
        long started = _time.GetTimestamp();

        // What each entry is comes first, so that the numbers left to look up are known: only they share the lookups.
        var ids = new Guid?[given.Count];
        var numbers = new int?[given.Count];
        var refs = new TicketRefs(_client, _cache, _options);
        for (int i = 0; i < given.Count && !Stop(); i++)
        {
            await TryAsync(i, async () =>
            {
                (ids[i], int number) = await refs.ReadAsync(given[i], timezoneOffset, reading, "tickets");
                numbers[i] = ids[i] is null ? number : null;
            });
        }

        // Then the numbers, one after another. Together they may read what one lookup may, and each that needs one gets an
        // even part of what is left: one that isn't there can take all it is given.
        bool NeedsLookup(int i) => numbers[i] is int number && Array.IndexOf(numbers, number) == i && !_cache.Numbers.TryGet(number, out _);

        int rows = _options.MaxScanTickets;
        for (int i = 0; i < given.Count && !Stop(); i++)
        {
            if (numbers[i] is not int number)
            {
                continue;
            }

            if (Array.IndexOf(numbers, number) is int first && first < i)
            {
                (ids[i], failed[i]) = (ids[first], failed[first]);
                continue;
            }

            int part = rows / Math.Max(1, Enumerable.Range(i, given.Count - i).Count(NeedsLookup));
            var budget = new TicketRefs.LookupBudget(part);
            await TryAsync(i, async () => ids[i] = await new TicketRefs(_client, _cache, _options, budget).FindAsync(number, timezoneOffset, reading));
            rows -= part - budget.Left;
        }

        using var gate = new SemaphoreSlim(BriefConcurrency);
        await Task.WhenAll(Enumerable.Range(0, given.Count).Where(i => ids[i] is Guid id && Array.IndexOf(ids, id) == i).Select(async i =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                if (!Stop())
                {
                    await TryAsync(i, async () => read[i] = await reader.ReadAsync(ids[i]!.Value));
                }
            }
            finally
            {
                gate.Release();
            }
        }));

        // A ticket given twice was read once, and what kept it from being read goes for each.
        for (int i = 0; i < given.Count; i++)
        {
            failed[i] ??= ids[i] is Guid id ? failed[Array.IndexOf(ids, id)] : null;
        }

        if (read.All(b => b is null))
        {
            // The API's failure, if there was one, is what the log should say.
            List<Exception> errors = failed.OfType<Exception>().ToList();
            bool late = failed.Any(e => e is null) && Stop() && !failed.Any(IsQuota);
            throw new McpException(
                string.Join(" ", errors.Select(e => e.Message).Distinct(StringComparer.Ordinal).Concat(late
                    ? ["The Ticketing API is answering too slowly to read these tickets together. Read them one at a time, or try again in a minute."]
                    : [])),
                errors.Select(e => e as TicketingApiException ?? e.InnerException as TicketingApiException).FirstOrDefault(e => e is not null));
        }

        var result = new JsonObject
        {
            ["items"] = new JsonArray(read.OfType<Brief>().Select(b =>
            {
                if (b.Hint is not null)
                {
                    b.Content["hint"] = b.Hint;
                }

                return (JsonNode?)b.Content;
            }).ToArray()),
        };
        var refused = new JsonArray();
        var notReached = new JsonArray();
        for (int i = 0; i < given.Count; i++)
        {
            if (failed[i] is { } error && !IsQuota(error))
            {
                refused.Add(new JsonObject { ["ticket"] = TicketViews.Shorten(given[i], 64), ["error"] = error.Message });
            }
            else if (read[i] is null && !(ids[i] is Guid id && Array.IndexOf(ids, id) < i))
            {
                notReached.Add(TicketViews.Shorten(given[i], 64));
            }
        }

        if (refused.Count > 0)
        {
            result["errors"] = refused;
        }

        if (notReached.Count > 0)
        {
            result["notReached"] = notReached;
        }

        string hint = string.Join(" ", new[]
        {
            notReached.Count == 0 ? null
                : failed.Any(IsQuota) ? "The request quota ran out before the tickets in notReached: pass those again after a minute."
                : "Time ran out before the tickets in notReached: pass those in another call.",
            read.Any(b => b?.Older == true) ? OlderHint : null,
            read.Select(b => b?.QuoteHint).FirstOrDefault(h => h is not null),
        }.OfType<string>());
        if (hint.Length > 0)
        {
            result["hint"] = hint;
        }

        return result;

        static bool IsQuota(Exception? ex) => ex is TicketingApiException { IsRateLimited: true };

        // Time counts only with several tickets, as for BriefsDeadline: with one, a late answer loses nothing already read.
        bool Stop() => failed.Any(IsQuota) || (given.Count > 1 && _time.GetElapsedTime(started) >= BulkTools.TimeBudget);

        async Task TryAsync(int i, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception ex) when (ex is McpException or TicketingApiException && !cancellationToken.IsCancellationRequested)
            {
                failed[i] = ex;
            }
            catch (OperationCanceledException) when (reading.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Out of time: neither read nor failed, so it is listed as not reached.
            }
        }
    }

    /// <summary>One ticket's brief, and what to say about it that several briefs would each repeat.</summary>
    private sealed record Brief(JsonObject Content, string? Hint = null, bool Older = false, string? QuoteHint = null);

    /// <summary>
    /// Reads briefs for one call. The instance settings and the caller are read once, whatever the number of tickets: a
    /// failed read isn't cached, so each ticket would repeat the failure.
    /// </summary>
    private sealed class BriefReader
    {
        private readonly LookupTools _tools;
        private readonly int? _timezoneOffset;
        private readonly CancellationToken _cancellationToken;
        private readonly Lazy<Task<Instance?>> _instance;
        private readonly Lazy<Task<TicketUser?>> _caller;

        public BriefReader(LookupTools tools, int? timezoneOffset, CancellationToken cancellationToken)
        {
            _tools = tools;
            _timezoneOffset = timezoneOffset;
            _cancellationToken = cancellationToken;
            _instance = new(() => WorkflowStatus.InstanceAsync(tools._cache, tools._client, timezoneOffset, cancellationToken));
            _caller = new(() => tools.CallerAsync(cancellationToken));
        }

        public required int Shown { get; init; }

        public required int Chars { get; init; }

        public required int DetailChars { get; init; }

        public required bool IncludePrivate { get; init; }

        public required bool IncludeAutomation { get; init; }

        public required bool IncludeHtml { get; init; }

        public async Task<Brief> ReadAsync(Guid id)
        {
            TicketingClient client = _tools._client;
            InstanceCache cache = _tools._cache;
            if (Shown == 0)
            {
                Ticket alone = await client.GetTicketAsync(id, IncludeHtml, _timezoneOffset, _cancellationToken);
                cache.Seen(alone);

                // One request was promised, so the settings are read only when the ticket's next steps need them, and custom
                // fields are otherwise named from settings already at hand.
                Instance? settings = WorkflowStatus.NeedsWorkflows(alone) ? await _instance.Value : null;
                return new Brief(TicketViews.Detail(alone, IncludeHtml, settings?.Workflows, DetailChars, settings ?? cache.CachedInstance(_timezoneOffset)));
            }

            // The three reads run together; the first to fail cancels the others (no point spending quota on the history of a
            // ticket that doesn't exist), and its error is the one reported rather than the others' cancellation. Enough
            // history is read to find the latest reply, whatever is shown: it is one request either way.
            int read = Math.Max(Shown, Waiting.HistoryWindow);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
            Task<Ticket> details = CancelOthersOnFailure(client.GetTicketAsync(id, IncludeHtml, _timezoneOffset, linked.Token), linked);
            Task<ListResponse<Activity>> history = CancelOthersOnFailure(client.ListActivitiesAsync(id, IncludeHtml, read, null, linked.Token), linked);
            Task<ListResponse<Attachment>> attachments = CancelOthersOnFailure(client.ListTicketAttachmentsAsync(id, _timezoneOffset, linked.Token), linked);
            try
            {
                await Task.WhenAll(details, history, attachments);
            }
            catch when (!_cancellationToken.IsCancellationRequested)
            {
                Task[] all = [details, history, attachments];
                if (all.FirstOrDefault(t => t.IsFaulted)?.Exception?.InnerException is Exception first)
                {
                    ExceptionDispatchInfo.Throw(first);
                }

                throw;
            }

            Ticket t = await details;
            cache.Seen(t);
            ListResponse<Activity> h = await history;
            IReadOnlyList<Activity> recent = h.Items ?? [];

            // The ticket's workflow, its custom fields' titles and the help desk's staff all come from the settings; without
            // them, states and fields show as the ticket carries them.
            Instance? instance = await _instance.Value;
            System.Text.Json.JsonElement? workflows = t.Workflow is { Count: > 0 } ? null : instance?.Workflows;
            JsonObject brief = TicketViews.Detail(t, IncludeHtml, workflows, DetailChars, instance);

            // The caller and everyone seen as an assignee count as staff, as in get_queue, so the two tools judge a reply
            // alike and the caller's own replies aren't taken for the requestor's.
            TicketPeople people = TicketPeople.From(instance, _tools._options).WithAgents(cache.Assignees.All);
            if (await _caller.Value is TicketUser caller)
            {
                people.WithAgents([caller]);
            }

            DateTimeOffset now = _tools._time.GetUtcNow();
            bool? resolved = brief["isResolved"]?.GetValue<bool>();
            Waiting.State state = Waiting.Compute(t, recent, people, resolved, complete: h.ContinuationToken is null, now,
                WorkflowStatus.LabelOf(t, workflows));
            if (Waiting.Parse(t.CreatedOn) is DateTimeOffset created)
            {
                brief["ageDays"] = Waiting.Days(created, now);
            }

            if (state.IdleDays is int idle)
            {
                brief["idleDays"] = idle;
            }

            if (state.WaitingOn is string waitingOn)
            {
                brief["waitingOn"] = waitingOn;
            }
            if (state.WaitingSince is DateTimeOffset since)
            {
                brief["waitingSince"] = TicketViews.Time(since);
            }

            bool Hidden(Activity a) => (!IncludeAutomation && a.IsAutomation) || (!IncludePrivate && a.IsPrivate == true);
            List<Activity> kept = recent.Where(a => !Hidden(a)).ToList();
            brief["activities"] = new JsonArray(kept.Take(Shown).Select(a => (JsonNode?)TicketViews.Activity(a, IncludeHtml, Chars)).ToArray());

            // What was left out from among the activities shown: older ones are covered by the "older activity" note.
            int automation = 0, notes = 0, listed = 0;
            foreach (Activity a in recent.TakeWhile(_ => listed < Shown))
            {
                if (!Hidden(a))
                {
                    listed++;
                }
                else if (!IncludeAutomation && a.IsAutomation)
                {
                    automation++;
                }
                else
                {
                    notes++;
                }
            }

            string?[] left =
            [
                automation > 0 ? $"{automation} by automation" : null,
                notes > 0 ? $"{notes} private {(notes == 1 ? "note" : "notes")}" : null,
            ];
            string? leftOut = left.Any(x => x is not null) ? $"Left out: {string.Join(" and ", left.OfType<string>())} (includeAutomation, includePrivate)." : null;
            string? unknown = state.WaitingOn is not null ? null
                : state.ResolutionUnknown ? "waitingOn is left out: the ticket's workflow doesn't say whether its state is resolved."
                : state.AuthorUnknown ? "waitingOn is left out: the latest public reply is from someone who is neither the requestor nor known staff (a cc, say), so who the ticket waits on isn't known."
                : $"waitingOn is left out: none of the latest {recent.Count} activities is a public reply; list_ticket_activities has older ones.";
            if ((await attachments).Items is { Count: > 0 } files)
            {
                brief["attachments"] = new JsonArray(files.Select(a => (JsonNode?)TicketViews.Attachment(a, includeUrl: false)).ToArray());
            }

            string hint = string.Join(" ", new[] { unknown, leftOut }.OfType<string>());
            return new Brief(
                brief,
                hint.Length > 0 ? hint : null,
                Older: kept.Count > Shown || h.ContinuationToken is not null,
                TicketViews.QuoteCutHint(brief["activities"]!.AsArray()));
        }
    }

    [McpServerTool(Name = "find_similar_tickets", Title = "Find similar tickets", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Find tickets whose titles resemble a proposed one, ranked by shared keywords (score 0 to 1), to avoid a duplicate: call it " +
        "before create_ticket, and comment on a match instead if it's the same problem. Unresolved tickets by default.")]
    public Task<string> FindSimilarTickets(
        [Description("Proposed title, or a short description of the problem.")] string title,
        [Description("true to include resolved and closed tickets.")] bool includeResolved = false,
        [Description("Maximum matches (default 5, max 20).")] int? limit = null,
        [Description(DateFilterText.TimezoneOffset)] int? timezoneOffset = null,
        CancellationToken cancellationToken = default)
    {
        return ToolRunner.RunAsync(async () =>
        {
            string text = ToolValidation.RequireText(title, "title", 500);
            int max = ToolValidation.ResolvePageSize(limit, 5, 20);

            // A title made only of short or common words ("PC", "VPN issue help") has no distinctive keywords; its plain
            // words are compared instead, so a real duplicate isn't scored 0 and hidden.
            List<string> keywords = Keywords(text, MaxQueryKeywords);
            if (keywords.Count == 0)
            {
                keywords = Words(text).Take(MaxQueryKeywords).ToList();
            }

            // The whole phrase first, then the most distinctive words on their own, since the API's full-text search
            // may require every word to match. At most four requests.
            var searches = new List<string> { text };
            searches.AddRange(keywords.OrderByDescending(k => k.Length).Take(3));

            var found = new Dictionary<string, Ticket>(StringComparer.OrdinalIgnoreCase);
            foreach (string search in searches.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ListResponse<Ticket> r = await _client.ListTicketsAsync(new TicketListQuery
                {
                    Search = search,
                    IsResolved = includeResolved ? null : false,
                    Select = SimilarFields,
                    Limit = 25,
                    TimezoneOffset = timezoneOffset,
                }, cancellationToken);
                _cache.Seen(r.Items);

                foreach (Ticket t in r.Items ?? [])
                {
                    if (t.Id is not null)
                    {
                        found.TryAdd(t.Id, t);
                    }
                }
            }

            System.Text.Json.JsonElement? workflows = await WorkflowStatus.WorkflowsForLabelsAsync(found.Values, _cache, _client, timezoneOffset, cancellationToken);
            if (keywords.Count == 0)
            {
                // Nothing to score with: return what the phrase search found, unranked, rather than claiming there's none.
                List<JsonObject> unranked = found.Values.Take(max).Select(t => Scored(null, t, workflows)).ToList();
                return new SimilarResult(unranked, keywords, unranked.Count == 0
                    ? "No similar tickets found; it's reasonable to create a new one."
                    : "The title has no words to compare, so these search results are unranked. Check them before creating a ticket.");
            }

            List<JsonObject> ranked = found.Values
                .Select(t => (Score: Math.Round(Similarity(keywords, t.Title), 2), Ticket: t))
                .Where(m => m.Score > 0)
                .OrderByDescending(m => m.Score)
                .Take(max)
                .Select(m => Scored(m.Score, m.Ticket, workflows))
                .ToList();

            return new SimilarResult(ranked, keywords,
                ranked.Count == 0 ? "No similar tickets found; it's reasonable to create a new one." : null);
        });
    }

    /// <summary>A match: its score first, then the ticket's row.</summary>
    private static JsonObject Scored(double? score, Ticket t, System.Text.Json.JsonElement? workflows)
    {
        var o = new JsonObject();
        if (score is double s)
        {
            o["score"] = s;
        }

        foreach ((string key, JsonNode? value) in TicketViews.Row(t, workflows: workflows).ToList())
        {
            o[key] = value?.DeepClone();
        }

        return o;
    }

    // Keywords taken from the proposed title; a candidate's title is compared in full.
    private const int MaxQueryKeywords = 12;

    /// <summary>Distinctive lower-case words of three or more letters, without common filler words.</summary>
    internal static List<string> Keywords(string? text, int max = int.MaxValue) =>
        Words(text).Where(w => w.Length >= 3 && !StopWords.Contains(w)).Take(max).ToList();

    /// <summary>The distinct lower-case words of <paramref name="text"/>.</summary>
    private static IEnumerable<string> Words(string? text) =>
        (text ?? "")
            .Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim('\'').ToLowerInvariant())
            .Where(w => w.Length > 0)
            .Distinct(StringComparer.Ordinal);

    /// <summary>Share of the query's words that also appear in the candidate's title.</summary>
    internal static double Similarity(List<string> queryWords, string? candidateTitle)
    {
        if (queryWords.Count == 0)
        {
            return 0;
        }

        var candidate = new HashSet<string>(Words(candidateTitle), StringComparer.Ordinal);
        return (double)queryWords.Count(candidate.Contains) / queryWords.Count;
    }

    /// <summary>The caller, for telling their replies apart; null when there is none to tell (a read needs no caller).</summary>
    private async Task<TicketUser?> CallerAsync(CancellationToken cancellationToken)
    {
        if (_actingUser is null)
        {
            return null;
        }

        try
        {
            return (await _actingUser.GetActingUserAsync(cancellationToken)).ToTicketUser();
        }
        catch (ActingUserException)
        {
            return null;
        }
    }

    private static async Task<T> CancelOthersOnFailure<T>(Task<T> task, CancellationTokenSource others)
    {
        try
        {
            return await task;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await others.CancelAsync();
            throw;
        }
    }

    private static readonly char[] WordSeparators = " \t\r\n.,;:!?()[]{}<>\"/\\|-_+=*&^%$#@~`".ToCharArray();

    private sealed record SimilarResult(
        [property: JsonPropertyName("matches")] IReadOnlyList<JsonObject> Matches,
        [property: JsonPropertyName("keywords")] IReadOnlyList<string> Keywords,
        [property: JsonPropertyName("hint")] string? Hint);
}
