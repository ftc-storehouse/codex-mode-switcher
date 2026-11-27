using System.IO.Pipes;
using Microsoft.Win32;

namespace CodexModeSwitcher;

internal sealed class SwitcherTrayContext : ApplicationContext
{
    public const string WakePipeName = "CodexModeSwitcher.Wake";

    private readonly string? _codexHomeOverride;
    private readonly string? _appDataOverride;
    private readonly SwitcherSettings _settings;
    private readonly ModeBadgeForm _badgeForm = new();
    private readonly SwitcherFlyoutForm _flyoutForm = new();
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _menu = new();
    private readonly ContextMenuStrip _accountPopupMenu = new();
    private readonly SynchronizationContext _uiContext;
    private readonly WinEventWindowTracker _winEventTracker;

    private readonly ToolStripMenuItem _statusHeaderItem;
    private readonly ToolStripMenuItem _quickToggleItem;
    private readonly ToolStripMenuItem _switchAccountItem;
    private readonly ToolStripMenuItem _accountsSubMenu;
    private readonly ToolStripMenuItem _gatewaysRootItem;
    private readonly ToolStripMenuItem _loginChatGptItem;
    private readonly ToolStripMenuItem _restartDesktopItem;
    private readonly ToolStripMenuItem _autoRestartMenuItem;
    private readonly ToolStripMenuItem _showBadgeMenuItem;
    private readonly ToolStripMenuItem _resetBadgePosItem;
    private readonly ToolStripMenuItem _startupMenuItem;

    private readonly System.Windows.Forms.Timer _fallbackWindowTimer;
    private readonly System.Windows.Forms.Timer _statusPollTimer;
    private readonly CancellationTokenSource _cts = new();

    private SwitcherPalette _palette = SwitcherPalette.Current();
    private SwitcherStatusReport? _status;
    private CodexHostWindow? _currentCodexWindow;
    private bool _isSwitching;
    private int _trackQueued;
    private int _pollBusy;
    private int _disposed;

