using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TeamsWork.Ticketing.Mcp.Auth;
using TeamsWork.Ticketing.Mcp.Configuration;
using TeamsWork.Ticketing.Mcp.Ticketing;
using TeamsWork.Ticketing.Mcp.Ticketing.Models;

namespace TeamsWork.Ticketing.Mcp.Tools;

/// <summary>
/// One change made to many tickets, in two calls: a read-only preview that says what would change on each ticket (and
/// which the workflow won't allow), and a confirmation that takes only the preview's token. Nothing is ever written from
/// a filter without a preview, a ticket changed since the preview is skipped rather than overwritten, and every write is
/// recorded as the caller. Each ticket costs a few API requests, so a batch is capped at <see cref="MaxTickets"/>; if the
/// quota runs out part way, or the call runs long, the confirmation stops and returns a token for the rest.
/// </summary>
[McpServerToolType]
public sealed partial class BulkTools
{
    /// <summary>
    /// Tickets one batch may change. A ticket costs a read and up to three writes when confirmed, against a quota of 100
    /// requests a minute shared by everyone (and 50 for one caller), so this is what fits in about two minutes.
    /// </summary>
    internal const int MaxTickets = 50;

    /// <summary>How long one confirmation works before handing the rest back with a resumeToken.</summary>
    internal static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(20);

    // What a preview reads of each ticket. isCustomWorkflow can't be selected (the API fails), and a status change needs it
    // to send a custom workflow's state ID rather than its label, so a preview that changes status reads whole tickets.
    // The description is read either way, so an edit to it alone is caught; that makes rows big enough to read in the
    // smaller pages whole tickets use. (Live, a selected description is the same as a read of the ticket's.)
    private const string BulkFields = "id,ticketId,title,status,priority,assignee,tags,expectedDate,lastUpdatedOn,_ts,description";

    /// <summary>
    /// How recently a ticket may have changed for a preview to take it. _ts counts whole seconds, so a comment in the same
    /// second as the preview's read wouldn't move it; a ticket changed that close is left for a preview a moment later.
    /// This compares the API's clock with this machine's, so the margin also covers a few seconds between them.
    /// </summary>
    internal static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(5);
    private const int TitleChars = 60;

    private readonly TicketingClient _client;
    private readonly IActingUserProvider _actingUser;
    private readonly InstanceCache _cache;
    private readonly TicketingOptions _options;
    private readonly BulkStore _store;
    private readonly IUpstreamCaller? _caller;
    private readonly ILogger<BulkTools> _logger;

    public BulkTools(
        TicketingClient client,
        IActingUserProvider actingUser,
        InstanceCache cache,
        IOptions<TicketingOptions> options,
        BulkStore store,
        IUpstreamCaller? caller = null,
        ILogger<BulkTools>? logger = null)
    {
        _client = client;
        _actingUser = actingUser;
        _cache = cache;
        _options = options.Value;
        _store = store;
        _caller = caller;
        _logger = logger ?? NullLogger<BulkTools>.Instance;
    }

