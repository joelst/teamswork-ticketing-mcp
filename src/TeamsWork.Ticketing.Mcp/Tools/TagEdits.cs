using System.Text.Json;
using ModelContextProtocol;
using TeamsWork.Ticketing.Mcp.Ticketing.Models;

namespace TeamsWork.Ticketing.Mcp.Tools;

/// <summary>
/// Adding and removing tags while keeping a ticket's others. The API only replaces the whole list, and writes need each
/// tag's category, but a ticket returns its tags as plain texts; so each is matched back to the one category that has
/// it, and anything uncertain is refused rather than guessed, since a wrong guess would quietly change the ticket.
/// </summary>
internal static class TagEdits
{
    /// <summary>
    /// The ticket's tags with their categories. Tags since deleted from their category still count, so a ticket keeps
    /// them unchanged: they aren't checked again the way new tags are.
    /// </summary>
    public static List<TicketTag> Current(JsonElement? ticketTags, IReadOnlyList<TagCategory> categories)
    {
        if (ticketTags is null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
        {
            return [];
        }

        // The edit replaces the whole list, so a value of another shape (a single tag object, say) is refused rather than
        // read as no tags, which would erase them.
        if (ticketTags is not { ValueKind: JsonValueKind.Array } list)
        {
            throw Unrecognised();
        }

        var current = new List<TicketTag>();
        foreach (JsonElement tag in list.EnumerateArray())
        {
            string text;
            if (tag.ValueKind == JsonValueKind.String)
            {
                text = tag.GetString()!;
            }
            else if (tag.ValueKind == JsonValueKind.Object &&
                     tag.TryGetProperty("text", out JsonElement written) && written.ValueKind == JsonValueKind.String)
            {
                // With its category, the tag is known as it is; without one (absent, null or blank), it is matched by its
                // text like a plain tag. A category of any other kind is refused, as a wrong reading would change the ticket.
                JsonElement id = tag.TryGetProperty("tagCategoryId", out JsonElement given) ? given : default;
                if (id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString()))
                {
                    current.Add(new TicketTag(id.GetString()!, written.GetString()!));
                    continue;
                }

                if (id.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String))
                {
                    throw Unrecognised();
                }

                text = written.GetString()!;
            }
            else
            {
                throw Unrecognised();
            }

            var owners = categories.Where(c => !string.IsNullOrWhiteSpace(c.Id) && (c.Tags ?? []).Any(t => Same(t.Text, text))).ToList();
            current.Add(owners.Count switch
            {
                1 => new TicketTag(owners[0].Id!, text),
                0 => throw InstanceLookup.TagMiss(
                    $"The ticket has the tag '{text}', which no tag category lists, so a change to its tags can't keep it. If it may go, pass the tags to " +
                    "keep in 'tags', without it; if not, add it to a tag category in Ticketing first."),
                _ => throw new McpException(
                    $"The ticket has the tag '{text}', which is in more than one category ({string.Join(", ", owners.Select(c => c.Text ?? c.Id))}), so " +
                    "which one is meant isn't known. Pass the whole list in 'tags' instead (list_tag_categories lists the categories)."),
            });
        }

