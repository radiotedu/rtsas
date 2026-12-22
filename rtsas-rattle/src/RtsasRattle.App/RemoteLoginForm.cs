using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class RemoteLoginForm : Form
{
    private readonly TextBox _hostBox;
    private readonly NumericUpDown _portBox;
    private readonly TextBox _usernameBox;
    private readonly TextBox _passwordBox;
    private readonly CheckBox _showPasswordCheck;
    private readonly Label _statusLabel;
    private readonly RoundedButton _connectButton;
    private bool _transferred;

    public RemoteApiClient? Client { get; private set; }
    public RemoteUserSession? Session { get; private set; }

    public RemoteLoginForm()
    {
        Text = "Remote Console · Sign in";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(480, 530);
        BackColor = Theme.P.Background;
        ForeColor = Theme.P.Text;
        Font = Theme.Font(9.5f);
        Theme.ApplyWindowChrome(this);

        var heading = Ui.Label("Remote Console", 19f, Theme.P.Text, FontStyle.Bold);
        heading.Location = new Point(28, 24);
        Controls.Add(heading);
        var subtitle = Ui.Muted("Connect to an RTSAS server for stateless remote control.\nCredentials are used for this session only and are never saved.", 9.5f);
        subtitle.AutoSize = false;
        subtitle.Location = new Point(28, 64);
        subtitle.Size = new Size(420, 42);
        Controls.Add(subtitle);

        var hostLabel = Ui.FieldLabel("SERVER HOST / IP");
        hostLabel.Location = new Point(28, 122);
        Controls.Add(hostLabel);
        _hostBox = new TextBox { Location = new Point(28, 142), Width = 424, Text = "127.0.0.1" };
        Ui.StyleTextBox(_hostBox);
        Controls.Add(_hostBox);

        var portLabel = Ui.FieldLabel("PORT");
        portLabel.Location = new Point(28, 186);
        Controls.Add(portLabel);
        _portBox = new NumericUpDown
        {
            Location = new Point(28, 206),
            Width = 130,
            Minimum = 1,
            Maximum = 65535,
            Value = 8080,
            BackColor = Theme.P.Input,
            ForeColor = Theme.P.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Font = Theme.Font(9.5f)
        };
        Controls.Add(_portBox);

        var userLabel = Ui.FieldLabel("USERNAME");
        userLabel.Location = new Point(28, 250);
        Controls.Add(userLabel);
        _usernameBox = new TextBox { Location = new Point(28, 270), Width = 424 };
        Ui.StyleTextBox(_usernameBox);
        Controls.Add(_usernameBox);

        var passLabel = Ui.FieldLabel("PASSWORD");
        passLabel.Location = new Point(28, 314);
        Controls.Add(passLabel);
        _passwordBox = new TextBox { Location = new Point(28, 334), Width = 424, UseSystemPasswordChar = true };
        Ui.StyleTextBox(_passwordBox);
        Controls.Add(_passwordBox);

        _showPasswordCheck = new CheckBox { Text = "Show password", Location = new Point(28, 368), AutoSize = true };
        Ui.StyleCheckBox(_showPasswordCheck);
        _showPasswordCheck.CheckedChanged += (_, _) => _passwordBox.UseSystemPasswordChar = !_showPasswordCheck.Checked;
        Controls.Add(_showPasswordCheck);

        _statusLabel = Ui.Label("Ready to connect.", 9f, Theme.P.Muted);
        _statusLabel.AutoSize = false;
        _statusLabel.Location = new Point(28, 402);
        _statusLabel.Size = new Size(424, 42);
        Controls.Add(_statusLabel);

        _connectButton = Ui.PrimaryButton("Connect", 130, 38);
        _connectButton.Location = new Point(322, 464);
        _connectButton.Click += async (_, _) => await ConnectAsync();
        Controls.Add(_connectButton);

        var cancel = Ui.SecondaryButton("Cancel", 100, 38);
        cancel.Location = new Point(212, 464);
        cancel.DialogResult = DialogResult.Cancel;
        Controls.Add(cancel);

        AcceptButton = _connectButton;
        CancelButton = cancel;
        Shown += (_, _) => _usernameBox.Focus();
    }

    private async Task ConnectAsync()
    {
        var host = _hostBox.Text.Trim();
        if (host.Length == 0)
        {
            _statusLabel.ForeColor = Theme.P.Danger;
            _statusLabel.Text = "Enter the server host name or IP address.";
            return;
        }
        if (_usernameBox.Text.Trim().Length == 0)
        {
            _statusLabel.ForeColor = Theme.P.Danger;
            _statusLabel.Text = "Enter your remote username.";
            return;
        }
        _connectButton.Enabled = false;
        _statusLabel.ForeColor = Theme.P.Warning;
        _statusLabel.Text = $"Connecting to {host}:{_portBox.Value}...";
        var client = new RemoteApiClient();
        try
        {
            var (success, error, session) = await client.LoginAsync(host, (int)_portBox.Value, _usernameBox.Text.Trim(), _passwordBox.Text);
            if (!success || session == null)
            {
                client.Dispose();
                _statusLabel.ForeColor = Theme.P.Danger;
                _statusLabel.Text = error;
                return;
            }
            Client = client;
            Session = session;
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex)
        {
            client.Dispose();
            _statusLabel.ForeColor = Theme.P.Danger;
            _statusLabel.Text = "Connection error: " + ex.Message;
        }
        finally
        {
            _connectButton.Enabled = true;
        }
    }

    public void TransferClient() => _transferred = true;

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_transferred)
        {
            try { Client?.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}