    [McpServerTool(Name = "preview_bulk_update", Title = "Preview a bulk update", ReadOnly = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "Preview one change to many tickets (up to 50), picked by number or by filter: status, assignee, priority, tags, due " +
        "date, and a comment. Changes nothing; says what would change on each ticket and which the workflow blocks, and returns " +
        "a confirmToken for bulk_update.")]
    public Task<string> PreviewBulkUpdate(
        [Description("The tickets, by number or UUID. Pass these or 'filter'.")] IReadOnlyList<string>? tickets = null,
        [Description("Pick the tickets by filter instead of 'tickets'.")] BulkFilter? filter = null,
        [Description("The change to make on every ticket.")] BulkChanges? set = null,
        [Description("A comment to add to every ticket.")] BulkComment? comment = null,
        [Description(DateFilterText.TimezoneOffset)] int? timezoneOffset = null,
        CancellationToken cancellationToken = default)
    {
        return ToolRunner.RunAsync(async () =>
        {
            if ((tickets is { Count: > 0 }) == (filter is not null))
            {
                throw new McpException("Pass either 'tickets' (numbers or UUIDs) or 'filter', not both.");
            }

            ToolValidation.MaxCount(tickets, "tickets", MaxTickets);
            ActingUser actor = await _actingUser.GetActingUserAsync(cancellationToken);
            var lookup = new InstanceLookup(_client, _cache, timezoneOffset, cancellationToken, _options.ExternalEmailDomainSet());
            Change change = await ReadChangeAsync(set, comment, lookup, timezoneOffset);
            System.Text.Json.JsonElement? workflows = await WorkflowStatus.InstanceWorkflowsAsync(_cache, _client, timezoneOffset, cancellationToken);

            // Taken before the tickets are read, so every read is at or after it.
            DateTimeOffset readFrom = _store.Now;
            List<Picked> picked;
            string? pickHint;
            string? filterAssignee = null;
            if (filter is not null)
            {
                (picked, pickHint, filterAssignee) = await PickByFilterAsync(filter, workflows, change.Status is not null, timezoneOffset, cancellationToken);
            }
            else
            {
                (picked, pickHint) = await PickByRefsAsync(tickets!, change.Status is not null, timezoneOffset, cancellationToken);
            }

            IReadOnlyList<TagCategory> categories = change.AddTags.Count > 0 || change.RemoveTags.Count > 0 ? await lookup.TagCategoriesAsync(change.RemoveTags) : [];
            // A mistake in the tags given (a removal with no text or an unknown category, a tag both added and removed)
            // is the request's, not any one ticket's: refused once here rather than blocking every ticket.
            _ = TagEdits.Apply([], change.AddTags, change.RemoveTags, categories);
            var items = new List<BulkItem>();
            var rows = new JsonArray();
            var unchanged = new JsonArray();
            int blocked = 0;
            foreach ((Ticket t, TicketVersion version) in picked)
            {
                (BulkItem? item, JsonObject row) = await PlanAsync(t, version, readFrom, change, workflows, categories, lookup);
                if (row["blocked"] is not null)
                {
                    blocked++;
                    rows.Add(row);
                }
                else if (item is null)
                {
                    unchanged.Add(t.TicketNo is int n ? JsonValue.Create(n) : JsonValue.Create(t.Id));
                }
                else
                {
                    items.Add(item);
                    rows.Add(row);
                }
            }

            var result = new JsonObject { ["count"] = items.Count };
            if (filterAssignee is not null)
            {
                result["filterAssignee"] = filterAssignee;   // part of a name can pick them, so say whose tickets these are
            }

            result["to"] = change.Describe();
            result["items"] = rows;
            if (unchanged.Count > 0)
            {
                result["unchanged"] = unchanged;
            }

            if (items.Count > 0)
            {
                var batch = new BulkStore.Batch(Owner(actor), _store.Now + BulkStore.Lifetime, BulkStore.NewBatchId(), change.Plan, items);
                result["confirmToken"] = _store.Add(batch);
                result["expiresAt"] = TicketViews.Time(batch.Expires);
            }

            string?[] hints =
            [
                pickHint,
                blocked > 0 ? $"{blocked} {(blocked == 1 ? "ticket is" : "tickets are")} blocked and won't be changed." : null,
                items.Count > 0
                    ? "Show the user what will change; when they agree, call bulk_update with confirmToken alone."
                    : "Nothing to change, so there is no confirmToken.",
            ];
            result["hint"] = string.Join(" ", hints.OfType<string>());
            return result;
        });
    }

    [McpServerTool(Name = "bulk_update", Title = "Apply a bulk update", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Apply a change previewed with preview_bulk_update, by its confirmToken alone, once the user has agreed. Tickets changed " +
        "since the preview are skipped (each is re-read just before it is written; the API can't make the write itself conditional). " +
        "Confirming the same token again returns the first result without changing anything, for 15 minutes. A comment isn't " +
        "deduplicated: previewing the same comment again adds it again to tickets that already have it, so check them first.")]
    public Task<string> BulkUpdate(
        [Description("The confirmToken from preview_bulk_update.")] string confirmToken,
        CancellationToken cancellationToken = default)
    {
        return ToolRunner.RunAsync(async () =>
        {
            string token = ToolValidation.RequireLine(confirmToken, "confirmToken", 64);
            ActingUser actor = await _actingUser.GetActingUserAsync(cancellationToken);
            BulkStore.Batch batch = _store.Find(token)
                ?? throw new McpException(
                    "That confirmToken is unknown or has expired: tokens and their results last 15 minutes and don't survive a server restart, " +
                    "so whether it was applied can't be told from here. Before previewing the change again with preview_bulk_update, check " +
                    "the tickets with get_ticket_brief: a comment isn't deduplicated, so it would be added again where an earlier " +
                    "confirmation already added it.");
            if (!string.Equals(batch.Owner, Owner(actor), StringComparison.Ordinal))
            {
                throw ExpectedToolErrors.Refusal(
                    "a confirmToken issued to someone else",
                    "That confirmToken was issued to someone else. Preview the change yourself with preview_bulk_update.");
            }

            if (batch.IsDone)
            {
                return batch.Result!;
            }

            if (!batch.TryStart())
            {
                // Another call has it, or it was finished or dropped between the lookup and here.
                throw batch.IsDone ? new McpException("That batch has just been applied; call bulk_update with the same confirmToken to see the result.")
                    : batch.IsEvicted ? new McpException("That confirmToken has expired. Preview the change again with preview_bulk_update.")
                    : new McpException("That batch is being applied by another call right now; wait for it to finish.");
            }

            JsonObject result;
            try
            {
                result = await ApplyAsync(batch, actor, cancellationToken);
            }
            catch (Exception)
            {
                // Unexpected here, since ApplyAsync reports each ticket's failure. Whatever it was, the batch is finished:
                // left running, no retry could reach it, and none can apply anything twice.
                batch.Finish(new JsonObject { ["ok"] = false, ["batchId"] = batch.BatchId, ["error"] = "The batch stopped part way. Check the tickets with get_ticket_brief before previewing again." }, _store.Now);
                throw;
            }

            batch.Finish(result, _store.Now);
            return result;
        });
    }

