using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using TeamsWork.Ticketing.Mcp.Ticketing;
using TeamsWork.Ticketing.Mcp.Ticketing.Models;

namespace TeamsWork.Ticketing.Mcp.Tools;

/// <summary>
/// Turns the names an agent knows (a person's email, a tag category's name, a custom field's title) into the IDs the
/// API needs, and checks custom field values against their definitions before they're sent. The API reports some bad
/// custom field values as a success that returns no ticket, so catching them here gives the agent something to fix.
/// Instance settings and tags are read through <see cref="InstanceCache"/>, and only when a lookup needs them.
/// </summary>
internal sealed partial class InstanceLookup
{
    private static readonly HashSet<string> UnusableStatuses = new(StringComparer.OrdinalIgnoreCase) { "hidden", "deleted", "inactive", "disabled", "archived" };

    private readonly TicketingClient _client;
    private readonly InstanceCache _cache;
    private readonly int? _timezoneOffset;
    private readonly CancellationToken _cancellationToken;
    private readonly IReadOnlySet<string> _externalDomains;
    private Instance? _instance;
    private bool _refreshed;

    // The tags as this call has read them itself. Once it has, all of it goes by them (see CategoriesForAsync).
    private IReadOnlyList<TagCategory>? _tagsRead;

    public InstanceLookup(TicketingClient client, InstanceCache cache, int? timezoneOffset, CancellationToken cancellationToken, IReadOnlySet<string>? externalDomains = null)
    {
        _client = client;
        _cache = cache;
        _timezoneOffset = timezoneOffset;
        _cancellationToken = cancellationToken;
        _externalDomains = externalDomains ?? new HashSet<string>();
    }

    /// <summary>
    /// Resolves a person with <see cref="ResolvePerson"/>. <paramref name="assigneeOnly"/> is for the assignee field,
    /// which only takes someone from the instance's assignee list.
    /// </summary>
    public async Task<TicketUser?> PersonAsync(UserRef? person, string paramName, bool assigneeOnly)
    {
        if (person is null)
        {
            return null;
        }

        return await WithInstanceAsync(instance => ResolvePerson(person, paramName, instance, assigneeOnly, _externalDomains));
    }

    /// <param name="removed">The tags the same call takes off, so that both are read by one list (see <see cref="CategoriesForAsync"/>).</param>
    public async Task<List<TicketTag>?> TagsAsync(IReadOnlyList<TagRef>? tags, string paramName = "tags", IReadOnlyList<TagRef>? removed = null)
    {
        if (tags is null)
        {
            return null;
        }

        if (tags.Count == 0)
        {
            return [];
        }

        // Deleted categories too, though none of their tags can be added: a text that was a tag of one isn't another's.
        IReadOnlyList<TagCategory> categories = await CategoriesForAsync([.. tags, .. removed ?? []]);
        try
        {
            return tags.Select((t, i) => MatchTag(t, i, categories, paramName)).ToList();
        }
        catch (McpException ex) when (IsMiss(ex))
        {
            // A tag added since the cache was filled isn't in it yet: read the tags once more before giving up.
            categories = await CategoriesAsync(refresh: true);
            return tags.Select((t, i) => MatchTag(t, i, categories, paramName)).ToList();
        }
    }

    /// <summary>
    /// The tags a ticket has now, each with its category, for adding or removing one while keeping the rest (see
    /// <see cref="TagEdits"/>). Read once more if one isn't found, in case it was added since the cache was filled.
    /// Deleted categories count too: a ticket keeps a tag from one, and a text that a deleted category and an active one
    /// both have is refused as ambiguous rather than read as the active one's.
    /// </summary>
    public async Task<List<TicketTag>> CurrentTagsAsync(JsonElement? ticketTags)
    {
        IReadOnlyList<TagCategory> categories = await CategoriesAsync(refresh: false);
        try
        {
            return TagEdits.Current(ticketTags, categories);
        }
        catch (McpException ex) when (IsMiss(ex))
        {
            return TagEdits.Current(ticketTags, await CategoriesAsync(refresh: true));
        }
    }

    /// <summary>
    /// The instance's tag categories (cached), for resolving the tags and categories <paramref name="remove"/> names. Read once more
    /// if one of them isn't found, in case it was added or renamed since the cache was filled, as with added tags. Deleted
    /// categories are included, after the active ones, since a ticket can still have a tag from one.
    /// </summary>
    public async Task<IReadOnlyList<TagCategory>> TagCategoriesAsync(IReadOnlyList<TagRef> remove)
    {
        IReadOnlyList<TagCategory> categories = await CategoriesForAsync(remove);
        if (remove.Any(r => !string.IsNullOrWhiteSpace(r.TagCategoryId) && TagEdits.FindCategory(r.TagCategoryId.Trim(), categories) is null))
        {
            categories = await CategoriesAsync(refresh: true);
        }

        return categories.OrderBy(c => c.Deleted == true).ToList();
    }

    private async Task<IReadOnlyList<TagCategory>> CategoriesAsync(bool refresh) =>
        _tagsRead ?? await _cache.GetTagCategoriesAsync(_client, refresh, _cancellationToken, includeDeleted: true);

