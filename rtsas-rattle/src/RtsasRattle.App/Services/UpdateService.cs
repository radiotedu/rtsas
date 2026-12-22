using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using RtsasRattle.Models;

namespace RtsasRattle.Services;

public sealed class UpdateService
{
    private readonly HttpClient _httpClient;
    private readonly string _gitHubRepo;

    public string CurrentVersion { get; }

    public UpdateService(string gitHubRepo = "radiotedu/rtsas", HttpClient? httpClient = null)
    {
        _gitHubRepo = gitHubRepo;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RTSAS-Rattle", "1.0.0"));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.v3+json"));
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        CurrentVersion = version != null ? $"{version.Major}.{version.Minor}.{version.Build}" : "1.0.0";
    }

    public async Task<UpdateInfo> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var result = new UpdateInfo { CurrentVersion = CurrentVersion, LatestVersion = CurrentVersion };
        try
        {
            var url = $"https://api.github.com/repos/{_gitHubRepo}/releases/latest";
            using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                result.ErrorMessage = "No public upstream GitHub releases were found yet.";
                return result;
            }
            if (!response.IsSuccessStatusCode)
            {
                result.ErrorMessage = $"GitHub API returned HTTP {(int)response.StatusCode}: {response.ReasonPhrase}";
                return result;
            }
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tagName = root.TryGetProperty("tag_name", out var tag) ? tag.GetString() ?? string.Empty : string.Empty;
            result.ReleaseNotes = root.TryGetProperty("body", out var body) ? body.GetString() ?? string.Empty : string.Empty;
            if (root.TryGetProperty("published_at", out var published) && DateTime.TryParse(published.GetString(), out var date))
                result.PublishedAt = date;
            result.DownloadUrl = root.TryGetProperty("html_url", out var html) ? html.GetString() ?? string.Empty : string.Empty;
            var latest = tagName.TrimStart('v', 'V').Trim();
            result.LatestVersion = latest.Length > 0 ? latest : CurrentVersion;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                    var downloadUrl = asset.TryGetProperty("browser_download_url", out var d) ? d.GetString() ?? string.Empty : string.Empty;
                    if (downloadUrl.Length > 0 && (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                    {
                        result.DownloadUrl = downloadUrl;
                        break;
                    }
                }
            }
            result.IsUpdateAvailable = IsNewerVersion(CurrentVersion, result.LatestVersion);
            return result;
        }
        catch (Exception ex)
        {
            result.ErrorMessage = ex.Message;
            return result;
        }
    }

    public static bool IsNewerVersion(string currentVersion, string latestVersion)
    {
        if (string.IsNullOrWhiteSpace(latestVersion))
            return false;
        return Version.TryParse(currentVersion, out var current) &&
               Version.TryParse(latestVersion, out var latest) &&
               latest > current;
    }

    public static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { }
    }
}
