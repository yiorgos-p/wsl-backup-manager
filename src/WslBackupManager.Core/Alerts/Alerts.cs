using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace WslBackupManager.Core.Alerts;

public enum AlertKind
{
    /// <summary>POSTs a JSON report to any URL.</summary>
    Webhook,

    /// <summary>POSTs the summary to an ntfy topic URL (ntfy.sh or your own server), as a phone or desktop notification.</summary>
    Ntfy,

    /// <summary>Pings a Healthchecks-style URL: /start when the run begins, then the URL itself on success or /fail on failure.</summary>
    Healthchecks,
}

/// <summary>Somewhere a schedule reports to.</summary>
public sealed record AlertTarget
{
    public AlertKind Kind { get; init; }

    public required string Url { get; init; }

    /// <summary>
    /// Also report runs that worked, not only failures. Healthchecks always gets every run: a missing ping is how it
    /// notices the backups stopped.
    /// </summary>
    public bool OnSuccess { get; init; }

    /// <summary>An ntfy access token or a webhook's bearer token, sent as "Authorization: Bearer". Optional.</summary>
    public string? Token { get; init; }

    public bool WantsSuccess => OnSuccess || Kind == AlertKind.Healthchecks;

    /// <summary>Returns a user-facing error, or null when it can be saved.</summary>
    public string? Validate() =>
        Uri.TryCreate(Url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? null
            : $"'{Url}' isn't a web address (http:// or https://).";

    public override string ToString() => $"{Kind} {Url}";

    /// <summary>
    /// Where it goes without the parts that act as secrets (an ntfy topic, a Healthchecks check's id): for messages
    /// and the history.
    /// </summary>
    public string Where => Uri.TryCreate(Url?.Trim(), UriKind.Absolute, out var uri) ? $"{Kind.ToString().ToLowerInvariant()} at {uri.Host}" : Kind.ToString().ToLowerInvariant();
}

/// <summary>What a run did, as it's reported.</summary>
public sealed record RunReport
{
    public required string Schedule { get; init; }
    public required bool Success { get; init; }
    public int ExitCode { get; init; }

    /// <summary>A line or a few: "2 backed up, 1 failed: Ubuntu: ...".</summary>
    public required string Summary { get; init; }

    public DateTimeOffset Started { get; init; }
    public DateTimeOffset Finished { get; init; }
    public string Machine { get; init; } = Environment.MachineName;

    /// <summary>Pairs Healthchecks' start and finish pings, so it can show how long the run took.</summary>
    public Guid RunId { get; init; } = Guid.NewGuid();
}

/// <summary>Sends run reports. Never throws for a target that doesn't answer: it returns what went wrong instead.</summary>
public sealed class AlertSender(HttpClient? http = null)
{
    private static readonly Lazy<HttpClient> Shared = new(() => new HttpClient { Timeout = TimeSpan.FromSeconds(20) });

    private HttpClient Http => http ?? Shared.Value;

    /// <summary>When a run begins: Healthchecks' /start ping, so it can time the run and notice one that never ends.</summary>
    public async Task<IReadOnlyList<string>> StartAsync(IEnumerable<AlertTarget> targets, RunReport run, CancellationToken cancellationToken = default)
    {
        var problems = new List<string>();
        foreach (var target in targets.Where(t => t.Kind == AlertKind.Healthchecks))
            await TryAsync(target, () => SendAsync(Request(HttpMethod.Post, Ping(target.Url, "start", run.RunId), target, null), cancellationToken), problems);
        return problems;
    }

    /// <summary>When a run ends: to every target for a failure, and to those that want successes for a success.</summary>
    public async Task<IReadOnlyList<string>> FinishAsync(IEnumerable<AlertTarget> targets, RunReport run, CancellationToken cancellationToken = default)
    {
        var problems = new List<string>();
        foreach (var target in targets.Where(t => !run.Success || t.WantsSuccess))
            await TryAsync(target, () => SendAsync(Build(target, run), cancellationToken), problems);
        return problems;
    }

    /// <summary>A test report to one target, marked as a test. Returns the problem, or null when it was accepted.</summary>
    public async Task<string?> TestAsync(AlertTarget target, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var test = new RunReport
        {
            Schedule = "test",
            Success = true,
            Summary = $"A test from {WbmInfo.ProductName} on {Environment.MachineName}. Nothing was backed up.",
            Started = now,
            Finished = now,
        };
        var problems = new List<string>();
        await TryAsync(target, () => SendAsync(Build(target, test), cancellationToken), problems);
        return problems.FirstOrDefault();
    }

    /// <summary>The request a target gets for <paramref name="run"/>.</summary>
    public static HttpRequestMessage Build(AlertTarget target, RunReport run)
    {
        var title = $"{WbmInfo.ProductName}: {run.Schedule} {(run.Success ? "worked" : "failed")}";
        switch (target.Kind)
        {
            case AlertKind.Ntfy:
            {
                var request = Request(HttpMethod.Post, target.Url, target, new StringContent(Truncate(run.Summary, 3500), Encoding.UTF8, "text/plain"));
                // ntfy's headers (docs.ntfy.sh/publish): Title, Priority 1-5, Tags (emoji short codes).
                request.Headers.TryAddWithoutValidation("Title", title);
                request.Headers.TryAddWithoutValidation("Priority", run.Success ? "3" : "4");
                request.Headers.TryAddWithoutValidation("Tags", run.Success ? "white_check_mark" : "warning");
                return request;
            }
            case AlertKind.Healthchecks:
                // healthchecks.io/docs/http_api: the URL itself is success, /fail failure; POST bodies are kept (100 kB).
                return Request(HttpMethod.Post, Ping(target.Url, run.Success ? null : "fail", run.RunId), target,
                    new StringContent(Truncate(run.Summary, 90_000), Encoding.UTF8, "text/plain"));
            default:
            {
                var body = JsonSerializer.Serialize(new
                {
                    tool = WbmInfo.ProductName,
                    version = WbmInfo.Version,
                    machine = run.Machine,
                    schedule = run.Schedule,
                    success = run.Success,
                    exitCode = run.ExitCode,
                    summary = run.Summary,
                    started = run.Started,
                    finished = run.Finished,
                    title,
                });
                return Request(HttpMethod.Post, target.Url, target, new StringContent(body, Encoding.UTF8, "application/json"));
            }
        }
    }

    /// <summary>The ping URL with /start or /fail added to its path and the run id to its query, whatever query it has already (?create=1).</summary>
    internal static string Ping(string url, string? suffix, Guid runId)
    {
        var builder = new UriBuilder(url);
        builder.Path = builder.Path.TrimEnd('/') + (suffix is null ? "" : "/" + suffix);
        var query = builder.Query.TrimStart('?');
        builder.Query = (query.Length > 0 ? query + "&" : "") + "rid=" + runId.ToString("D");
        return builder.Uri.AbsoluteUri;
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, AlertTarget target, HttpContent? content)
    {
        var request = new HttpRequestMessage(method, url.Trim()) { Content = content };
        if (!string.IsNullOrWhiteSpace(target.Token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Token.Trim());
        return request;
    }

    private async Task SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        using (var response = await Http.SendAsync(request, cancellationToken))
        {
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"it answered {(int)response.StatusCode} {response.ReasonPhrase}");
        }
    }

    private static async Task TryAsync(AlertTarget target, Func<Task> send, List<string> problems)
    {
        try
        {
            await send();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            problems.Add($"{target.Where}: {(ex is TaskCanceledException ? "no answer in time" : ex.Message)}");
        }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
