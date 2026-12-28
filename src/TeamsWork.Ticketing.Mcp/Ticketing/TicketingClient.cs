using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using TeamsWork.Ticketing.Mcp.Configuration;
using TeamsWork.Ticketing.Mcp.Observability;
using TeamsWork.Ticketing.Mcp.Ticketing.Models;

namespace TeamsWork.Ticketing.Mcp.Ticketing;

/// <summary>
/// Typed client for the TeamsWork Ticketing REST API. This is the only place the API key is used, and it is
/// appended to the outbound query string just before the request is sent. Nothing in this class logs or
/// throws the full request URI.
/// </summary>
public sealed class TicketingClient
{
    private const int MaxAttempts = 3;

    /// <summary>The longest wait between attempts. An API that asks for more isn't asked again: the call fails, and says to retry later.</summary>
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly TicketingOptions _options;
    private readonly TicketingRateLimiter _rateLimiter;
    private readonly TimeZoneOffsetResolver _timeZones;
    private readonly ILogger<TicketingClient> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly UpstreamQuota? _quota;
    private readonly IUpstreamCaller? _caller;

    public TicketingClient(
        HttpClient http,
        IOptions<TicketingOptions> options,
        TicketingRateLimiter rateLimiter,
        TimeZoneOffsetResolver timeZones,
        ILogger<TicketingClient> logger,
        TimeProvider? timeProvider = null,
        UpstreamQuota? quota = null,
        IUpstreamCaller? caller = null)
    {
        _http = http;
        _options = options.Value;
        _rateLimiter = rateLimiter;
        _timeZones = timeZones;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _quota = quota;
        _caller = caller;
    }

    /// <summary>The offsets this client sends, for tools that describe days in the caller's local time.</summary>
    internal TimeZoneOffsetResolver TimeZones => _timeZones;

    // ---- Tickets ----------------------------------------------------------------------------------------------

