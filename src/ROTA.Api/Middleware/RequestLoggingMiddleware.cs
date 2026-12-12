namespace ROTA.Api.Middleware;

// Logs method, path, status code, and duration.
// SECURITY: never logs Authorization headers, passwords, or JWT payloads.
public class RequestLoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<RequestLoggingMiddleware> _logger;

    public RequestLoggingMiddleware(RequestDelegate next, ILogger<RequestLoggingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var start = DateTime.UtcNow;
        await _next(context);
        var duration = DateTime.UtcNow - start;

        // Method and path come from the client: strip line breaks so a request can't forge log lines.
        _logger.LogInformation("{Method} {Path} {StatusCode} {DurationMs}ms",
            OneLine(context.Request.Method),
            OneLine(context.Request.Path.Value),
            context.Response.StatusCode,
            duration.TotalMilliseconds);
    }

    private static string OneLine(string? value)
        => (value ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);
}