    public SwitcherTrayContext(string? codexHomeOverride = null, string? appDataOverride = null)
    {
        _codexHomeOverride = codexHomeOverride;
        _appDataOverride = appDataOverride;
        _settings = SwitcherSettings.Load(_appDataOverride);
        _ = _badgeForm.Handle;
        _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _statusHeaderItem = new ToolStripMenuItem("当前模式：正在读取…") { Enabled = false };
        _quickToggleItem = new ToolStripMenuItem("一键切换模式");
        _quickToggleItem.Click += async (_, _) => await HandleQuickToggleAsync();

        _switchAccountItem = new ToolStripMenuItem("切换到 ChatGPT 登录账号");
        _switchAccountItem.Click += async (_, _) =>
            await ExecuteInteractiveSwitchAsync(CodexModeKind.ChatGptAccount, null);

        _accountsSubMenu = new ToolStripMenuItem("切换 / 管理 ChatGPT 账号");
        _gatewaysRootItem = new ToolStripMenuItem("自定义 API 网关");

        var importAuthItem = new ToolStripMenuItem("导入新账号 (选择 auth.json)…");
        importAuthItem.Click += async (_, _) => await HandleImportAuthJsonAndSwitchAsync();

        _loginChatGptItem = new ToolStripMenuItem("浏览器登录新账号 (codex login)…");
        _loginChatGptItem.Click += async (_, _) => await HandleBrowserLoginNewAccountAsync();

        _restartDesktopItem = new ToolStripMenuItem("启动 / 重启 Codex 桌面端");
        _restartDesktopItem.Click += async (_, _) => await HandleManualRestartDesktopAsync();

        var repairSessionsItem = new ToolStripMenuItem("修复旧对话跨账号报错 (解锁并清洗加密块)");
        repairSessionsItem.Click += async (_, _) => await HandleRepairSessionsAsync();

        _autoRestartMenuItem = new ToolStripMenuItem("切换后自动重启运行中的桌面端")
        {
            CheckOnClick = true,
            Checked = _settings.AutoRestartDesktop
        };
        _autoRestartMenuItem.CheckedChanged += (_, _) =>
        {
            _settings.AutoRestartDesktop = _autoRestartMenuItem.Checked;
            _settings.TrySave(_appDataOverride);
            SyncFlyout();
        };

        _showBadgeMenuItem = new ToolStripMenuItem("在 Codex 窗口显示悬浮胶囊")
        {
            CheckOnClick = true,
            Checked = _settings.ShowWindowBadge
        };
        _showBadgeMenuItem.CheckedChanged += (_, _) =>
        {
            _settings.ShowWindowBadge = _showBadgeMenuItem.Checked;
            _settings.TrySave(_appDataOverride);
            if (!_settings.ShowWindowBadge && _badgeForm.Visible)
            {
                _badgeForm.Hide();
            }
            else
            {
                TrackCodexWindow();
            }
        };

        _resetBadgePosItem = new ToolStripMenuItem("重置悬浮胶囊位置");
        _resetBadgePosItem.Click += (_, _) =>
        {
            _settings.ResetBadgePlacement();
            _settings.TrySave(_appDataOverride);
            TrackCodexWindow();
        };

        _startupMenuItem = new ToolStripMenuItem("开机自动启动")
        {
            CheckOnClick = true,
            Checked = SwitcherSettings.IsRunAtStartupEnabled()
        };
        _startupMenuItem.CheckedChanged += (_, _) =>
        {
            SwitcherSettings.SetRunAtStartup(_startupMenuItem.Checked, Application.ExecutablePath);
        };

        var openPanelItem = new ToolStripMenuItem("打开模式切换面板…");
        openPanelItem.Click += (_, _) => ShowFlyoutAtBestAnchor();

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => ExitCleanly();

        _menu.Items.Add(_statusHeaderItem);
        _menu.Items.Add(_quickToggleItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_switchAccountItem);
        _menu.Items.Add(_accountsSubMenu);
        _menu.Items.Add(_gatewaysRootItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(openPanelItem);
        _menu.Items.Add(importAuthItem);
        _menu.Items.Add(_loginChatGptItem);
        _menu.Items.Add(repairSessionsItem);
        _menu.Items.Add(_restartDesktopItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_autoRestartMenuItem);
        _menu.Items.Add(_showBadgeMenuItem);
        _menu.Items.Add(_resetBadgePosItem);
        _menu.Items.Add(_startupMenuItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _accountPopupMenu.Closed += (_, _) =>
        {
            _uiContext.Post(_ => _flyoutForm.SuppressAutoClose = false, null);
        };

        _trayIcon = new NotifyIcon
        {
            Icon = TrayIconFactory.GetCachedModeIcon(CodexModeKind.CustomGateway, healthy: true),
            Text = "Codex 模式切换工具",
            ContextMenuStrip = _menu,
            Visible = true
        };
        _trayIcon.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                if (_flyoutForm.Visible)
                {
                    _flyoutForm.Hide();
                }
                else
                {
                    _flyoutForm.ShowNearCursor();
                }
            }
        };

        _badgeForm.BadgeClicked += (_, _) =>
        {
            if (_flyoutForm.Visible)
            {
                _flyoutForm.Hide();
            }
            else
            {
                _flyoutForm.ShowAnchored(_badgeForm.Bounds);
            }
        };
        _badgeForm.BadgeRightClicked += (_, screenPoint) => _menu.Show(screenPoint);
        _badgeForm.BadgeDragCompleted += (_, topLeft) =>
        {
            if (_currentCodexWindow is not null)
            {
                CodexDesktopController.CaptureDraggedPlacement(
                    _currentCodexWindow,
                    topLeft,
                    _badgeForm.Size,
                    _settings);
                _settings.TrySave(_appDataOverride);
                TrackCodexWindow();
            }
        };

        _flyoutForm.SwitchRequested += async (_, req) =>
            await ExecuteInteractiveSwitchAsync(req.TargetMode, req.ProviderId);
        _flyoutForm.AccountSwitchMenuRequested += (_, btnScreenBounds) =>
            ShowAccountSwitchPopup(btnScreenBounds);
        _flyoutForm.RefreshRequested += async (_, _) =>
            await RefreshStatusAsync(probeNetwork: true);
        _flyoutForm.BrowserLoginRequested += async (_, _) =>
            await HandleBrowserLoginNewAccountAsync();
        _flyoutForm.RestartDesktopRequested += async (_, _) =>
            await HandleManualRestartDesktopAsync();
        _flyoutForm.AutoRestartChanged += (_, enabled) =>
        {
            _settings.AutoRestartDesktop = enabled;
            _autoRestartMenuItem.Checked = enabled;
            _settings.TrySave(_appDataOverride);
        };

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        // Event-driven 144Hz window tracking + lightweight 750ms fallback timer
        _winEventTracker = new WinEventWindowTracker(ScheduleWindowTrack);
        _fallbackWindowTimer = new System.Windows.Forms.Timer { Interval = 750 };
        _fallbackWindowTimer.Tick += (_, _) => TrackCodexWindow();
        _fallbackWindowTimer.Start();

        _statusPollTimer = new System.Windows.Forms.Timer { Interval = 20000 };
        _statusPollTimer.Tick += async (_, _) => await RefreshStatusAsync(probeNetwork: true);
        _statusPollTimer.Start();

        TrackCodexWindow();
        _ = RefreshStatusAsync(probeNetwork: true);
        _ = RunWakePipeServerAsync(_cts.Token);
    }

