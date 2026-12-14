using System.Text;
using System.Text.Json;

namespace IcecastStreamMonitor.Services;

/// <summary>
/// Dispatches asynchronous outbound webhooks (e.g. to Discord, Slack, Telegram, or automation services)
/// when station broadcast events occur.
/// </summary>
public class WebhookService
{
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly Func<string> _getUrlFunc;

    public WebhookService(Func<string> getUrlFunc)
    {
        _getUrlFunc = getUrlFunc;
    }

    /// <summary>
    /// Sends a non-blocking webhook notification payload to the configured endpoint.
    /// </summary>
    public void DispatchEvent(string eventType, object data)
    {
        var url = _getUrlFunc?.Invoke();
        if (string.IsNullOrWhiteSpace(url)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var payload = new
                {
                    @event = eventType,
                    timestamp = DateTime.UtcNow.ToString("o"),
                    server = "RTSAS",
                    data
                };

                var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = false
                });

                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                await HttpClient.PostAsync(url, content);
            }
            catch
            {
                // Silently ignore webhook transmission errors to keep audio broadcasting uninterrupted
            }
        });
    }
}
