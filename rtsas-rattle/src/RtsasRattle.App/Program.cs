using System.Text;
using RtsasRattle.Services;

namespace RtsasRattle;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var dataDirectory = ParseOption(args, "--data-dir");
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => HandleUiException(e.Exception, dataDirectory);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                WriteCrashLog(ex, dataDirectory);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteCrashLog(e.Exception, dataDirectory);
            e.SetObserved();
        };
        ApplicationConfiguration.Initialize();

        if (args.Any(a => a.Equals("--remote", StringComparison.OrdinalIgnoreCase)))
        {
            using var login = new RemoteLoginForm();
            Application.Run(login);
            if (login.DialogResult == DialogResult.OK && login.Client != null && login.Session != null)
            {
                login.TransferClient();
                using var remote = new RemoteMainForm(login.Client, login.Session);
                Application.Run(remote);
            }
            return;
        }

        AppServices? services = null;
        try
        {
            services = new AppServices(dataDirectory);
            using var form = new MainForm(services);
            Application.Run(form);
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex, dataDirectory);
            MessageBox.Show(
                "RTSAS Rattle Edition could not start.\n\n" + ex.Message +
                "\n\nA crash log was written to the data folder.",
                "RTSAS Rattle Edition", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            services?.Dispose();
        }
    }

    private static string? ParseOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static string GetDataDirectory(string? dataDirectory) =>
        string.IsNullOrWhiteSpace(dataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RTSAS-Rattle")
            : dataDirectory;

    private static void HandleUiException(Exception exception, string? dataDirectory)
    {
        WriteCrashLog(exception, dataDirectory);
        try
        {
            MessageBox.Show(
                "An unexpected interface error occurred, but the servers were kept running.\n\n" +
                exception.Message + "\n\nThe error was written to crash.log.",
                "RTSAS Rattle Edition", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch { }
    }

    private static void WriteCrashLog(Exception exception, string? dataDirectory)
    {
        try
        {
            var directory = GetDataDirectory(dataDirectory);
            Directory.CreateDirectory(directory);
            var text = new StringBuilder();
            text.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {exception.GetType().FullName}: {exception.Message}");
            text.AppendLine(exception.StackTrace);
            if (exception.InnerException != null)
                text.AppendLine("Inner: " + exception.InnerException);
            text.AppendLine();
            File.AppendAllText(Path.Combine(directory, "crash.log"), text.ToString());
        }
        catch { }
    }
}
