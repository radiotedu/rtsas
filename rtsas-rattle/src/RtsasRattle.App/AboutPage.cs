using System.Diagnostics;
using System.Reflection;
using System.Text;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class AboutPage : AppPage
{
    private readonly Label _coreStatusLabel;
    private readonly Label _coreDetailLabel;
    private readonly Label _updateResultLabel;
    private readonly Label _updateNotesLabel;
    private readonly Label _diagnosticsStatusLabel;
    private string _releaseUrl = "https://github.com/radiotedu/rtsas/releases";

    public AboutPage(AppServices services) : base(services)
    {
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.P.Background };
        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            BackColor = Theme.P.Background,
            Padding = new Padding(0),
            Margin = new Padding(0)
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        // Brand card
        var brand = Card();
        var brandLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, BackColor = Theme.P.Card };
        brandLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));
        brandLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        brandLayout.Controls.Add(new BrandMark { Size = new Size(48, 48), Margin = new Padding(0, 2, 12, 0) }, 0, 0);
        var brandText = new Panel { AutoSize = true, Dock = DockStyle.Fill, BackColor = Theme.P.Card };
        var heading = Ui.Label("RTSAS Rattle Edition", 18f, Theme.P.Text, FontStyle.Bold);
        heading.Location = new Point(0, 0);
        brandText.Controls.Add(heading);
        var version = Ui.Muted($"Version {CurrentVersion()}  ·  RadioTEDU Stream Application Suite", 9.5f);
        version.Location = new Point(0, 34);
        brandText.Controls.Add(version);
        var description = Ui.Muted("A native Windows desktop edition of RTSAS with an Anthropic Rattle decision core, a rewritten listener pipeline and a stronger reliability boundary around ingest, playback and monitoring.", 9.5f);
        description.AutoSize = false;
        description.Location = new Point(0, 60);
        description.Size = new Size(780, 44);
        brandText.Controls.Add(description);
        brandText.Resize += (_, _) => description.Width = Math.Max(240, brandText.ClientSize.Width - 4);
        brandLayout.Controls.Add(brandText, 1, 0);
        brand.Controls.Add(brandLayout);
        stack.Controls.Add(brand);

        // Rattle core card
        var core = Card();
        var coreLayout = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Theme.P.Card, Padding = new Padding(0), Margin = new Padding(0) };
        coreLayout.Controls.Add(Ui.SectionTitle("Rattle core"));
        _coreStatusLabel = Ui.Label(string.Empty, 10f, Theme.P.Text, FontStyle.Bold);
        _coreStatusLabel.Margin = new Padding(0, 8, 0, 0);
        coreLayout.Controls.Add(_coreStatusLabel);
        _coreDetailLabel = Ui.Muted(string.Empty, 9f);
        _coreDetailLabel.AutoSize = false;
        _coreDetailLabel.Size = new Size(780, 44);
        _coreDetailLabel.Margin = new Padding(0, 6, 0, 0);
        coreLayout.Controls.Add(_coreDetailLabel);
        var coreNote = Ui.Muted("Rattle evaluates the pure policy: mount normalization and aliases, audio profiles, ICY metadata framing, trusted-proxy listener admission, RBAC, channel validation, probe order, CSV safety and TinyIce naming. The .NET host owns sockets, UI, DPAPI cryptography, persistence and process lifecycle. If the core faults, a managed reference implementation keeps the station running.", 9f);
        coreNote.AutoSize = false;
        coreNote.Size = new Size(780, 58);
        coreNote.Margin = new Padding(0, 4, 0, 10);
        coreLayout.Controls.Add(coreNote);
        var coreButtons = new FlowLayoutPanel { AutoSize = true, BackColor = Theme.P.Card, Margin = new Padding(0) };
        var restart = Ui.SecondaryButton("Restart Rattle core", 148, 34);
        restart.SurfaceColor = Theme.P.Card;
        restart.Margin = new Padding(0, 0, 8, 0);
        restart.Click += (_, _) =>
        {
            Services.Rattle.TryRestartCore();
            RefreshFromServices();
        };
        var copyDiagnostics = Ui.SecondaryButton("Copy diagnostics", 128, 34);
        copyDiagnostics.SurfaceColor = Theme.P.Card;
        copyDiagnostics.Click += (_, _) => CopyDiagnostics();
        coreButtons.Controls.Add(restart);
        coreButtons.Controls.Add(copyDiagnostics);
        coreLayout.Controls.Add(coreButtons);
        core.Controls.Add(coreLayout);
        stack.Controls.Add(core);

        // Updates card
        var updates = Card();
        var updateLayout = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Theme.P.Card, Padding = new Padding(0), Margin = new Padding(0) };
        updateLayout.Controls.Add(Ui.SectionTitle("Upstream RTSAS releases"));
        var updateNote = Ui.Muted("This Rattle edition is a separate desktop port. Upstream RTSAS releases are checked for information only and are never installed automatically.", 9f);
        updateNote.AutoSize = false;
        updateNote.Size = new Size(780, 38);
        updateNote.Margin = new Padding(0, 6, 0, 8);
        updateLayout.Controls.Add(updateNote);
        var updateButtons = new FlowLayoutPanel { AutoSize = true, BackColor = Theme.P.Card, Margin = new Padding(0) };
        var check = Ui.SecondaryButton("Check upstream releases", 190, 34);
        check.SurfaceColor = Theme.P.Card;
        check.Margin = new Padding(0, 0, 8, 0);
        check.Click += async (_, _) => await CheckUpdatesAsync(check);
        var openRelease = Ui.GhostButton("Open release page", 132, 34);
        openRelease.SurfaceColor = Theme.P.Card;
        openRelease.Click += (_, _) => UpdateService.OpenUrl(_releaseUrl);
        updateButtons.Controls.Add(check);
        updateButtons.Controls.Add(openRelease);
        updateLayout.Controls.Add(updateButtons);
        _updateResultLabel = Ui.Muted("No update check has been run.", 9f);
        _updateResultLabel.Margin = new Padding(0, 10, 0, 0);
        updateLayout.Controls.Add(_updateResultLabel);
        _updateNotesLabel = Ui.Muted(string.Empty, 8.5f);
        _updateNotesLabel.AutoSize = false;
        _updateNotesLabel.Size = new Size(780, 48);
        _updateNotesLabel.Margin = new Padding(0, 4, 0, 0);
        updateLayout.Controls.Add(_updateNotesLabel);
        updates.Controls.Add(updateLayout);
        stack.Controls.Add(updates);

        // Data & license card
        var data = Card();
        var dataLayout = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Theme.P.Card, Padding = new Padding(0), Margin = new Padding(0) };
        dataLayout.Controls.Add(Ui.SectionTitle("Data, diagnostics and license"));
        var dataLabel = Ui.Muted($"Data folder: {Services.DataDirectory}", 9f);
        dataLabel.AutoSize = false;
        dataLabel.Size = new Size(780, 22);
        dataLabel.Margin = new Padding(0, 8, 0, 0);
        dataLayout.Controls.Add(dataLabel);
        var diagnosticsStatus = Ui.Muted("Configuration, audit logs, 24-hour history and crash logs stay in this folder. The original RTSAS data folder is never modified.", 9f);
        diagnosticsStatus.AutoSize = false;
        diagnosticsStatus.Size = new Size(780, 34);
        diagnosticsStatus.Margin = new Padding(0, 4, 0, 8);
        dataLayout.Controls.Add(diagnosticsStatus);
        _diagnosticsStatusLabel = diagnosticsStatus;
        var dataButtons = new FlowLayoutPanel { AutoSize = true, BackColor = Theme.P.Card, Margin = new Padding(0) };
        var openFolder = Ui.SecondaryButton("Open data folder", 124, 34);
        openFolder.SurfaceColor = Theme.P.Card;
        openFolder.Margin = new Padding(0, 0, 8, 0);
        openFolder.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Services.DataDirectory}\"") { UseShellExecute = true }); } catch { }
        };
        var copyDiagnostics2 = Ui.SecondaryButton("Copy diagnostics", 128, 34);
        copyDiagnostics2.SurfaceColor = Theme.P.Card;
        copyDiagnostics2.Click += (_, _) => CopyDiagnostics();
        dataButtons.Controls.Add(openFolder);
        dataButtons.Controls.Add(copyDiagnostics2);
        dataLayout.Controls.Add(dataButtons);
        var license = Ui.Muted("MIT License · RTSAS original © RadioTEDU. Rattle language and toolchain © Anthropic PBC (Apache-2.0, research preview, not security audited). The Rattle edition is an independent port and is not an official Anthropic product.", 8.5f);
        license.AutoSize = false;
        license.Size = new Size(780, 36);
        license.Margin = new Padding(0, 10, 0, 0);
        dataLayout.Controls.Add(license);
        data.Controls.Add(dataLayout);
        stack.Controls.Add(data);

        scroll.Controls.Add(stack);
        Controls.Add(scroll);
        RefreshFromServices();
    }

    private static RoundedPanel Card()
    {
        return new RoundedPanel
        {
            Dock = DockStyle.Top,
            FillColor = Theme.P.Card,
            BorderColor = Theme.P.Border,
            CornerRadius = 14,
            Padding = new Padding(18, 14, 18, 16),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 12)
        };
    }

    private static string CurrentVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return version == null ? "1.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    public override void RefreshFromServices()
    {
        if (IsDisposed) return;
        _coreStatusLabel.Text = Services.Rattle.CoreInUse
            ? $"Active  ·  {Services.Rattle.CoreVersion}"
            : "Fallback active  ·  managed reference policy";
        _coreStatusLabel.ForeColor = Services.Rattle.CoreInUse ? Theme.P.Success : Theme.P.Warning;
        _coreDetailLabel.Text = Services.Rattle.CoreInUse
            ? $"The compiled Rattle WebAssembly core is running in-process through Wasmtime. Fallback count: {Services.Rattle.FallbackCount}. Core errors: {(string.IsNullOrEmpty(Services.Rattle.CoreError) ? "none" : Services.Rattle.CoreError)}"
            : $"The Rattle core could not be started: {Services.Rattle.CoreError}. The managed reference implementation is keeping all policy decisions available. Fallback count: {Services.Rattle.FallbackCount}.";
        _coreDetailLabel.ForeColor = Services.Rattle.CoreInUse ? Theme.P.Muted : Theme.P.Warning;
    }

    private void CopyDiagnostics()
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine($"RTSAS Rattle Edition {CurrentVersion()}");
            sb.AppendLine($"OS: {Environment.OSVersion} ({Environment.ProcessPath})");
            sb.AppendLine($"Runtime: {Environment.Version}");
            sb.AppendLine($"Rattle core: {(Services.Rattle.CoreInUse ? "active" : "fallback")} ({Services.Rattle.CoreVersion})");
            sb.AppendLine($"Rattle core error: {Services.Rattle.CoreError}");
            sb.AppendLine($"Fallback count: {Services.Rattle.FallbackCount}");
            sb.AppendLine($"Streaming server: {(Services.Streaming.IsRunning ? $"running :{Services.Streaming.Port}" : "stopped")}");
            sb.AppendLine($"Remote API: {(Services.RemoteApi.IsRunning ? $"running :{Services.RemoteApi.Port}" : "stopped")}");
            sb.AppendLine($"Channels: {Services.GetChannelsSnapshot().Count}");
            sb.AppendLine($"Last refresh: {Services.LastRefreshAt:yyyy-MM-dd HH:mm:ss} ({Services.LastRefreshDurationMs} ms)");
            sb.AppendLine($"Last refresh error: {Services.LastRefreshError}");
            sb.AppendLine($"Data folder: {Services.DataDirectory}");
            sb.AppendLine($"Startup errors: {string.Join(" | ", Services.StartupErrors)}");
            Clipboard.SetText(sb.ToString());
            _diagnosticsStatusLabel.ForeColor = Theme.P.Success;
            _diagnosticsStatusLabel.Text = "Diagnostics copied to the clipboard (no passwords or secret values are included).";
        }
        catch (Exception ex)
        {
            _diagnosticsStatusLabel.ForeColor = Theme.P.Danger;
            _diagnosticsStatusLabel.Text = "Could not copy diagnostics: " + ex.Message;
        }
    }

    private async Task CheckUpdatesAsync(RoundedButton button)
    {
        button.Enabled = false;
        _updateResultLabel.ForeColor = Theme.P.Warning;
        _updateResultLabel.Text = "Checking GitHub for the latest upstream RTSAS release...";
        _updateNotesLabel.Text = string.Empty;
        try
        {
            var service = new UpdateService();
            var info = await service.CheckForUpdatesAsync();
            if (!string.IsNullOrEmpty(info.ErrorMessage))
            {
                _updateResultLabel.ForeColor = Theme.P.Warning;
                _updateResultLabel.Text = "Update check could not complete: " + info.ErrorMessage;
                return;
            }
            if (!string.IsNullOrEmpty(info.DownloadUrl))
                _releaseUrl = info.DownloadUrl;
            _updateResultLabel.ForeColor = Theme.P.Text;
            _updateResultLabel.Text = info.IsUpdateAvailable
                ? $"Upstream RTSAS v{info.LatestVersion} is available (this Rattle edition is v{info.CurrentVersion})."
                : $"Upstream RTSAS is at v{info.LatestVersion}; this Rattle edition is v{info.CurrentVersion}.";
            _updateNotesLabel.Text = Ui.Truncate(info.ReleaseNotes.Replace("\r", " ").Replace("\n", " "), 220);
        }
        catch (Exception ex)
        {
            _updateResultLabel.ForeColor = Theme.P.Danger;
            _updateResultLabel.Text = "Update check failed: " + ex.Message;
        }
        finally
        {
            button.Enabled = true;
        }
    }
}