    public Task<ListResponse<Ticket>> ListTicketsAsync(TicketListQuery q, CancellationToken cancellationToken)
    {
        var query = new List<KeyValuePair<string, string?>>
        {
            new("limit", q.Limit?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("offset", q.Offset?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("search", q.Search),
            new("title", q.Title),
            new("statusId", q.StatusId),
            new("isResolved", q.IsResolved switch { true => "true", false => "false", null => null }),
            new("priority", q.Priority),
            new("tags", q.Tags),
            new("orderBy", q.OrderBy),
            new("order", q.Order),
            new("select", q.Select),
            new("include", q.IncludeHtml ? "description_HTML" : null),
        };

        // Date filters take their 'timezone' the opposite way to every other request; TicketDateFilters works out both.
        if (TicketDateFilters.For(q, _timeZones) is TicketDateFilters.Plan dates)
        {
            query.AddRange(dates.Parameters);
            return SendAsync<ListResponse<Ticket>>(HttpMethod.Get, "tickets", query, body: null, q.ContinuationToken, dates.Timezone, cancellationToken);
        }

        return SendAsync<ListResponse<Ticket>>(HttpMethod.Get, "tickets", query, body: null, q.ContinuationToken, CallerOffset(q.TimezoneOffset), cancellationToken);
    }

    public async Task<Ticket> GetTicketAsync(Guid ticketId, bool includeHtml, int? timezoneOffset, CancellationToken cancellationToken)
    {
        var query = new List<KeyValuePair<string, string?>> { new("include", includeHtml ? "description_HTML" : null) };
        return await SendItemAsync<Ticket>(
            HttpMethod.Get, $"tickets/{ticketId:D}", query, null, CallerOffset(timezoneOffset),
            "The Ticketing API returned no ticket for that ID.", cancellationToken, missing: HttpStatusCode.NotFound);
    }

    public async Task<Ticket> CreateTicketAsync(TicketWrite ticket, TicketUser actor, bool includeHtml, int? timezoneOffset, CancellationToken cancellationToken)
    {
        var query = new List<KeyValuePair<string, string?>> { new("include", includeHtml ? "description_HTML" : null) };
        return await SendItemAsync<Ticket>(
            HttpMethod.Post, "tickets", query, new InsertTicketRequest(ticket, actor), CallerOffset(timezoneOffset),
            "The Ticketing API reported success but returned no ticket. This is known to happen when 'expectedDate' is not " +
            "a plain YYYY-MM-DD date while custom fields are also supplied.", cancellationToken);
    }

    public async Task<Ticket> UpdateTicketAsync(Guid ticketId, TicketWrite ticket, TicketUser actor, bool includeHtml, int? timezoneOffset, CancellationToken cancellationToken)
    {
        var query = new List<KeyValuePair<string, string?>> { new("include", includeHtml ? "description_HTML" : null) };
        return await SendItemAsync<Ticket>(
            HttpMethod.Put, $"tickets/{ticketId:D}", query, new UpdateTicketRequest(ticket, actor), CallerOffset(timezoneOffset),
            "The Ticketing API reported success but returned no ticket.", cancellationToken);
    }

    public async Task<Ticket> UpdateTicketStatusAsync(Guid ticketId, string status, string? resolution, string? comment, TicketUser actor, int? timezoneOffset, CancellationToken cancellationToken)
    {
        var body = new UpdateTicketStatusRequest(status, resolution, comment, actor);
        // Moving to the same state twice is harmless, but a status change with a note records the note each time.
        return await SendItemAsync<Ticket>(
            HttpMethod.Put, $"tickets/{ticketId:D}/status", [], body, CallerOffset(timezoneOffset),
            "The Ticketing API reported success but returned no ticket.", cancellationToken, idempotent: comment is null);
    }

    // ---- Activities -------------------------------------------------------------------------------------------

    public Task<ListResponse<Activity>> ListActivitiesAsync(Guid ticketId, bool includeHtml, int? limit, string? continuationToken, CancellationToken cancellationToken)
    {
        var query = new List<KeyValuePair<string, string?>>
        {
            new("include", includeHtml ? "comment_HTML" : null),
            new("limit", limit?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };
        return SendAsync<ListResponse<Activity>>(HttpMethod.Get, $"tickets/{ticketId:D}/activities", query, null, continuationToken, timezone: null, cancellationToken);
    }

    public async Task<CommentActivity> AddCommentAsync(Guid ticketId, string? comment, string? commentHtml, bool isPrivate, TicketUser actor, bool includeHtml, CancellationToken cancellationToken)
    {
        var query = new List<KeyValuePair<string, string?>> { new("include", includeHtml ? "comment_HTML" : null) };
        var body = new InsertCommentRequest(comment, commentHtml, isPrivate, actor);
        return await SendItemAsync<CommentActivity>(
            HttpMethod.Post, $"tickets/{ticketId:D}/activities", query, body, timezone: null,
            "The Ticketing API reported success but returned no comment.", cancellationToken);
    }

    // ---- Attachments ------------------------------------------------------------------------------------------

    public Task<ListResponse<Attachment>> ListTicketAttachmentsAsync(Guid ticketId, int? timezoneOffset, CancellationToken cancellationToken) =>
        SendAsync<ListResponse<Attachment>>(HttpMethod.Get, $"tickets/{ticketId:D}/attachments", [], null, null, CallerOffset(timezoneOffset), cancellationToken);

    public async Task<CommentActivity> AddLinkAttachmentsAsync(
        Guid ticketId,
        IReadOnlyList<AttachmentLink> links,
        string? comment,
        string? commentHtml,
        bool isPrivate,
        TicketUser actor,
        bool includeHtml,
        int? timezoneOffset,
        CancellationToken cancellationToken)
    {
        var query = new List<KeyValuePair<string, string?>> { new("include", includeHtml ? "comment_HTML" : null) };
        var body = new InsertAttachmentLinkRequest(comment, commentHtml, links, isPrivate, actor);
        return await SendItemAsync<CommentActivity>(
            HttpMethod.Post, $"tickets/{ticketId:D}/attachments", query, body, CallerOffset(timezoneOffset),
            "The Ticketing API reported success but returned no attachment activity.", cancellationToken);
    }

    /// <summary>Uploads files to a ticket with <c>multipart/form-data</c>, recorded as one attachment activity.</summary>
    public async Task<CommentActivity> UploadFilesAsync(
        Guid ticketId,
        IReadOnlyList<UploadFile> files,
        string? comment,
        string? commentHtml,
        bool isPrivate,
        TicketUser actor,
        bool includeHtml,
        int? timezoneOffset,
        CancellationToken cancellationToken)
    {
        var query = new List<KeyValuePair<string, string?>> { new("include", includeHtml ? "comment_HTML" : null) };

        // Built afresh for each attempt: a sent HttpContent can't be sent again.
        var body = new ContentFactory(() =>
        {
            var form = new MultipartFormDataContent();
            foreach (UploadFile file in files)
            {
                var part = new ByteArrayContent(file.Content);
                part.Headers.ContentType = new MediaTypeHeaderValue(file.ContentType);
                form.Add(FormPart(part, "files", file.FileName));
            }

            if (comment is not null)
            {
                form.Add(FormPart(new StringContent(comment, Encoding.UTF8), "comment"));
            }

            if (commentHtml is not null)
            {
                form.Add(FormPart(new StringContent(commentHtml, Encoding.UTF8), "comment_HTML"));
            }

            // The multipart schema takes these as strings: a "true"/"false" enum and a JSON-encoded user.
            form.Add(FormPart(new StringContent(isPrivate ? "true" : "false"), "isPrivate"));
            form.Add(FormPart(new StringContent(JsonSerializer.Serialize(actor, JsonOptions), Encoding.UTF8), "user"));
            return form;
        });

        return await SendItemAsync<CommentActivity>(
            HttpMethod.Post, $"tickets/{ticketId:D}/attachments", query, body, CallerOffset(timezoneOffset),
            "The Ticketing API reported success but returned no attachment activity.", cancellationToken);
    }

    public Task<ListResponse<Attachment>> ListActivityAttachmentsAsync(string activityId, int? timezoneOffset, CancellationToken cancellationToken) =>
        SendAsync<ListResponse<Attachment>>(HttpMethod.Get, $"tickets/activity/{Uri.EscapeDataString(activityId)}/attachments", [], null, null, CallerOffset(timezoneOffset), cancellationToken);

    // ---- Instance / tags --------------------------------------------------------------------------------------

    /// <param name="shared">
    /// True for a read made on behalf of every caller (the instance cache): it is charged only to the process-wide quota,
    /// never to the caller who happened to start it, so one caller's used-up share can't fail the others waiting on it.
    /// </param>
    public async Task<Instance> GetInstanceAsync(int? timezoneOffset, CancellationToken cancellationToken, bool shared = false) =>
        await SendItemAsync<Instance>(
            HttpMethod.Get, "instance", [], null, CallerOffset(timezoneOffset),
            "The Ticketing API returned no instance details.", cancellationToken, chargeCaller: !shared);

    /// <param name="shared">As for <see cref="GetInstanceAsync"/>.</param>
    public Task<ListResponse<TagCategory>> ListTagCategoriesAsync(CancellationToken cancellationToken, bool shared = false) =>
        SendAsync<ListResponse<TagCategory>>(HttpMethod.Get, "tags", [], null, null, timezone: null, cancellationToken, chargeCaller: !shared);

    // ---- Plumbing ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The <c>timezone</c> value for a request that follows the spec's convention (local = UTC + offset), which the live
    /// API does for instance times and writes: the caller's offset as given, or the configured zone's. Resolved (and an
    /// out-of-range value refused) before anything is sent.
    /// </summary>
    private int CallerOffset(int? timezoneOffset) => _timeZones.Resolve(timezoneOffset);

    /// <summary>Builds the request URI. <paramref name="timezone"/> is sent as given: each caller states its convention.</summary>
    private Uri BuildUri(string path, IEnumerable<KeyValuePair<string, string?>> query, int? timezone)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new TicketingApiException("Ticketing:ApiKey is not configured on this server.");
        }

        var sb = new StringBuilder(_options.BaseUrl.TrimEnd('/'));
        sb.Append('/').Append(path);
        sb.Append("?key=").Append(Uri.EscapeDataString(_options.ApiKey));

        if (timezone is int tz)
        {
            sb.Append("&timezone=").Append(tz.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        foreach ((string name, string? value) in query)
        {
            if (!string.IsNullOrEmpty(value))
            {
                sb.Append('&').Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
            }
        }

        return new Uri(sb.ToString(), UriKind.Absolute);
    }

    /// <summary>
    /// A request answered with one item. A success without it is a failure, reported as <paramref name="missing"/> with
    /// <paramref name="message"/>: for a write, one that may have been made, since the API said it was.
    /// </summary>
    private async Task<T> SendItemAsync<T>(
        HttpMethod method,
        string path,
        IEnumerable<KeyValuePair<string, string?>> query,
        object? body,
        int? timezone,
        string message,
        CancellationToken cancellationToken,
        bool? idempotent = null,
        bool chargeCaller = true,
        HttpStatusCode missing = HttpStatusCode.OK)
        where T : class
    {
        ItemResponse<T> r = await SendAsync<ItemResponse<T>>(method, path, query, body, continuationToken: null, timezone, cancellationToken, idempotent, chargeCaller);
        if (r.Item is not null)
        {
            return r.Item;
        }

        LogFailure(method, path, "a success status but nothing in the answer");
        throw Failure(method, idempotent ?? method != HttpMethod.Post, mayHaveBeenProcessed: true, missing, message, null);
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        IEnumerable<KeyValuePair<string, string?>> query,
        object? body,
        string? continuationToken,
        int? timezone,
        CancellationToken cancellationToken,
        bool? idempotent = null,
        bool chargeCaller = true)
    {
        Uri uri = BuildUri(path, query, timezone);
        // Whether repeating a request is harmless belongs to the operation, not the HTTP method. By default a POST (which
        // creates tickets, comments and attachments) isn't, and anything else is; callers say otherwise.
        // The caller is identified once, before any retry, so a retry after the caller's request has ended is still
        // charged to them rather than to nobody.
        string? callerKey = chargeCaller ? _caller?.Key : null;
        return await SendCoreAsync<T>(method, path, uri, body, continuationToken, idempotent ?? method != HttpMethod.Post, callerKey, cancellationToken);
    }

    private async Task<T> SendCoreAsync<T>(
        HttpMethod method,
        string path,
        Uri uri,
        object? body,
        string? continuationToken,
        bool idempotent,
        string? callerKey,
        CancellationToken cancellationToken)
    {
        // A request that isn't idempotent is only retried when it provably wasn't processed. An idempotent write retried
        // after an attempt that may have been carried out (a 5xx, a connection lost after sending) may have been made
        // if a later attempt then fails, even one held back for rate: "nothing was changed" would no longer be true.
        bool mayHaveBeenProcessed = false;
        for (int attempt = 1; ; attempt++)
        {
            bool done;
            T? result;
            TimeSpan retryDelay;
            bool reached;
            try
            {
                (done, result, retryDelay, reached) = await AttemptAsync<T>(method, path, uri, body, continuationToken, idempotent, callerKey, attempt, cancellationToken);
            }
            catch (TicketingApiException ex)
            {
                if (ex.Throttled)
                {
                    // Never sent, so nothing else logs it, and a tool that carries on without the answer won't say so.
                    _logger.LogWarning("Ticketing API {Method} /{Path} held back by a request limit on this server (attempt {Attempt}); not retrying.", method, path, attempt);
                }

                if (mayHaveBeenProcessed && method != HttpMethod.Get && !ex.MayHaveBeenCarriedOut)
                {
                    throw Failure(method, idempotent, mayHaveBeenProcessed: true, ex.StatusCode, ex.Message + " An earlier attempt may have been carried out.", ex);
                }

                throw;
            }

            if (done)
            {
                return result!;
            }

            mayHaveBeenProcessed |= reached;

            // Waited out with every lease released, so a backoff holds no in-flight slot while others queue for one.
            await Task.Delay(retryDelay, cancellationToken);
        }
    }

    /// <summary>
    /// One attempt: the answer (Done), or the delay before trying again. Throws for a failure that isn't retried.
    /// </summary>
    private async Task<(bool Done, T? Result, TimeSpan RetryDelay, bool MayHaveBeenProcessed)> AttemptAsync<T>(
        HttpMethod method,
        string path,
        Uri uri,
        object? body,
        string? continuationToken,
        bool idempotent,
        string? callerKey,
        int attempt,
        CancellationToken cancellationToken)
    {
        // The in-flight slot is taken first because it is the only lease that is given back when released: a request
        // refused a slot, or cancelled while waiting for one, then spends no share of either quota. Then one permit per
        // upstream call, so retries count against the vendor quota too: the caller's own share, then the process-wide quota.
        using var inFlight = await _rateLimiter.AcquireInFlightAsync(cancellationToken);
        using RateLimitLease? callerLease = _quota?.Acquire(callerKey);
        using var lease = await _rateLimiter.AcquireAsync(cancellationToken);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(continuationToken))
        {
            // TryAddWithoutValidation writes the value to the wire as is, so a CR/LF would inject headers into a
            // request that carries the API key. Tool validation rejects such tokens too; this guards every caller.
            if (!IsSafeHeaderValue(continuationToken))
            {
                throw new TicketingApiException("The continuation token contains characters that can't be sent. Pass back the value the API returned.") { InvalidArgument = true };
            }

            request.Headers.TryAddWithoutValidation("continuationToken", continuationToken);
        }

        if (body is ContentFactory factory)
        {
            request.Content = factory.Create();
        }
        else if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        }

        // HttpClient.Timeout ends once the headers arrive (ResponseHeadersRead), so this also bounds the body read:
        // an upstream that sends headers and then stalls would otherwise hold the request open indefinitely.
        // A request that isn't safe to repeat is seen through once it is sent: the caller's cancellation still stops the
        // waiting before it (the rate limiter, a backoff), but not the exchange itself, which would leave a ticket or
        // comment created with no one told. Only the server's own time limit ends it, and a time-out reports the
        // outcome as unknown.
        CancellationToken exchange = idempotent ? cancellationToken : CancellationToken.None;
        using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(exchange);
        attemptTimeout.CancelAfter(TimeSpan.FromSeconds(_options.RequestTimeoutSeconds));

        long started = _timeProvider.GetTimestamp();
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptTimeout.Token);
            ServiceMetrics.RecordUpstreamRequest(
                method,
                MetricOperation(path),
                (int)response.StatusCode,
                errorType: null,
                durationMs: ServiceMetrics.ElapsedMilliseconds(_timeProvider, started));
        }
        catch (HttpRequestException ex) when (attempt < MaxAttempts && (idempotent || IsPreSendFailure(ex)))
        {
            ServiceMetrics.RecordUpstreamRequest(method, MetricOperation(path), statusCode: null, errorType: "network_error", durationMs: ServiceMetrics.ElapsedMilliseconds(_timeProvider, started));
            ServiceMetrics.RecordUpstreamFailure(MetricOperation(path), statusCode: null, "network_error");
            ServiceMetrics.RecordUpstreamRetry(method, MetricOperation(path));
            _logger.LogWarning("Ticketing API {Method} /{Path} failed to connect (attempt {Attempt}); retrying. {Error}", method, path, attempt, ex.HttpRequestError);
            return (false, default, Backoff(attempt, null), !IsPreSendFailure(ex));
        }
        catch (HttpRequestException ex)
        {
            ServiceMetrics.RecordUpstreamRequest(method, MetricOperation(path), statusCode: null, errorType: "network_error", durationMs: ServiceMetrics.ElapsedMilliseconds(_timeProvider, started));
            ServiceMetrics.RecordUpstreamFailure(MetricOperation(path), statusCode: null, "network_error");
            LogFailure(method, path, $"{ex.HttpRequestError} (attempt {attempt})");
            throw Failure(method, idempotent, mayHaveBeenProcessed: !IsPreSendFailure(ex), null, $"Could not reach the Ticketing API ({ex.HttpRequestError}).", ex);
        }
        catch (TaskCanceledException ex) when (!exchange.IsCancellationRequested)
        {
            ServiceMetrics.RecordUpstreamRequest(method, MetricOperation(path), statusCode: null, errorType: "timeout", durationMs: ServiceMetrics.ElapsedMilliseconds(_timeProvider, started));
            ServiceMetrics.RecordUpstreamFailure(MetricOperation(path), statusCode: null, "timeout");
            LogFailure(method, path, $"a timeout (attempt {attempt})");
            throw Failure(method, idempotent, mayHaveBeenProcessed: true, null, $"The Ticketing API did not respond within {_options.RequestTimeoutSeconds} seconds.", ex);
        }
        catch (OperationCanceledException)
        {
            ServiceMetrics.RecordUpstreamRequest(method, MetricOperation(path), statusCode: null, errorType: "cancelled", durationMs: ServiceMetrics.ElapsedMilliseconds(_timeProvider, started));
            ServiceMetrics.RecordUpstreamFailure(MetricOperation(path), statusCode: null, "cancelled");
            throw;
        }