    private async Task<JsonObject> ApplyAsync(BulkStore.Batch batch, ActingUser actor, CancellationToken cancellationToken)
    {
        BulkPlan plan = batch.Plan;
        TicketUser who = actor.ToTicketUser();
        var applied = new JsonArray();
        var skipped = new JsonArray();
        var failed = new JsonArray();
        List<BulkItem> remaining = [];
        string? stopped = null;
        long started = Stopwatch.GetTimestamp();

        for (int i = 0; i < batch.Items.Count; i++)
        {
            // Clients give a tool call about 30 seconds (Copilot Cowork, for one), so a long batch hands the rest back.
            TimeSpan left = TimeBudget - Stopwatch.GetElapsedTime(started);
            if (left <= TimeSpan.Zero)
            {
                remaining.AddRange(batch.Items.Skip(i));
                stopped = "time";
                break;
            }

            BulkItem item = batch.Items[i];
            JsonNode label = item.TicketNo is int no ? JsonValue.Create(no) : JsonValue.Create(item.Id.ToString("D"));
            var done = new List<string>();
            // The write under way, and whether a cancel can leave it done: the client sends a comment, or a status change
            // carrying one, to the end once sent, so a cancel stops those only before they go; a PUT can be cut off after.
            string? attempting = null;
            bool mayHaveLanded = false;
            IDisposable? hold = null;
            try
            {
                // One ticket at a time across batches, from its re-read to its last write: two confirmations running
                // at once over the same ticket would otherwise both see the preview's version and both write. The wait
                // fits in what is left of the time budget; if another confirmation holds the ticket longer, the rest of
                // this batch is handed back for later.
                hold = await _store.EnterTicketAsync(item.Id, left, cancellationToken);
                if (hold is null)
                {
                    remaining.AddRange(batch.Items.Skip(i));
                    stopped = "time";
                    break;
                }

                Ticket now;
                try
                {
                    now = await _client.GetTicketAsync(item.Id, includeHtml: false, plan.TimezoneOffset, cancellationToken);
                    _cache.Seen(now);
                }
                catch (TicketingApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    skipped.Add(new JsonObject { ["ticketNo"] = label.DeepClone(), ["reason"] = "no longer exists" });
                    continue;
                }

                // The window between this read and the write below can't be closed: the API has no conditional write.
                TicketVersion current = TicketVersion.Of(now);
                if (!item.Version.Comparable(current))
                {
                    skipped.Add(new JsonObject { ["ticketNo"] = label.DeepClone(), ["reason"] = "can't confirm it's unchanged: the API sent no _ts for it" });
                    continue;
                }

                if (!item.Version.Matches(current))
                {
                    skipped.Add(new JsonObject { ["ticketNo"] = label.DeepClone(), ["reason"] = "changedSincePreview" });
                    continue;
                }

                if (item.ChangesAssignee || item.ChangesPriority || item.ChangesExpectedDate || item.Tags is not null)
                {
                    (attempting, mayHaveLanded) = ("fields", true);
                    await _client.UpdateTicketAsync(item.Id, new TicketWrite
                    {
                        Assignee = item.ChangesAssignee ? plan.Assignee : null,
                        Priority = item.ChangesPriority ? plan.Priority : null,
                        ExpectedDate = item.ChangesExpectedDate ? plan.ExpectedDate : null,
                        Tags = item.Tags,
                    }, who, includeHtml: false, plan.TimezoneOffset, cancellationToken);
                    done.Add("fields");
                    attempting = null;
                }

                bool noteWithStatus = item.StatusValue is not null && plan.CommentText is not null && !plan.CommentIsPrivate;
                if (item.StatusValue is not null)
                {
                    (attempting, mayHaveLanded) = ("status", !noteWithStatus);
                    await _client.UpdateTicketStatusAsync(item.Id, item.StatusValue, plan.Resolution, noteWithStatus ? plan.CommentText : null, who, plan.TimezoneOffset, cancellationToken);
                    done.Add("status");
                    attempting = null;
                }

                if (plan.CommentText is not null && !noteWithStatus)
                {
                    (attempting, mayHaveLanded) = ("comment", false);
                    await _client.AddCommentAsync(item.Id, plan.CommentText, null, plan.CommentIsPrivate, who, includeHtml: false, cancellationToken);
                    done.Add("comment");
                    attempting = null;
                }

                applied.Add(label.DeepClone());
            }
            catch (TicketingApiException ex) when (ex.IsRateLimited)
            {
                // The quota ran out. A ticket nothing was done to goes back in the queue with the rest; one part done is
                // reported, since its version has moved and it can't be retried as previewed.
                if (done.Count == 0)
                {
                    remaining.AddRange(batch.Items.Skip(i));
                }
                else
                {
                    failed.Add(new JsonObject { ["ticketNo"] = label.DeepClone(), ["error"] = $"Only partly changed ({string.Join(", ", done)}) before the API quota ran out." });
                    remaining.AddRange(batch.Items.Skip(i + 1));
                }

                stopped = "quota";
                break;
            }
            catch (Exception ex) when (ex is TicketingApiException or McpException)
            {
                string partly = done.Count > 0 ? $" ({string.Join(", ", done)} changed first)" : "";
                failed.Add(new JsonObject { ["ticketNo"] = label.DeepClone(), ["error"] = ex.Message + partly });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller gave up (a client's time limit, say). A ticket nothing can have reached goes back with the
                // rest: nothing done yet, and no write out that may still land (a comment isn't cut off once sent, so one
                // interrupted wasn't sent). Otherwise it is reported, not resumed: a PUT cut off after it was sent may still
                // be applied, and resuming it could race that write. What was done is kept with the batch, so confirming
                // the token again returns it, with a token for the tickets not reached.
                bool uncertain = attempting is not null && mayHaveLanded;
                if (done.Count == 0 && !uncertain)
                {
                    remaining.AddRange(batch.Items.Skip(i));
                }
                else
                {
                    string changed = done.Count == 0 ? "nothing was changed first" : $"{string.Join(", ", done)} changed";
                    string next = attempting is null ? "nothing else was" : mayHaveLanded ? $"the {attempting} change may or may not have been" : $"the {attempting} change was not made";
                    failed.Add(new JsonObject { ["ticketNo"] = label.DeepClone(), ["error"] = $"Interrupted: {changed}; {next}. Check it with get_ticket_brief." });
                    remaining.AddRange(batch.Items.Skip(i + 1));
                }

                stopped = "cancelled";
                break;
            }
            finally
            {
                hold?.Dispose();
            }
        }

        var result = new JsonObject
        {
            ["ok"] = failed.Count == 0 && remaining.Count == 0,
            ["batchId"] = batch.BatchId,
            ["applied"] = applied,
        };
        if (skipped.Count > 0)
        {
            result["skipped"] = skipped;
        }

        if (failed.Count > 0)
        {
            result["failed"] = failed;
        }

        result["actedAs"] = TicketViews.Person(actor.Name, actor.Email) ?? actor.Id;
        if (remaining.Count > 0)
        {
            string why = stopped switch
            {
                "quota" => $"The API quota ran out with {remaining.Count} tickets to go.",
                "cancelled" => $"The call was interrupted with {remaining.Count} tickets to go{(failed.Count > 0 ? "; check the one marked interrupted" : "")}.",
                _ => $"Stopped after {TimeBudget.TotalSeconds:0} seconds with {remaining.Count} tickets to go.",
            };
            var rest = new BulkStore.Batch(batch.Owner, _store.Now + BulkStore.Lifetime, batch.BatchId, plan, remaining);
            try
            {
                result["resumeToken"] = _store.Add(rest, resume: true);
                result["hint"] = why + (stopped == "quota" ? " Wait a minute, then call" : " Call") + " bulk_update with resumeToken as the confirmToken to carry on.";
            }
            catch (McpException ex)
            {
                // The store is full: the tickets not reached are named instead, so the work isn't lost.
                result["notReached"] = new JsonArray(remaining.Select(r => r.TicketNo is int n ? JsonValue.Create(n) : (JsonNode?)JsonValue.Create(r.Id.ToString("D"))).ToArray());
                result["hint"] = $"{why} No resumeToken could be kept ({ex.Message}), so preview the tickets in notReached again.";
            }
        }

        _logger.LogInformation("Bulk update {BatchId}: {Applied} applied, {Skipped} skipped, {Failed} failed, {Remaining} left for later.",
            batch.BatchId, applied.Count, skipped.Count, failed.Count, remaining.Count);
        return result;
    }

    // ---- Preview -------------------------------------------------------------------------------------------------

    /// <summary>
    /// What one ticket would get: its planned change, and its row in the preview (what changes from what, or why it is
    /// blocked). Null when nothing would change on it.
    /// </summary>
    private static async Task<(BulkItem? Item, JsonObject Row)> PlanAsync(Ticket t, TicketVersion version, DateTimeOffset readFrom, Change change, System.Text.Json.JsonElement? workflows, IReadOnlyList<TagCategory> categories, InstanceLookup lookup)
    {
        var row = new JsonObject();
        if (t.TicketNo is int no)
        {
            row["ticketNo"] = no;
        }
        else
        {
            row["id"] = t.Id;
        }

        if (TicketViews.Short(t.Title, TitleChars) is string title)
        {
            row["title"] = title;
        }

        if (version.Ts is null)
        {
            // Without it the confirmation couldn't tell whether the ticket changed since, so it would only be skipped then.
            row["blocked"] = "Its version couldn't be read (it may be new, or have changed during the preview). Preview it again.";
            return (null, row);
        }

        if (DateTimeOffset.FromUnixTimeSeconds(version.Ts.Value) >= readFrom - SettleTime)
        {
            // Changed in the second it was read, or near enough: a comment in that same second wouldn't move _ts.
            row["blocked"] = "It changed just now, so a reply in the same second couldn't be told from it. Preview it again in a few seconds.";
            return (null, row);
        }

        var from = new JsonObject();
        string? statusValue = null;
        if (change.Status is string target && !WorkflowStatus.IsIn(t, target, workflows))
        {
            string? publicNote = change.Plan.CommentIsPrivate ? null : change.Plan.CommentText;
            try
            {
                statusValue = WorkflowStatus.CheckTarget(t, target, publicNote, workflows);
            }
            catch (McpException ex)
            {
                // A step that records a comment would show a private one to the requestor: refused, not made public.
                bool privateNoteWouldDo = change.Plan.CommentIsPrivate && change.Plan.CommentText is string text && Allows(t, target, text, workflows);
                row["blocked"] = privateNoteWouldDo
                    ? "This step records a comment the requestor can see, and the comment given is private. Change this ticket on its own, or make the comment public."
                    : ex.Message;
                return (null, row);
            }

            from["status"] = WorkflowStatus.LabelOf(t, workflows);
        }

        bool assignee = change.Plan.Assignee is TicketUser a && !TicketPeople.Same(t.Assignee, a);
        if (assignee)
        {
            from["assignee"] = TicketViews.Person(t.Assignee) ?? "(unassigned)";
        }

        bool priority = change.Plan.Priority is string p && !string.Equals(TicketViews.Priority(t.Priority), p, StringComparison.OrdinalIgnoreCase);
        if (priority)
        {
            from["priority"] = TicketViews.Priority(t.Priority);
        }

        bool due = change.Plan.ExpectedDate is string d && !string.Equals(t.ExpectedDate?.Trim(), d, StringComparison.Ordinal);
        if (due)
        {
            from["expectedDate"] = t.ExpectedDate ?? "(none)";
        }

        List<TicketTag>? tags = null;
        if (change.AddTags.Count > 0 || change.RemoveTags.Count > 0)
        {
            // A tag this ticket has that can't be matched to one category blocks this ticket, not the whole preview.
            List<TicketTag> current;
            List<TicketTag> next;
            try
            {
                current = await lookup.CurrentTagsAsync(t.Tags);
                (next, _) = TagEdits.Apply(current, change.AddTags, change.RemoveTags, categories);
            }
            catch (McpException ex)
            {
                row["blocked"] = ex.Message;
                return (null, row);
            }

            // By category and text: the same text in another category is another tag.
            static string Key(TicketTag tag) => tag.TagCategoryId.Trim().ToLowerInvariant() + "\u001f" + tag.Text.Trim().ToLowerInvariant();
            if (!next.Select(Key).ToHashSet(StringComparer.Ordinal).SetEquals(current.Select(Key)))
            {
                tags = next;
                from["tags"] = TicketViews.TagList(current, categories: true);
            }
        }

        if (from.Count == 0 && change.Plan.CommentText is null)
        {
            return (null, row);
        }

        if (from.Count > 0)
        {
            row["from"] = from;
        }

        return (new BulkItem(Guid.Parse(t.Id!), t.TicketNo, version, statusValue, tags, assignee, priority, due), row);
    }

    private static bool Allows(Ticket t, string target, string comment, System.Text.Json.JsonElement? workflows)
    {
        try
        {
            WorkflowStatus.CheckTarget(t, target, comment, workflows);
            return true;
        }
        catch (McpException)
        {
            return false;
        }
    }

    /// <summary>The tickets a filter picks, refused when there are more than a batch takes, and the person its assignee turned out to be.</summary>
    private async Task<(List<Picked> Tickets, string? Hint, string? Assignee)> PickByFilterAsync(BulkFilter filter, System.Text.Json.JsonElement? workflows, bool wholeTickets, int? timezoneOffset, CancellationToken cancellationToken)
    {
        Regex? titlePattern = ToolValidation.OptionalText(filter.TitlePattern, "filter.titlePattern", 500) is string pattern ? Glob(pattern) : null;
        string? assigneeText = ToolValidation.OptionalText(filter.Assignee, "filter.assignee", 320);
        string? assignee = null;
        Func<Ticket, bool> assigneeMatches = _ => true;
        if (string.Equals(assigneeText, "unassigned", StringComparison.OrdinalIgnoreCase))
        {
            assigneeMatches = t => string.IsNullOrWhiteSpace(t.Assignee?.Email) && string.IsNullOrWhiteSpace(t.Assignee?.Id);
        }
        else if (assigneeText is not null)
        {
            TicketUser them = await QueueTools.FindPersonAsync(_client, _cache, assigneeText, "filter.assignee", timezoneOffset, cancellationToken);
            assignee = TicketViews.Person(them);
            assigneeMatches = t => TicketPeople.IsPerson(t.Assignee, them.Id, them.Email);
        }

        string? state = ToolValidation.OptionalText(filter.Status, "filter.status", 128);
        var query = new TicketListQuery
        {
            Search = ToolValidation.OptionalText(filter.Search, "filter.search", 500),
            StatusId = state is null ? null : WorkflowStatus.ResolveFilter(state, workflows, "filter.status"),
            IsResolved = filter.IncludeResolved == true ? null : false,
            Priority = ToolValidation.OptionalEnum(filter.Priority, "filter.priority", ToolValidation.Priorities),
            CreatedAfter = ToolValidation.OptionalDateFilter(filter.CreatedAfter, "filter.createdAfter"),
            CreatedBefore = ToolValidation.OptionalDateFilter(filter.CreatedBefore, "filter.createdBefore"),
            Select = wholeTickets ? null : BulkFields,
            TimezoneOffset = timezoneOffset,
        };
        if (query.Search is null && titlePattern is null && state is null && query.Priority is null && assigneeText is null &&
            query.CreatedAfter is null && query.CreatedBefore is null)
        {
            throw new McpException("'filter' needs at least one condition, so a batch can't take every ticket by accident.");
        }

        Dictionary<string, long>? stamps = wholeTickets ? await StampsAsync(query, cancellationToken) : null;
        TicketScan.Result<Picked> scan = await TicketScan.RunAsync(
            _client,
            query,
            t =>
            {
                _cache.Seen(t);
                return Guid.TryParse(t.Id, out Guid id) && id != Guid.Empty && (titlePattern is null || titlePattern.IsMatch(t.Title ?? "")) && assigneeMatches(t) ? Pick(t, stamps) : null;
            },
            _options.MaxScanTickets,
            WorkloadTools.FullTicketPageSize,   // descriptions either way
            cancellationToken);

        if (scan.Matches.Count > MaxTickets)
        {
            throw new McpException($"{scan.Matches.Count} tickets match; a batch takes at most {MaxTickets}. Narrow the filter, or split it (by createdAfter and createdBefore, say).");
        }

        return (scan.Matches, TicketScan.TruncationHint(scan, query, _client.TimeZones), assignee);
    }

    /// <summary>
    /// The tickets named, as they stand now. Tickets known by UUID (given, or a number seen in an earlier response) are
    /// read one at a time when there are only a couple. Otherwise one scan of the tickets, resolved ones included, finds
    /// them, numbers too, without a lookup each, and stops once it has them all; one a complete scan didn't find doesn't
    /// exist. The rest are found and read one at a time, all within one budget for the batch, so naming many old tickets
    /// can't spend the caller's request quota before the preview returns.
    /// </summary>
    private async Task<(List<Picked> Tickets, string? Hint)> PickByRefsAsync(IReadOnlyList<string> refs, bool wholeTickets, int? timezoneOffset, CancellationToken cancellationToken)
    {
        var wanted = new List<(string Given, Guid? Id, int? Number)>();
        foreach (string r in refs)
        {
            string given = ToolValidation.RequireText(r, "tickets", 64);
            int? number = TicketRefs.BareNumber(given);
            Guid? known = Guid.TryParse(given, out Guid id) && id != Guid.Empty ? id
                : number is int n && _cache.Numbers.TryGet(n, out Guid cached) ? cached
                : null;
            wanted.Add((given, known, number));
        }

        static bool Names((string Given, Guid? Id, int? Number) w, Ticket t) =>
            (w.Id is Guid g && Guid.TryParse(t.Id, out Guid tid) && tid == g) || (w.Number is int n && t.TicketNo == n);

        // A scan is one request (or a few on a very large help desk); reading each ticket is one each.
        bool scanPays = wanted.Any(w => w.Id is null) || wanted.Count > 2;
        var allQuery = new TicketListQuery { Select = wholeTickets ? null : BulkFields, TimezoneOffset = timezoneOffset };
        Dictionary<string, long>? stamps = scanPays && wholeTickets ? await StampsAsync(allQuery, cancellationToken) : null;
        var reached = new HashSet<int>();
        TicketScan.Result<Picked> scan = !scanPays ? new TicketScan.Result<Picked>([], 0, 0, false) : await TicketScan.RunAsync(
            _client,
            allQuery,
            t =>
            {
                _cache.Seen(t);
                bool named = false;
                for (int i = 0; i < wanted.Count; i++)
                {
                    if (Names(wanted[i], t))
                    {
                        reached.Add(i);
                        named = true;
                    }
                }

                return named ? Pick(t, stamps) : null;
            },
            _options.MaxScanTickets,
            WorkloadTools.FullTicketPageSize,   // descriptions either way
            cancellationToken,
            enough: () => reached.Count == wanted.Count);

        // Every ticket was read, so one named by number or UUID that wasn't among them doesn't exist. A prefixed number
        // (ITH-2213) is left to the lookup, which checks its prefix.
        if (scanPays && !scan.Truncated)
        {
            List<string> missing = wanted.Where((w, i) => !reached.Contains(i) && (w.Id is not null || w.Number is not null)).Select(w => $"'{w.Given}'").ToList();
            if (missing.Count > 0)
            {
                throw new McpException($"No ticket is {string.Join(", ", missing)}: every ticket was checked. Check the numbers, or search with list_tickets.");
            }
        }

        var found = new List<Picked>();
        var seen = new HashSet<Guid>();
        var budget = new TicketRefs.LookupBudget(_options.MaxScanTickets);
        var refsTool = new TicketRefs(_client, _cache, _options, budget);
        foreach ((string Given, Guid? Id, int? Number) w in wanted)
        {
            // A match whose _ts wasn't read (the two reads drifted apart) is read on its own, which carries it.
            Picked? p = scan.Matches.FirstOrDefault(m => m.Version.Ts is not null && Names(w, m.Ticket));
            if (p is null)
            {
                Guid id = w.Id ?? await refsTool.ResolveAsync(w.Given, timezoneOffset, cancellationToken, "tickets");
                if (budget.Left < TicketRefs.LookupBudget.ReadCharge)
                {
                    throw new McpException(
                        $"Reading the tickets named one at a time would take more requests than a batch may use, as some ({w.Given}, for one) " +
                        $"aren't among the {_options.MaxScanTickets} most recently created tickets. Name fewer tickets at a time, or select them with a filter.");
                }

                budget.Left -= TicketRefs.LookupBudget.ReadCharge;
                Ticket t = await _client.GetTicketAsync(id, includeHtml: false, timezoneOffset, cancellationToken);
                _cache.Seen(t);
                p = Pick(t, null);
            }

            if (Guid.TryParse(p.Ticket.Id, out Guid key) && seen.Add(key))
            {
                found.Add(p);
            }
        }

        return (found, null);
    }

    private static async Task<Change> ReadChangeAsync(BulkChanges? set, BulkComment? comment, InstanceLookup lookup, int? timezoneOffset)
    {
        string? status = ToolValidation.OptionalText(set?.Status, "set.status", 128);
        string? resolution = ToolValidation.OptionalEnum(set?.Resolution, "set.resolution", ToolValidation.Resolutions);
        if (resolution is not null && status is null)
        {
            throw new McpException("'set.resolution' goes with 'set.status' (the resolved state).");
        }

        string? assigneeText = ToolValidation.OptionalText(set?.Assignee, "set.assignee", 320);
        TicketUser? assignee = assigneeText is null ? null
            : await lookup.PersonAsync(UserRef.Parse(assigneeText), "set.assignee", assigneeOnly: true);
        ToolValidation.MaxCount(set?.AddTags, "set.addTags", 20);
        ToolValidation.MaxCount(set?.RemoveTags, "set.removeTags", 20);
        List<TagRef> removeTags = set?.RemoveTags?.Select(r => r.AsTagRef()).ToList() ?? [];
        List<TicketTag> addTags = await lookup.TagsAsync(set?.AddTags, "set.addTags", removeTags) ?? [];

        string? text = null;
        bool isPrivate = false;
        if (comment is not null)
        {
            text = ToolValidation.RequireText(comment.Text, "comment.text");
            isPrivate = comment.IsPrivate ?? throw new McpException(
                "'comment.isPrivate' is required: true for a private note to agents, false for a reply the requestor sees.");
        }

        var plan = new BulkPlan(
            status,
            resolution,
            assignee,
            ToolValidation.OptionalEnum(set?.Priority, "set.priority", ToolValidation.Priorities),
            ToolValidation.OptionalDateOnly(set?.ExpectedDate, "set.expectedDate"),
            text,
            isPrivate,
            timezoneOffset);
        if (plan is { Status: null, Assignee: null, Priority: null, ExpectedDate: null, CommentText: null } && addTags.Count == 0 && removeTags.Count == 0)
        {
            throw new McpException("Nothing to change: give 'set' (status, assignee, priority, tags or due date) or a 'comment'.");
        }

        return new Change(plan, status, addTags, removeTags);
    }

    /// <summary>The change asked for, with the tag edits, which are worked out per ticket.</summary>
    private sealed record Change(BulkPlan Plan, string? Status, List<TicketTag> AddTags, IReadOnlyList<TagRef> RemoveTags)
    {
        public JsonObject Describe()
        {
            var to = new JsonObject();
            Put(to, "status", Plan.Status);
            Put(to, "resolution", Plan.Resolution);
            Put(to, "assignee", TicketViews.Person(Plan.Assignee));
            Put(to, "priority", Plan.Priority);
            Put(to, "expectedDate", Plan.ExpectedDate);
            if (AddTags.Count > 0)
            {
                to["addTags"] = TicketViews.TagList(AddTags, categories: true);
            }

            if (RemoveTags.Count > 0)
            {
                // A removal without a category takes the text from any category; from.tags shows which the ticket has.
                to["removeTags"] = new JsonArray(RemoveTags.Select(t => string.IsNullOrWhiteSpace(t.TagCategoryId)
                    ? (JsonNode?)JsonValue.Create(t.Text)
                    : new JsonObject { ["text"] = t.Text, ["tagCategoryId"] = t.TagCategoryId.Trim() }).ToArray());
            }

            if (Plan.CommentText is not null)
            {
                // The text itself, so the user approves the message every ticket will get, not just its kind.
                to["comment"] = new JsonObject
                {
                    ["text"] = Plan.CommentText,
                    ["visibility"] = Plan.CommentIsPrivate ? "private note" : "reply the requestor sees",
                };
            }

            return to;
        }

        private static void Put(JsonObject o, string name, string? value)
        {
            if (value is not null)
            {
                o[name] = value;
            }
        }
    }

    /// <summary>A picked ticket, slimmed, with how it stood when read.</summary>
    private sealed record Picked(Ticket Ticket, TicketVersion Version);

    /// <summary>
    /// A ticket as a preview keeps it. Its version is taken from the whole of what was read, before the description is
    /// dropped, with _ts from <paramref name="stamps"/> for a whole list row, which doesn't carry it.
    /// </summary>
    private static Picked Pick(Ticket t, Dictionary<string, long>? stamps) =>
        new(Slim(t), TicketVersion.Of(t) with { Ts = t.Ts ?? (t.Id is string id && stamps?.TryGetValue(id, out long ts) == true ? ts : (long?)null) });

    /// <summary>
    /// Each listed ticket's _ts, for a preview that reads whole tickets: whole list rows don't carry it (a selected row
    /// and a read of one ticket do), and nothing selects it along with isCustomWorkflow. Read before the whole tickets,
    /// so a change made between the two reads moves _ts past what is kept, and the ticket is skipped when confirmed.
    /// </summary>
    private async Task<Dictionary<string, long>> StampsAsync(TicketListQuery query, CancellationToken cancellationToken)
    {
        TicketScan.Result<Ticket> scan = await TicketScan.RunAsync(
            _client, query with { Select = "id,_ts" }, t => t.Id is not null && t.Ts is not null ? t : null,
            _options.MaxScanTickets, TicketScan.MaxApiPageSize, cancellationToken);
        var stamps = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (Ticket t in scan.Matches)
        {
            stamps.TryAdd(t.Id!, t.Ts!.Value);
        }

        return stamps;
    }

    /// <summary>What a preview keeps of a picked ticket: whole tickets would otherwise be held, descriptions and all.</summary>
    private static Ticket Slim(Ticket t) => new()
    {
        Id = t.Id,
        TicketNo = t.TicketNo,
        Title = t.Title,
        Status = t.Status,
        Priority = t.Priority,
        Assignee = t.Assignee,
        Tags = t.Tags,
        ExpectedDate = t.ExpectedDate,
        LastUpdatedOn = t.LastUpdatedOn,
        Ts = t.Ts,
        IsCustomWorkflow = t.IsCustomWorkflow,
        Workflow = t.Workflow,
        ResolvedStatus = t.ResolvedStatus,
    };

    /// <summary>The caller a token belongs to: the person (or service account) acting, and the caller the HTTP server knows.</summary>
    private string Owner(ActingUser actor) => $"{actor.Source}|{actor.Id}|{_caller?.Key}";

    /// <summary>A title pattern: * stands for any text, ? for one character, and case doesn't matter.</summary>
    internal static Regex Glob(string pattern) =>
        new("^" + Regex.Escape(pattern.Trim()).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal) + "$",
            // Without backtracking, a pattern of many wildcards (*a*a*a*b) takes time linear in the title, not exponential.
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

}

/// <summary>Which tickets a bulk update picks. At least one condition is required.</summary>
public sealed record BulkFilter
{
    [Description("Full-text search.")]
    [JsonPropertyName("search")]
    public string? Search { get; init; }

