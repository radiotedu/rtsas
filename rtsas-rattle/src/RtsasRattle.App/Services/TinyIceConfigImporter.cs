using System.Text.Json;
using RtsasRattle.Models;

namespace RtsasRattle.Services;

public sealed class TinyIceImportResult
{
    public int Port { get; set; } = 11154;
    public string Hostname { get; set; } = "127.0.0.1";
    public string AdminUser { get; set; } = "radiotedu";
    public List<StreamChannel> Channels { get; } = new();
    public List<string> TrustedProxies { get; } = new();
    public string Error { get; set; } = string.Empty;
    public int TotalMountsCount => Channels.Count;
}

public static class TinyIceConfigImporter
{
    public static TinyIceImportResult ImportFromTinyIceJson(string jsonContent, RattleDecisions rattle, string defaultHost = "127.0.0.1")
    {
        var result = new TinyIceImportResult();
        if (string.IsNullOrWhiteSpace(jsonContent))
        {
            result.Error = "The TinyIce configuration is empty.";
            return result;
        }
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            var root = doc.RootElement;
            if (root.TryGetProperty("port", out var portProp))
            {
                if (portProp.ValueKind == JsonValueKind.Number && portProp.TryGetInt32(out var number))
                    result.Port = number;
                else if (portProp.ValueKind == JsonValueKind.String && int.TryParse(portProp.GetString(), out var parsed))
                    result.Port = parsed;
            }
            if (root.TryGetProperty("hostname", out var hostProp) && hostProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(hostProp.GetString()))
                result.Hostname = hostProp.GetString()!;
            if (root.TryGetProperty("admin_user", out var adminProp) && adminProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(adminProp.GetString()))
                result.AdminUser = adminProp.GetString()!;
            if (root.TryGetProperty("trusted_proxies", out var proxiesProp) && proxiesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in proxiesProp.EnumerateArray())
                {
                    var proxy = item.GetString();
                    if (!string.IsNullOrWhiteSpace(proxy))
                        result.TrustedProxies.Add(proxy.Trim());
                }
            }

            var mountNames = new List<string>();
            if (root.TryGetProperty("mounts", out var mountsProp))
            {
                if (mountsProp.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in mountsProp.EnumerateObject())
                        mountNames.Add(prop.Name.Trim());
                }
                else if (mountsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in mountsProp.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                            mountNames.Add((item.GetString() ?? string.Empty).Trim());
                    }
                }
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawMount in mountNames)
            {
                if (string.IsNullOrWhiteSpace(rawMount))
                    continue;
                string mountPath;
                string friendlyName;
                try
                {
                    mountPath = rattle.NormalizeMount(rawMount);
                    friendlyName = rattle.TinyIceName(mountPath);
                }
                catch
                {
                    mountPath = rawMount.StartsWith('/') ? rawMount : "/" + rawMount;
                    friendlyName = RattleReference.TinyIceName(mountPath);
                }
                if (!seen.Add(mountPath))
                    continue;
                result.Channels.Add(new StreamChannel
                {
                    Id = Guid.NewGuid(),
                    Name = friendlyName,
                    Host = defaultHost,
                    Port = result.Port,
                    MountPath = mountPath,
                    ServerType = ServerType.Auto,
                    UseDefaultPassword = true,
                    CustomPassword = string.Empty,
                    Enabled = true,
                    CreatedAt = DateTime.UtcNow
                });
            }
            result.Channels.Sort((a, b) => string.Compare(a.MountPath, b.MountPath, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            result.Error = $"Invalid TinyIce configuration: {ex.Message}";
        }
        return result;
    }
}