    /// <summary>
    /// The tag categories, deleted ones too, for reading the tags <paramref name="given"/>. A text the cached list doesn't have
    /// may be a tag added since. If it would be taken for a category and its tag, that is another tag, so the list is read from
    /// the API first: the cache re-reads only once in 30 seconds, and refusing instead would refuse the very text an error
    /// just said to write. A list that wasn't cached has just been read, so it will do. Any other such text can only be
    /// refused, so for that the cache's own re-read is enough.
    /// </summary>
    private async Task<IReadOnlyList<TagCategory>> CategoriesForAsync(IReadOnlyList<TagRef> given)
    {
        bool cached = _cache.HasTagCategories;
        IReadOnlyList<TagCategory> categories = await CategoriesAsync(refresh: false);
        if (_tagsRead is not null || !given.Any(t => IsUnlistedText(t, categories)))
        {
            return categories;
        }

        if (given.Any(t => IsUnlistedText(t, categories) && Qualified(t.Text!.Trim(), categories) is not null))
        {
            return _tagsRead = cached ? (await _client.ListTagCategoriesAsync(_cancellationToken)).Items ?? [] : categories;
        }

        return await CategoriesAsync(refresh: true);
    }

    /// <summary>A tag given by a text that isn't one in these categories.</summary>
    private static bool IsUnlistedText(TagRef tag, IReadOnlyList<TagCategory> categories) =>
        string.IsNullOrWhiteSpace(tag.TagCategoryId) && tag.Text is string text && !TagEdits.IsListed(text, categories);

    internal static McpException TagMiss(string message) => Miss(message);

    public async Task<JsonElement?> CustomFieldsAsync(Dictionary<string, JsonElement>? customFields)
    {
        if (customFields is null || customFields.Count == 0)
        {
            return null;
        }

        return await WithInstanceAsync(instance => CheckCustomFields(customFields, instance, _externalDomains));
    }

    /// <summary>
    /// Runs a lookup against the cached instance settings. If something isn't found (a person, field, or option added
    /// since the cache was filled), the settings are read once more, for this whole call, before the error stands.
    /// </summary>
    private async Task<T> WithInstanceAsync<T>(Func<Instance, T> resolve)
    {
        // Read once per call, so a call that resolves several things uses one copy (and one request when uncached).
        _instance ??= await _cache.GetInstanceAsync(_client, _timezoneOffset, refresh: false, _cancellationToken);
        try
        {
            return resolve(_instance);
        }
        catch (McpException ex) when (IsMiss(ex) && !_refreshed)
        {
            _refreshed = true;
            _instance = await _cache.GetInstanceAsync(_client, _timezoneOffset, refresh: true, _cancellationToken);
            return resolve(_instance);
        }
    }

    // ---- Matching (pure, so it can be tested without an API) ------------------------------------------------------

    /// <summary>
    /// The one rule for every person an agent names (assignee, requestor, people-picker fields), so a reference can't
    /// pair one person's ID with another's email and have the ticket look assigned to, or approved by, someone else:
    /// <list type="bullet">
    ///   <item>an email or name alone is looked up in the assignee list;</item>
    ///   <item>a complete {id, name, email} whose ID or email belongs to someone in that list must match that person
    ///   (their own name is then used);</item>
    ///   <item>anyone else is accepted as given only where people outside the list make sense (requestors and
    ///   people-picker fields), and refused for the assignee. They may not use the name of someone on the list, and
    ///   when Ticketing:ExternalEmailDomains is set, their email must be in one of those domains.</item>
    /// </list>
    /// </summary>
    internal static TicketUser ResolvePerson(UserRef person, string paramName, Instance instance, bool assigneeOnly, IReadOnlySet<string>? externalDomains = null)
    {
        List<Persona> people = AssigneesOf(instance);
        if (assigneeOnly && people.Count == 0)
        {
            // Nothing to check an assignee against; an empty list doesn't mean anyone goes. A miss, so a copy cached before
            // the list was filled in is read again.
            throw Uncheckable(
                $"'{paramName}' can't be checked: the instance's assignee list is empty or unreadable, so this server can't assign tickets. " +
                "Assign it in the Ticketing app.");
        }

        if (!person.IsComplete)
        {
            return MatchPerson(person, paramName, instance);
        }

        TicketUser given = person.ToTicketUser(paramName);
        // IDs are compared as object IDs, so one written another way ("N" form, braces) is still recognised.
        Persona? byId = people.FirstOrDefault(p => SameId(p.Id, given.Id));
        Persona? byEmail = people.FirstOrDefault(p => Same(p.Email, given.Email));

        // The email-to-ticket form puts the email in every field, so its ID is no one's object ID.
        bool emailForm = Same(given.Id, given.Email);
        if (byEmail is not null && (byId == byEmail || (byId is null && emailForm)))
        {
            return new TicketUser(byEmail.Id!, byEmail.Name!, byEmail.Email!);
        }

        if (byId is not null || byEmail is not null)
        {
            throw ExpectedToolErrors.Refusal(
                "the ID and email of different people",
                $"'{paramName}' mixes the ID and email of different people ({(byId ?? byEmail)!.Name} is in the assignee list with other " +
                "details). Give just the listed person's email (get_instance shows each assignee as name and email).");
        }

        if (assigneeOnly)
        {
            throw Miss(
                $"'{paramName}' '{given.Email}' isn't in the instance's assignee list, and a ticket can only be assigned to someone " +
                "in it. Use a name or email from get_instance (section 'assignees').");
        }

        // Someone outside the list can't appear under a listed person's name, however it is spelled on screen. The
        // zero-width joiner and non-joiner are part of how many Persian and Indic names are written, so they are allowed
        // (and ignored in the comparison); no other invisible character belongs in a name.
        if (given.Name.EnumerateRunes().Any(r => IsInvisible(r) && r.Value is not (0x200C or 0x200D)))
        {
            throw ExpectedToolErrors.Refusal(
                "a person's name with invisible characters",
                $"'{paramName}' name contains invisible characters. Give the person's name as it should appear.");
        }

        IReadOnlySet<string> givenSkeletons = NameSkeletons(given.Name);
        if (people.FirstOrDefault(p => NameSkeletons(p.Name).Overlaps(givenSkeletons)) is Persona namesake)
        {
            throw ExpectedToolErrors.Refusal(
                "a person outside the assignee list under a listed person's name",
                $"'{paramName}' uses the name of {namesake.Name}, who is in the assignee list with a different ID and email. Use their " +
                "details from get_instance; if this is someone else with the same name, add something that tells them apart, such as " +
                "their organisation.");
        }

        // A listed person's email can't be imitated with look-alike letters in its local part (the domain is ASCII already).
        if (!given.Email.All(char.IsAscii))
        {
            throw ExpectedToolErrors.Refusal(
                "a person outside the assignee list whose email could pass for another",
                $"'{paramName}' email must be all ASCII for someone outside the assignee list, so it can't pass for a listed person's address.");
        }

        // An outsider's ID is either an object ID in the standard form or, in the email-to-ticket form, the email itself.
        if (!emailForm && !(Guid.TryParseExact(given.Id, "D", out Guid objectId) && objectId != Guid.Empty))
        {
            throw new McpException(
                $"'{paramName}' id must be the person's Entra object ID (a GUID such as 3fa85f64-5717-4562-b3fc-2c963f66afa6), or their " +
                "email address in all three fields for the email-to-ticket form.");
        }

        if (externalDomains is { Count: > 0 } && !externalDomains.Contains(ToolValidation.EmailDomain(given.Email)))
        {
            throw ExpectedToolErrors.Refusal(
                "a person outside the allowed email domains",
                $"'{paramName}' '{given.Email}' is outside the email domains allowed for people not in the assignee list " +
                $"(Ticketing:ExternalEmailDomains: {string.Join(", ", externalDomains.Order(StringComparer.OrdinalIgnoreCase))}).");
        }

        // Sent as validated: an object ID in its standard lower-case form, or the canonical email in the email-to-ticket form.
        return given with { Id = emailForm ? given.Email : Guid.ParseExact(given.Id, "D").ToString("D") };
    }

