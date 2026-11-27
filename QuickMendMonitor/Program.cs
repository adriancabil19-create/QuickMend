using System.Globalization;
using System.Net;

var builder = WebApplication.CreateBuilder(args);

var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port))
{
    if (!int.TryParse(port, out var parsedPort) || parsedPort is < 1 or > 65535)
        throw new InvalidOperationException("The PORT environment variable must be a valid TCP port.");
    builder.WebHost.UseUrls($"http://0.0.0.0:{parsedPort}");
}

var apiBaseUrl = builder.Configuration["QuickMend:ApiBaseUrl"];
if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var apiBaseUri) ||
    (apiBaseUri.Scheme != Uri.UriSchemeHttp && apiBaseUri.Scheme != Uri.UriSchemeHttps) ||
    !string.IsNullOrEmpty(apiBaseUri.UserInfo))
    throw new InvalidOperationException("Configure QuickMend:ApiBaseUrl with the account service's HTTP(S) URL.");

builder.Services.AddHttpClient("QuickMendApi", client =>
{
    client.BaseAddress = new Uri(apiBaseUri.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(10);
});

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/live-queue", async (
    HttpContext context,
    string? date,
    IHttpClientFactory clientFactory,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _))
        return Results.BadRequest(new { error = "Date must use the yyyy-MM-dd format." });

    context.Response.Headers["Cache-Control"] = "no-store";
    try
    {
        using var response = await clientFactory.CreateClient("QuickMendApi")
            .GetAsync($"api/queue/monitor?date={WebUtility.UrlEncode(date)}", cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";
        return Results.Content(content, contentType, statusCode: (int)response.StatusCode);
    }
    catch (HttpRequestException exception)
    {
        logger.LogError(exception, "Could not reach the QuickMend queue API.");
        return Results.Problem("The queue service is temporarily unavailable.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

app.Run();
