using RtsasRattle.Models;

namespace RtsasRattle;

public sealed class ChannelCard : RoundedPanel
{
    private readonly StatusPill _pill;
    private readonly Label _nameLabel;
    private readonly Label _mountLabel;
    private readonly Label _rightLabel;
    private readonly Label _latencyLabel;
    private readonly Label _titleLabel;
    private readonly RoundedButton _listenersButton;
    private readonly RoundedButton _analyticsButton;
    private readonly RoundedButton _editButton;

    public StreamChannel Channel { get; }
    public event Action<StreamChannel>? ListenersClicked;
    public event Action<StreamChannel>? AnalyticsClicked;
    public event Action<StreamChannel>? EditClicked;

    public ChannelCard(StreamChannel channel, StreamStatus? status)
    {
        Channel = channel;
        FillColor = Theme.P.Card;
        BorderColor = Theme.P.Border;
        CornerRadius = 12;
        Height = 116;
        Margin = new Padding(0, 0, 0, 8);

        _pill = new StatusPill { SurfaceColor = Theme.P.Card };
        _nameLabel = Ui.Label(string.Empty, 11f, Theme.P.Text, FontStyle.Bold);
        _nameLabel.AutoSize = false;
        _nameLabel.AutoEllipsis = true;
        _mountLabel = Ui.Muted(string.Empty, 9f);
        _mountLabel.AutoSize = false;
        _mountLabel.AutoEllipsis = true;
        _rightLabel = Ui.Label(string.Empty, 9.5f, Theme.P.Text);
        _rightLabel.AutoSize = false;
        _rightLabel.TextAlign = ContentAlignment.MiddleRight;
        _latencyLabel = Ui.Muted(string.Empty, 8.5f);
        _latencyLabel.AutoSize = false;
        _latencyLabel.TextAlign = ContentAlignment.MiddleRight;
        _titleLabel = Ui.Muted(string.Empty, 9f);
        _titleLabel.AutoSize = false;
        _titleLabel.AutoEllipsis = true;

        _listenersButton = new RoundedButton("Listeners", ButtonKind.Ghost) { Width = 82, Height = 28, SurfaceColor = Theme.P.Card, Font = Theme.Font(8.5f, FontStyle.Bold) };
        _analyticsButton = new RoundedButton("Analytics", ButtonKind.Ghost) { Width = 82, Height = 28, SurfaceColor = Theme.P.Card, Font = Theme.Font(8.5f, FontStyle.Bold) };
        _editButton = new RoundedButton("Edit", ButtonKind.Ghost) { Width = 70, Height = 28, SurfaceColor = Theme.P.Card, Font = Theme.Font(8.5f, FontStyle.Bold) };
        _listenersButton.Click += (_, _) => ListenersClicked?.Invoke(Channel);
        _analyticsButton.Click += (_, _) => AnalyticsClicked?.Invoke(Channel);
        _editButton.Click += (_, _) => EditClicked?.Invoke(Channel);
        DoubleClick += (_, _) => AnalyticsClicked?.Invoke(Channel);

        Controls.Add(_pill);
        Controls.Add(_nameLabel);
        Controls.Add(_mountLabel);
        Controls.Add(_rightLabel);
        Controls.Add(_latencyLabel);
        Controls.Add(_titleLabel);
        Controls.Add(_listenersButton);
        Controls.Add(_analyticsButton);
        Controls.Add(_editButton);

        SetData(status);
        LayoutItems();
    }

    public void SetData(StreamStatus? status)
    {
        if (!Channel.Enabled)
        {
            _pill.SetStatus("DISABLED", Theme.P.Muted);
            _rightLabel.Text = "Monitoring paused";
            _latencyLabel.Text = string.Empty;
            _titleLabel.Text = "Enable this channel to include it in automatic refreshes.";
        }
        else if (status == null)
        {
            _pill.SetStatus("PENDING", Theme.P.Warning);
            _rightLabel.Text = "Waiting for check";
            _latencyLabel.Text = string.Empty;
            _titleLabel.Text = "No status has been collected yet.";
        }
        else if (status.IsOnline)
        {
            _pill.SetStatus("ONLINE", Theme.P.Success);
            _rightLabel.Text = $"{status.ConcurrentListeners:N0} listeners · {status.AudioFormat} · {status.BitRateKbps} kbps";
            _latencyLabel.Text = $"{status.LatencyMs} ms · {status.LastChecked:HH:mm:ss}";
            _titleLabel.Text = !string.IsNullOrWhiteSpace(status.StreamTitle) ? status.StreamTitle : status.ServerDescription;
        }
        else
        {
            _pill.SetStatus("OFFLINE", Theme.P.Danger);
            _rightLabel.Text = "0 listeners";
            _latencyLabel.Text = status.LatencyMs > 0 ? $"{status.LatencyMs} ms" : string.Empty;
            _titleLabel.Text = status.StatusMessage;
        }
        _nameLabel.Text = string.IsNullOrWhiteSpace(Channel.Name) ? Channel.MountPath : Channel.Name;
        _mountLabel.Text = $"{Channel.Host}:{Channel.Port}{Channel.MountPath} · {Channel.ServerType}";
        LayoutItems();
    }

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        LayoutItems();
    }

    private void LayoutItems()
    {
        if (Width <= 0 || _pill == null || _nameLabel == null || _mountLabel == null ||
            _rightLabel == null || _latencyLabel == null || _titleLabel == null ||
            _listenersButton == null || _analyticsButton == null || _editButton == null)
            return;
        _pill.Location = new Point(16, 14);
        var nameLeft = 104;
        var rightWidth = Math.Min(270, Math.Max(150, Width / 2 - 10));
        var nameWidth = Math.Max(80, Width - nameLeft - rightWidth - 24);
        _nameLabel.Location = new Point(nameLeft, 10);
        _nameLabel.Size = new Size(nameWidth, 22);
        _mountLabel.Location = new Point(nameLeft, 34);
        _mountLabel.Size = new Size(nameWidth, 18);
        _rightLabel.Location = new Point(Width - rightWidth - 16, 12);
        _rightLabel.Size = new Size(rightWidth, 20);
        _latencyLabel.Location = new Point(Width - rightWidth - 16, 34);
        _latencyLabel.Size = new Size(rightWidth, 18);
        _titleLabel.Location = new Point(16, 64);
        _titleLabel.Size = new Size(Math.Max(100, Width - 32), 20);
        _editButton.Location = new Point(Width - 86, 82);
        _analyticsButton.Location = new Point(Width - 172, 82);
        _listenersButton.Location = new Point(Width - 260, 82);
    }
}
