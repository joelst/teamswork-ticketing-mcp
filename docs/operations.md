# Operations and telemetry

## Metrics

HTTP deployments create a workspace-based Application Insights resource in the Log Analytics workspace. The server
exports metrics when `ApplicationInsights:ConnectionString` is set; the pipeline supplies the connection string
created by `infra/core.bicep`, as does `infra/scripts/Deploy-TestInstance.ps1`. No ticket content, caller identity,
ticket ID, API key, or raw URL is used as a metric dimension. Only HTTP method, route category, upstream operation,
status, and the names of this server's tools and their arguments are tagged, keeping cardinality bounded.
Unrecognized incoming HTTP methods are recorded as `_OTHER`; transport failures use a bounded `error.type` value
instead of masquerading as an HTTP status code. A tool or argument name the server doesn't have is recorded as `_other`,
and an argument's value never is.

The custom metrics are:

| Metric | What it measures |
| --- | --- |
| `ticketing.mcp.http.requests` | MCP, health, and other HTTP requests |
| `ticketing.mcp.http.duration` | HTTP request duration in milliseconds |
| `ticketing.mcp.tool.calls` | Tool calls, by `mcp.tool` and `outcome` (`ok`, or `error` for any failed or refused call) |
| `ticketing.mcp.tool.arguments` | Arguments given, by `mcp.tool` and `mcp.argument`, each counted by itself |
| `ticketing.mcp.tool.result.size` | Bytes of text in a tool's answer, by `mcp.tool` and `outcome`: roughly what the call costs the agent |
| `ticketing.upstream.requests` | Individual Ticketing API attempts, including retries |
| `ticketing.upstream.duration` | Time to upstream response headers, in milliseconds |
| `ticketing.upstream.retries` | Retries initiated after a connection failure or retryable response |
| `ticketing.upstream.failures` | Failed upstream attempts, including transport errors, timeouts, error responses, and attempts that are retried |
| `ticketing.upstream.response.size` | Read upstream response bytes |

Example query in Application Insights Logs:

```kusto
customMetrics
| where timestamp > ago(24h)
| where name == "ticketing.upstream.requests"
| summarize requests = sum(value)
    by bin(timestamp, 5m),
       operation = tostring(customDimensions["ticketing.operation"]),
       status = tostring(customDimensions["http.response.status_code"]),
       error = tostring(customDimensions["error.type"])
| order by timestamp desc
```

To see what agents use, and what it costs them (about four bytes of English text make one token):

```kusto
customMetrics
| where timestamp > ago(30d)
| where name == "ticketing.mcp.tool.result.size"
| summarize calls = sum(valueCount), averageBytes = sum(valueSum) / sum(valueCount), largest = max(valueMax)
    by tool = tostring(customDimensions["mcp.tool"]), outcome = tostring(customDimensions["outcome"])
| order by calls desc
```

A tool with many `_other` arguments in `ticketing.mcp.tool.arguments` is being asked for something it doesn't offer.

Container Apps metrics, platform logs, and Application Insights ingestion have separate billing and retention
behavior. The app's custom metric volume is bounded by its fixed route, operation, status, tool and argument dimensions; review workspace
retention and ingestion limits when changing traffic or the number of instruments.

## Logs and common signals

Container Apps sends application console output to `ContainerAppConsoleLogs_CL`, one row per line. This query counts
common signals without returning log messages:

```kusto
ContainerAppConsoleLogs_CL
| where TimeGenerated > ago(24h)
| where ContainerAppName_s == "taasmcp-prod-app"
| extend signal = case(
    Log_s contains "IDX208", "sign-in keys unreachable",
    Log_s startswith "fail: Microsoft.IdentityModel", "sign-in refused",
    Log_s startswith "fail:" or Log_s startswith "crit:", "error",
    Log_s contains "; retrying.", "API request retried",
    Log_s contains "on this server (attempt", "API request held back",
    Log_s contains "; not retrying.", "API request failed",
    Log_s contains "failed: held back by a request limit", "call held back",
    Log_s contains "failed: the Ticketing API found nothing", "call found nothing",
    Log_s matches regex @"^\s+Tool \w+ failed:", "call failed",
    Log_s matches regex @"^\s+Tool \w+ refused the call:", "call refused",
    "")
| where isnotempty(signal)
| summarize occurrences = count() by signal
| order by occurrences desc
```

