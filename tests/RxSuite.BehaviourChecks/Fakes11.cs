using System.Net;
using System.Text;

// A stand-in for Meta's and SMS Misr's servers: records every request the adapters make and answers
// with whatever the check queued, so the real adapter code runs without the internet.
sealed class FakeHttp : HttpMessageHandler
{
    public sealed record Call(HttpMethod Method, Uri Uri, string? Authorization, string? ContentType, string Body);

    public List<Call> Calls = new();
    public Queue<(HttpStatusCode Status, string Body, string ContentType)> Answers = new();

    public FakeHttp Answer(HttpStatusCode status, string body, string contentType = "application/json")
    {
        Answers.Enqueue((status, body, contentType));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
        Calls.Add(new Call(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(),
            request.Content?.Headers.ContentType?.MediaType, body));
        var (status, text, type) = Answers.Count > 0 ? Answers.Dequeue() : (HttpStatusCode.OK, "{}", "application/json");
        return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, type) };
    }
}
