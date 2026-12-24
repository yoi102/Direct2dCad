using DialogHostAvalonia;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.Cloud.Contracts;
using Direct2dCad.ViewModels;
using global::Avalonia;
using global::Avalonia.Controls;
using global::Avalonia.Layout;
using global::Avalonia.Media;

namespace Direct2dCad.Avalonia.Views;

/// <summary>
/// Cross-platform modal dialog for signing into <c>Direct2dCad.Server</c>, managing multi-tenant workspaces,
/// opening/pushing cloud drawings, viewing revision history, managing checkout locks, and running server-side exports.
/// </summary>
internal sealed class CloudWorkspaceDialog : UserControl
{
    private readonly CloudWorkspaceService _cloud;
    private readonly MainViewModel _main;
    private readonly StackPanel _body = new() { Spacing = 10 };
    private readonly TextBlock _statusBanner = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, IsVisible = false };
    private readonly TextBlock _footerStatus = new() { FontSize = 11, Opacity = 0.75 };
    private Guid? _expandedRevisionsDrawingId;
    private IReadOnlyList<DrawingRevisionDto> _expandedRevisions = [];
    private bool _busy;

    public CloudWorkspaceDialog(CloudWorkspaceService cloud, MainViewModel main)
    {
        _cloud = cloud;
        _main = main;
        Width = 760;
        MaxHeight = 640;

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var closeButton = new Button { Content = "Close", HorizontalAlignment = HorizontalAlignment.Right };
        closeButton.Click += (_, _) => CloseDialog();
        DockPanel.SetDock(closeButton, global::Avalonia.Controls.Dock.Right);
        header.Children.Add(closeButton);
        header.Children.Add(new TextBlock
        {
            Text = "Direct2dCad Cloud Workspace",
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(header, global::Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(_statusBanner, global::Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(_footerStatus, global::Avalonia.Controls.Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(_statusBanner);
        root.Children.Add(_footerStatus);
        root.Children.Add(new ScrollViewer { Content = _body });

        Content = root;

        _cloud.StateChanged += OnCloudStateChanged;
        DetachedFromVisualTree += (_, _) => _cloud.StateChanged -= OnCloudStateChanged;
        RebuildContent();
    }

    private void OnCloudStateChanged() => RebuildContent();

    private void RebuildContent()
    {
        _body.Children.Clear();
        UpdateFooter();

        if (!_cloud.IsSignedIn)
        {
            BuildAuthView();
        }
        else
        {
            BuildWorkspaceView();
        }
    }

    private void UpdateFooter()
    {
        if (!_cloud.IsSignedIn)
        {
            _footerStatus.Text = $"Server: {_cloud.ServerUrl}  |  Not signed in";
            return;
        }

        var collab = _cloud.ActiveCollaborators.Count > 0
            ? $"  |  Collaborators ({_cloud.ActiveCollaborators.Count}): {string.Join(", ", _cloud.ActiveCollaborators.Select(c => c.DisplayName))}"
            : string.Empty;
        _footerStatus.Text = $"Server: {_cloud.ServerUrl}  |  User: {_cloud.Session!.User.DisplayName} ({_cloud.Session.User.Email})  |  Realtime: {_cloud.RealtimeStatus}{collab}";
    }

    private void BuildAuthView()
    {
        var serverBox = new TextBox { Text = _cloud.ServerUrl, PlaceholderText = "http://127.0.0.1:5290" };
        var emailBox = new TextBox { PlaceholderText = "engineer@company.com" };
        var nameBox = new TextBox { PlaceholderText = "Display Name (for Registration)" };
        var passwordBox = new TextBox { PlaceholderText = "Password (min 6 chars)", PasswordChar = '●' };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var loginBtn = new Button { Content = "Sign In", IsEnabled = !_busy };
        loginBtn.Click += async (_, _) => await RunActionAsync(async () =>
        {
            await _cloud.LoginAsync(serverBox.Text ?? string.Empty, emailBox.Text ?? string.Empty, passwordBox.Text ?? string.Empty);
            ShowBanner("Signed in successfully.", isError: false);
        });

        var registerBtn = new Button { Content = "Register & Sign In", IsEnabled = !_busy };
        registerBtn.Click += async (_, _) => await RunActionAsync(async () =>
        {
            var displayName = string.IsNullOrWhiteSpace(nameBox.Text) ? (emailBox.Text ?? "User").Split('@')[0] : nameBox.Text!;
            await _cloud.RegisterAsync(serverBox.Text ?? string.Empty, emailBox.Text ?? string.Empty, displayName, passwordBox.Text ?? string.Empty);
            ShowBanner("Account created and signed in.", isError: false);
        });

        actions.Children.Add(loginBtn);
        actions.Children.Add(registerBtn);

        _body.Children.Add(new TextBlock
        {
            Text = "Connect to a Direct2dCad.Server instance for multi-user workspaces, cloud revisions, editing locks, and server-side exports.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.8
        });
        _body.Children.Add(Labeled("Server URL", serverBox));
        _body.Children.Add(Labeled("Email", emailBox));
        _body.Children.Add(Labeled("Display Name (Registration)", nameBox));
        _body.Children.Add(Labeled("Password", passwordBox));
        _body.Children.Add(actions);
    }

    private void BuildWorkspaceView()
    {
        var topBar = new WrapPanel { Orientation = Orientation.Horizontal };
        var workspaceCombo = new ComboBox
        {
            Width = 240,
            ItemsSource = _cloud.Workspaces,
            SelectedItem = _cloud.SelectedWorkspace,
            Margin = new Thickness(0, 0, 8, 4)
        };
        workspaceCombo.ItemTemplate = new global::Avalonia.Controls.Templates.FuncDataTemplate<WorkspaceDto>((ws, _) =>
            new TextBlock { Text = ws is null ? string.Empty : $"{ws.Name} ({ws.Role})" });
        workspaceCombo.SelectionChanged += async (_, _) =>
        {
            if (workspaceCombo.SelectedItem is WorkspaceDto ws && ws.Id != _cloud.SelectedWorkspace?.Id)
                await RunActionAsync(() => _cloud.SelectWorkspaceAsync(ws.Id));
        };

        var refreshBtn = new Button { Content = "Refresh", IsEnabled = !_busy };
        refreshBtn.Click += async (_, _) => await RunActionAsync(() => _cloud.RefreshDrawingsAsync());

        var pushBtn = new Button
        {
            Content = "Push Active Tab to Cloud",
            IsEnabled = !_busy && _main.CurrentEditorTabViewModel is not null && _cloud.SelectedWorkspace?.Role >= WorkspaceRole.Editor
        };
        pushBtn.Click += async (_, _) => await RunActionAsync(async () =>
        {
            var saved = await _cloud.PushActiveTabToCloudAsync(_main);
            ShowBanner($"Uploaded drawing revision v{saved.Version}.", isError: false);
        });

        var signOutBtn = new Button { Content = "Sign Out", IsEnabled = !_busy };
        signOutBtn.Click += async (_, _) => await RunActionAsync(() => _cloud.SignOutAsync());

        topBar.Children.Add(workspaceCombo);
        topBar.Children.Add(pushBtn);
        topBar.Children.Add(refreshBtn);
        topBar.Children.Add(signOutBtn);
        _body.Children.Add(topBar);

        if (_cloud.SelectedWorkspace?.Role >= WorkspaceRole.Editor)
        {
            var newDrawingRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var newNameBox = new TextBox { Width = 260, PlaceholderText = "New cloud drawing name..." };
            var createBtn = new Button { Content = "+ New Drawing", IsEnabled = !_busy };
            createBtn.Click += async (_, _) => await RunActionAsync(async () =>
            {
                if (string.IsNullOrWhiteSpace(newNameBox.Text))
                    throw new InvalidOperationException("Enter a drawing name first.");
                var created = await _cloud.CreateDrawingAsync(newNameBox.Text);
                ShowBanner($"Created cloud drawing '{created.Name}'.", isError: false);
            });
            newDrawingRow.Children.Add(newNameBox);
            newDrawingRow.Children.Add(createBtn);

            var newWsBox = new TextBox { Width = 180, PlaceholderText = "New workspace..." };
            var createWsBtn = new Button { Content = "+ Workspace", IsEnabled = !_busy };
            createWsBtn.Click += async (_, _) => await RunActionAsync(async () =>
            {
                if (string.IsNullOrWhiteSpace(newWsBox.Text))
                    throw new InvalidOperationException("Enter a workspace name first.");
                await _cloud.CreateWorkspaceAsync(newWsBox.Text);
                ShowBanner($"Created workspace '{newWsBox.Text}'.", isError: false);
            });
            newDrawingRow.Children.Add(newWsBox);
            newDrawingRow.Children.Add(createWsBtn);
            _body.Children.Add(newDrawingRow);
        }

        if (_cloud.SelectedWorkspace?.Role == WorkspaceRole.Owner)
        {
            var inviteRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var inviteEmail = new TextBox { Width = 240, PlaceholderText = "Invite member email..." };
            var roleBox = new ComboBox
            {
                Width = 110,
                ItemsSource = new[] { WorkspaceRole.Viewer, WorkspaceRole.Editor, WorkspaceRole.Owner },
                SelectedIndex = 1
            };
            var inviteBtn = new Button { Content = "Invite Member", IsEnabled = !_busy };
            inviteBtn.Click += async (_, _) => await RunActionAsync(async () =>
            {
                if (string.IsNullOrWhiteSpace(inviteEmail.Text))
                    throw new InvalidOperationException("Enter a user email to invite.");
                var role = roleBox.SelectedItem is WorkspaceRole r ? r : WorkspaceRole.Editor;
                var member = await _cloud.AddMemberAsync(inviteEmail.Text, role);
                ShowBanner($"Added {member.DisplayName} ({member.Email}) as {member.Role}.", isError: false);
            });
            inviteRow.Children.Add(inviteEmail);
            inviteRow.Children.Add(roleBox);
            inviteRow.Children.Add(inviteBtn);
            _body.Children.Add(inviteRow);
        }

        if (_cloud.Drawings.Count == 0)
        {
            _body.Children.Add(new TextBlock
            {
                Text = "No drawings in this workspace yet. Create a new cloud drawing or push your active drawing tab.",
                Opacity = 0.7,
                Margin = new Thickness(0, 12, 0, 0)
            });
            return;
        }

        foreach (var drawing in _cloud.Drawings)
            _body.Children.Add(BuildDrawingCard(drawing));
    }

    private Control BuildDrawingCard(DrawingSummaryDto drawing)
    {
        var card = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8),
            BorderBrush = new SolidColorBrush(Color.FromArgb(64, 128, 128, 128))
        };

        var stack = new StackPanel { Spacing = 4 };
        var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleLine.Children.Add(new TextBlock { Text = drawing.Name, FontWeight = FontWeight.SemiBold, FontSize = 13 });
        titleLine.Children.Add(new TextBlock { Text = $"v{drawing.CurrentVersion}", Opacity = 0.75, FontSize = 12 });
        titleLine.Children.Add(new TextBlock { Text = $"{drawing.EntityCount} entities", Opacity = 0.75, FontSize = 12 });
        titleLine.Children.Add(new TextBlock { Text = $"{Math.Max(1, drawing.SizeBytes / 1024)} KB", Opacity = 0.75, FontSize = 12 });
        if (drawing.ActiveLock is { } lockInfo)
        {
            titleLine.Children.Add(new TextBlock
            {
                Text = $"[Locked by {lockInfo.HolderDisplayName}]",
                Foreground = new SolidColorBrush(Color.FromRgb(230, 145, 56)),
                FontSize = 12,
                FontWeight = FontWeight.SemiBold
            });
        }
        stack.Children.Add(titleLine);

        stack.Children.Add(new TextBlock
        {
            Text = $"Updated {drawing.UpdatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm} by {drawing.UpdatedByName}",
            FontSize = 11,
            Opacity = 0.7
        });

        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        var openBtn = new Button { Content = "Open", IsEnabled = !_busy };
        openBtn.Click += async (_, _) => await RunActionAsync(async () =>
        {
            await _cloud.OpenDrawingInEditorAsync(_main, drawing);
            CloseDialog();
        });
        actions.Children.Add(openBtn);

        var canEdit = _cloud.SelectedWorkspace?.Role >= WorkspaceRole.Editor;
        if (canEdit)
        {
            var isLockedByMe = drawing.ActiveLock?.HolderUserId == _cloud.Session?.User.Id;
            var lockBtn = new Button { Content = isLockedByMe ? "Unlock" : "Lock", IsEnabled = !_busy };
            lockBtn.Click += async (_, _) => await RunActionAsync(async () =>
            {
                if (isLockedByMe)
                {
                    await _cloud.ReleaseLockAsync(drawing.Id);
                    ShowBanner($"Unlocked '{drawing.Name}'.", isError: false);
                }
                else
                {
                    await _cloud.AcquireLockAsync(drawing.Id);
                    ShowBanner($"Locked '{drawing.Name}' for editing.", isError: false);
                }
            });
            actions.Children.Add(lockBtn);
        }

        var revBtn = new Button { Content = "Revisions", IsEnabled = !_busy };
        revBtn.Click += async (_, _) => await RunActionAsync(async () =>
        {
            if (_expandedRevisionsDrawingId == drawing.Id)
            {
                _expandedRevisionsDrawingId = null;
                _expandedRevisions = [];
            }
            else
            {
                _expandedRevisions = await _cloud.ListRevisionsAsync(drawing.Id);
                _expandedRevisionsDrawingId = drawing.Id;
            }
            RebuildContent();
        });
        actions.Children.Add(revBtn);

        foreach (var format in new[] { CloudExportFormat.Pdf, CloudExportFormat.Svg, CloudExportFormat.Dxf, CloudExportFormat.Png })
        {
            var fmt = format;
            var expBtn = new Button { Content = fmt.ToString().ToUpperInvariant(), IsEnabled = !_busy };
            expBtn.Click += async (_, _) => await RunActionAsync(() => _cloud.ExportDrawingAsync(drawing, fmt));
            actions.Children.Add(expBtn);
        }

        if (canEdit)
        {
            var deleteBtn = new Button { Content = "Delete", IsEnabled = !_busy };
            deleteBtn.Click += async (_, _) => await RunActionAsync(async () =>
            {
                await _cloud.DeleteDrawingAsync(drawing.Id);
                ShowBanner($"Deleted '{drawing.Name}'.", isError: false);
            });
            actions.Children.Add(deleteBtn);
        }

        stack.Children.Add(actions);

        if (_expandedRevisionsDrawingId == drawing.Id && _expandedRevisions.Count > 0)
        {
            var revPanel = new StackPanel { Spacing = 3, Margin = new Thickness(12, 4, 0, 0) };
            foreach (var rev in _expandedRevisions.Take(10))
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(new TextBlock
                {
                    Text = $"v{rev.Version} · {rev.CreatedAtUtc.ToLocalTime():MM-dd HH:mm} · {rev.CreatedByName} · {rev.EntityCount} entities" +
                           (string.IsNullOrWhiteSpace(rev.Comment) ? string.Empty : $" · {rev.Comment}"),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                });
                if (canEdit && rev.Version != drawing.CurrentVersion)
                {
                    var targetVersion = rev.Version;
                    var restoreBtn = new Button { Content = "Restore", FontSize = 11, Padding = new Thickness(6, 2), IsEnabled = !_busy };
                    restoreBtn.Click += async (_, _) => await RunActionAsync(async () =>
                    {
                        await _cloud.RestoreRevisionAsync(drawing.Id, targetVersion);
                        _expandedRevisions = await _cloud.ListRevisionsAsync(drawing.Id);
                    });
                    row.Children.Add(restoreBtn);
                }
                revPanel.Children.Add(row);
            }
            stack.Children.Add(revPanel);
        }

        card.Child = stack;
        return card;
    }

    private static StackPanel Labeled(string label, Control input)
    {
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 11, Opacity = 0.75 });
        panel.Children.Add(input);
        return panel;
    }

    private async Task RunActionAsync(Func<Task> action)
    {
        if (_busy)
            return;
        _busy = true;
        RebuildContent();
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, isError: true);
        }
        finally
        {
            _busy = false;
            RebuildContent();
        }
    }

    private void ShowBanner(string message, bool isError)
    {
        _statusBanner.Text = message;
        _statusBanner.Foreground = isError
            ? new SolidColorBrush(Color.FromRgb(220, 72, 72))
            : new SolidColorBrush(Color.FromRgb(64, 168, 96));
        _statusBanner.IsVisible = true;
    }

    private static void CloseDialog()
    {
        if (DialogHost.IsDialogOpen("Root"))
            DialogHost.Close("Root");
    }
}
