using System.Net;
using System.Text;
using CodingAgent.Infrastructure.Telemetry;

namespace CodingAgent.Web.TestUtilities;

/// <summary>One request the fake webhook received. Marked = it carried NotificationHttp.Marker.</summary>
public sealed record RecordedNotificationRequest(HttpMethod Method, Uri Uri, string Body, bool Marked, DateTimeOffset At);

/// <summary>
/// What the fake webhook received and how it answers. Thread-safe. One log per test host; every
/// RecordingNotificationHandler instance of that host writes into it.
/// </summary>
public sealed class NotificationRequestLog(TimeProvider? time = null)
{
    private readonly object _gate = new();
    private readonly List<RecordedNotificationRequest> _requests = [];
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>A copy of the requests so far, in arrival order (taken under the lock).</summary>
    public IReadOnlyList<RecordedNotificationRequest> Requests
    {
        get
        {
            lock (_gate)
                return _requests.ToArray();
        }
    }

    /// <summary>The answer when <see cref="Responder"/> is null. Default 200.</summary>
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

    /// <summary>The JSON body of that answer. Default "{}".</summary>
    public string ResponseBody { get; set; } = "{}";

    /// <summary>Optional: builds the answer from the request and its 1-based call number; wins over Status/ResponseBody.</summary>
    public Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>>? Responder { get; set; }

    /// <summary>Records the request (time from the TimeProvider, default TimeProvider.System) and returns its 1-based call number.</summary>
    public int Add(HttpRequestMessage request, string body)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            _requests.Add(new RecordedNotificationRequest(
                request.Method,
                request.RequestUri ?? new Uri("http://localhost"),
                body,
                NotificationHttp.IsMarked(request),
                _time.GetUtcNow()));
            return _requests.Count;
        }
    }

    /// <summary>Forgets the requests and resets the answer to 200 "{}" with no Responder.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _requests.Clear();
            Status = HttpStatusCode.OK;
            ResponseBody = "{}";
            Responder = null;
        }
    }
}

/// <summary>
/// Primary handler for the "Notifications" HttpClient in tests: records the request and answers from the log; never
/// calls out. Create a new instance each time the handler is built (IHttpClientFactory disposes expired primary
/// handlers); all instances share one log.
/// </summary>
public sealed class RecordingNotificationHandler(NotificationRequestLog log) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var call = log.Add(request, body);
        var responder = log.Responder;
        if (responder is not null)
            return await responder(request, call, cancellationToken);
        return new HttpResponseMessage(log.Status)
        {
            Content = new StringContent(log.ResponseBody, Encoding.UTF8, "application/json"),
        };
    }
}