    /// <summary>
    /// Finds the one assignee that matches every field supplied. A name that is no one's whole name may match the start
    /// of a word in a name, so "Jane" finds "Jane Doe" if she is the only one, but "ane" finds no one.
    /// </summary>
    internal static TicketUser MatchPerson(UserRef person, string paramName, Instance instance)
    {
        string? id = Blank(person.Id);
        string? name = Blank(person.Name);
        string? email = Blank(person.Email);
        if (id is null && name is null && email is null)
        {
            throw new McpException($"'{paramName}' needs an email, a name, or all of id, name, and email.");
        }

        List<Persona> people = AssigneesOf(instance);

        // Taken for the start of a name, it would be whoever is called Megan.
        if (id is null && email is null && Same(name, "me") && !people.Any(p => Same(p.Name, name)))
        {
            throw new McpException($"'{paramName}' takes a person's email or name, not 'me'. whoami tells who is signed in.");
        }

        bool Matches(Persona p, bool partialName) =>
            (id is null || SameId(p.Id, id)) &&
            (email is null || Same(p.Email, email)) &&
            (name is null || (partialName ? StartsAWord(p.Name!, name) : Same(p.Name, name)));

        List<Persona> found = people.Where(p => Matches(p, partialName: false)).ToList();
        if (found.Count == 0 && name is not null && !people.Any(p => Same(p.Name, name)))
        {
            found = people.Where(p => Matches(p, partialName: true)).ToList();
        }

        // A name and an address of different people: one of the two is wrong, and which isn't guessed.
        if (found.Count == 0 && email is not null && name is not null)
        {
            if (people.Find(p => Same(p.Email, email)) is { } listed)
            {
                throw Mismatch($"'{paramName}': {email} is {listed.Name} in the assignee list, not '{name}'. Give the email alone if that is who you mean.");
            }

            // However it is spelled on screen, or by the part of it that would find them, as when the name is given alone.
            IReadOnlySet<string> skeletons = NameSkeletons(name);
            if (people.Find(p => StartsAWord(p.Name!, name) || NameSkeletons(p.Name).Overlaps(skeletons)) is { } namesake)
            {
                throw Mismatch($"'{paramName}': {namesake.Name} is {namesake.Email} in the assignee list, not '{email}'. " +
                    $"If you mean whoever has {email}, give the email alone or, for a requestor or people field, id, name, and email together.");
            }

            // Someone listed without an email can't be picked, but the name is theirs, and whose the address is can't be told.
            if ((instance.Assignees?.Peoples ?? []).FirstOrDefault(p => Blank(p.Email) is null && Blank(p.Name) is string listedName &&
                (StartsAWord(listedName, name) || NameSkeletons(listedName).Overlaps(skeletons))) is { } partly)
            {
                throw Mismatch($"'{paramName}': {partly.Name} is in the assignee list without an email, so whether {email} is theirs can't be checked. " +
                    $"If you mean whoever has {email}, give the email alone or, for a requestor or people field, id, name, and email together.");
            }
        }

        string wanted = (email ?? name) is not string text ? id! : id is null ? text : $"{text}' with the ID '{id}";
        return found.Count switch
        {
            1 => new TicketUser(found[0].Id!, found[0].Name!, found[0].Email!),
            0 => throw Miss(
                $"'{paramName}' '{wanted}' doesn't match anyone in the instance's assignee list. Use a name or email from " +
                "get_instance (section 'assignees'), or, for a requestor or people field, pass id, name, and email together for someone outside that list."),
            _ => throw new McpException(
                $"'{paramName}' '{wanted}' matches more than one person: " +
                string.Join("; ", found.Take(5).Select(p => $"{p.Name} <{p.Email}>")) +
                (found.Count > 5 ? $" and {found.Count - 5} more" : "") + ". Use the email address."),
        };
    }

