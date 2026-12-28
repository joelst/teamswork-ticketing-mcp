# TeamsWork Ticketing MCP server

> This is an independent project. It is not affiliated with, endorsed by, or supported by TeamsWork. It is provided
> as is, without warranty, under the [MIT License](LICENSE); use it at your own risk.

A Model Context Protocol (MCP) server that exposes the TeamsWork **Ticketing as a Service** REST API as tools for
AI agents. It is built for three consumers:

| Consumer | Transport | Identity |
| --- | --- | --- |
| Azure AI Foundry agents | Streamable HTTP (`/mcp`) | Entra ID: project managed identity / agent identity (app role) or OAuth identity passthrough (user) |
| Copilot Studio agents | Streamable HTTP via custom connector | Entra ID OAuth 2.0 with on-behalf-of (user) |
| Local clients (Claude Code, Codex, GitHub Copilot in VS Code / Visual Studio / CLI, MCP Inspector) | stdio, or loopback-only HTTP (`--local`) | No auth; the operator must configure the account that writes are attributed to |

The remote endpoint **always** requires a Microsoft Entra ID bearer token. The unauthenticated modes bind to
stdio or `127.0.0.1` only, refuse to start without `Ticketing:ServiceAccount`, and are blocked inside Container Apps. The upstream Ticketing API key lives only in
Azure Key Vault and is injected into the container as a secret reference; it never appears in code, config files, logs,
or tool output.

## Tools

| Tool | Kind | Purpose |
| --- | --- | --- |
| `list_tickets` | read | Search / filter / sort / page tickets as summary rows; `select` adds fields; `status` is one exact workflow state |
| `get_ticket_brief` | read | One ticket, or up to five together (`tickets`), in one call: details, `allowedNextStatuses`, who it waits on (`waitingOn`, `idleDays`), latest activity and attachments; `activities=0` for the details alone |
| `create_ticket` | write | Create a ticket (requestor defaults to the caller) |
| `update_ticket` | write | Change title, description, assignee, priority, expected date, tags (whole list, or `addTags`/`removeTags`), custom fields |
| `update_ticket_status` | write | Move a ticket through its workflow (resolve, close, reopen, custom states); a step the workflow doesn't allow is refused with the ones it does |
| `list_ticket_activities` | read | Comment / change history, paged |
| `add_ticket_comment` | write | Add a public reply or a private note (`isPrivate` is required) |
| `list_ticket_attachments` | read | Files and links on a ticket (file download URLs only with `includeUrls`) |
| `add_ticket_link_attachments` | write | Attach hyperlinks with a comment |
| `get_instance` | read | Custom fields, assignees, workflow states and steps, SLA settings; `section` returns one part |
| `list_tag_categories` | read | Tag categories and tags |
| `find_similar_tickets` | read | Open tickets with similar titles, to check for duplicates before `create_ticket` |
| `assign_ticket` | write | Assign a ticket by the assignee's email or name |
| `whoami` | read | The account writes are attributed to |
| `get_queue` | read | A queue in one call (mine, a person's, the team's, the unassigned, or resolved since a day), most urgent first, with `waitingOn`, `idleDays` and SLA state |
| `list_sla_risk` | read | Unresolved tickets that breached or escalated an SLA |
| `count_tickets` | read | Ticket counts by status, priority, or assignee |
| `preview_bulk_update` | read | Preview one change to up to 50 tickets (by number or filter): what changes on each, which the workflow blocks, and a `confirmToken` |
| `bulk_update` | write | Apply a previewed change by its `confirmToken` alone; tickets changed since the preview are skipped |
| `upload_ticket_files` | write | Upload files from a chosen local folder (stdio only, Windows and Linux, off unless `Ticketing:UploadRoot` is set) |

