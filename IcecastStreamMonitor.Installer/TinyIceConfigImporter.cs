using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace IcecastStreamMonitor.Installer;

public class TinyIceImportResult
{
    public int Port { get; set; } = 11154;
    public string Hostname { get; set; } = "127.0.0.1";
    public string AdminUser { get; set; } = "radiotedu";
    public List<ImportedMount> Mounts { get; set; } = new();
    public List<string> TrustedProxies { get; set; } = new();
    public int TotalMountsCount => Mounts.Count;
}

public class ImportedMount
{
    public string Name { get; set; } = string.Empty;
    public string MountPath { get; set; } = string.Empty;
}

public static class TinyIceConfigImporter
{
    public static TinyIceImportResult ImportFromTinyIceJson(string jsonContent)
    {
        var result = new TinyIceImportResult();
        if (string.IsNullOrWhiteSpace(jsonContent))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            var root = doc.RootElement;

            // 1. Port
            if (root.TryGetProperty("port", out var portProp))
            {
                if (portProp.ValueKind == JsonValueKind.Number && portProp.TryGetInt32(out var pNum))
                {
                    result.Port = pNum;
                }
                else if (portProp.ValueKind == JsonValueKind.String && int.TryParse(portProp.GetString(), out var pStr))
                {
                    result.Port = pStr;
                }
            }

            // 2. Hostname
            if (root.TryGetProperty("hostname", out var hostProp) && !string.IsNullOrWhiteSpace(hostProp.GetString()))
            {
                result.Hostname = hostProp.GetString()!;
            }

            // 3. Admin User
            if (root.TryGetProperty("admin_user", out var adminProp) && !string.IsNullOrWhiteSpace(adminProp.GetString()))
            {
                result.AdminUser = adminProp.GetString()!;
            }

            // 4. Trusted Proxies
            if (root.TryGetProperty("trusted_proxies", out var proxiesProp) && proxiesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in proxiesProp.EnumerateArray())
                {
                    var proxy = item.GetString();
                    if (!string.IsNullOrWhiteSpace(proxy))
                    {
                        result.TrustedProxies.Add(proxy.Trim());
                    }
                }
            }

            // 5. Mounts
            if (root.TryGetProperty("mounts", out var mountsProp) && mountsProp.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in mountsProp.EnumerateObject())
                {
                    var rawMount = prop.Name.Trim();
                    if (string.IsNullOrEmpty(rawMount)) continue;

                    var mountPath = rawMount.StartsWith('/') ? rawMount : "/" + rawMount;
                    var friendlyName = FormatFriendlyChannelName(mountPath);

                    result.Mounts.Add(new ImportedMount
                    {
                        Name = friendlyName,
                        MountPath = mountPath
                    });
                }
            }

            // Sort alphabetically by mount path
            result.Mounts = result.Mounts.OrderBy(m => m.MountPath).ToList();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error parsing TinyIce config: {ex.Message}");
        }

        return result;
    }

    [DllImport("services_tinyiceconfigimporter_rs", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rust_anything_call(byte[] name, byte[] args);

    [DllImport("services_tinyiceconfigimporter_rs", CallingConvention = CallingConvention.Cdecl)]
    private static extern void rust_anything_free(IntPtr ptr);

    private static byte[] ToNullTerminatedUtf8(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Array.Resize(ref bytes, bytes.Length + 1);
        return bytes;
    }

    /// <summary>
    /// Delegates to the gated Rust library (`services-tinyiceconfigimporter-rs`).
    /// </summary>
    public static string FormatFriendlyChannelName(string mountPath)
    {
        var argsJson = JsonSerializer.Serialize(new[] { mountPath });
        var ptr = rust_anything_call(ToNullTerminatedUtf8("FormatFriendlyChannelName"), ToNullTerminatedUtf8(argsJson));
        if (ptr == IntPtr.Zero)
            throw new InvalidOperationException("services_tinyiceconfigimporter_rs returned null pointer.");

        string responseJson;
        try
        {
            responseJson = Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
        }
        finally
        {
            rust_anything_free(ptr);
        }

        using var doc = JsonDocument.Parse(responseJson);
        var root = doc.RootElement;
        if (root.TryGetProperty("ok", out var ok))
            return ok.GetString() ?? "Main Stream";
        if (root.TryGetProperty("panic", out var panic))
            throw new InvalidOperationException($"Rust panic: {panic.GetString()}");
        if (root.TryGetProperty("error", out var err))
            throw new InvalidOperationException(err.GetString() ?? "Unknown Rust error");

        throw new InvalidOperationException("Unexpected response from services_tinyiceconfigimporter_rs.");
    }
}
