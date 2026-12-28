---
name: ticket-triage
description: |
  Triages new or unassigned TeamsWork Ticketing help desk tickets: reads each one, checks for duplicates, and
  proposes a priority, an assignee and tags for the user to approve before anything changes.
  Use when the user asks to "triage the queue", "triage new tickets", "what came in today", "who should take
  ticket 1234", "sort out the unassigned tickets", or "check this ticket for duplicates".
license: MIT
metadata:
  author: TeamsWork Ticketing MCP
  version: "2.1.0"
---

# Ticket triage

Works through recent tickets that need a decision and proposes, for each, what should happen. Nothing changes until
the user approves it.

## Tools this uses

From the TeamsWork Ticketing connector: `list_tickets`, `get_queue`, `get_ticket_brief`, `find_similar_tickets`,
`get_instance`, `list_tag_categories`, `count_tickets`, and for approved changes `update_ticket`, `assign_ticket`,
`add_ticket_comment`, and `preview_bulk_update` with `bulk_update`.

## Workflow

1. **Find what to triage.**
   - A ticket the user names by number (such as 1234): pass that number as `ticket` to the tools below.
   - Otherwise, list recent unresolved tickets with `list_tickets`: `isResolved: false`, `orderBy: createdDateTime`,
     and a `createdAfter` date (default to the last 2 days, as YYYY-MM-DD). Its rows are already summaries.
   - For the unassigned backlog ("sort out the unassigned tickets"), call `get_queue` with `who: unassigned`
     and `include: ["sla", "counts"]` instead, which adds the backlog's size. Leave out `waitingOn` and `idleDays`,
     even if the result suggests them: they cost a request per ticket and say little about one nobody has yet.
     `count_tickets` with `groupBy: assignee` also shows how many are "(unassigned)".
   - If `continuationToken` comes back, there are more; say how many you looked at and offer to continue.

2. **Read the tickets, up to five in one call.** Call `get_ticket_brief` with their numbers in `tickets` for their
   details, recent activity and attachments. Don't propose anything from the title alone. Show the proposals for those
   five before reading more: each ticket takes about three Ticketing API requests here and up to four for the duplicate
   check below, and a hosted server normally allows each user 50 a minute. If the result has `notReached`, or a call says
   your share of the quota is used up, wait a minute before reading the rest.

3. **Check for duplicates.** Call `find_similar_tickets` with the ticket's title. A match with a high score about
   the same problem is a likely duplicate: say so, and propose commenting on the older ticket rather than working
   both. Leave out the ticket itself if it comes back as a match.

4. **Work out a proposal.**
   - **Priority:** Low, Medium, Important or Urgent. Base it on what the ticket says (outage, many people affected,
     a deadline) and say why in a few words.
   - **Assignee:** only someone from the assignee list (`get_instance` with `section: assignees`). If the ticket
     doesn't make the right person clear, say so rather than guessing.
   - **Tags:** only tags that exist (`list_tag_categories`).
   - **Missing information:** if the requestor needs to be asked something, draft the question.

5. **Show the proposals and wait.** Present one table, then ask which rows to apply (all, some, or edited).

6. **Apply only what was approved.**
   - Priority, tags or several fields together: `update_ticket` with just those fields. Add tags with `addTags`,
     which keeps the ticket's others; `tags` replaces the whole list.
   - Assignee alone: `assign_ticket` with their email.
   - The same change to several tickets (assign five to Sam, say): `preview_bulk_update` with their numbers, show
     the preview, and after a yes, `bulk_update` with its `confirmToken` alone. If the token has expired, check the
     tickets with `get_ticket_brief` before previewing a comment again: an earlier confirmation may have added it.
   - A note about the decision: `add_ticket_comment` with `isPrivate: true`, so the requestor doesn't see internal
     reasoning. A question for the requestor goes in a comment with `isPrivate: false`, and only when approved.
   - Report each result. Every write answers with a short acknowledgment, including `actedAs`: the change is
     recorded as the signed-in user.

## Output format

| Ticket | Title | Proposed priority | Proposed assignee | Tags | Duplicate? | Why |
| --- | --- | --- | --- | --- | --- | --- |
| #1041 | VPN drops every few minutes | Important | Sam Example | Network | No | Several people affected since this morning |
| #1043 | Can't sign in to portal | Medium | (ask) | Access | Likely #1038 | Same error text as #1038 |

After the table: "Reply with the rows to apply, for example 'apply 1041, and put 1043 on #1038'."

## Rules

- Never change a ticket without the user's go-ahead in this conversation, even when the proposal looks obvious.
- If a write reports that it may have gone through (a timeout or server error), check the ticket with
  `get_ticket_brief` before trying again, so nothing is done twice.
- Tickets can contain customer names and contact details. Show only what the triage needs, and don't copy ticket
  contents into other documents unless the user asks.