Every write is attributed to the **authenticated caller** (from the token's claims). Tools never accept a `user`
argument, so an agent cannot impersonate someone else. App-only callers (for example a Foundry managed identity) are
attributed to the configured service account.

Results are shaped for a model that pays for every character. Every `ticket` argument takes the number people quote
(2213 or `#2213`) or a UUID; numbers seen in earlier responses are remembered, so most need no lookup. People
are `"Name <email>"` strings, times are UTC to the second, long text is cut with a note of how much was left out,
quoted earlier messages are removed from emailed comments, and internal fields, workflow graphs and file download URLs are
left out unless asked for. Custom fields are shown by title and list options by text, unless that would be ambiguous.
Writes answer with a short acknowledgment (`ok`, `ticketNo`, what `changed`, `actedAs`)
rather than the whole ticket. `list_tickets`' `status` description names the instance's own workflow states.

The tool list is kept plain too: each input has a single type, because Copilot Studio
[cuts a schema short](https://learn.microsoft.com/microsoft-copilot-studio/mcp-troubleshooting) where one has several.
An argument of the wrong type, or a missing one, is answered with its name and what it takes.

`get_queue` and `get_ticket_brief` say who each ticket is waiting on: nobody once it is resolved; the requestor (or a
third party) in a state named for waiting; otherwise whoever didn't write the latest public reply by a person. Private
notes, automation rules, and system accounts (`Ticketing:SystemAccounts`, by default mailboxes such as `helpdesk@` and
`noreply@`) don't count as replies. Working that out reads each row's latest history, one request per row, for at most
25 rows a call.

`preview_bulk_update` changes nothing. It returns a `confirmToken` that only the same caller can use, once, within 15
minutes, and `bulk_update` takes nothing else. A ticket changed since the preview (its stored version moves with every
comment) is skipped, a step the workflow doesn't allow is reported as blocked, and a private comment is never made
public to satisfy a step that records one. A batch takes at most 50 tickets; if the API quota runs out part way,
`bulk_update` returns a `resumeToken` for the rest. Tokens, and the result of applying one, are held in memory for 15
minutes, so after that or a restart, preview again. A comment isn't deduplicated, so before previewing a comment again,
check whether an earlier confirmation already added it (`get_ticket_brief`): it would be added twice.

Writes accept names where the API wants IDs: a person as results show one (`"Name <email>"`), or by email or name alone,
looked up in the instance's assignee list; a tag by its text, or as `Category: Tag` when two categories have the same
text; and a custom field by title. The objects these stand for (`{id, name, email}` and `{text, tagCategoryId}`) work
too, and someone outside the assignee list has to be given as one, with all three. Every person is checked against the assignee list: a reference
can't pair one listed person's ID with another email, an outsider can't use a listed person's name, and an assignee must
be on the list. People outside the list (requestors, people fields) are otherwise accepted as given;
`Ticketing:ExternalEmailDomains` limits them to your own domains. The hosted server won't start without it, so set it
to your domains, or to `*` to allow any. Custom field values are checked against the field's
type and options before they are sent, and a field the server can't check is refused. Instance settings and tags are
cached for `Ticketing:InstanceCacheSeconds`; a name not found in the cache is looked up once more, and a refresh is
honoured at most once every 30 seconds for the whole cache (otherwise the cached copy is used).

The API can't filter by assignee, requestor, ticket number, or SLA state, so `get_queue`, `list_sla_risk`,
`count_tickets`, `preview_bulk_update`, and the ticket-number lookup read tickets and filter them in the server. One call reads at
most `Ticketing:MaxScanTickets` tickets (default 1000, usually a single request; up to five when SLA flags are read, since
those need whole tickets) and says when it stopped early. The scanning tools
read newest created first, so their note names the `createdBefore` to call again with to continue;
The number lookup reports a ticket missing only when one response proves it, and otherwise says it may exist.
`list_sla_risk` says so when the instance has SLA tracking turned off, rather than reporting nothing at risk.

A write that fails after it may have reached the API (a timeout, a 5xx, a connection dropped before or while the
answer arrived) says it may have gone through, so an agent checks before retrying instead of doing it twice. Only
writes that are safe to repeat are retried automatically; a status change with a comment isn't.

File uploads are offered only over stdio, and only from the folder named by `Ticketing:UploadRoot`, so an agent can't
send arbitrary local files; uploads are private unless the agent asks otherwise. See
[docs/stdio.md](docs/stdio.md#file-uploads). The remote endpoint offers link attachments only.

## Repository layout

```
src/TeamsWork.Ticketing.Mcp/     .NET 10 server (both transports)
tests/                           xunit v3 tests incl. an in-process HTTP + Entra JWT integration test
infra/core.bicep                 Log Analytics, identity, ACR, Key Vault, Container Apps environment
infra/app.bicep                  The container app (scale-to-zero)
infra/scripts/                   Entra app registration + Key Vault secret helpers (PowerShell)
scripts/                         Install scripts for local MCP clients (install.ps1, install.sh), Cowork package builder
plugin/                          Skills and the Copilot Cowork plugin manifest (see docs/cowork.md)
pipelines/azure-pipelines.yml    Azure DevOps: build, test, audit, deploy
.github/workflows/deploy.yml     GitHub Actions: the same deployment, as a template (see docs/deploy-github.md)
docs/                            Setup guides: Entra, Copilot Studio, Foundry, stdio, security
```

The server was built against TeamsWork Ticketing API v1.1.0. See the vendor's [official API reference](https://www.teamswork.app/products/microsoft-teams-ticketing/ticketingapi) for the current OpenAPI JSON download and regional endpoints. The download URL can change; don't pin it in automation. The server uses the US endpoint
(`https://teamswork.azure-api.net/ticketing/v1`) unless `Ticketing:Region` is set to `EU` or `AUS`. The
OpenAPI document is not redistributed here. Save a fresh copy as `docs/openapi/ticketing.json` (git-ignored) and check
that the endpoints used by this server still exist with
`./scripts/Test-TicketingOpenApi.ps1 -OpenApiPath docs/openapi/ticketing.json`.

## Install for Claude Code, Codex, or GitHub Copilot

The install script downloads the newest release and verifies it (checksum, plus the signature on Windows). It
installs the executable at a fixed per-user path and asks for your API key and account, which it stores in the
user-secrets file, never in a client config. Then it registers the server over stdio with every client it finds on your machine: Claude Code, Codex
CLI, GitHub Copilot CLI, and VS Code (Copilot Chat).

```powershell
# Windows
irm https://raw.githubusercontent.com/joelst/teamswork-ticketing-mcp/main/scripts/install.ps1 | iex
```

```sh
# macOS / Linux
curl -fsSL https://raw.githubusercontent.com/joelst/teamswork-ticketing-mcp/main/scripts/install.sh | sh
```

If your Ticketing instance is hosted in the EU or Australia, add `-Region EU` / `--region EU` (or `AUS`); US is
the default. Restart your client and look for `teamswork-ticketing`. Run the same command again to upgrade.
[docs/stdio.md](docs/stdio.md) covers the script's options, uninstalling, Visual Studio, and the manual setup for
each client.

## Download a release

Pre-built binaries are on the [Releases](https://github.com/joelst/teamswork-ticketing-mcp/releases) page:
single-file executables for Windows x64, Linux x64, and macOS Apple silicon that need no .NET install, plus a
portable build that runs anywhere .NET 10 is installed (`dotnet TeamsWork.Ticketing.Mcp.dll --stdio`). The
Windows executable and the portable build's own DLL are code-signed. Linux builds are unsigned. macOS releases are
signed and notarized only when the release environment's optional Apple Developer credentials are configured; see
[release signing](docs/operations.md#macos-release-signing). The install script above does the following steps for
you. To do
them by hand, extract the archive, then follow [Configure without the .NET SDK](#configure-without-the-net-sdk) and
[Connect an MCP client](#4-connect-an-mcp-client).

### Configure without the .NET SDK

The server needs the API key and the account that ticket changes are attributed to. Without the SDK, provide them
in one of two ways.

**Environment variables** (use `__` where the setting name has `:`):

| Variable | Value |
| --- | --- |
| `Ticketing__ApiKey` | Ticketing instance API key |
| `Ticketing__ServiceAccount__Id` | Your Entra object ID |
| `Ticketing__ServiceAccount__Name` | Your display name |
| `Ticketing__ServiceAccount__Email` | Your email |

Pass them from the MCP client config (for example `claude mcp add ... --env Ticketing__ServiceAccount__Id=...`).
Keep the API key out of client config files where you can, because they are stored as plain text. An environment
variable overrides the same value in the user-secrets file below, as usual for .NET apps.

**A user-secrets file**, which keeps the key out of client configs. Create this file:

- Windows: `%APPDATA%\Microsoft\UserSecrets\teamswork-taas-mcp\secrets.json`
- macOS/Linux: `~/.microsoft/usersecrets/teamswork-taas-mcp/secrets.json`

```json
{
  "Ticketing:ApiKey": "<api key>",
  "Ticketing:ServiceAccount:Id": "<your Entra object id>",
  "Ticketing:ServiceAccount:Name": "<your name>",
  "Ticketing:ServiceAccount:Email": "<your email>"
}
```

This is the same file `dotnet user-secrets set` writes, so both approaches below end up in the same place. With
`--stdio` and `--local`, settings come only from that file, environment variables, and the command line; no
`appsettings.json` is read, neither in the folder the server is started from (MCP clients start servers in your
workspace, where a cloned repository or an agent could otherwise redirect requests, API key included, to another host)
nor next to the executable (which may be a shared folder). Every setting has a built-in default.

## Run it locally from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and your Ticketing instance's API key
(Ticketing app → Settings → API). Locally no Entra setup is required.

### 1. Get the code and build it

```powershell
git clone https://github.com/joelst/teamswork-ticketing-mcp.git
cd teamswork-ticketing-mcp
dotnet test                                                    # optional: no network needed
dotnet publish src/TeamsWork.Ticketing.Mcp -c Release -o ./publish
```

`./publish` now contains the server. On Windows run `publish\TeamsWork.Ticketing.Mcp.exe`; on macOS/Linux run
`dotnet publish/TeamsWork.Ticketing.Mcp.dll`. The folder can be moved anywhere; it needs the .NET 10 runtime.

### 2. Configure it

Two things are required: the API key, and the account that ticket changes are attributed to (there is no sign-in
locally, so you say who you are). Store them with .NET user secrets, which live in your user profile, outside the
repo and outside any MCP client config file. The published build finds them automatically.

```powershell
$p = "src/TeamsWork.Ticketing.Mcp"
dotnet user-secrets set "Ticketing:ApiKey"               "<api key>"              --project $p
dotnet user-secrets set "Ticketing:ServiceAccount:Id"    "<your Entra object id>" --project $p
dotnet user-secrets set "Ticketing:ServiceAccount:Name"  "<your name>"            --project $p
dotnet user-secrets set "Ticketing:ServiceAccount:Email" "<your email>"           --project $p
```

Your Entra object ID is shown in the Entra admin center under your user profile, or by
`az ad signed-in-user show --query id -o tsv`. Any value in the table under [Configuration](#configuration) can
instead be set as an environment variable, with `__` in place of `:` (for example `Ticketing__ApiKey`).

Optional: if your help desk is not on US Central time, set `Ticketing:DefaultTimeZoneId` (for example
`America/New_York`) the same way. The server uses it to fill in the `timezone` offset the API requires.

### 3. Check that it starts

```powershell
./publish/TeamsWork.Ticketing.Mcp.exe --local
# LOCAL MODE: no authentication. Listening on http://127.0.0.1:5188/mcp (loopback only).
# Ticket changes are attributed to <your name> <<your email>>.
```

If the API key or account is missing, it exits with a message naming the missing setting. Press Ctrl+C to stop.

### 4. Connect an MCP client

**Claude Code** (stdio; Claude Code starts and stops the server itself):

```powershell
claude mcp add --transport stdio --scope user teamswork-ticketing -- "<full path>\publish\TeamsWork.Ticketing.Mcp.exe" --stdio
```

Restart Claude Code and run `/mcp`. It should list `teamswork-ticketing` with 19 tools. Try
"list my five most recent open tickets".

**VS Code / GitHub Copilot Chat** (`.vscode/mcp.json`, or your user `mcp.json` for every workspace):

```json
{
  "servers": {
    "teamswork-ticketing": {
      "type": "stdio",
      "command": "<full path>/publish/TeamsWork.Ticketing.Mcp.exe",
      "args": ["--stdio"]
    }
  }
}
```

**Codex CLI** and **GitHub Copilot CLI** take the same form as Claude Code. The executable is
`publish\TeamsWork.Ticketing.Mcp.exe` on Windows and `publish/TeamsWork.Ticketing.Mcp` on macOS/Linux:

```sh
codex mcp add teamswork-ticketing -- "<full path to the executable>" --stdio
copilot mcp add teamswork-ticketing -- "<full path to the executable>" --stdio
```

**Any HTTP MCP client**: start `TeamsWork.Ticketing.Mcp.exe --local` and point the client at
`http://127.0.0.1:5188/mcp` with no auth. Local mode accepts only loopback connections addressed to
`127.0.0.1`/`localhost`, so other machines and web pages cannot reach it. Change the port with `Local:Port`.

Use the published build rather than `dotnet run` for stdio clients: it starts faster and never writes build output
to stdout, which is the MCP channel.

Visual Studio, config-file formats, and troubleshooting are in [docs/stdio.md](docs/stdio.md). For the Entra-protected remote deployment see
[docs/setup-entra.md](docs/setup-entra.md), [docs/copilot-studio.md](docs/copilot-studio.md),
[docs/foundry.md](docs/foundry.md), [docs/cowork.md](docs/cowork.md) (Copilot Cowork plugin), and
[docs/security.md](docs/security.md).

## Build and test

```powershell
dotnet build
dotnet test            # uses the .NET 10 Microsoft.Testing.Platform runner (see global.json)
dotnet run --project src/TeamsWork.Ticketing.Mcp -- --local    # run from source
```

## Deploy

With Azure DevOps, as below, or with GitHub Actions: see [docs/deploy-github.md](docs/deploy-github.md).

1. Run `infra/scripts/New-EntraAppRegistrations.ps1` once (see docs/setup-entra.md).
2. Create the Azure DevOps service connection, variable group `taas-mcp-prod`, and environment `taas-mcp-prod`
   (details at the top of `pipelines/azure-pipelines.yml`).
3. Run the pipeline. After the **Core** stage has created the Key Vault, store the API key with
   `infra/scripts/Set-TicketingApiKey.ps1` (or supply it once as the secret pipeline variable `ticketingApiKey`).
4. The **Deploy** stage prints the MCP endpoint (`https://<app>.<region>.azurecontainerapps.io/mcp`).

For a test instance without the pipeline, `infra/scripts/Deploy-TestInstance.ps1 -Location <region>
-ExternalEmailDomains <your domain>` runs the same
steps with your own Azure CLI sign-in, in its own resource group (`rg-taasmcp-test`), and smoke-tests the result. Run
`New-EntraAppRegistrations.ps1` first; the deploy script finds the server's app registration by name. To use the
endpoint from Microsoft 365 Copilot Cowork, see [docs/cowork.md](docs/cowork.md).

Each deploy sets every value, so one left out goes back to its default. To keep your tenant's values out of the
repository and off the command line, put them in `infra/tenant.local.json` (git-ignored), under each script's name.
`New-EntraAppRegistrations.ps1`, `Deploy-TestInstance.ps1`, `Set-TicketingApiKey.ps1` and `Complete-CoworkSetup.ps1`
read any parameter you don't pass from there, and one you pass still wins:

```json
{
  "New-EntraAppRegistrations": { "TenantId": "<tenantId>" },
  "Deploy-TestInstance": { "Location": "<region>", "ExternalEmailDomains": "contoso.com" }
}
```

The test instance scales to zero when idle, and the first request after that waits about 20 seconds for it to start,
which a client such as Cowork may give up on; `"MinReplicas": 1` (or `-MinReplicas 1`) keeps one replica running, at
the cost of an idle replica around the clock.

A name the script has no parameter for stops the run, so a misspelt setting can't be left out unnoticed. So do the
switches for one run (`SetApiKey`, `SkipImage`, `CreateSecret`, `Install`, `OpenPortal`), which go on the command
line. The API key never goes in the file.
`-SettingsPath` reads another file.

The pipeline creates a workspace-based Application Insights resource in the Log Analytics workspace and exports
low-cardinality application metrics. Configure `acceptedClientApplicationIds` and `blockedClientApplicationIds` in
the production variable group to restrict which Entra client apps can call the MCP endpoint. See
[operations](docs/operations.md) for dashboards and [Entra setup](docs/setup-entra.md) for the access policy.

## Configuration

| Key | Where | Meaning |
| --- | --- | --- |
| `Ticketing:ApiKey` | Key Vault secret `Ticketing--ApiKey` → container secret → env `Ticketing__ApiKey`; user secrets locally | Ticketing instance API key |
| `Ticketing:Region` | env / user secrets | Data region of the Ticketing instance: `US` (default), `EU`, or `AUS`; picks the vendor endpoint |
| `Ticketing:BaseUrl` | appsettings / env | Ticketing API base URL, for an endpoint `Region` doesn't cover. Set one or the other |
| `Ticketing:InstanceCacheSeconds` | env | How long instance settings and tags are cached, default 300; `0` turns it off |
| `Ticketing:MaxScanTickets` | env | Most tickets one filtering tool call (or ticket-number lookup) reads, default 1000 |
| `Ticketing:SystemAccounts` | env | Comma-separated accounts whose comments aren't anyone's reply when working out who a ticket waits on: whole addresses, or the part before the @ (matching any domain). Unset uses the built-in mailbox names such as `helpdesk`; empty turns them off. For a hosted server, set `Ticketing__SystemAccounts` on the container app. |
| `Ticketing:ExternalEmailDomains` | env / appsettings; hosted: `externalEmailDomains` in app.bicep (pipeline variable `externalEmailDomains`) | Comma-separated email domains allowed for people outside the assignee list (requestors, people fields), or `*` alone to allow any. Required with Entra sign-in (app.bicep, the pipeline and the server's startup check all refuse it empty); unset allows any for stdio and `--local`. Matching is exact (list each subdomain), ASCII only (punycode for an internationalised domain); startup refuses other wildcards. Images built before `*` was accepted refuse it at startup, so set real domains before rolling back to one |
| `Ticketing:MaxUpstreamRequestsPerCallerPerMinute` | env | Upstream requests one caller may cause per minute, counting every request a tool call makes, default 50; `0` turns it off (Entra mode) |
| `Ticketing:UploadRoot` | env / user secrets (stdio only) | Folder `upload_ticket_files` may read; unset turns uploads off |
| `Ticketing:MaxUploadBytes` | env | Largest total size of one upload, default 10 MiB |
| `Ticketing:DefaultTimeZoneId` | appsettings / env | IANA zone for the API's required `timezone` offset (default `America/Chicago`) |
| `Ticketing:ServiceAccount:{Id,Name,Email}` | env / user secrets | Actor for app-only callers; **required** in stdio and `--local` modes. `Id` must be the account's Entra object ID (a GUID), or its email in the email-to-ticket form; startup refuses anything else |
| `Auth:Mode` / `--local` | CLI / env (dev only) | `Local` = unauthenticated loopback HTTP on `Local:Port` (default 5188). Unset means `Entra`; any other value stops startup |
| `Entra:TenantId`, `Entra:ClientId` | env | Server app registration (Entra HTTP mode) |
| `Entra:PublicBaseUrl` | env | Optional custom domain for protected-resource metadata |
| `Entra:AcceptedClientApplicationIds` | env; hosted: `acceptedClientApplicationIds` in app.bicep (pipeline variable with the same name) | Comma-separated caller app IDs; empty allows any app |
| `Entra:BlockedClientApplicationIds` | env; hosted: `blockedClientApplicationIds` in app.bicep (pipeline variable with the same name) | Comma-separated caller app IDs always denied; takes precedence over the accepted list |
| `ApplicationInsights:ConnectionString` | env; hosted: created by core.bicep | Application Insights export for application metrics; empty disables export |
| `Mcp:RequestsPerMinutePerCaller` | env | Requests one caller (token tenant and object ID) may make per minute, default 60; `0` turns it off (Entra mode) |
| `Mcp:MaxRequestBodyBytes` | env | Largest request body accepted, default 1 MiB |
| `Ticketing:MaxResponseBytes` | env | Largest upstream response read, default 8 MiB |
| `Ticketing:MaxConcurrentUpstreamRequests` | env | Upstream requests in flight at once across all callers, default 8, bounding the memory responses take; up to 32 more wait their turn, and beyond that a request is refused as busy |
| `Ticketing:RateLimitPermits`, `Ticketing:RateLimitWindowSeconds` | env | The process-wide upstream limit, default 100 requests per 60 s to match the vendor's. Keep `MaxUpstreamRequestsPerCallerPerMinute` below it |
| `Ticketing:DefaultPageSize`, `Ticketing:MaxPageSize` | env | Page size when a tool call gives none (default 20) and the largest it may ask for (default 100); startup refuses a default above the maximum |
| `Ticketing:RequestTimeoutSeconds` | env | Time limit for each upstream attempt, default 30 |
| `Entra:RequiredScope`, `Entra:RequiredAppRole` | appsettings / env | What a caller's token must carry: the delegated scope (default `access_as_user`) or the app role (default `Ticketing.ReadWrite`) |
| `Entra:Instance` | appsettings / env | Entra sign-in endpoint, default `https://login.microsoftonline.com/` |
| `KeyVault:Uri` | env (local only) | Load `Ticketing--ApiKey` from Key Vault with `DefaultAzureCredential` |
