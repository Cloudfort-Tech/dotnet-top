using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Cloudfort.Top;

namespace Cloudfort.Top.Tests;

/// <summary>
/// A stubbed transport: answers from a queue and keeps every request, so route maps, headers and
/// bodies are asserted without a server. The last answer repeats, which is what makes a polling
/// test readable.
/// </summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _answers = new();
    private readonly List<(string Suffix, Func<HttpRequestMessage, HttpResponseMessage> Answer)> _routes = [];
    private Func<HttpRequestMessage, HttpResponseMessage>? _last;

    public List<HttpRequestMessage> Requests { get; } = [];
    public List<string> Bodies { get; } = [];
    public List<string> Urls { get; } = [];

    public FakeHandler Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        Answer(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });

    public FakeHandler Text(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        Answer(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(text, Encoding.UTF8, "text/plain"),
        });

    public FakeHandler Status(HttpStatusCode status, string json = "{}") => Json(json, status);

    public FakeHandler Fail(string message = "connection refused") =>
        Answer(_ => throw new HttpRequestException(message));

    /// <summary>Answer as if the request never came back: the client's own deadline fired.</summary>
    public FakeHandler Hang() => Answer(_ => throw new TaskCanceledException("the request was cancelled"));

    public FakeHandler Answer(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        _answers.Enqueue(answer);
        _last = answer;

        return this;
    }

    /// <summary>
    /// A standing answer for any url ending in <paramref name="suffix"/>, checked before the queue.
    /// For the request a polling loop makes last, like a leave that the service refuses.
    /// </summary>
    public FakeHandler On(string suffix, Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        _routes.Add((suffix, answer));

        return this;
    }

    public FakeHandler FailsOn(string suffix, string message = "connection reset") =>
        On(suffix, _ => throw new HttpRequestException(message));

    public string PathOf(int index) => new Uri(Urls[index]).AbsolutePath;

    public string QueryOf(int index) => new Uri(Urls[index]).Query.TrimStart('?');

    public int CountOf(string suffix) => Urls.Count(u => u.Contains(suffix));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        Urls.Add(request.RequestUri!.ToString());
        Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));

        var route = _routes.Find(r => Urls[^1].EndsWith(r.Suffix));
        var answer = route.Answer ?? (_answers.Count > 0 ? _answers.Dequeue() : _last);
        if (answer is null)
        {
            throw new InvalidOperationException("FakeHandler has no queued answer left");
        }

        return answer(request);
    }
}

internal static class Fixture
{
    /// <summary>The token the Go verifier accepts, used by every SDK's parity test.</summary>
    internal const string Secret = "parity-secret-0123456789abcdef";

    internal const string Golden = "tp1.piole.uid-alice.write.1779267600.x1YZhgVbK_v4kuachu_S5P8Ew_BQolKEbKjj57QTkHw";

    internal const string BaseUrl = "https://top.test";

    internal static TopClient Client(FakeHandler handler, string? credential = "game-key", string? playerId = null) =>
        new(BaseUrl, "piole", credential, playerId: playerId, handler: handler);

    /// <summary>The signed part of a token, for a known clock.</summary>
    internal static string TokenBody(string game, string playerId, string scope, long expires) =>
        $"tp1.{game}.{playerId}.{scope}.{expires}";

    internal static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();
}