    /// <summary>Whether two IDs name the same object ID (in any GUID form), or are the same text when either isn't a GUID.</summary>
    private static bool SameId(string? a, string? b) =>
        Guid.TryParse(a?.Trim(), out Guid ga) && Guid.TryParse(b?.Trim(), out Guid gb) ? ga == gb : Same(a, b);

    /// <summary>
    /// What a name looks like to a reader, as written and in upper and lower case: two names that share any of these
    /// look the same (or differ only in case). Look-alikes are defined per case (capital I looks like l, small i doesn't),
    /// so each case of the name is reduced on its own and the results compared, rather than lower-casing first, which
    /// would make "Ivan" and a Cyrillic "Іvan" differ, or merging case classes, which would chain unrelated letters
    /// (Greek Η looks like H, its small η like n).
    /// </summary>
    internal static IReadOnlySet<string> NameSkeletons(string? name)
    {
        string n = name ?? "";
        return new HashSet<string>(StringComparer.Ordinal) { Skeleton(n), Skeleton(n.ToUpperInvariant()), Skeleton(n.ToLowerInvariant()) };
    }

    /// <summary>
    /// One case of a name reduced to what a reader sees, using nothing that depends on globalisation data (the Linux build
    /// has none, and Unicode normalisation there silently does nothing): invisible code points removed; accents removed
    /// from Latin, Greek and Cyrillic letters however they are written (a precomposed "é" through
    /// <see cref="BaseLetters"/>, or "e" and a combining accent, by dropping the mark); every character mapped, on its own
    /// case, to the plain Latin letters it looks like (<see cref="LookAlikes"/>: the Unicode confusables, ASCII included,
    /// and compatibility forms); the result lower-cased; runs of whitespace collapsed. In other scripts a combining mark is
    /// part of the letter (a Devanagari vowel sign), so it is kept there. It errs towards matching: "José" and "Jose", or
    /// "Ian" and "lan", are the same name here, which only means an outsider with such a name must be told apart.
    /// </summary>
    private static string Skeleton(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length);
        bool space = false;
        bool accentsDropped = true; // a mark here would sit on the start of the name, a space, or a Latin, Greek or Cyrillic letter
        foreach (System.Text.Rune rune in name.EnumerateRunes())
        {
            if (IsInvisible(rune))
            {
                continue;
            }

            bool mark = System.Text.Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark;
            if (mark && accentsDropped)
            {
                continue;
            }

            if (System.Text.Rune.IsWhiteSpace(rune) || rune.Value == 0x2800) // U+2800, the blank braille pattern, shows as a space
            {
                space = builder.Length > 0;
                accentsDropped = true;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            int plain = BaseLetters.Of(rune.Value);
            string? letters = LookAlikes.Of(plain);
            builder.Append((letters ?? new System.Text.Rune(plain).ToString()).ToLowerInvariant());
            if (!mark)
            {
                // Latin, Greek and Cyrillic (with their extensions) and the phonetic and extended Latin blocks.
                accentsDropped = letters is not null || plain is < 0x0530 or (>= 0x1D00 and <= 0x1FFF);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Whether a code point is invisible when displayed: format characters (zero-width spaces and joiners, tag characters)
    /// and the other Default_Ignorable_Code_Point characters that aren't format characters (combining grapheme joiner,
    /// Hangul fillers, variation selectors, and the unassigned ones in the U+2060 block, which render as nothing).
    /// </summary>
    internal static bool IsInvisible(System.Text.Rune rune) =>
        System.Text.Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format ||
        rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x3164 or 0xFFA0 ||
        rune.Value is >= 0x2060 and <= 0x206F ||
        rune.Value is >= 0x180B and <= 0x180F ||
        rune.Value is >= 0xFE00 and <= 0xFE0F ||
        rune.Value is >= 0xFFF0 and <= 0xFFF8 ||
        rune.Value is >= 0xE0000 and <= 0xE0FFF;

    private static List<Persona> AssigneesOf(Instance instance) =>
        (instance.Assignees?.Peoples ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p.Id) && !string.IsNullOrWhiteSpace(p.Name) && !string.IsNullOrWhiteSpace(p.Email))
            .ToList();

    /// <summary>True when the name, or one of its words, starts with <paramref name="prefix"/>.</summary>
    private static bool StartsAWord(string name, string prefix) =>
        name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
        name.Split([' ', '-', '.', ','], StringSplitOptions.RemoveEmptyEntries).Any(w => w.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A tag written with its category, "Category: Tag" (the category by name or ID), or null when the text doesn't start
    /// with a category. For a text that isn't a tag as it stands: one with a colon of its own comes first. The longest
    /// category counts, then one with that ID before one of that name, then an active one before a deleted one. Adding and
    /// removing both ask with the deleted categories too, so that a text means the same tag in either.
    /// </summary>
    internal static TagRef? Qualified(string text, IEnumerable<TagCategory> categories) =>
        categories.Where(c => Blank(c.Id) is not null)
            .SelectMany(c => new[] { (Name: c.Id, IsId: true, Category: c), (Name: Blank(c.Text), IsId: false, Category: c) })
            .Where(n => n.Name is not null && text.StartsWith(n.Name + ":", StringComparison.OrdinalIgnoreCase) && Blank(text[(n.Name.Length + 1)..]) is not null)
            .OrderByDescending(n => n.Name!.Length).ThenByDescending(n => n.IsId).ThenBy(n => n.Category.Deleted == true)
            .Select(n => new TagRef { TagCategoryId = n.Category.Id, Text = text[(n.Name!.Length + 1)..].Trim() })
            .FirstOrDefault();

    // A tag's text, and that with room for a category before it.
    internal const int TagChars = 256;
    private const int QualifiedTagChars = 2 * TagChars + 8;

    /// <summary>
    /// Accepts a category ID or name, and a tag's text in any case; returns the canonical ID and text. The category may be
    /// left out when exactly one category has a tag with that text.
    /// </summary>
    internal static TicketTag MatchTag(TagRef tag, int index, IReadOnlyList<TagCategory> categories, string paramName = "tags")
    {
        // Without its ID a category can't be written.
        List<TagCategory> active = categories.Where(c => c.Deleted != true && Blank(c.Id) is not null).ToList();
        if (Blank(tag.TagCategoryId) is null)
        {
            string text = ToolValidation.RequireText(tag.Text, $"{paramName}[{index}].text", QualifiedTagChars);
            bool Has(TagCategory c, string wanted) => (c.Tags ?? []).Any(t => t.Deleted != true && Same(t.Text, wanted));
            List<TagCategory> owners = active.Where(c => Has(c, text)).ToList();

            // A text that was a tag itself is read as that when it is removed, so here it isn't taken for another category's.
            bool listed = TagEdits.IsListed(text, categories);
            TagRef? qualified = listed ? null : Qualified(text, categories);
            if (qualified is null)
            {
                ToolValidation.RequireText(text, $"{paramName}[{index}].text", TagChars);
            }

            // The tag there is to add, when what the text says is a deleted one.
            string Instead() => Qualified(text, active) is TagRef other && active.Find(c => c.Id == other.TagCategoryId && Has(c, other.Text)) is TagCategory its &&
                TagEdits.WithCategory(its, other.Text, categories) is string way
                ? $" If you mean the tag '{other.Text}' of '{its.Text}', write {way}."
                : "";

            return owners.Count switch
            {
                1 => MatchTag(new TagRef { TagCategoryId = owners[0].Id, Text = text }, index, categories, paramName),
                0 when listed => throw Miss($"'{paramName}[{index}].text' '{text}' was deleted from the help desk's tags, so it can't be added.{Instead()}"),
                0 when qualified is not null && active.All(c => c.Id != qualified.TagCategoryId) && categories.First(c => c.Id == qualified.TagCategoryId) is var gone => throw Miss(
                    $"'{paramName}[{index}].text' '{text}' names the tag '{qualified.Text}' of the category '{gone.Text}', which was deleted, so it can't be added.{Instead()}"),
                0 when qualified is not null => MatchTag(qualified, index, categories, paramName),
                0 => throw Miss($"'{paramName}[{index}].text' '{text}' isn't a tag in any category. list_tag_categories lists them."),
                _ => throw new McpException(
                    $"'{paramName}[{index}].text' '{text}' is a tag in more than one category. " +
                    TagEdits.WithEachCategory(owners, text, categories, onTicket: null, otherwise: ", as other tags have every text it could be")),
            };
        }

        string tagText = ToolValidation.RequireText(tag.Text, $"{paramName}[{index}].text", TagChars);
        string category = ToolValidation.RequireText(tag.TagCategoryId, $"{paramName}[{index}].tagCategoryId", 256);

        TagCategory? match = active.FirstOrDefault(c => string.Equals(c.Id, category, StringComparison.Ordinal))
                             ?? active.FirstOrDefault(c => Same(c.Text, category));
        if (match?.Id is null)
        {
            throw Miss(
                $"'{paramName}[{index}].tagCategoryId' '{category}' is not a tag category ID or name. Categories: " +
                (active.Count == 0 ? "(none defined)" : string.Join(", ", active.Select(c => c.Text).Where(t => t is not null))) + ".");
        }

        List<string> tagTexts = (match.Tags ?? []).Where(t => t.Deleted != true && t.Text is not null).Select(t => t.Text!).ToList();
        string? canonical = tagTexts.FirstOrDefault(t => string.Equals(t, tagText, StringComparison.Ordinal))
                            ?? tagTexts.FirstOrDefault(t => Same(t, tagText));
        return canonical is not null
            ? new TicketTag(match.Id, canonical)
            : throw Miss(
                $"'{paramName}[{index}].text' '{tagText}' is not a tag in category '{match.Text}'. Tags there: " +
                (tagTexts.Count == 0 ? "(none)" : string.Join(", ", tagTexts.Take(30)) + (tagTexts.Count > 30 ? ", ..." : "")) + ".");
    }

    /// <summary>
    /// Maps each key (a field ID, or a field's title) to a field the instance defines, and checks each value against
    /// the field's type: a length-capped string for text, a YYYY-MM-DD date, a boolean for toggles, option keys for
    /// lists (an option's text is accepted and replaced by its key), and resolved people for people and email pickers.
    /// JSON null clears a field and is always allowed. A field of a type this server can't check is refused, so nothing
    /// unchecked reaches the API.
    /// </summary>
    internal static JsonElement CheckCustomFields(Dictionary<string, JsonElement> values, Instance instance, IReadOnlySet<string>? externalDomains = null)
    {
        List<FieldDefinition> fields = CustomFieldsOf(instance);

        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach ((string key, JsonElement value) in values)
        {
            FieldDefinition field = fields.FirstOrDefault(f => string.Equals(f.Field.Id, key.Trim(), StringComparison.OrdinalIgnoreCase))
                                    ?? SingleByTitle(fields, key)
                                    ?? throw Miss(
                                        $"'customFields' key '{key}' is not a custom field ID or title on this instance. Fields: " +
                                        (fields.Count == 0 ? "(none defined)" : string.Join("; ", fields.Take(30).Select(f => $"{f.Field.Title} ({f.Field.Id})"))) + ".");

            // The API answers a hidden field with "not found or invalid definition".
            if (field.UnusableStatus is string status)
            {
                throw new McpException(
                    $"Custom field '{field.Field.Title ?? field.Field.Id}' is {status} on this instance, so the API won't accept a value for it. " +
                    "Leave it out, or ask a Ticketing administrator to show the field.");
            }

            if (field.Conflicting)
            {
                throw new McpException(
                    $"Custom field '{field.Field.Title ?? field.Field.Id}' is defined differently in different parts of the instance settings, " +
                    "so its value can't be checked. Ask a Ticketing administrator to review the field.");
            }

            if (result.ContainsKey(field.Field.Id!))
            {
                throw new McpException($"Custom field '{field.Field.Title ?? field.Field.Id}' is given more than once (by ID and by title). Give it once.");
            }

            result[field.Field.Id!] = CheckValue(field.Field, value, instance, externalDomains);
        }

        return JsonSerializer.SerializeToElement(result, TicketingClient.JsonOptions);
    }

    /// <summary>
    /// The custom fields, one per ID. The live API lists custom fields in customFields and again in the
    /// customFieldsLeft/Right columns; the copies can disagree, so a field is unusable if any copy says it is. The
    /// optional fields are left out: they are the form's built-in ones (Requestor, Priority, Expected Date, Tags) with
    /// non-GUID IDs, set through their own parameters.
    /// </summary>
    internal static List<FieldDefinition> CustomFieldsOf(Instance instance) =>
        new[] { instance.CustomFields, instance.CustomFieldsLeft, instance.CustomFieldsRight }
            .SelectMany(list => list ?? [])
            .Where(f => Guid.TryParse(f.Id, out _))
            .GroupBy(f => f.Id!, StringComparer.OrdinalIgnoreCase)
            .Select(copies => new FieldDefinition(
                Merge(copies.ToList()),
                copies.Select(c => c.Status).FirstOrDefault(status => status is not null && UnusableStatuses.Contains(status)),
                // Copies that state different things about what the field is leave no definition to check a value against.
                // A copy that leaves an attribute out doesn't disagree.
                copies.Select(TypeKey).OfType<string>().Distinct().Count() > 1 ||
                copies.Select(c => c.IsMultiple).OfType<bool>().Distinct().Count() > 1 ||
                copies.Select(OptionKeys).Where(keys => keys.Length > 0).Distinct().Count() > 1))
            .ToList();

    /// <summary>One definition from a field's copies, taking each attribute from the first copy that states it.</summary>
    private static CustomField Merge(List<CustomField> copies) => new()
    {
        Id = copies[0].Id,
        Title = copies.Select(c => c.Title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)),
        // The same attributes the conflict check reads: a type this server can name, and options it can read.
        Type = copies.FirstOrDefault(c => TypeKey(c) is not null)?.Type,
        IsMultiple = copies.Select(c => c.IsMultiple).FirstOrDefault(m => m is not null),
        IsMandatory = copies.Select(c => c.IsMandatory).FirstOrDefault(m => m is not null),
        Status = copies.Select(c => c.Status).FirstOrDefault(st => st is not null),
        Options = copies.FirstOrDefault(c => OptionsOf(c).Count > 0)?.Options,
        DefaultValue = copies.Select(c => c.DefaultValue).FirstOrDefault(d => d is not null),
    };

    /// <summary>A title matches usable fields first, so a hidden field doesn't make a visible one of the same name ambiguous.</summary>
    private static FieldDefinition? SingleByTitle(List<FieldDefinition> fields, string title)
    {
        List<FieldDefinition> all = fields.Where(f => Same(f.Field.Title, title.Trim())).ToList();
        List<FieldDefinition> matches = all.Where(f => f.UnusableStatus is null).ToList() is { Count: > 0 } usable ? usable : all;
        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new McpException($"'customFields' key '{title}' is the title of more than one field. Use the field ID: {string.Join(", ", matches.Select(f => f.Field.Id))}."),
        };
    }

    internal sealed record FieldDefinition(CustomField Field, string? UnusableStatus, bool Conflicting);

    // Matches the limit on descriptions and comments.
    private const int MaxTextLength = 20_000;

    /// <summary>
    /// Checks the value itself, not only its JSON kind, and returns what should be sent: dates in YYYY-MM-DD form,
    /// list options as keys, and people as complete {id, name, email} references.
    /// </summary>
    private static JsonElement CheckValue(CustomField field, JsonElement value, Instance instance, IReadOnlySet<string>? externalDomains)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            return value;
        }

