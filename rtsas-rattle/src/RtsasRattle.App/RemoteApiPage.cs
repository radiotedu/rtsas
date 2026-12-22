using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class RemoteApiPage : AppPage
{
    private readonly CheckBox _enableCheck;
    private readonly NumericUpDown _portBox;
    private readonly Label _statusLabel;
    private readonly DataGridView _usersGrid;
    private readonly Label _detailTitle;
    private readonly Label _detailBody;
    private bool _suppressSelection;

    public RemoteApiPage(AppServices services) : base(services)
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 118));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var settingsCard = new RoundedPanel
        {
            Dock = DockStyle.Fill,
            FillColor = Theme.P.Card,
            BorderColor = Theme.P.Border,
            CornerRadius = 14,
            Padding = new Padding(18, 12, 18, 12),
            Margin = new Padding(0, 0, 0, 12)
        };
        var controls = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 42,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Theme.P.Card,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        _enableCheck = new CheckBox { Text = "Enable remote API", AutoSize = true, Margin = new Padding(0, 10, 18, 0) };
        Ui.StyleCheckBox(_enableCheck);
        var portLabel = Ui.FieldLabel("PORT");
        portLabel.Margin = new Padding(0, 11, 6, 0);
        _portBox = new NumericUpDown
        {
            Width = 90,
            Minimum = 1,
            Maximum = 65535,
            BackColor = Theme.P.Input,
            ForeColor = Theme.P.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Font = Theme.Font(9.5f),
            Margin = new Padding(0, 5, 18, 0)
        };
        var save = Ui.PrimaryButton("Save & restart API", 156, 34);
        save.Margin = new Padding(0, 0, 6, 0);
        save.Click += (_, _) => SaveApiSettings();
        var copy = Ui.SecondaryButton("Copy API URL", 108, 34);
        copy.SurfaceColor = Theme.P.Card;
        copy.Margin = new Padding(0, 0, 6, 0);
        copy.Click += (_, _) => CopyApiUrl();
        var remoteConsole = Ui.SecondaryButton("Open Remote Console", 156, 34);
        remoteConsole.SurfaceColor = Theme.P.Card;
        remoteConsole.Margin = new Padding(0);
        remoteConsole.Click += (_, _) => OpenRemoteConsole();
        controls.Controls.AddRange(new Control[] { _enableCheck, portLabel, _portBox, save, copy, remoteConsole });
        settingsCard.Controls.Add(controls);
        _statusLabel = Ui.Muted(string.Empty, 9f);
        _statusLabel.AutoSize = false;
        _statusLabel.Location = new Point(18, 62);
        _statusLabel.Height = 26;
        _statusLabel.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        _statusLabel.AutoEllipsis = true;
        settingsCard.Controls.Add(_statusLabel);
        settingsCard.Resize += (_, _) => _statusLabel.Width = Math.Max(100, settingsCard.ClientSize.Width - 36);
        root.Controls.Add(settingsCard, 0, 0);

        var content = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));

        var usersCard = new RoundedPanel
        {
            Dock = DockStyle.Fill,
            FillColor = Theme.P.Card,
            BorderColor = Theme.P.Border,
            CornerRadius = 14,
            Padding = new Padding(14, 12, 14, 14),
            Margin = new Padding(0, 0, 12, 0)
        };
        var usersHeader = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = Theme.P.Card };
        var usersTitle = Ui.SectionTitle("Remote users");
        usersTitle.Location = new Point(0, 6);
        usersHeader.Controls.Add(usersTitle);
        var userButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Theme.P.Card,
            Margin = new Padding(0)
        };
        var newUser = Ui.SecondaryButton("New", 64, 32);
        newUser.SurfaceColor = Theme.P.Card;
        newUser.Margin = new Padding(0, 0, 6, 0);
        newUser.Click += (_, _) => NewUser();
        var editUser = Ui.SecondaryButton("Edit", 64, 32);
        editUser.SurfaceColor = Theme.P.Card;
        editUser.Margin = new Padding(0, 0, 6, 0);
        editUser.Click += (_, _) => EditSelectedUser();
        var deleteUser = Ui.DangerButton("Delete", 70, 32);
        deleteUser.Margin = new Padding(0);
        deleteUser.Click += (_, _) => DeleteSelectedUser();
        userButtons.Controls.Add(newUser);
        userButtons.Controls.Add(editUser);
        userButtons.Controls.Add(deleteUser);
        usersHeader.Controls.Add(userButtons);
        usersCard.Controls.Add(usersHeader);

        _usersGrid = new DataGridView { Dock = DockStyle.Fill, Margin = new Padding(0) };
        Ui.StyleGrid(_usersGrid);
        _usersGrid.Columns.Add(Column("Username", "username", 120));
        _usersGrid.Columns.Add(Column("Role", "role", 140));
        _usersGrid.Columns.Add(Column("On", "active", 50));
        _usersGrid.Columns.Add(Column("Permissions", "permissions", 240, fill: true));
        _usersGrid.SelectionChanged += (_, _) =>
        {
            if (!_suppressSelection)
                UpdateDetails();
        };
        _usersGrid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0) EditSelectedUser();
        };
        usersCard.Controls.Add(_usersGrid);
        _usersGrid.BringToFront();
        content.Controls.Add(usersCard, 0, 0);

        var detailsCard = new RoundedPanel
        {
            Dock = DockStyle.Fill,
            FillColor = Theme.P.Card,
            BorderColor = Theme.P.Border,
            CornerRadius = 14,
            Padding = new Padding(18, 14, 18, 14),
            Margin = new Padding(0)
        };
        _detailTitle = Ui.SectionTitle("Selected user");
        _detailTitle.Dock = DockStyle.Top;
        _detailTitle.Height = 32;
        _detailBody = Ui.Muted("Select a remote user to inspect their permissions.", 9f);
        _detailBody.Dock = DockStyle.Fill;
        _detailBody.AutoSize = false;
        _detailBody.Padding = new Padding(0, 6, 0, 0);
        detailsCard.Controls.Add(_detailBody);
        detailsCard.Controls.Add(_detailTitle);
        content.Controls.Add(detailsCard, 1, 0);
        root.Controls.Add(content, 0, 1);
        Controls.Add(root);

        Services.RuntimeStateChanged += OnRuntimeChanged;
    }

    private static RoundedButton ToolButton(RoundedButton button, Color surface)
    {
        button.SurfaceColor = surface;
        button.Height = 32;
        button.Margin = new Padding(0, 0, 6, 0);
        return button;
    }

    private static DataGridViewTextBoxColumn Column(string header, string name, int width, bool fill = false) => new()
    {
        HeaderText = header,
        Name = name,
        Width = width,
        AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
        SortMode = DataGridViewColumnSortMode.NotSortable
    };

    private void OnRuntimeChanged() => SafeUi(() => { if (Visible) RefreshFromServices(); });

    protected override void Unsubscribe()
    {
        Services.RuntimeStateChanged -= OnRuntimeChanged;
    }

    private Guid? SelectedUserId => _usersGrid.CurrentRow?.Tag is Guid id ? id : null;

    public override void RefreshFromServices()
    {
        if (IsDisposed) return;
        bool enabled;
        int port;
        lock (Services.SyncRoot)
        {
            enabled = Services.Settings.RemoteServerEnabled;
            port = Services.Settings.RemoteServerPort;
        }
        _enableCheck.Checked = enabled;
        _portBox.Value = Math.Clamp(port, 1, 65535);
        _statusLabel.Text = Services.RemoteApi.IsRunning
            ? $"Listening on all interfaces on port {Services.RemoteApi.Port}  ·  {Services.RemoteApi.ActiveSessionCount} active session(s)  ·  sessions expire after 12 hours."
            : "Remote API is stopped. Enable it and save to start listening.";
        _statusLabel.ForeColor = Services.RemoteApi.IsRunning ? Theme.P.Success : Theme.P.Muted;

        var users = Services.GetRemoteUsersSnapshot();
        var selected = SelectedUserId;
        _suppressSelection = true;
        _usersGrid.Rows.Clear();
        foreach (var user in users)
        {
            var rowIndex = _usersGrid.Rows.Add(user.Username, user.RoleName, user.IsActive ? "Yes" : "No", PermissionsText(user.Permissions));
            var row = _usersGrid.Rows[rowIndex];
            row.Tag = user.Id;
            row.Height = 36;
            row.Cells["active"].Style.ForeColor = user.IsActive ? Theme.P.Success : Theme.P.Danger;
        }
        DataGridViewRow? selectRow = null;
        if (selected.HasValue)
            selectRow = _usersGrid.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => r.Tag is Guid id && id == selected.Value);
        if (selectRow == null && _usersGrid.Rows.Count > 0)
            selectRow = _usersGrid.Rows[0];
        if (selectRow != null)
        {
            selectRow.Selected = true;
            _usersGrid.CurrentCell = selectRow.Cells["username"];
        }
        _suppressSelection = false;
        UpdateDetails();
    }

    private static string PermissionsText(RemotePermissions permissions)
    {
        var names = new List<string>();
        if (permissions.CanViewStatus) names.Add("Status");
        if (permissions.CanViewLogs) names.Add("Logs");
        if (permissions.CanViewListenerIps) names.Add("IPs");
        if (permissions.CanRefreshStreams) names.Add("Refresh");
        if (permissions.CanManageChannels) names.Add("Manage");
        if (permissions.CanViewAuditLogs) names.Add("Audit");
        return names.Count == 0 ? "None" : string.Join(", ", names);
    }

    private void UpdateDetails()
    {
        if (SelectedUserId is not { } id)
        {
            _detailTitle.Text = "Selected user";
            _detailBody.Text = "Select a remote user to inspect their permissions.";
            return;
        }
        var user = Services.GetRemoteUsersSnapshot().FirstOrDefault(u => u.Id == id);
        if (user == null)
            return;
        _detailTitle.Text = user.Username;
        _detailBody.Text =
            $"Role: {user.RoleName}\n" +
            $"Account: {(user.IsActive ? "Active" : "Disabled")}\n" +
            $"Created: {user.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}\n\n" +
            "PERMISSIONS\n" +
            $"  • View status: {(user.Permissions.CanViewStatus ? "Yes" : "No")}\n" +
            $"  • View 24h logs: {(user.Permissions.CanViewLogs ? "Yes" : "No")}\n" +
            $"  • View listener IPs: {(user.Permissions.CanViewListenerIps ? "Yes" : "No")}\n" +
            $"  • Refresh streams: {(user.Permissions.CanRefreshStreams ? "Yes" : "No")}\n" +
            $"  • Manage channels: {(user.Permissions.CanManageChannels ? "Yes" : "No")}\n" +
            $"  • View audit logs: {(user.Permissions.CanViewAuditLogs ? "Yes" : "No")}";
        _detailBody.ForeColor = Theme.P.Muted;
    }

    private void SaveApiSettings()
    {
        if (!ChannelActions.RequireAdmin(FindForm(), Services, "Remote API settings", "Enter the Master Admin Password to change the remote API settings."))
            return;
        lock (Services.SyncRoot)
        {
            var oldEnabled = Services.Settings.RemoteServerEnabled;
            var oldPort = Services.Settings.RemoteServerPort;
            Services.Settings.RemoteServerEnabled = _enableCheck.Checked;
            Services.Settings.RemoteServerPort = (int)_portBox.Value;
            try { Services.Config.SaveSettings(Services.Settings); }
            catch (Exception ex)
            {
                Services.Settings.RemoteServerEnabled = oldEnabled;
                Services.Settings.RemoteServerPort = oldPort;
                Error(FindForm(), "Could not save Remote API settings: " + ex.Message);
                return;
            }
            Services.Audit.Log(AuditCategory.ConfigChange, "Remote API", "Settings Updated",
                $"Remote API {(oldEnabled ? oldPort.ToString() : "disabled")} -> {(_enableCheck.Checked ? _portBox.Value.ToString() : "disabled")}");
        }
        Services.ApplyRuntimeSettings(restartServers: true);
        RefreshFromServices();
    }

    private void CopyApiUrl()
    {
        int port;
        lock (Services.SyncRoot)
            port = Services.Settings.RemoteServerPort;
        var url = $"http://localhost:{port}/api";
        try { Clipboard.SetText(url); } catch { }
        _statusLabel.ForeColor = Theme.P.Success;
        _statusLabel.Text = $"Copied {url}  ·  replace localhost with this machine's LAN IP or public hostname for remote clients.";
    }

    private void NewUser()
    {
        if (!ChannelActions.RequireAdmin(FindForm(), Services, "New remote user", "Enter the Master Admin Password to create a remote user."))
            return;
        using var dialog = new RemoteUserEditDialog(null, Services.Rattle);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        lock (Services.SyncRoot)
        {
            if (Services.Settings.RemoteUsers.Any(u => u.Username.Equals(dialog.User.Username, StringComparison.OrdinalIgnoreCase)))
            {
                Error(FindForm(), "A remote user with that username already exists.");
                return;
            }
            Services.Settings.RemoteUsers.Add(dialog.User);
            try { Services.Config.SaveSettings(Services.Settings); }
            catch (Exception ex)
            {
                Services.Settings.RemoteUsers.Remove(dialog.User);
                Error(FindForm(), "Could not save the remote user: " + ex.Message);
                return;
            }
            Services.Audit.Log(AuditCategory.AuthChange, dialog.User.Username, "Remote User Created", $"Role: {dialog.User.RoleName}");
        }
        RestartApiAndRefresh();
    }

    private void EditSelectedUser()
    {
        if (SelectedUserId is not { } id)
        {
            Info(FindForm(), "Select a remote user first.");
            return;
        }
        RemoteUser? existing;
        lock (Services.SyncRoot)
            existing = Services.Settings.RemoteUsers.FirstOrDefault(u => u.Id == id)?.Clone();
        if (existing == null) return;
        if (!ChannelActions.RequireAdmin(FindForm(), Services, "Edit remote user", $"Enter the Master Admin Password to edit '{existing.Username}'."))
            return;
        using var dialog = new RemoteUserEditDialog(existing, Services.Rattle);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        lock (Services.SyncRoot)
        {
            if (Services.Settings.RemoteUsers.Any(u => u.Id != id && u.Username.Equals(dialog.User.Username, StringComparison.OrdinalIgnoreCase)))
            {
                Error(FindForm(), "A remote user with that username already exists.");
                return;
            }
            var target = Services.Settings.RemoteUsers.FirstOrDefault(u => u.Id == id);
            if (target == null) return;
            target.Username = dialog.User.Username;
            target.RoleName = dialog.User.RoleName;
            target.IsActive = dialog.User.IsActive;
            target.Permissions = dialog.User.Permissions;
            if (dialog.User.PasswordHash != existing.PasswordHash)
            {
                target.PasswordHash = dialog.User.PasswordHash;
                target.PlainPassword = dialog.User.PlainPassword;
            }
            try { Services.Config.SaveSettings(Services.Settings); }
            catch (Exception ex)
            {
                Error(FindForm(), "Could not save the remote user: " + ex.Message);
                return;
            }
            Services.Audit.Log(AuditCategory.AuthChange, target.Username, "Remote User Updated", $"Role: {target.RoleName}, active: {target.IsActive}");
        }
        RestartApiAndRefresh();
    }

    private void DeleteSelectedUser()
    {
        if (SelectedUserId is not { } id)
        {
            Info(FindForm(), "Select a remote user first.");
            return;
        }
        if (!ChannelActions.RequireAdmin(FindForm(), Services, "Delete remote user", "Enter the Master Admin Password to delete this remote user."))
            return;
        RemoteUser? existing;
        lock (Services.SyncRoot)
            existing = Services.Settings.RemoteUsers.FirstOrDefault(u => u.Id == id);
        if (existing == null) return;
        if (Services.GetRemoteUsersSnapshot().Count <= 1)
        {
            Error(FindForm(), "You cannot delete the last remaining remote user.");
            return;
        }
        if (!Confirm(FindForm(), $"Delete remote user '{existing.Username}'?\n\nAny active sessions for this user will be invalidated.", "Confirm delete"))
            return;
        lock (Services.SyncRoot)
        {
            var target = Services.Settings.RemoteUsers.FirstOrDefault(u => u.Id == id);
            if (target == null) return;
            Services.Settings.RemoteUsers.Remove(target);
            try { Services.Config.SaveSettings(Services.Settings); }
            catch (Exception ex)
            {
                Services.Settings.RemoteUsers.Add(target);
                Error(FindForm(), "Could not delete the remote user: " + ex.Message);
                return;
            }
            Services.Audit.Log(AuditCategory.AuthChange, target.Username, "Remote User Deleted", "Remote user removed and sessions invalidated.");
        }
        RestartApiAndRefresh();
    }

    private void RestartApiAndRefresh()
    {
        try { Services.RemoteApi.Stop(); } catch { }
        Services.ApplyRuntimeSettings(restartServers: true);
        RefreshFromServices();
    }

    private void OpenRemoteConsole()
    {
        using var login = new RemoteLoginForm();
        if (login.ShowDialog(FindForm()) == DialogResult.OK && login.Client != null && login.Session != null)
        {
            login.TransferClient();
            using var remote = new RemoteMainForm(login.Client, login.Session);
            remote.ShowDialog(FindForm());
        }
    }
}