    [Description("Title pattern, * for any text: 'Weekly check:*'.")]
    [JsonPropertyName("titlePattern")]
    public string? TitlePattern { get; init; }

    [Description("Only tickets in exactly this workflow state.")]
    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [Description("Low, Medium, Important, or Urgent.")]
    [JsonPropertyName("priority")]
    public string? Priority { get; init; }

    [Description("The assignee's email or name, or unassigned.")]
    [JsonPropertyName("assignee")]
    public string? Assignee { get; init; }

    [Description(DateFilterText.CreatedAfter)]
    [JsonPropertyName("createdAfter")]
    public string? CreatedAfter { get; init; }

    [Description(DateFilterText.CreatedBefore)]
    [JsonPropertyName("createdBefore")]
    public string? CreatedBefore { get; init; }

    [Description("true to include resolved and closed tickets (default: open ones only).")]
    [JsonPropertyName("includeResolved")]
    public bool? IncludeResolved { get; init; }
}

/// <summary>The change a bulk update makes; only what is given changes.</summary>
public sealed record BulkChanges
{
    [Description("Target workflow state, as update_ticket_status takes it.")]
    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [Description("With a resolving status: fixed, cannotResolve, or cancelled.")]
    [JsonPropertyName("resolution")]
    public string? Resolution { get; init; }