        string label = $"Custom field '{field.Title ?? field.Id}'";
        switch (TypeKey(field))
        {
            case "text" or "textarea":
                if (value.ValueKind != JsonValueKind.String)
                {
                    throw new McpException($"{label} takes a string.");
                }

                return value.GetString()!.Length <= MaxTextLength
                    ? value
                    : throw new McpException($"{label} is too long (max {MaxTextLength} characters).");

            case "date":
                // The API fails silently on datetimes in date fields, as it does for expectedDate.
                string dateMessage = $"{label} takes a date in YYYY-MM-DD form (no time), for example 2026-04-01.";
                return value.ValueKind == JsonValueKind.String && ToolValidation.OptionalDate(value.GetString(), dateMessage) is DateOnly date
                    ? JsonSerializer.SerializeToElement(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    : throw new McpException(dateMessage);

            case "toggle":
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? value
                    : throw new McpException($"{label} is a toggle and takes true or false.");

            case "list":
                return CheckListValue(field, value, label);

            case "peoplepicker" or "emailpicker":
                return CheckPeopleValue(field, value, label, instance, externalDomains);

            default:
                throw new McpException(
                    $"{label} is of a type this server can't check ({TypeKey(field) ?? "unknown"}), so it can't be set through this tool.");
        }
    }

