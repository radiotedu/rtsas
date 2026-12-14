#if WINDOWS_FORMS
using IcecastStreamMonitor.Forms;

namespace IcecastStreamMonitor;

static class Program
{
    /// <summary>
    ///  The main entry point for the application.
    /// </summary>
    [STAThread]
    static void Main()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                MessageBox.Show(
                    $"An unexpected fatal error occurred:\n\n{ex.Message}\n\nStack Trace:\n{ex.StackTrace}",
                    "Fatal Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        };

        Application.ThreadException += (sender, args) =>
        {
            MessageBox.Show(
                $"An error occurred:\n\n{args.Exception.Message}",
                "Stream Monitor Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        };

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }    
}
#else
using IcecastStreamMonitor.Models;
using IcecastStreamMonitor.Services;
using IcecastStreamMonitor.Services.Streaming;

namespace IcecastStreamMonitor;

static class Program
{
    static async Task Main(string[] args)
    {
        Console.WriteLine("==================================================");
        Console.WriteLine("  RADIOTEDU Stream Audio Server (Headless Mode)");
        Console.WriteLine("==================================================");

        var configService = new ConfigStorageService();
        var settings = configService.LoadSettings();

        var audioServer = new AudioStreamServer
        {
            ReconnectGracePeriodSeconds = settings.ReconnectGracePeriodSeconds,
            DeadAirDetectionEnabled = settings.DeadAirDetectionEnabled,
            DeadAirTimeoutSeconds = settings.DeadAirTimeoutSeconds,
            DefaultSourcePassword = settings.DefaultSourcePassword,
            AdminPassword = settings.MasterAdminPassword,
            WebhookService = new WebhookService(() => settings.WebhookUrl)
        };

        audioServer.SetTrustedProxies(settings.TrustedProxies);

        if (settings.Channels != null)
        {
            foreach (var ch in settings.Channels)
            {
                var password = ch.UseDefaultPassword ? settings.DefaultSourcePassword : ch.CustomPassword;
                audioServer.EnsureMount(ch.MountPath, password, ch.Enabled);
            }
        }

        audioServer.OnSourceConnected += (mount, ip) =>
        {
            Console.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [SOURCE CONNECTED] Mount: {mount} from IP: {ip}");
        };

        audioServer.OnSourceDisconnected += (mount) =>
        {
            Console.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [SOURCE DISCONNECTED] Mount: {mount}");
        };

        audioServer.OnClientConnected += (mount, ip) =>
        {
            Console.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [LISTENER CONNECTED] Mount: {mount} from IP: {ip}");
        };

        audioServer.OnClientDisconnected += (mount, ip) =>
        {
            Console.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [LISTENER DISCONNECTED] Mount: {mount} from IP: {ip}");
        };

        if (settings.StreamingServerEnabled)
        {
            audioServer.Start(settings.StreamingServerPort);
            Console.WriteLine($"Audio Stream Server listening on port {settings.StreamingServerPort}...");
        }

        RemoteApiService? remoteApi = null;
        if (settings.RemoteServerEnabled)
        {
            try
            {
                var statusCache = new Dictionary<Guid, StreamStatus>();
                var historyService = new StreamHistoryService();
                var monitorService = new StreamMonitorService { LocalServer = audioServer };
                var auditLogService = new AuditLogService();

                remoteApi = new RemoteApiService(
                    settings,
                    () => statusCache,
                    () => Task.CompletedTask,
                    historyService,
                    monitorService,
                    auditLogService,
                    () => configService.SaveSettings(settings));

                remoteApi.Start();
                Console.WriteLine($"Remote API server listening on port {settings.RemoteServerPort}...");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WARNING] Failed to start Remote API server: {ex.Message}");
            }
        }

        Console.WriteLine("Press Ctrl+C to shut down.");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (sender, eventArgs) =>
        {
            eventArgs.Cancel = true;
            Console.WriteLine("\nShutting down server...");
            cts.Cancel();
        };

        try
        {
            await Task.Delay(Timeout.Infinite, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            remoteApi?.Dispose();
            audioServer.Stop();
            Console.WriteLine("Server stopped cleanly.");
        }
    }
}
#endif
