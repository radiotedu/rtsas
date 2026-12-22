using RtsasRattle.Models;

namespace RtsasRattle;

public sealed class RemoteAddChannelDialog : Form
{
    private readonly TextBox _nameBox;
    private readonly TextBox _mountBox;
    private readonly TextBox _hostBox;
    private readonly NumericUpDown _portBox;
    private readonly ThemedComboBox _typeBox;

    public string ChannelName => _nameBox.Text.Trim();
    public string MountPath => _mountBox.Text.Trim();
    public string Host => _hostBox.Text.Trim();
    public int Port => (int)_portBox.Value;
    public int ServerType => Math.Clamp(_typeBox.SelectedIndex, 0, 4);

    public RemoteAddChannelDialog()
    {
        Text = "Add remote channel";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(480, 500);
        BackColor = Theme.P.Background;
        ForeColor = Theme.P.Text;
        Font = Theme.Font(9.5f);
        Theme.ApplyWindowChrome(this);

        var heading = Ui.Label("Add channel on remote server", 15f, Theme.P.Text, FontStyle.Bold);
        heading.Location = new Point(24, 18);
        Controls.Add(heading);

        var y = 66;
        void AddText(string label, out TextBox box, string initial)
        {
            var l = Ui.FieldLabel(label);
            l.Location = new Point(24, y);
            Controls.Add(l);
            box = new TextBox { Location = new Point(24, y + 20), Width = 430, Text = initial };
            Ui.StyleTextBox(box);
            Controls.Add(box);
            y += 68;
        }
        AddText("CHANNEL NAME", out _nameBox, "New Remote Channel");
        AddText("MOUNT PATH", out _mountBox, "/new-stream");
        AddText("SERVER HOST / IP", out _hostBox, "127.0.0.1");

        var portLabel = Ui.FieldLabel("PORT");
        portLabel.Location = new Point(24, y);
        Controls.Add(portLabel);
        _portBox = new NumericUpDown
        {
            Location = new Point(24, y + 20),
            Width = 140,
            Minimum = 1,
            Maximum = 65535,
            Value = 8000,
            BackColor = Theme.P.Input,
            ForeColor = Theme.P.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Font = Theme.Font(9.5f)
        };
        Controls.Add(_portBox);
        y += 68;

        var typeLabel = Ui.FieldLabel("SERVER TYPE");
        typeLabel.Location = new Point(24, y);
        Controls.Add(typeLabel);
        _typeBox = new ThemedComboBox { Location = new Point(24, y + 20), Width = 260 };
        _typeBox.Items.AddRange(new object[] { "Auto-detect", "Icecast 2", "SHOUTcast v1", "SHOUTcast v2", "Direct ICY stream" });
        _typeBox.SelectedIndex = 0;
        Controls.Add(_typeBox);

        var save = Ui.PrimaryButton("Add channel", 120, 36);
        save.Location = new Point(324, 438);
        save.Click += (_, _) =>
        {
            if (ChannelName.Length == 0 || MountPath.Length == 0 || Host.Length == 0)
            {
                MessageBox.Show(this, "Name, mount path and host are required.", "Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        };
        Controls.Add(save);
        var cancel = Ui.SecondaryButton("Cancel", 100, 36);
        cancel.Location = new Point(214, 438);
        cancel.DialogResult = DialogResult.Cancel;
        Controls.Add(cancel);
        AcceptButton = save;
        CancelButton = cancel;
    }
}