    /// <summary>
    /// Each entry is resolved by <see cref="ResolvePerson"/>, like a requestor, and can be text like any person.
    /// </summary>
    private static JsonElement CheckPeopleValue(CustomField field, JsonElement value, string label, Instance instance, IReadOnlySet<string>? externalDomains)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new McpException($"{label} takes an array of people, each an email, a name or {{\"id\",\"name\",\"email\"}}.");
        }

        RequireSingleIfNotMultiple(field, value, label);
        ToolValidation.MaxCount(value.EnumerateArray().ToList(), label, 50);

        var people = new List<TicketUser>();
        int index = 0;
        foreach (JsonElement entry in value.EnumerateArray())
        {
            string param = $"customFields.{field.Title ?? field.Id}[{index++}]";
            UserRef person = entry.ValueKind switch
            {
                JsonValueKind.String => UserRef.Parse(entry.GetString()!),
                JsonValueKind.Object => ReadPerson(entry),
                _ => throw new McpException($"{param} must be an email, a name or {{\"id\",\"name\",\"email\"}}."),
            };

            people.Add(ResolvePerson(person, param, instance, assigneeOnly: false, externalDomains));
        }

        return JsonSerializer.SerializeToElement(people, TicketingClient.JsonOptions);
    }

    private static UserRef ReadPerson(JsonElement entry)
    {
        string? Text(string name) =>
            entry.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        // An empty reference is refused by MatchPerson, which names the parameter.
        return new UserRef(Text("id"), Text("name"), Text("email"));
    }

    /// <summary>The key of the option <paramref name="chosen"/> names, by key or by text, or null when none does.</summary>
    private static string? OptionKey(List<(string Key, string? Text)> options, string chosen) =>
        options.FirstOrDefault(o => string.Equals(o.Key, chosen, StringComparison.Ordinal)).Key
        ?? options.FirstOrDefault(o => Same(o.Key, chosen) || Same(o.Text, chosen)).Key;

    /// <summary>
    /// A ticket's custom field values as the tools take them, for showing: each field by its title, and a list's options
    /// by their texts, where the API gives IDs and keys that mean nothing to an agent. An ID or key stays where the title
    /// or text wouldn't lead back to it (two fields share the title, or it isn't in the settings), or where the ticket
    /// has another value by that title, so what is shown whole can be passed to a tool as it is.
    /// </summary>
    internal static JsonNode? NamedCustomFields(JsonElement values, Instance? instance)
    {
        if (instance is null || values.ValueKind != JsonValueKind.Object)
        {
            return JsonNode.Parse(values.GetRawText());
        }

        List<FieldDefinition> fields = CustomFieldsOf(instance);
        var named = new JsonObject();
        foreach (JsonProperty value in values.EnumerateObject())
        {
            FieldDefinition? field = fields.Find(f => string.Equals(f.Field.Id, value.Name, StringComparison.OrdinalIgnoreCase));
            string? title = TitleOf(field, fields);
            bool taken = title is not null && (named.ContainsKey(title) || values.EnumerateObject().Any(v => string.Equals(v.Name, title, StringComparison.OrdinalIgnoreCase)));
            named[taken ? value.Name : title ?? value.Name] = field is { Conflicting: false } && TypeKey(field.Field) == "list"
                ? OptionTexts(OptionsOf(field.Field), value.Value)
                : JsonNode.Parse(value.Value.GetRawText());
        }

        return named;
    }

    private static string? TitleOf(FieldDefinition? field, List<FieldDefinition> fields)
    {
        if (Blank(field?.Field.Title) is not string title || fields.Exists(f => string.Equals(f.Field.Id, title, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        try
        {
            return SingleByTitle(fields, title) == field ? title : null;
        }
        catch (McpException)
        {
            return null;   // the title of more than one field
        }
    }

    private static JsonNode? OptionTexts(List<(string Key, string? Text)> options, JsonElement value)
    {
        JsonNode? Text(JsonElement chosen) =>
            chosen.ValueKind == JsonValueKind.String &&
            Blank(options.FirstOrDefault(o => string.Equals(o.Key, chosen.GetString(), StringComparison.Ordinal)).Text) is string text &&
            OptionKey(options, text) == chosen.GetString()
                ? JsonValue.Create(text)
                : JsonNode.Parse(chosen.GetRawText());

        return value.ValueKind == JsonValueKind.Array ? new JsonArray(value.EnumerateArray().Select(Text).ToArray()) : Text(value);
    }

    private static JsonElement CheckListValue(CustomField field, JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String))
        {
            throw new McpException($"{label} is a list and takes an array of option keys, for example [\"option1\"].");
        }

        RequireSingleIfNotMultiple(field, value, label);

        List<(string Key, string? Text)> options = OptionsOf(field);
        if (options.Count == 0)
        {
            throw new McpException($"{label} has no options this server can read, so a value can't be checked or set through this tool.");
        }

        var keys = new List<string>();
        foreach (JsonElement item in value.EnumerateArray())
        {
            string chosen = item.GetString()!;
            string key = OptionKey(options, chosen) ?? throw Miss(
                $"{label} has no option '{chosen}'. Options: {string.Join(", ", options.Select(o => o.Text is null ? o.Key : $"{o.Key} ({o.Text})"))}.");
            // An option chosen twice (by key and by its text, say) is sent once, so the list is never longer than the
            // field's own options, however long the array given.
            if (!keys.Contains(key, StringComparer.Ordinal))
            {
                keys.Add(key);
            }
        }

        return JsonSerializer.SerializeToElement(keys, TicketingClient.JsonOptions);
    }

    private static void RequireSingleIfNotMultiple(CustomField field, JsonElement value, string label)
    {
        if (field.IsMultiple == false && value.GetArrayLength() > 1)
        {
            throw new McpException($"{label} takes a single value; pass an array with one entry.");
        }
    }

    /// <summary>The type key without the numeric prefix the OpenAPI document uses (1_text becomes text).</summary>
    internal static string? TypeKey(CustomField field)
    {
        string? key = field.Type switch
        {
            { ValueKind: JsonValueKind.Object } t when t.TryGetProperty("key", out JsonElement k) && k.ValueKind == JsonValueKind.String => k.GetString(),
            { ValueKind: JsonValueKind.String } t => t.GetString(),
            _ => null,
        };

        return key is null ? null : TypePrefix().Replace(key, "").ToLowerInvariant();
    }

    /// <summary>A field's option keys, sorted and joined, for comparing copies of it.</summary>
    private static string OptionKeys(CustomField field) =>
        string.Join(',', OptionsOf(field).Select(o => o.Key).Order(StringComparer.Ordinal));

    private static List<(string Key, string? Text)> OptionsOf(CustomField field)
    {
        if (field.Options is not { ValueKind: JsonValueKind.Array } options)
        {
            return [];
        }

        var result = new List<(string, string?)>();
        foreach (JsonElement option in options.EnumerateArray())
        {
            if (option.ValueKind == JsonValueKind.Object && option.TryGetProperty("key", out JsonElement key) && key.ValueKind == JsonValueKind.String)
            {
                string? text = option.TryGetProperty("text", out JsonElement t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                result.Add((key.GetString()!, text));
            }
        }

        return result;
    }

    private const string MissKey = "TeamsWork.InstanceLookup.Miss";

    /// <summary>A "not found" error, which a lookup against cached settings retries once with fresh settings.</summary>
    private static McpException Miss(string message)
    {
        var ex = new McpException(message);
        ex.Data[MissKey] = true;
        return ex;
    }

    private static bool IsMiss(McpException ex) => ex.Data.Contains(MissKey);

    private const string MismatchKey = "TeamsWork.InstanceLookup.Mismatch";

    /// <summary>A miss because the name and the address given belong to different people, which no other way of matching may get around.</summary>
    private static McpException Mismatch(string message)
    {
        McpException ex = Miss(message);
        ex.Data[MismatchKey] = true;
        return ex;
    }

    internal static bool IsMismatch(McpException ex) => ex.Data.Contains(MismatchKey);

    private const string UncheckableKey = "TeamsWork.InstanceLookup.Uncheckable";

    /// <summary>A miss because there is no assignee list to look in, so nothing is known about the person either way.</summary>
    private static McpException Uncheckable(string message)
    {
        McpException ex = Miss(message);
        ex.Data[UncheckableKey] = true;
        return ex;
    }

    internal static bool IsUncheckable(McpException ex) => ex.Data.Contains(UncheckableKey);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^\d+_")]
    private static partial Regex TypePrefix();
}