The signals starting with `API request` count requests to the Ticketing API; those starting with `call` count tool calls.
One failure can show up in both, and a request that fails inside a tool that carries on without it (one ticket of a bulk
update or of several briefs, a history `get_queue` couldn't read) only in the first. One case shows up in neither: the server's copy of the
help desk's settings or tags has to be read again just as the caller's share runs out, and the tool carries on without
them. Take the counts as a guide: one refused sign-in can log several rows, and a tool name or a token a client makes up
can put its own text in the log.

A tool call that fails in a way the server expects is answered as a tool error and logged in one line: a warning,
`Tool <name> failed: ...`, when a request to the Ticketing API failed or the caller's identity couldn't be used, and
information, `Tool <name> refused the call: ...`, when the server turned the call down. The line leaves out the message
the agent got, since it can repeat names or addresses. To see it while investigating, set `Logging__LogLevel__TeamsWork`
to `Debug`, and remove the setting afterwards.

(Images built before this was added log every expected failure as `fail:`, "threw an unhandled exception", with a stack
trace.)

Interpret common signals as follows:

- **Error**: usually a fault worth looking into. A request that `failed with 401` means the Ticketing API rejected this
  server's API key, so every call fails until the key in Key Vault is right. With `403` it refused the request: see
  whether every call gets that or only some tickets. One error is a client's doing: `threw an unhandled exception` after
  the name of a tool the server doesn't have. Several point to a client with an old tool list: have it reconnect, and
  compare its calls with the current tools.
- **Sign-in refused**: a request came with a token that has expired, is meant for another application, or isn't a token
  at all. Anyone who can reach the address can cause these; they matter when a real user can't connect.
- **Sign-in keys unreachable**: the server couldn't read the keys it checks tokens with from Microsoft Entra, so it
  refuses everyone, and those refusals are counted too. Check outbound network access, `Entra:TenantId` and
  `Entra:Instance`.
- **API request failed**: the line has the method, the path (with the ticket's ID, for a request about one ticket) and
  the status, which with the time is what the vendor needs to look into it. Requests answered with 500 aren't retried.
- **API request retried** with a 429: the vendor counts requests per API key, while each server only counts its own.
  Every local (stdio) install and any other integration using the same key draws on the same 100 a minute, so a 429 can
  arrive while this server is well under it. `Retry-After` in the line is how long the vendor asked to wait.
  Up to 10 seconds, the server waits and tries again; for longer it gives up at once, and tells the agent to retry later.
- **API request held back** and **call held back**: a request limit is working. Usually it is the caller's share, 50
  requests a minute by default; it can also be the limit for the whole server, or too many requests at once. A
  `get_ticket_brief` usually takes three or more for each ticket, so an agent reading many tickets in a row gets there. Have it read
  fewer at a time; don't raise the share above the vendor's 100 a minute.
- **Call failed**: the line says why. For `no answer from the Ticketing API`, check the selected region, endpoint health,
  network path, and vendor status.
- Any line that ends with `the change may have been made`: check the ticket before repeating the change.
- **Call found nothing**: usually the ID of a ticket that has been deleted. From every call at once, it points to a wrong
  `Ticketing:BaseUrl`.
- **Call refused**: a mistyped ticket number or argument, or a guard or limit. The line names those worth telling apart,
  such as a person outside the allowed email domains or an argument of the wrong type; for the rest it says `the agent was told why`. A high count can
  indicate stale tool descriptions or client prompts; compare against the current tool list before adding compatibility
  behavior.

Platform events are in `ContainerAppSystemLogs_CL`. Most warnings there need no action:

- `Probe of Readiness failed` or `Probe of Liveness failed`: one alone is a slow answer to a health check. It takes three
  in a row to take the replica out of service or restart it.
- `FailedGetExternalMetric` and `FailedComputeMetricsReplicas`: by their names, the platform couldn't read the scaling
  metrics. The app has one replica at most, so look into it only if it doesn't start when a request comes in.
- A replica being assigned and started: with `minReplicas` 0, the default, the app stops when idle and starts again with
  the next request. With 1, and no deployment at that time, the platform most likely moved it. Requests can fail or wait
  for up to a minute meanwhile.

The service is stateless and uses no cookie or server-side session persistence. Its upstream quotas, caller shares,
and cache live in process memory; `infra/app.bicep` therefore caps the deployment at one replica. Scaling beyond one
requires moving those shared limits to a distributed store first.

Logs and metrics use separate pipelines: console logs continue to go to Log Analytics, while Application Insights
receives custom metrics only. The Application Insights connection string is configuration, not an API credential;
the Ticketing API key remains in Key Vault.

## Dependency updates

Dependabot proposes NuGet and GitHub Actions updates weekly, once a release is 14 days old; security updates don't wait.
Restore fails on any package with a known vulnerability, so a new advisory can turn the build red with nothing changed
here. When the vulnerable package is one that another package brings in, add it to `Directory.Packages.props` and the
server's project at a fixed version, as `Microsoft.Bcl.Cryptography` is, until the package that needs it catches up.
Then run `dotnet restore` and commit both `packages.lock.json` files with the change: CI only restores what they list.

An update reaches a running server when it is built and deployed again. So does a .NET security release, because the
container image and the release executables carry the runtime they were built with: deploy again, and publish a new
release. The portable download and a build from source use the .NET runtime installed on the machine, so update that too.

## macOS release signing

The release workflow supports optional Developer ID signing and notarization for the macOS executable. Enable the
repository variable `MACOS_SIGNING_ENABLED=true` and configure these secrets in the GitHub `release` environment:
`APPLE_CERTIFICATE_P12_BASE64`, `APPLE_CERTIFICATE_PASSWORD`, `APPLE_ID`, `APPLE_TEAM_ID`, and
`APPLE_APP_SPECIFIC_PASSWORD`. Use a Developer ID Application certificate exported as base64-encoded PKCS#12.
When enabled, a missing value or an unsuitable certificate fails the macOS release job rather than silently
publishing an unsigned build. When disabled, the release remains unsigned. The workflow signs the apphost with the
.NET runtime entitlements in `scripts/macos-entitlements.plist`, notarizes the stage, and smoke-tests the signed
executable before archiving it.