    [Description("New assignee: an email or name from the assignee list.")]
    [JsonPropertyName("assignee")]
    public string? Assignee { get; init; }

    [Description("Low, Medium, Important, or Urgent.")]
    [JsonPropertyName("priority")]
    public string? Priority { get; init; }

    [Description("Tags to add, keeping the others.")]
    [JsonPropertyName("addTags")]
    public IReadOnlyList<TagRef>? AddTags { get; init; }

    // A type of its own, though shaped like TagRef: the schema would otherwise point one list at the other with a $ref,
    // which some MCP clients don't follow.
    [Description("Tags to remove, keeping the others.")]
    [JsonPropertyName("removeTags")]
    public IReadOnlyList<TagRemoval>? RemoveTags { get; init; }

    [Description("New due date, YYYY-MM-DD.")]
    [JsonPropertyName("expectedDate")]
    public string? ExpectedDate { get; init; }
}

/// <summary>A tag a bulk update removes: by its text, and its category when the text is in more than one.</summary>
public sealed record TagRemoval
{
    [Description("ID or name of the tag category (from list_tag_categories). Can be left out when the tag's text is in one category only.")]
    [JsonPropertyName("tagCategoryId")]
    public string? TagCategoryId { get; init; }

    [Description("Tag text as defined in the category (case doesn't matter).")]
    [JsonPropertyName("text")]
    public required string Text { get; init; }

    internal TagRef AsTagRef() => new() { TagCategoryId = TagCategoryId, Text = Text };
}

/// <summary>A comment a bulk update adds to every ticket.</summary>
public sealed record BulkComment
{
    [Description("The comment text.")]
    [JsonPropertyName("text")]
    public required string Text { get; init; }

    [Description("Required: true for a private note to agents, false for a reply the requestor sees.")]
    [JsonPropertyName("isPrivate")]
    public bool? IsPrivate { get; init; }
}
