using System.Net.Http.Json;

namespace SmartFactory.Analyzer;

public interface IAlertNotifier
{
    Task SendAsync(Alert alert, CancellationToken ct);
}

public sealed class LogNotifier(ILogger<LogNotifier> logger) : IAlertNotifier
{
    public Task SendAsync(Alert alert, CancellationToken ct)
    {
        logger.LogWarning("ALERT {Message}", alert.Message);
        return Task.CompletedTask;
    }
}

public sealed class LineOptions
{
    public const string SectionName = "Line";
    public string? ChannelAccessToken { get; init; }
    /// <summary>User, group or room id that receives the push message.</summary>
    public string? To { get; init; }
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ChannelAccessToken) && !string.IsNullOrWhiteSpace(To);
}

/// <summary>LINE Messaging API push. A failed push is logged, never thrown: alerts are already in the DB.</summary>
public sealed class LineNotifier(HttpClient http, LineOptions options, ILogger<LineNotifier> logger) : IAlertNotifier
{
    public async Task SendAsync(Alert alert, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.line.me/v2/bot/message/push")
        {
            Content = JsonContent.Create(new { to = options.To, messages = new[] { new { type = "text", text = alert.Message } } }),
        };
        request.Headers.Authorization = new("Bearer", options.ChannelAccessToken);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                logger.LogError("LINE push failed: {Status}", (int)response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("LINE push failed: {Message}", ex.Message);
        }
    }
}