    private void ScheduleWindowTrack()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _trackQueued, 1, 0) != 0)
        {
            return;
        }

        _uiContext.Post(_ =>
        {
            Interlocked.Exchange(ref _trackQueued, 0);
            TrackCodexWindow();
        }, null);
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        _palette = SwitcherPalette.Current();
        SyncUiFromStatus();
    }

    private void ShowFlyoutAtBestAnchor()
    {
        if (_badgeForm.Visible)
        {
            _flyoutForm.ShowAnchored(_badgeForm.Bounds);
        }
        else
        {
            _flyoutForm.ShowNearCursor();
        }
    }

    private void ShowAccountSwitchPopup(Rectangle anchorScreenBounds)
    {
        PopulateAccountMenuItems(_accountPopupMenu.Items);
        _flyoutForm.SuppressAutoClose = true;
        _accountPopupMenu.Show(new Point(anchorScreenBounds.Left, anchorScreenBounds.Bottom + 4));
    }

    private void PopulateAccountMenuItems(ToolStripItemCollection target)
    {
        target.Clear();
        var saved = _status?.Account.SavedAccounts
            ?? CodexAuthVault.ListSavedAccounts(_settings.SelectedChatGptAccountKey, _appDataOverride);
        var isAccountMode = _status?.Config.ActiveMode == CodexModeKind.ChatGptAccount;

        if (saved.Count == 0)
        {
            target.Add(new ToolStripMenuItem("暂无已保存的账号") { Enabled = false });
        }
        else
        {
            foreach (var acc in saved)
            {
                var item = new ToolStripMenuItem(acc.DisplayLabel)
                {
                    Checked = isAccountMode && acc.IsSelected
                };
                var capturedKey = acc.AccountKey;
                item.Click += async (_, _) => await SwitchToSavedAccountAndActivateAsync(capturedKey);
                target.Add(item);
            }
        }

        target.Add(new ToolStripSeparator());

        var importItem = new ToolStripMenuItem("➕ 导入新账号 (选择 auth.json)…");
        importItem.Click += async (_, _) => await HandleImportAuthJsonAndSwitchAsync();
        target.Add(importItem);

        var browserItem = new ToolStripMenuItem("🌐 浏览器登录新账号 (codex login)…");
        browserItem.Click += async (_, _) => await HandleBrowserLoginNewAccountAsync();
        target.Add(browserItem);

        var repairItem = new ToolStripMenuItem("🔧 修复旧对话跨账号报错并重启桌面端");
        repairItem.Click += async (_, _) => await HandleRepairSessionsAsync();
        target.Add(repairItem);

        if (saved.Count > 1)
        {
            var deleteMenu = new ToolStripMenuItem("移除已存账号");
            foreach (var acc in saved)
            {
                var delItem = new ToolStripMenuItem($"移除 {acc.DisplayLabel}");
                var capturedKey = acc.AccountKey;
                delItem.Click += async (_, _) =>
                {
                    CodexAuthVault.RemoveSavedAccount(capturedKey, _settings, _appDataOverride);
                    await RefreshStatusAsync(probeNetwork: false, feedbackOverride: "已移除该保存的账号。");
                };
                deleteMenu.DropDownItems.Add(delItem);
            }

            target.Add(deleteMenu);
        }
    }

    private async Task SwitchToSavedAccountAndActivateAsync(string accountKey)
    {
        if (_isSwitching)
        {
            return;
        }

        var codexHome = CodexConfigService.ResolveCodexHome(_codexHomeOverride);
        if (!CodexAuthVault.TrySelectSavedAccount(accountKey, codexHome, _settings, _appDataOverride, out var selectMsg))
        {
            SyncFlyout(selectMsg);
            return;
        }

        await ExecuteInteractiveSwitchAsync(CodexModeKind.ChatGptAccount, null, prefixMessage: selectMsg);
    }

    private void TrackCodexWindow()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!_settings.ShowWindowBadge)
        {
            if (_badgeForm.Visible)
            {
                _badgeForm.Hide();
            }

            return;
        }

        if (_badgeForm.IsDragging)
        {
            return;
        }

        var retainedHandle = _currentCodexWindow?.Handle ?? IntPtr.Zero;
        if (!CodexDesktopController.TryGetForegroundOrRetainedCodexWindow(retainedHandle, out var host))
        {
            _currentCodexWindow = null;
            if (_badgeForm.Visible)
            {
                _badgeForm.Hide();
            }

            return;
        }

        _currentCodexWindow = host;
        if (_status is not null)
        {
            _badgeForm.UpdateState(
                _status.Config.ActiveMode,
                _status.BadgeShortText,
                _status.IsCurrentModeHealthy,
                _isSwitching,
                _palette,
                host.Dpi);
        }

        var nextLocation = CodexDesktopController.CalculateBadgeLocation(host, _badgeForm.Size, _settings);
        if (_badgeForm.Location != nextLocation)
        {
            CodexDesktopController.MoveTopMostNoActivate(_badgeForm.Handle, nextLocation.X, nextLocation.Y);
        }

        if (!_badgeForm.Visible)
        {
            _badgeForm.Show();
        }
    }

    private async Task RefreshStatusAsync(bool probeNetwork, string? feedbackOverride = null)
    {
        if (Volatile.Read(ref _disposed) != 0
            || Interlocked.CompareExchange(ref _pollBusy, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var report = await Task.Run(() => SwitchCoordinator.QueryStatusAsync(
                _settings,
                _codexHomeOverride,
                _appDataOverride,
                probeNetwork,
                _cts.Token));

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _status = report;
            SyncUiFromStatus(feedbackOverride);
        }
        catch
        {
        }
        finally
        {
            Interlocked.Exchange(ref _pollBusy, 0);
        }
    }

    private async Task HandleQuickToggleAsync()
    {
        var current = _status?.Config ?? CodexConfigService.ReadSnapshot(_codexHomeOverride, _appDataOverride);
        if (current.ActiveMode == CodexModeKind.CustomGateway)
        {
            await ExecuteInteractiveSwitchAsync(CodexModeKind.ChatGptAccount, null);
        }
        else
        {
            var gwId = SwitchCoordinator.SelectDefaultGatewayId(current, _settings);
            await ExecuteInteractiveSwitchAsync(CodexModeKind.CustomGateway, gwId);
        }
    }

    private async Task ExecuteInteractiveSwitchAsync(
        CodexModeKind targetMode,
        string? providerId,
        string? prefixMessage = null)
    {
        if (_isSwitching)
        {
            return;
        }

        var codexHome = CodexConfigService.ResolveCodexHome(_codexHomeOverride);
        var shouldRestart = _settings.AutoRestartDesktop && CodexDesktopController.IsCodexDesktopRunning();

        if (shouldRestart)
        {
            var activity = CodexDesktopController.CheckRecentSessionActivity(codexHome, TimeSpan.FromSeconds(6));
            if (activity.IsLikelyBusy)
            {
                _flyoutForm.SuppressAutoClose = true;
                try
                {
                    var choice = MessageBox.Show(
                        $"检测到 Codex 会话文件在 {activity.SecondsSinceLastWrite:0} 秒前仍有写入。\n" +
                        "注意：必须重启 Codex 桌面端才能断开旧网关连接！\n\n" +
                        "【是】：立即重启桌面端并使新模式彻底生效（推荐）\n" +
                        "【否】：仅写配置，稍后自行重启\n" +
                        "【取消】：放弃切换",
                        "需要重启 Codex 桌面端",
                        MessageBoxButtons.YesNoCancel,
                        MessageBoxIcon.Warning);

                    if (choice == DialogResult.Cancel)
                    {
                        return;
                    }

                    if (choice == DialogResult.No)
                    {
                        shouldRestart = false;
                    }
                }
                finally
                {
                    _flyoutForm.SuppressAutoClose = false;
                }
            }
        }

        _isSwitching = true;
        SyncUiFromStatus("正在切换配置并同步进程…");

        try
        {
            // Fast switch without blocking on HTTP ping; ping asynchronously right after!
            var result = await Task.Run(() => SwitchCoordinator.ExecuteSwitchAsync(
                targetMode,
                providerId,
                restartRunningDesktop: shouldRestart,
                launchDesktopIfClosed: false,
                _settings,
                _codexHomeOverride,
                _appDataOverride,
                validateWithCli: false,
                probeNetworkAfter: false));

            _status = result.UpdatedStatus;
            _isSwitching = false;
            var finalMsg = string.IsNullOrWhiteSpace(prefixMessage)
                ? result.Message
                : $"{prefixMessage} {result.Message}";
            SyncUiFromStatus(finalMsg);

            _trayIcon.ShowBalloonTip(
                3000,
                result.Success ? "Codex 模式已切换" : "Codex 模式切换失败",
                finalMsg,
                result.Success
                    ? (result.NeedsChatGptBrowserLogin ? ToolTipIcon.Warning : ToolTipIcon.Info)
                    : ToolTipIcon.Error);

            // Non-blocking background gateway ping to refresh latency indicator
            if (targetMode == CodexModeKind.CustomGateway)
            {
                _ = RefreshStatusAsync(probeNetwork: true, feedbackOverride: finalMsg);
            }
        }
        catch (Exception ex)
        {
            _isSwitching = false;
            SyncUiFromStatus($"切换异常：{ex.Message}");
        }
    }

    private async Task HandleImportAuthJsonAndSwitchAsync()
    {
        _flyoutForm.SuppressAutoClose = true;
        string? selectedFile = null;
        try
        {
            using var dialog = new OpenFileDialog
            {
                Title = "选择 ChatGPT 登录凭证文件 (auth.json)",
                Filter = "JSON 凭证文件 (auth.json;*.json)|auth.json;*.json|所有文件 (*.*)|*.*",
                CheckFileExists = true,
                RestoreDirectory = true
            };

            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(downloads))
            {
                dialog.InitialDirectory = downloads;
            }

            if (dialog.ShowDialog() == DialogResult.OK)
            {
                selectedFile = dialog.FileName;
            }
        }
        finally
        {
            _flyoutForm.SuppressAutoClose = false;
        }

        if (string.IsNullOrWhiteSpace(selectedFile))
        {
            return;
        }

        var codexHome = CodexConfigService.ResolveCodexHome(_codexHomeOverride);
        var ok = CodexAuthVault.TryImportAuthFile(
            selectedFile,
            codexHome,
            CodexModeKind.ChatGptAccount,
            _appDataOverride,
            out var msg,
            _settings);

        if (!ok)
        {
            await RefreshStatusAsync(probeNetwork: false, feedbackOverride: msg);
            _trayIcon.ShowBalloonTip(3500, "凭证导入失败", msg, ToolTipIcon.Error);
            return;
        }

        // Immediately switch to ChatGPT Account mode, exit cc-switch, and sync desktop!
        await ExecuteInteractiveSwitchAsync(CodexModeKind.ChatGptAccount, null, prefixMessage: msg);
    }

    private async Task HandleBrowserLoginNewAccountAsync()
    {
        var codexHome = CodexConfigService.ResolveCodexHome(_codexHomeOverride);

        // Exit cc-switch immediately and switch config to ChatGPT mode before starting browser login.
        await Task.Run(() =>
        {
            CodexDesktopController.StopCcSwitchProcesses();
            CodexConfigService.SwitchMode(
                CodexModeKind.ChatGptAccount,
                null,
                _settings,
                codexHome,
                _appDataOverride,
                validateWithCodexCli: false,
                isolateGatewayBlocksInAccountMode: true);
        });

        var authPath = CodexAuthVault.GetAuthJsonPath(codexHome);
        var beforeTicks = File.Exists(authPath) ? File.GetLastWriteTimeUtc(authPath).Ticks : 0L;

        if (!CodexAuthVault.TryLaunchBrowserLoginForNewAccount(codexHome, _appDataOverride, out var msg))
        {
            await RefreshStatusAsync(probeNetwork: false, feedbackOverride: msg);
            return;
        }

        await RefreshStatusAsync(probeNetwork: false, feedbackOverride: msg);
        _trayIcon.ShowBalloonTip(3000, "ChatGPT 账号登录", msg, ToolTipIcon.Info);

        // Background watcher: capture newly written auth.json automatically upon OAuth completion!
        _ = WatchBrowserLoginCompletionAsync(codexHome, beforeTicks, _cts.Token);
    }

    private async Task WatchBrowserLoginCompletionAsync(string codexHome, long beforeTicks, CancellationToken token)
    {
        var authPath = CodexAuthVault.GetAuthJsonPath(codexHome);
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(3);

        while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
        {
            await Task.Delay(1000, token).ConfigureAwait(false);
            if (!File.Exists(authPath))
            {
                continue;
            }

            long writeTicks;
            try
            {
                writeTicks = File.GetLastWriteTimeUtc(authPath).Ticks;
            }
            catch
            {
                continue;
            }

            if (writeTicks <= beforeTicks)
            {
                continue;
            }

            var summary = CodexAuthVault.InspectAndSyncBackup(codexHome, _appDataOverride, allowEmbeddedSeed: null, _settings);
            if (!summary.IsLoggedIn)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(summary.SelectedAccountKey))
            {
                _settings.SelectedChatGptAccountKey = summary.SelectedAccountKey;
                _settings.TrySave(_appDataOverride);
            }

            CodexDesktopController.StopCcSwitchProcesses();
            if (_settings.AutoRestartDesktop && CodexDesktopController.IsCodexDesktopRunning())
            {
                await CodexDesktopController.RestartOrLaunchCodexDesktopAsync(
                    launchWhenNotRunning: false,
                    onAfterStoppedBeforeRelaunch: () => CodexDesktopController.SyncLocalThreadProviders(codexHome, "openai")).ConfigureAwait(false);
            }
            else
            {
                CodexDesktopController.SyncLocalThreadProviders(codexHome, "openai");
            }

            _uiContext.Post(async _ =>
            {
                await RefreshStatusAsync(probeNetwork: false, feedbackOverride: $"新账号登录成功：{summary.StatusText}");
                _trayIcon.ShowBalloonTip(3500, "新账号已保存并生效", summary.StatusText, ToolTipIcon.Info);
            }, null);
            return;
        }
    }

    private async Task HandleRepairSessionsAsync()
    {
        if (_isSwitching)
        {
            return;
        }

        _isSwitching = true;
        SyncFlyout("正在解锁历史会话并清理跨账号加密块…");
        try
        {
            var snap = CodexConfigService.ReadSnapshot(_codexHomeOverride, _appDataOverride);
            CodexAuthVault.InspectAndSyncBackup(snap.CodexHome, _appDataOverride, allowEmbeddedSeed: null, _settings);

            var targetProvider = snap.ActiveMode == CodexModeKind.CustomGateway && !string.IsNullOrWhiteSpace(snap.ActiveProviderId)
                ? snap.ActiveProviderId
                : "openai";

            if (snap.ActiveMode == CodexModeKind.ChatGptAccount)
            {
                CodexDesktopController.StopCcSwitchProcesses();
            }

            var cleanedFiles = 0;
            var wasRunning = CodexDesktopController.IsCodexDesktopRunning();
            var outcome = await Task.Run(() =>
                CodexDesktopController.RestartOrLaunchCodexDesktopAsync(
                    launchWhenNotRunning: false,
                    onAfterStoppedBeforeRelaunch: () =>
                    {
                        cleanedFiles = CodexDesktopController.SyncLocalThreadProviders(snap.CodexHome, targetProvider);
                    }));

            _isSwitching = false;
            var msg = $"已修复 {cleanedFiles} 个会话文件并解除账号绑定。" + (wasRunning ? " 已重启桌面端。" : string.Empty);
            await RefreshStatusAsync(probeNetwork: false, feedbackOverride: msg);
            _trayIcon.ShowBalloonTip(3500, "历史会话修复完成", msg, ToolTipIcon.Info);
        }
        finally
        {
            _isSwitching = false;
        }
    }

    private async Task HandleManualRestartDesktopAsync()
    {
        if (_isSwitching)
        {
            return;
        }

        _isSwitching = true;
        SyncFlyout("正在启动 / 重启 Codex 桌面端…");
        try
        {
            var snap = CodexConfigService.ReadSnapshot(_codexHomeOverride, _appDataOverride);
            var targetProvider = snap.ActiveMode == CodexModeKind.CustomGateway && !string.IsNullOrWhiteSpace(snap.ActiveProviderId)
                ? snap.ActiveProviderId
                : "openai";
            if (snap.ActiveMode == CodexModeKind.ChatGptAccount)
            {
                CodexDesktopController.StopCcSwitchProcesses();
            }

            var outcome = await Task.Run(() =>
                CodexDesktopController.RestartOrLaunchCodexDesktopAsync(
                    launchWhenNotRunning: true,
                    onAfterStoppedBeforeRelaunch: () => CodexDesktopController.SyncLocalThreadProviders(snap.CodexHome, targetProvider)));
            _isSwitching = false;
            await RefreshStatusAsync(probeNetwork: false, feedbackOverride: outcome.Message);
        }
        finally
        {
            _isSwitching = false;
        }
    }

    private void SyncUiFromStatus(string? feedback = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_status is not null)
        {
            _trayIcon.Icon = TrayIconFactory.GetCachedModeIcon(_status.Config.ActiveMode, _status.IsCurrentModeHealthy);
            _trayIcon.Text = _status.TrayTooltipText;
            _statusHeaderItem.Text = $"当前：{_status.BadgeShortText}" +
                (string.IsNullOrWhiteSpace(_status.Config.ActiveModel) ? string.Empty : $" ({_status.Config.ActiveModel})");

            if (_status.Config.ActiveMode == CodexModeKind.CustomGateway)
            {
                _quickToggleItem.Text = "⚡ 一键切换到 ChatGPT 登录账号";
            }
            else
            {
                var gw = SwitchCoordinator.SelectDefaultGatewayId(_status.Config, _settings) ?? "API";
                _quickToggleItem.Text = $"⚡ 一键切换到 自定义网关 ({gw})";
            }

            _switchAccountItem.Checked = _status.Config.ActiveMode == CodexModeKind.ChatGptAccount;
            PopulateAccountMenuItems(_accountsSubMenu.DropDownItems);
            RebuildGatewayMenuItems(_status);

            var dpi = _currentCodexWindow?.Dpi ?? 96u;
            _badgeForm.UpdateState(
                _status.Config.ActiveMode,
                _status.BadgeShortText,
                _status.IsCurrentModeHealthy,
                _isSwitching,
                _palette,
                dpi);
        }

        SyncFlyout(feedback);
        TrackCodexWindow();
    }

    private void SyncFlyout(string? feedback = null)
    {
        _flyoutForm.BindState(_status, _settings, _palette, _isSwitching, feedback);
    }

    private void RebuildGatewayMenuItems(SwitcherStatusReport report)
    {
        _gatewaysRootItem.DropDownItems.Clear();
        if (report.Config.CustomProviders.Count == 0)
        {
            _gatewaysRootItem.DropDownItems.Add(new ToolStripMenuItem("未在 config.toml 中配置网关") { Enabled = false });
            return;
        }

        foreach (var provider in report.Config.CustomProviders)
        {
            var isCurrent = report.Config.ActiveMode == CodexModeKind.CustomGateway
                && string.Equals(report.Config.ActiveProviderId, provider.Id, StringComparison.OrdinalIgnoreCase);
            var health = report.Gateways.FirstOrDefault(g => g.ProviderId.Equals(provider.Id, StringComparison.OrdinalIgnoreCase));
            var healthNote = health is not null ? $" · {health.StatusText}" : string.Empty;
            var item = new ToolStripMenuItem($"{provider.DisplayName} ({provider.Id}){healthNote}")
            {
                Checked = isCurrent
            };
            var capturedId = provider.Id;
            item.Click += async (_, _) => await ExecuteInteractiveSwitchAsync(CodexModeKind.CustomGateway, capturedId);
            _gatewaysRootItem.DropDownItems.Add(item);
        }
    }

    private async Task RunWakePipeServerAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    WakePipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                _uiContext.Post(_ => ShowFlyoutAtBestAnchor(), null);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(500, token).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private void ExitCleanly()
    {
        Dispose(true);
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _cts.Cancel();
            _winEventTracker.Dispose();
            _fallbackWindowTimer.Stop();
            _statusPollTimer.Stop();
            _fallbackWindowTimer.Dispose();
            _statusPollTimer.Dispose();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            TrayIconFactory.DisposeCachedIcons();
            _accountPopupMenu.Dispose();
            _menu.Dispose();
            _flyoutForm.Dispose();
            _badgeForm.Dispose();
            _cts.Dispose();
        }

        base.Dispose(disposing);
    }
}