        try
        {
            using (response)
            {
                TimeSpan elapsed = _timeProvider.GetElapsedTime(started);
                _logger.LogDebug("Ticketing API {Method} /{Path} -> {Status} in {ElapsedMs} ms", method, path, (int)response.StatusCode, (long)elapsed.TotalMilliseconds);

                if (IsRetryable(response.StatusCode, idempotent) && attempt < MaxAttempts && !(RetryAfter(response) > MaxRetryDelay))
                {
                    ServiceMetrics.RecordUpstreamFailure(
                        MetricOperation(path),
                        (int)response.StatusCode,
                        (int)response.StatusCode >= 500 ? "server_error" : "client_error");
                    ServiceMetrics.RecordUpstreamRetry(method, MetricOperation(path));
                    _logger.LogWarning("Ticketing API {Method} /{Path} returned {Status} (attempt {Attempt}{RetryAfter}); retrying.", method, path, (int)response.StatusCode, attempt, DescribeRetryAfter(response));
                    return (false, default, Backoff(attempt, RetryAfter(response)), (int)response.StatusCode >= 500);
                }

                // The headers arrived, so the API received the request. A 4xx refused it, whatever its body says, so a body
                // that can't be read still leaves that known (and a final 429 still rate-limited); any other status may have
                // come after the request was carried out.
                HttpStatusCode status = response.StatusCode;
                bool refused = (int)status is >= 400 and < 500;
                TicketingApiException Unreadable(string message, Exception ex) => refused
                    ? Failure(method, idempotent, mayHaveBeenProcessed: false, status, DescribeError(status, null), ex)
                    : Failure(method, idempotent, mayHaveBeenProcessed: true, status, message, ex);

                ReadOnlyMemory<byte> payload;
                try
                {
                    payload = await ReadBodyAsync(response.Content, _options.MaxResponseBytes, attemptTimeout.Token);
                }
                catch (OperationCanceledException ex) when (!exchange.IsCancellationRequested)
                {
                    throw Unreadable($"The Ticketing API did not respond within {_options.RequestTimeoutSeconds} seconds.", ex);
                }
                catch (OperationCanceledException) when (exchange.IsCancellationRequested)
                {
                    ServiceMetrics.RecordUpstreamFailure(MetricOperation(path), (int)response.StatusCode, "cancelled");
                    throw;
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException)
                {
                    throw Unreadable("The connection to the Ticketing API dropped while its answer was arriving.", ex);
                }
                catch (TicketingApiException ex) when (!ex.MayHaveBeenCarriedOut)
                {
                    // An answer too large to read.
                    throw Unreadable(ex.Message, ex);
                }

                ServiceMetrics.RecordUpstreamResponseBytes(MetricOperation(path), payload.Length);

                if (!response.IsSuccessStatusCode)
                {
                    // A 4xx means the API refused the request; a 5xx can come after it already acted.
                    throw Failure(method, idempotent, mayHaveBeenProcessed: (int)response.StatusCode >= 500, response.StatusCode, DescribeError(response.StatusCode, CleanApiMessage(ExtractMessage(payload.Span))), null);
                }

                // Some endpoints report failures with HTTP 200 and error=true. The request reached the endpoint, and nothing
                // says an error reported this way means nothing was done, so for a request that isn't safe to repeat it is
                // an unknown outcome (with the API's message), like every other failure after the request arrived. Checked before
                // the typed read, so an error response whose other fields don't fit the model still reports the API's error.
                if (ErrorFlag(payload.Span) is { Error.ValueKind: JsonValueKind.True } flagged)
                {
                    string? apiMessage = CleanApiMessage(flagged.Message is { ValueKind: JsonValueKind.String } m ? m.GetString() : null);
                    throw Failure(method, idempotent, mayHaveBeenProcessed: true, response.StatusCode, apiMessage ?? "The Ticketing API reported an error.", null);
                }

                T? result;
                try
                {
                    // Read straight from the UTF-8 bytes: no text copy of the response (twice its size) is ever made.
                    result = JsonSerializer.Deserialize<T>(payload.Span, JsonOptions);
                }
                catch (JsonException ex)
                {
                    throw Failure(method, idempotent, mayHaveBeenProcessed: true, response.StatusCode, "The Ticketing API returned a response that could not be parsed as JSON.", ex);
                }

                if (result is null)
                {
                    throw Failure(method, idempotent, mayHaveBeenProcessed: true, response.StatusCode, "The Ticketing API returned an empty response.", null);
                }

                return (true, result, default, true);
            }
        }
        catch (TicketingApiException ex)
        {
            string errorType = FailureErrorType(ex);
            ServiceMetrics.RecordUpstreamFailure(MetricOperation(path), ex.StatusCode is { } status ? (int)status : null, errorType);
            // The API turning this server away (a rejected key, say) lasts until someone acts, so it is an error.
            LogFailure(
                method, path, $"{(int)response.StatusCode} ({errorType}) (attempt {attempt}{DescribeRetryAfter(response)})",
                response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? LogLevel.Error : LogLevel.Warning);
            throw;
        }
    }

    /// <summary>
    /// A request that failed for good, so a failure can be traced to its ticket and time when asking the vendor about it.
    /// The path holds IDs only. The API's own message is left out: it can quote the ticket.
    /// </summary>
    private void LogFailure(HttpMethod method, string path, string what, LogLevel level = LogLevel.Warning) =>
        _logger.Log(level, "Ticketing API {Method} /{Path} failed with {What}; not retrying.", method, path, what);

    /// <summary>How long the API asked to wait, which it may give in seconds or as a time; null when it didn't ask.</summary>
    private TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter is { } header && (header.Delta ?? header.Date - _timeProvider.GetUtcNow()) is { } wait && wait > TimeSpan.Zero ? wait : null;

    private string DescribeRetryAfter(HttpResponseMessage response) =>
        RetryAfter(response) is { } wait ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $", Retry-After {wait.TotalSeconds:0} s") : "";

    private static string FailureErrorType(TicketingApiException exception)
    {
        if (exception.OutcomeUnknown)
        {
            return "outcome_unknown";
        }

        for (Exception? inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is OperationCanceledException or TimeoutException)
            {
                return "timeout";
            }

            if (inner is HttpRequestException or IOException)
            {
                return "network_error";
            }
        }

        return exception.StatusCode is null ? "upstream_error" :
            (int)exception.StatusCode >= 500 ? "server_error" :
            (int)exception.StatusCode >= 400 ? "client_error" : "invalid_response";
    }

    private static string MetricOperation(string path)
    {
        string[] segments = path.Split('/');
        if (path.StartsWith("tickets/activity/", StringComparison.Ordinal))
        {
            return "activity.attachments";
        }

        if (segments.Length >= 3 && segments[0] == "tickets")
        {
            return $"tickets.{segments[2]}";
        }

        return segments[0];
    }

    /// <summary>
    /// Sets a multipart part's Content-Disposition with quoted values. MultipartFormDataContent.Add writes
    /// <c>name=files</c> unquoted (plus a <c>filename*</c> parameter), which the Ticketing API answers with HTTP 500;
    /// <c>name="files"</c> works. File names reach here already stripped of quotes and non-ASCII characters.
    /// </summary>
    private static HttpContent FormPart(HttpContent content, string name, string? fileName = null)
    {
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = $"\"{name}\"",
            FileName = fileName is null ? null : $"\"{fileName}\"",
        };
        return content;
    }

    /// <summary>
    /// The exception for a failed request. For a write that may have reached the API, it is marked
    /// <see cref="TicketingApiException.MayHaveBeenCarriedOut"/> and advises checking the ticket; a create request (not
    /// idempotent) is also marked <see cref="TicketingApiException.OutcomeUnknown"/>, since repeating it could do it
    /// twice. For a read, or a request the API refused, the message is left as is.
    /// </summary>
    private static TicketingApiException Failure(HttpMethod method, bool idempotent, bool mayHaveBeenProcessed, HttpStatusCode? status, string message, Exception? inner)
    {
        if (mayHaveBeenProcessed && method != HttpMethod.Get)
        {
            return idempotent ? TicketingApiException.PossiblyApplied(status, message, inner) : TicketingApiException.Unknown(status, message, inner);
        }

        return inner is null ? new TicketingApiException(status, message) : new TicketingApiException(status, message, inner);
    }

    /// <summary>A request body that isn't JSON. Called once per attempt, since a sent HttpContent can't be reused.</summary>
    private sealed record ContentFactory(Func<HttpContent> Create);

    /// <summary>True when every character is visible ASCII, the only characters an HTTP header value may safely hold.</summary>
    internal static bool IsSafeHeaderValue(string value)
    {
        foreach (char c in value)
        {
            if (c is < '!' or > '~')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Reads the body as UTF-8 JSON, refusing to buffer more than <paramref name="maxBytes"/>. A byte-order mark decides
    /// the encoding when there is one (and is removed, since JSON parsing fails on it); otherwise the declared charset
    /// does (UTF-8 when absent or unknown), as ReadAsStringAsync decided. UTF-8, nearly every response, is used as read;
    /// anything else is converted.
    /// </summary>
    private static async Task<ReadOnlyMemory<byte>> ReadBodyAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maxBytes)
        {
            throw TooLarge(maxBytes);
        }

        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream((int)(content.Headers.ContentLength ?? 0));
        byte[] chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw TooLarge(maxBytes);
            }

            buffer.Write(chunk, 0, read);
        }

        var data = new ReadOnlyMemory<byte>(buffer.GetBuffer(), 0, (int)buffer.Length);
        (Encoding? marked, int markLength) = ByteOrderMark(data.Span);
        Encoding encoding = marked ?? DeclaredEncoding(content.Headers.ContentType?.CharSet);
        data = data[markLength..];
        return encoding.CodePage == Encoding.UTF8.CodePage ? data : Encoding.UTF8.GetBytes(encoding.GetString(data.Span));
    }

    private static (Encoding? Encoding, int Length) ByteOrderMark(ReadOnlySpan<byte> b) =>
        b.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? (Encoding.UTF8, 3)
        : b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0x00, 0x00]) ? (Encoding.UTF32, 4)
        : b.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF]) ? (new UTF32Encoding(bigEndian: true, byteOrderMark: false), 4)
        : b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) ? (Encoding.Unicode, 2)
        : b.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) ? (Encoding.BigEndianUnicode, 2)
        : (null, 0);

    private static Encoding DeclaredEncoding(string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset.Trim('"', ' '));
            }
            catch (ArgumentException)
            {
                // An unknown charset name; fall back to UTF-8, the JSON default.
            }
        }

        return Encoding.UTF8;
    }

    private static TicketingApiException TooLarge(int maxBytes)
    {
        string limit = maxBytes >= 1024 * 1024 ? $"{maxBytes / (1024.0 * 1024):0.#} MB" : $"{maxBytes / 1024.0:0.#} KB";
        return new($"The Ticketing API response was too large (over {limit}). Request fewer items or use 'select' to return fewer fields.");
    }

    /// <summary>
    /// 429 means the gateway rejected the call without processing it, so it is safe to retry for any method.
    /// 502/503/504 can arrive after the backend already acted, so only idempotent methods retry on them.
    /// </summary>
    private static bool IsRetryable(HttpStatusCode status, bool idempotent) =>
        status == HttpStatusCode.TooManyRequests ||
        (idempotent && status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout);

    /// <summary>
    /// Failures that can only happen before any request bytes are sent: the name didn't resolve, the TLS handshake failed
    /// (the request is sent only over an established TLS session), or the TCP connection couldn't be made. The last is
    /// recognised by its cause as well as its category: the handler reports a failed connect as a connection error
    /// wrapping the socket's own error, whereas a connection lost after the request went out surfaces as an I/O error.
    /// Anything else, for a request that isn't safe to repeat, is an unknown outcome rather than proof nothing happened.
    /// </summary>
    internal static bool IsPreSendFailure(HttpRequestException ex) =>
        ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError ||
        (ex.HttpRequestError is HttpRequestError.ConnectionError && ex.InnerException is System.Net.Sockets.SocketException);

    /// <summary>
    /// The longest one request can take, retries included. An attempt holds an in-flight slot while it waits for a rate
    /// permit and then runs to its time limit, so one "hold" is at most a full rate-limiter queue (as many windows as the
    /// permits need to serve it) plus the time limit. Each attempt waits its turn for a slot behind a full in-flight
    /// queue (as many holds as it takes the slots to serve it) and then holds one itself; the longest honoured delay
    /// comes between attempts, holding nothing. A caller that must let a request finish on its own (after the caller's
    /// token no longer applies) bounds it by this, so it isn't cut short mid-exchange.
    /// </summary>
    internal static TimeSpan LongestRequest(TicketingOptions options)
    {
        int permits = Math.Max(1, options.RateLimitPermits);
        int slots = Math.Max(1, options.MaxConcurrentUpstreamRequests);
        int windows = (TicketingRateLimiter.QueueLimit + permits) / permits;                 // ceil((queue + 1) / permits)
        int turns = (TicketingRateLimiter.InFlightQueueLimit + slots - 1) / slots;           // ceil(queue / slots)
        TimeSpan hold = TimeSpan.FromSeconds((windows * options.RateLimitWindowSeconds) + options.RequestTimeoutSeconds);
        return MaxAttempts * (turns + 1) * hold + (MaxAttempts - 1) * MaxRetryDelay + TimeSpan.FromSeconds(5);
    }

    /// <summary><paramref name="wait"/>, or the longest a timer can wait (uint.MaxValue - 1 ms) if it is longer.</summary>
    internal static TimeSpan TimerLimit(TimeSpan wait) =>
        wait < MaxTimer ? wait : MaxTimer;

    private static readonly TimeSpan MaxTimer = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private static TimeSpan Backoff(int attempt, TimeSpan? retryAfter)
    {
        if (retryAfter is TimeSpan wait)
        {
            return wait;   // at most MaxRetryDelay: a request asked to wait longer isn't retried
        }

        double baseMs = 400 * Math.Pow(2, attempt - 1);
        return TimeSpan.FromMilliseconds(baseMs + Random.Shared.Next(0, 250));
    }

    private static string DescribeError(HttpStatusCode status, string? apiMessage)
    {
        string prefix = status switch
        {
            HttpStatusCode.Unauthorized => "The Ticketing API rejected the server's API key (401). Ask an administrator to check the key stored in Key Vault.",
            HttpStatusCode.Forbidden => "The Ticketing API refused the request (403).",
            HttpStatusCode.NotFound => "Not found (404). Check the ticket or activity ID.",
            HttpStatusCode.BadRequest => "The Ticketing API rejected the request (400).",
            HttpStatusCode.TooManyRequests => "The Ticketing API rate limit was hit (429). Wait a minute and retry.",
            _ => $"The Ticketing API returned HTTP {(int)status}.",
        };

        return string.IsNullOrWhiteSpace(apiMessage) ? prefix : $"{prefix} API message: {apiMessage}";
    }

    /// <summary>
    /// The API's own error message, as passed on to the agent: nothing checks what the vendor puts in it, so the API key
    /// (plain or URL-escaped, in case the message quotes the request URL) is replaced, control characters are dropped,
    /// and it is cut to <see cref="MaxApiMessageLength"/> characters (a response may be megabytes).
    /// </summary>
    internal string? CleanApiMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        if (!string.IsNullOrEmpty(_options.ApiKey))
        {
            message = message.Replace(_options.ApiKey, "[API key]", StringComparison.Ordinal)
                .Replace(Uri.EscapeDataString(_options.ApiKey), "[API key]", StringComparison.OrdinalIgnoreCase);
        }

        message = new string(message.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (message.Length <= MaxApiMessageLength)
        {
            return message;
        }

        int cut = char.IsHighSurrogate(message[MaxApiMessageLength - 1]) ? MaxApiMessageLength - 1 : MaxApiMessageLength;
        return message[..cut] + "...";
    }

    internal const int MaxApiMessageLength = 500;

    private static string? ExtractMessage(ReadOnlySpan<byte> payload)
    {
        try
        {
            ErrorResponse? e = JsonSerializer.Deserialize<ErrorResponse>(payload, JsonOptions);
            return e?.Message;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The response's top-level error flag and message, whatever else it holds. Read into a two-field type, so the rest
    /// of the document is skipped rather than built into a second full copy; the fields are kept as JSON values, so an
    /// unexpected type in one can't hide the other. Null when the response isn't an object.
    /// </summary>
    private static ErrorFlagFields? ErrorFlag(ReadOnlySpan<byte> payload)
    {
        try
        {
            return JsonSerializer.Deserialize<ErrorFlagFields>(payload, JsonOptions);
        }
        catch (JsonException)
        {
            return null; // not an object: no flag to report
        }
    }

    private sealed record ErrorFlagFields(
        [property: System.Text.Json.Serialization.JsonPropertyName("error")] JsonElement? Error,
        [property: System.Text.Json.Serialization.JsonPropertyName("message")] JsonElement? Message);
}
