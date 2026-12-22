using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class AdminAuthDialog : Form
{
    private readonly string _expectedHash;
    private readonly TextBox _passwordBox;
    private readonly Label _errorLabel;

    public AdminAuthDialog(string expectedHash, string title, string prompt)
    {
        _expectedHash = expectedHash;
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(440, 236);
        BackColor = Theme.P.Background;
        ForeColor = Theme.P.Text;
        Font = Theme.Font(9.5f);
        Theme.ApplyWindowChrome(this);

        var heading = Ui.Label("Administrator verification", 14f, Theme.P.Text, FontStyle.Bold);
        heading.Location = new Point(22, 18);
        Controls.Add(heading);
        var promptLabel = Ui.Muted(prompt, 9.5f);
        promptLabel.MaximumSize = new Size(396, 0);
        promptLabel.Location = new Point(22, 52);
        Controls.Add(promptLabel);

        var label = Ui.FieldLabel("MASTER ADMIN PASSWORD");
        label.Location = new Point(22, 98);
        Controls.Add(label);

        _passwordBox = new TextBox
        {
            Location = new Point(22, 118),
            Width = 396,
            UseSystemPasswordChar = true
        };
        Ui.StyleTextBox(_passwordBox);
        Controls.Add(_passwordBox);

        var show = new CheckBox { Text = "Show password", Location = new Point(22, 152) };
        Ui.StyleCheckBox(show);
        show.CheckedChanged += (_, _) => _passwordBox.UseSystemPasswordChar = !show.Checked;
        Controls.Add(show);

        _errorLabel = Ui.Label(string.Empty, 9f, Theme.P.Danger);
        _errorLabel.Location = new Point(150, 154);
        Controls.Add(_errorLabel);

        var unlock = Ui.PrimaryButton("Unlock", 110, 36);
        unlock.Location = new Point(308, 186);
        unlock.Click += (_, _) => TryUnlock();
        Controls.Add(unlock);

        var cancel = Ui.SecondaryButton("Cancel", 100, 36);
        cancel.Location = new Point(198, 186);
        cancel.DialogResult = DialogResult.Cancel;
        Controls.Add(cancel);

        AcceptButton = unlock;
        CancelButton = cancel;
        _passwordBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                TryUnlock();
            }
        };
        Shown += (_, _) => _passwordBox.Focus();
    }

    private void TryUnlock()
    {
        if (SecurityHelper.VerifyPassword(_passwordBox.Text, _expectedHash))
        {
            DialogResult = DialogResult.OK;
            Close();
            return;
        }
        _errorLabel.Text = "Incorrect administrator password.";
        _passwordBox.SelectAll();
        _passwordBox.Focus();
    }
}