        return current;
    }

    /// <summary>
    /// The ticket's tags with <paramref name="add"/> added and <paramref name="remove"/> taken off. A removeTags entry
    /// matches by text, and by category too when it names one; one that matches nothing is reported, not refused.
    /// </summary>
    public static (List<TicketTag> Tags, string? Warning) Apply(
        List<TicketTag> current, IReadOnlyList<TicketTag> add, IReadOnlyList<TagRef> remove, IReadOnlyList<TagCategory> categories)
    {
        var removals = remove.Select((given, i) =>
        {
            // "Category: Tag" names both, unless that very text is a tag. The help desk's tags say so, never the ticket's: read
            // by the ticket, one bulk change could take different tags off different tickets. So a ticket that still has the
            // very text, though it is no tag now, is refused.
            TagRef r = given;
            if (string.IsNullOrWhiteSpace(given.TagCategoryId) && given.Text is string whole && !IsListed(whole, categories) &&
                InstanceLookup.Qualified(whole.Trim(), categories) is TagRef qualified)
            {
                if (current.Find(t => Same(t.Text, whole)) is TicketTag literal)
                {
                    string Way(string? categoryId, string text, string otherwise) =>
                        categories.FirstOrDefault(c => c.Id == categoryId) is TagCategory its && WithCategory(its, text, categories, current) is string way
                            ? $"write {way}" : otherwise;
                    throw new McpException(
                        $"removeTags[{i}] '{whole.Trim()}' could be two tags: the ticket has one with that text, which the help desk no longer lists, and it also reads as a " +
                        $"category and its tag. For the category's tag, {Way(qualified.TagCategoryId, qualified.Text!, "no text can name it")}; " +
                        $"for the other, {Way(literal.TagCategoryId, literal.Text, "pass the tags to keep in 'tags', without it")}.");
                }

                r = qualified;
            }

            string text = ToolValidation.RequireText(r.Text, $"removeTags[{i}].text", InstanceLookup.TagChars);
            string? category = string.IsNullOrWhiteSpace(r.TagCategoryId) ? null : CategoryId(r.TagCategoryId.Trim(), $"removeTags[{i}].tagCategoryId", categories);
            return (Text: text, Category: category);
        }).ToList();

        bool Removes((string Text, string? Category) r, TicketTag t) =>
            Same(r.Text, t.Text) && (r.Category is null || string.Equals(r.Category, t.TagCategoryId, StringComparison.Ordinal));

        // Without a category, a text the ticket has in two categories names two tags; which one is meant isn't guessed.
        foreach ((string text, _) in removals.Where(r => r.Category is null))
        {
            List<string> owners = current.Where(t => Same(text, t.Text))
                .Select(t => t.TagCategoryId).Distinct(StringComparer.Ordinal).ToList();
            if (owners.Count > 1)
            {
                throw new McpException($"The ticket has '{text}' in more than one category. " + WithEachCategory(
                    owners.Select(id => categories.FirstOrDefault(c => c.Id == id) ?? new TagCategory { Id = id }), text, categories, current,
                    otherwise: ": for that, pass the whole list in 'tags' instead"));
            }
        }

        if (add.FirstOrDefault(a => removals.Any(r => Removes(r, a))) is TicketTag both)
        {
            throw new McpException($"'{both.Text}' is in both addTags and removeTags; pass it in one of them.");
        }

        List<string> notOnTicket = removals.Where(r => !current.Any(t => Removes(r, t))).Select(r => r.Text).ToList();
        var tags = current.Where(t => !removals.Any(r => Removes(r, t))).ToList();
        foreach (TicketTag tag in add)
        {
            if (!tags.Any(t => Same(t.Text, tag.Text) && string.Equals(t.TagCategoryId, tag.TagCategoryId, StringComparison.Ordinal)))
            {
                tags.Add(tag);
            }
        }

        string? warning = notOnTicket.Count == 0
            ? null
            : $"The ticket didn't have {string.Join(", ", notOnTicket.Select(t => $"'{t}'"))}, so nothing was removed for {(notOnTicket.Count == 1 ? "it" : "them")}.";
        return (tags, warning);
    }

    private static McpException Unrecognised() =>
        new("The ticket's tags are in a form this server doesn't recognise, so they can't be kept for certain. Pass the whole list in 'tags' instead.");

    /// <summary>The category <paramref name="given"/> names, by ID or by name; null when none does.</summary>
    internal static TagCategory? FindCategory(string given, IReadOnlyList<TagCategory> categories) =>
        categories.FirstOrDefault(c => string.Equals(c.Id, given, StringComparison.Ordinal))
        ?? categories.FirstOrDefault(c => Same(c.Text, given));

    /// <summary>Whether a category has a tag with this very text, a deleted one included: a ticket can still have it.</summary>
    internal static bool IsListed(string text, IReadOnlyList<TagCategory> categories) =>
        categories.Any(c => (c.Tags ?? []).Any(t => Same(t.Text, text)));

    /// <summary>
    /// How to write a tag with its category so that it is read as that, for an error to suggest: 'Name: Tag', or with the
    /// category's ID where the name would make another tag or category of it, or else with other spaces after the colon,
    /// which make it another text but the same tag. Always text, as that is all the listed inputs take; null when other tags
    /// have each of those texts, since following a wrong one would change another tag.
    /// </summary>
    /// <param name="onTicket">The tags of the ticket the text is for, none of which it may be (see <see cref="Apply"/>).</param>
    internal static string? WithCategory(TagCategory category, string text, IReadOnlyList<TagCategory> categories, IReadOnlyList<TicketTag>? onTicket = null)
    {
        IEnumerable<string> ways = new[] { ": ", ":", ":  " }.SelectMany(colon =>
            new[] { category.Text?.Trim(), category.Id }.Where(name => !string.IsNullOrEmpty(name)).Select(name => $"{name}{colon}{text}"));
        string? clear = ways.FirstOrDefault(whole =>
            !IsListed(whole, categories) && onTicket?.Any(t => Same(t.Text, whole)) != true &&
            InstanceLookup.Qualified(whole, categories) is TagRef read && read.TagCategoryId == category.Id && Same(read.Text, text));
        return clear is null ? null : $"'{clear}'";
    }

    /// <summary>
    /// For an error about a text that is a tag in each of these categories: how to write each one's, and which can't be
    /// written, with what to do about it in <paramref name="otherwise"/>. All of them, as the way one is written needn't
    /// work for the next.
    /// </summary>
    internal static string WithEachCategory(
        IEnumerable<TagCategory> owners, string text, IReadOnlyList<TagCategory> categories, IReadOnlyList<TicketTag>? onTicket, string otherwise)
    {
        var ways = owners.Select(c => (Name: string.IsNullOrWhiteSpace(c.Text) ? c.Id : c.Text.Trim(), Way: WithCategory(c, text, categories, onTicket))).ToList();
        string written = string.Join(" or ", ways.Where(w => w.Way is not null)
            .Select(w => w.Way!.StartsWith($"'{w.Name}:", StringComparison.Ordinal) ? w.Way : $"{w.Way} ({w.Name})"));
        string unwritten = string.Join(", ", ways.Where(w => w.Way is null).Select(w => w.Name));
        return string.Join(' ', new[]
        {
            written.Length > 0 ? $"Write it with the category you mean: {written}." : null,
            unwritten.Length > 0 ? $"No text can name the one in {unwritten}{otherwise}." : null,
        }.OfType<string>());
    }

    private static string CategoryId(string given, string paramName, IReadOnlyList<TagCategory> categories) =>
        FindCategory(given, categories)?.Id
        ?? throw new McpException(
            $"'{paramName}' '{given}' is not a tag category ID or name. Categories: " +
            (categories.Count == 0 ? "(none defined)" : string.Join(", ", categories.Select(c => c.Text).OfType<string>())) + ".");

    private static bool Same(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
