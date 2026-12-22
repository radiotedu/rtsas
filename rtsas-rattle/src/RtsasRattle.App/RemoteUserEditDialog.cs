using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class RemoteUserEditDialog : Form
{
    private readonly RemoteUser? _existing;
    private readonly RattleDecisions _rattle;
    private readonly TextBox _usernameBox;
    private readonly TextBox _passwordBox;
    private readonly ThemedComboBox _roleBox;
    private readonly CheckBox _activeCheck;
    private readonly CheckBox _showPasswordCheck;
    private readonly CheckBox[] _permissionChecks;
    private readonly string[] _permissionNames =
    {
        "view-status", "view-logs", "view-listener-ips", "refresh-streams", "manage-channels", "view-audit-logs"
    };
    private bool _loading;

    public RemoteUser User { get; private set; } = new();

    public RemoteUserEditDialog(RemoteUser? existing, RattleDecisions rattle)
    {
        _existing = existing;
        _rattle = rattle;

        Text = existing == null ? "New remote user" : "Edit remote user";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(520, 560);
        BackColor = Theme.P.Background;
        ForeColor = Theme.P.Text;
        Font = Theme.Font(9.5f);
        Theme.ApplyWindowChrome(this);

        var heading = Ui.Label(existing == null ? "Create a remote user" : "Remote user permissions", 15f, Theme.P.Text, FontStyle.Bold);
        heading.Location = new Point(24, 18);
        Controls.Add(heading);

        var nameLabel = Ui.FieldLabel("USERNAME");
        nameLabel.Location = new Point(24, 64);
        Controls.Add(nameLabel);
        _usernameBox = new TextBox { Location = new Point(24, 84), Width = 460 };
        Ui.StyleTextBox(_usernameBox);
        Controls.Add(_usernameBox);

        var passLabel = Ui.FieldLabel("PASSWORD");
        passLabel.Location = new Point(24, 126);
        Controls.Add(passLabel);
        _passwordBox = new TextBox { Location = new Point(24, 146), Width = 460, UseSystemPasswordChar = true };
        Ui.StyleTextBox(_passwordBox);
        Controls.Add(_passwordBox);
        _showPasswordCheck = new CheckBox { Text = "Show password", Location = new Point(24, 180), AutoSize = true };
        Ui.StyleCheckBox(_showPasswordCheck);
        _showPasswordCheck.CheckedChanged += (_, _) => _passwordBox.UseSystemPasswordChar = !_showPasswordCheck.Checked;
        Controls.Add(_showPasswordCheck);

        var roleLabel = Ui.FieldLabel("ROLE PRESET");
        roleLabel.Location = new Point(24, 216);
        Controls.Add(roleLabel);
        _roleBox = new ThemedComboBox { Location = new Point(24, 236), Width = 240 };
        _roleBox.Items.AddRange(new object[] { "SuperAdmin", "Operator", "Standard Viewer", "Custom Role" });
        Controls.Add(_roleBox);

        _activeCheck = new CheckBox { Text = "Account is active", Location = new Point(292, 238), AutoSize = true };
        Ui.StyleCheckBox(_activeCheck);
        Controls.Add(_activeCheck);

        var permLabel = Ui.FieldLabel("PERMISSIONS");
        permLabel.Location = new Point(24, 286);
        Controls.Add(permLabel);
        var labels = new[]
        {
            "View stream status",
            "View 24-hour logs and history",
            "View listener IP addresses",
            "Refresh streams",
            "Manage channels (add / delete)",
            "View audit logs"
        };
        _permissionChecks = new CheckBox[labels.Length];
        for (var i = 0; i < labels.Length; i++)
        {
            var check = new CheckBox
            {
                Text = labels[i],
                Location = new Point(24 + (i % 2) * 236, 310 + (i / 2) * 32),
                AutoSize = true
            };
            Ui.StyleCheckBox(check);
            Controls.Add(check);
            _permissionChecks[i] = check;
        }

        var save = Ui.PrimaryButton("Save user", 120, 36);
        save.Location = new Point(364, 498);
        save.Click += (_, _) => SaveUser();
        Controls.Add(save);
        var cancel = Ui.SecondaryButton("Cancel", 100, 36);
        cancel.Location = new Point(254, 498);
        cancel.DialogResult = DialogResult.Cancel;
        Controls.Add(cancel);
        AcceptButton = save;
        CancelButton = cancel;

        _roleBox.SelectedIndexChanged += (_, _) =>
        {
            if (_loading) return;
            ApplyRolePreset(_roleBox.SelectedItem?.ToString() ?? "Custom Role");
        };

        _loading = true;
        if (existing != null)
        {
            _usernameBox.Text = existing.Username;
            _passwordBox.Text = existing.PlainPassword;
            _activeCheck.Checked = existing.IsActive;
            var roleIndex = _roleBox.Items.IndexOf(existing.RoleName);
            _roleBox.SelectedIndex = roleIndex >= 0 ? roleIndex : 3;
            var mask = existing.Permissions.ToMask();
            for (var i = 0; i < _permissionChecks.Length; i++)
                _permissionChecks[i].Checked = (mask & (1 << i)) != 0;
        }
        else
        {
            _usernameBox.Text = "user";
            _passwordBox.Text = string.Empty;
            _activeCheck.Checked = true;
            _roleBox.SelectedIndex = 2;
            ApplyRolePreset("Standard Viewer");
        }
        _loading = false;
    }

    private void ApplyRolePreset(string role)
    {
        int mask;
        try { mask = _rattle.RoleMask(role); }
        catch { mask = 0; }
        for (var i = 0; i < _permissionChecks.Length; i++)
            _permissionChecks[i].Checked = (mask & (1 << i)) != 0;
    }

    private void SaveUser()
    {
        var username = _usernameBox.Text.Trim();
        var password = _passwordBox.Text;
        if (string.IsNullOrWhiteSpace(username))
        {
            MessageBox.Show(this, "Username cannot be empty.", "Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (_existing == null && string.IsNullOrEmpty(password))
        {
            MessageBox.Show(this, "Enter a password for the new remote user.", "Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var mask = 0;
        for (var i = 0; i < _permissionChecks.Length; i++)
        {
            if (_permissionChecks[i].Checked)
                mask |= 1 << i;
        }

        var user = _existing?.Clone() ?? new RemoteUser();
        user.Username = username;
        user.RoleName = _roleBox.SelectedItem?.ToString() ?? "Custom Role";
        user.IsActive = _activeCheck.Checked;
        user.Permissions = RemotePermissions.FromMask(mask);
        if (_existing == null || (password.Length > 0 && password != _existing.PlainPassword))
        {
            user.PlainPassword = password;
            user.PasswordHash = SecurityHelper.HashPassword(password);
        }
        User = user;
        DialogResult = DialogResult.OK;
        Close();
    }
}
