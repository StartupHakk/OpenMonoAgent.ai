namespace OpenMono.Llm;

/// <summary>
/// An HTTP error the client must not retry (a 4xx other than 408/429): the same request
/// would be rejected again. Carries the status code and a bounded copy of the body.
/// </summary>
public sealed class NonRetryableHttpException : HttpRequestException
{
    public string Body { get; }

    public NonRetryableHttpException(int statusCode, string? body)
        : base($"Response status code does not indicate success: {statusCode} ({(System.Net.HttpStatusCode)statusCode}). " +
               Bounded(body), inner: null, (System.Net.HttpStatusCode)statusCode)
    {
        Body = Bounded(body);
    }

    private static string Bounded(string? body)
        => string.IsNullOrEmpty(body) ? "" : body.Length <= 500 ? body : body[..500] + "…";
}
