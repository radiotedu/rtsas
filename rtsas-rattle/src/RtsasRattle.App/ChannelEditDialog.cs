using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class ChannelEditDialog : Form
{
    private readonly StreamChannel _channel;
    private readonly string _defaultPassword;
    private readonly StreamMonitorService _monitor;
    private readonly RattleDecisions _rattle;

    private readonly TextBox _nameBox;
    private readonly TextBox _hostBox;
    private readonly NumericUpDown _portBox;
    private readonly TextBox _mountBox;
    private readonly ThemedComboBox _typeBox;
    private readonly RadioButton _defaultPasswordRadio;
    private readonly RadioButton _customPasswordRadio;
    private readonly TextBox _customPasswordBox;
    private readonly CheckBox _showPasswordCheck;
    private readonly CheckBox _enabledCheck;
    private readonly Label _testResultLabel;

    public StreamChannel Channel => _channel;

    public ChannelEditDialog(StreamChannel channel, string defaultPassword, StreamMonitorService monitor, RattleDecisions rattle)
    {
        _channel = channel.Clone(false);
        _defaultPassword = defaultPassword;
        _monitor = monitor;
        _rattle = rattle;

        Text = "Channel / Mountpoint";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(580, 620);
        BackColor = Theme.P.Background;
        ForeColor = Theme.P.Text;
        Font = Theme.Font(9.5f);
        Theme.ApplyWindowChrome(this);

        var heading = Ui.Label("Channel settings", 15f, Theme.P.Text, FontStyle.Bold);
        heading.Location = new Point(24, 18);
        Controls.Add(heading);
        var sub = Ui.Muted("Used for both monitoring and the embedded streaming server.", 9f);
        sub.Location = new Point(24, 48);
        Controls.Add(sub);

        var y = 88;
        AddField("CHANNEL NAME", out _nameBox, ref y);
        AddField("SERVER HOST / IP", out _hostBox, ref y);
        AddField("PORT", out _portBox, ref y);
        AddField("MOUNT PATH", out _mountBox, ref y);

        var typeLabel = Ui.FieldLabel("SERVER TYPE");
        typeLabel.Location = new Point(24, y);
        Controls.Add(typeLabel);
        _typeBox = new ThemedComboBox { Location = new Point(24, y + 20), Width = 530 };
        _typeBox.Items.AddRange(new object[]
        {
            "Auto-detect (Icecast / SHOUTcast / ICY)",
            "Icecast 2 (JSON / Admin XML / ICY)",
            "SHOUTcast v1 (7.html / CSV)",
            "SHOUTcast v2 (JSON / Stats)",
            "Direct ICY stream header probe"
        });
        Controls.Add(_typeBox);
        y += 64;

        var authLabel = Ui.FieldLabel("SOURCE AUTHENTICATION");
        authLabel.Location = new Point(24, y);
        Controls.Add(authLabel);
        _defaultPasswordRadio = new RadioButton { Text = "Use the default source password", Location = new Point(24, y + 20), AutoSize = true };
        _customPasswordRadio = new RadioButton { Text = "Use a channel-specific password", Location = new Point(24, y + 44), AutoSize = true };
        foreach (var radio in new[] { _defaultPasswordRadio, _customPasswordRadio })
        {
            radio.ForeColor = Theme.P.Text;
            radio.BackColor = Color.Transparent;
            radio.Font = Theme.Font(9.5f);
            Controls.Add(radio);
        }
        _customPasswordBox = new TextBox { Location = new Point(46, y + 72), Width = 380, UseSystemPasswordChar = true };
        Ui.StyleTextBox(_customPasswordBox);
        Controls.Add(_customPasswordBox);
        _showPasswordCheck = new CheckBox { Text = "Show", Location = new Point(438, y + 74), AutoSize = true };
        Ui.StyleCheckBox(_showPasswordCheck);
        Controls.Add(_showPasswordCheck);
        _showPasswordCheck.CheckedChanged += (_, _) => _customPasswordBox.UseSystemPasswordChar = !_showPasswordCheck.Checked;
        _defaultPasswordRadio.CheckedChanged += (_, _) => UpdatePasswordEnabled();
        _customPasswordRadio.CheckedChanged += (_, _) => UpdatePasswordEnabled();
        y += 116;

        _enabledCheck = new CheckBox { Text = "Monitor this channel and include it in automatic refreshes", Location = new Point(24, y), AutoSize = true };
        Ui.StyleCheckBox(_enabledCheck);
        Controls.Add(_enabledCheck);
        y += 36;

        _testResultLabel = Ui.Label("Not tested yet.", 9f, Theme.P.Muted);
        _testResultLabel.AutoSize = false;
        _testResultLabel.Location = new Point(24, y);
        _testResultLabel.Size = new Size(530, 24);
        _testResultLabel.AutoEllipsis = true;
        Controls.Add(_testResultLabel);
        y += 32;

        var test = Ui.SecondaryButton("Test connection", 150, 36);
        test.Location = new Point(24, y);
        test.Click += async (_, _) => await TestConnectionAsync(test);
        Controls.Add(test);

        var save = Ui.PrimaryButton("Save channel", 130, 36);
        save.Location = new Point(424, y);
        save.Click += (_, _) => SaveChannel();
        Controls.Add(save);

        var cancel = Ui.SecondaryButton("Cancel", 100, 36);
        cancel.Location = new Point(316, y);
        cancel.DialogResult = DialogResult.Cancel;
        Controls.Add(cancel);

        AcceptButton = save;
        CancelButton = cancel;

        _nameBox.Text = _channel.Name;
        _hostBox.Text = _channel.Host;
        _portBox.Value = Math.Clamp(_channel.Port, 1, 65535);
        _mountBox.Text = _channel.MountPath;
        _typeBox.SelectedIndex = Math.Clamp((int)_channel.ServerType, 0, 4);
        _enabledCheck.Checked = _channel.Enabled;
        _defaultPasswordRadio.Checked = _channel.UseDefaultPassword;
        _customPasswordRadio.Checked = !_channel.UseDefaultPassword;
        _customPasswordBox.Text = _channel.CustomPassword;
        UpdatePasswordEnabled();
    }

    private void AddField(string labelText, out TextBox textBox, ref int y)
    {
        var label = Ui.FieldLabel(labelText);
        label.Location = new Point(24, y);
        Controls.Add(label);
        textBox = new TextBox { Location = new Point(24, y + 20), Width = 530 };
        Ui.StyleTextBox(textBox);
        Controls.Add(textBox);
        y += 68;
    }

    private void AddField(string labelText, out NumericUpDown numeric, ref int y)
    {
        var label = Ui.FieldLabel(labelText);
        label.Location = new Point(24, y);
        Controls.Add(label);
        numeric = new NumericUpDown
        {
            Location = new Point(24, y + 20),
            Width = 160,
            Minimum = 1,
            Maximum = 65535,
            BackColor = Theme.P.Input,
            ForeColor = Theme.P.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Font = Theme.Font(9.5f)
        };
        Controls.Add(numeric);
        y += 68;
    }

    private void UpdatePasswordEnabled()
    {
        var custom = _customPasswordRadio.Checked;
        _customPasswordBox.Enabled = custom;
        _showPasswordCheck.Enabled = custom;
    }

    private StreamChannel BuildDraft()
    {
        return new StreamChannel
        {
            Id = _channel.Id,
            Name = _nameBox.Text.Trim(),
            Host = _hostBox.Text.Trim(),
            Port = (int)_portBox.Value,
            MountPath = _mountBox.Text.Trim(),
            ServerType = (ServerType)Math.Clamp(_typeBox.SelectedIndex, 0, 4),
            UseDefaultPassword = _defaultPasswordRadio.Checked,
            CustomPassword = _customPasswordRadio.Checked ? _customPasswordBox.Text : string.Empty,
            Enabled = _enabledCheck.Checked,
            CreatedAt = _channel.CreatedAt
        };
    }

    private async Task TestConnectionAsync(RoundedButton button)
    {
        button.Enabled = false;
        _testResultLabel.ForeColor = Theme.P.Warning;
        _testResultLabel.Text = "Testing connection...";
        try
        {
            var draft = BuildDraft();
            var status = await _monitor.CheckStreamAsync(draft, _defaultPassword, TimeSpan.FromSeconds(5));
            if (status.IsOnline)
            {
                var bitrate = status.BitRateKbps > 0 ? $"{status.BitRateKbps}k" : "N/A";
                _testResultLabel.ForeColor = Theme.P.Success;
                _testResultLabel.Text = $"Online: {status.AudioFormat} at {bitrate}, {status.ConcurrentListeners} listeners ({status.LatencyMs} ms)";
            }
            else
            {
                _testResultLabel.ForeColor = Theme.P.Danger;
                _testResultLabel.Text = $"Offline or error: {status.StatusMessage}";
            }
        }
        catch (Exception ex)
        {
            _testResultLabel.ForeColor = Theme.P.Danger;
            _testResultLabel.Text = $"Error: {ex.Message}";
        }
        finally
        {
            button.Enabled = true;
        }
    }

    private void SaveChannel()
    {
        var draft = BuildDraft();
        try
        {
            var validated = _rattle.ValidateChannel(draft.Name, draft.Host, draft.Port, draft.MountPath, draft.ServerType);
            draft.Name = validated.Name;
            draft.Host = validated.Host;
            draft.MountPath = validated.Mount;
        }
        catch (RattleRuleException ex)
        {
            MessageBox.Show(this, ex.Message, "Validation error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Validation error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _channel.Name = draft.Name;
        _channel.Host = draft.Host;
        _channel.Port = draft.Port;
        _channel.MountPath = draft.MountPath;
        _channel.ServerType = draft.ServerType;
        _channel.UseDefaultPassword = draft.UseDefaultPassword;
        _channel.CustomPassword = draft.CustomPassword;
        _channel.Enabled = draft.Enabled;
        DialogResult = DialogResult.OK;
        Close();
    }
}
