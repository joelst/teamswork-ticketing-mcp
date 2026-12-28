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

            var owners = categories.Where(c => c.Id is not null && (c.Tags ?? []).Any(t => Same(t.Text, text))).ToList();
            current.Add(owners.Count switch
            {
                1 => new TicketTag(owners[0].Id!, text),
                0 => throw InstanceLookup.TagMiss(
                    $"The ticket has the tag '{text}', which no tag category lists, so it can't be kept for certain. Pass the whole list in 'tags' instead."),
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
            // "Category: Tag" names both, unless that very text is a tag. The help desk's tags say so, not only the ticket's:
            // read by the ticket alone, one bulk change could take different tags off different tickets.
            TagRef r = string.IsNullOrWhiteSpace(given.TagCategoryId) && given.Text is string whole &&
                       !IsListed(whole, categories) && !current.Any(t => Same(t.Text, whole))
                ? InstanceLookup.Qualified(whole.Trim(), categories) ?? given
                : given;
            string text = ToolValidation.RequireText(r.Text, $"removeTags[{i}].text", 256);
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
                throw new McpException(
                    $"The ticket has '{text}' in more than one category ({string.Join(", ", owners.Select(id => categories.FirstOrDefault(c => c.Id == id)?.Text ?? id))}); " +
                    $"write it with the category you mean, as in '{(categories.FirstOrDefault(c => c.Id == owners[0]) is { } category ? WithCategory(category, text, categories) : $"{owners[0]}: {text}")}'.");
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

    /// <summary>A tag with its category as text that is read as that: by the category's ID where its name would make the text of another tag.</summary>
    internal static string WithCategory(TagCategory category, string text, IReadOnlyList<TagCategory> categories) =>
        category.Text is string name && !IsListed($"{name}: {text}", categories) ? $"{name}: {text}" : $"{category.Id}: {text}";

    private static string CategoryId(string given, string paramName, IReadOnlyList<TagCategory> categories) =>
        FindCategory(given, categories)?.Id
        ?? throw new McpException(
            $"'{paramName}' '{given}' is not a tag category ID or name. Categories: " +
            (categories.Count == 0 ? "(none defined)" : string.Join(", ", categories.Select(c => c.Text).OfType<string>())) + ".");

    private static bool Same(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
