using System.Drawing.Drawing2D;

namespace CodexModeSwitcher;

internal sealed record ModeSwitchRequestEventArgs(
    CodexModeKind TargetMode,
    string? ProviderId);

internal sealed class SwitcherFlyoutForm : Form
{
    private const int CsDropShadow = 0x00020000;

    private enum HoverZone
    {
        None = 0,
        Refresh,
        AccountCard,
        AccountSwitch,
        GatewayCard,
        GatewayCycle,
        AutoRestart,
        AutoQuotaFailover,
        ImportAuth,
        RestartDesktop
    }

    private SwitcherPalette _palette = SwitcherPalette.Current();
    private SwitcherStatusReport? _status;
    private string? _selectedGatewayId;
    private string? _bannerFeedback;
    private bool _isBusy;
    private bool _suppressAutoClose;

    private Rectangle _refreshRect;
    private Rectangle _accountCardRect;
    private Rectangle _accountSwitchRect;
    private Rectangle _gatewayCardRect;
    private Rectangle _gatewayCycleRect;
    private Rectangle _autoRestartRect;
    private Rectangle _autoFailoverRect;
    private Rectangle _loginBtnRect;
    private Rectangle _restartBtnRect;

    private HoverZone _hoverZone = HoverZone.None;
    private bool _autoRestartChecked = true;
    private bool _autoFailoverChecked = true;

    private int _cachedFontDpi;
    private Font? _titleFont;
    private Font? _cardTitleFont;
    private Font? _bodyFont;
    private Font? _smallFont;

    public SwitcherFlyoutForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = _palette.Surface;
        Size = new Size(376, 326);
    }

    public event EventHandler<ModeSwitchRequestEventArgs>? SwitchRequested;
    public event EventHandler<Rectangle>? AccountSwitchMenuRequested;
    public event EventHandler? RefreshRequested;
    public event EventHandler? BrowserLoginRequested;
    public event EventHandler? RestartDesktopRequested;
    public event EventHandler<bool>? AutoRestartChanged;
    public event EventHandler<bool>? AutoFailoverChanged;

    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool SuppressAutoClose
    {
        get => _suppressAutoClose;
        set => _suppressAutoClose = value;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= CsDropShadow;
            return cp;
        }
    }

    public void BindState(
        SwitcherStatusReport? status,
        SwitcherSettings settings,
        SwitcherPalette palette,
        bool isBusy,
        string? feedbackMessage = null)
    {
        _status = status;
        _palette = palette;
        _isBusy = isBusy;
        _autoRestartChecked = settings.AutoRestartDesktop;
        _autoFailoverChecked = settings.AutoFailoverOnQuotaZero;
        if (feedbackMessage is not null)
        {
            _bannerFeedback = feedbackMessage;
        }

        if (status is not null)
        {
            if (status.Config.ActiveMode == CodexModeKind.CustomGateway
                && !string.IsNullOrWhiteSpace(status.Config.ActiveProviderId))
            {
                _selectedGatewayId = status.Config.ActiveProviderId;
            }
            else if (string.IsNullOrWhiteSpace(_selectedGatewayId)
                || !status.Config.CustomProviders.Any(p => p.Id.Equals(_selectedGatewayId, StringComparison.OrdinalIgnoreCase)))
            {
                _selectedGatewayId = SwitchCoordinator.SelectDefaultGatewayId(status.Config, settings);
            }
        }

        BackColor = palette.Surface;
        ApplyDpiLayout();
        Invalidate();
    }

    public void ShowAnchored(Rectangle anchorScreenBounds)
    {
        _bannerFeedback = null;
        _hoverZone = HoverZone.None;
        ApplyDpiLayout();

        var screen = Screen.FromRectangle(anchorScreenBounds).WorkingArea;
        var x = anchorScreenBounds.Right - Width;
        if (x < screen.Left + 8)
        {
            x = anchorScreenBounds.Left;
        }

        x = Math.Clamp(x, screen.Left + 8, Math.Max(screen.Left + 8, screen.Right - Width - 8));

        var gap = ScalePx(6);
        var y = anchorScreenBounds.Bottom + gap;
        if (y + Height > screen.Bottom - 8)
        {
            y = anchorScreenBounds.Top - Height - gap;
        }

        y = Math.Clamp(y, screen.Top + 8, Math.Max(screen.Top + 8, screen.Bottom - Height - 8));

        Location = new Point(x, y);
        if (!Visible)
        {
            Show();
        }

        Activate();
        Focus();
    }

    public void ShowNearCursor()
    {
        var cursor = Cursor.Position;
        ShowAnchored(new Rectangle(cursor.X - 12, cursor.Y - 12, 24, 24));
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!_suppressAutoClose && Visible)
        {
            Hide();
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Hide();
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplyDpiLayout();
        Invalidate();
    }

    private int ScalePx(double dip)
    {
        var dpi = DeviceDpi > 0 ? DeviceDpi : 96;
        return (int)Math.Round(dip * dpi / 96.0, MidpointRounding.AwayFromZero);
    }

    private void EnsureFonts()
    {
        var dpi = DeviceDpi > 0 ? DeviceDpi : 96;
        if (_cachedFontDpi == dpi && _titleFont is not null)
        {
            return;
        }

        DisposeCachedFonts();
        _cachedFontDpi = dpi;
        Font Make(double px96, bool semibold) =>
            new(semibold ? "Segoe UI Semibold" : "Segoe UI", (float)Math.Round(px96 * dpi / 96.0, 2), FontStyle.Regular, GraphicsUnit.Pixel);

        _titleFont = Make(14.5, true);
        _cardTitleFont = Make(13.0, true);
        _bodyFont = Make(11.5, false);
        _smallFont = Make(10.8, false);
    }

    private void DisposeCachedFonts()
    {
        _titleFont?.Dispose();
        _cardTitleFont?.Dispose();
        _bodyFont?.Dispose();
        _smallFont?.Dispose();
        _titleFont = null;
        _cardTitleFont = null;
        _bodyFont = null;
        _smallFont = null;
        _cachedFontDpi = 0;
    }

    private void ApplyDpiLayout()
    {
        var w = ScalePx(380);
        var pad = ScalePx(16);
        var headerH = ScalePx(28);
        var statusH = ScalePx(54);
        var cardH = ScalePx(70);
        var checkH = ScalePx(26);
        var btnH = ScalePx(32);
        var gap = ScalePx(10);

        var y = pad;
        _refreshRect = new Rectangle(w - pad - ScalePx(64), y, ScalePx(64), headerH);
        y += headerH + ScalePx(8) + statusH + gap;

        _accountCardRect = new Rectangle(pad, y, w - (2 * pad), cardH);
        _accountSwitchRect = new Rectangle(
            _accountCardRect.Right - ScalePx(84),
            _accountCardRect.Top + ScalePx(9),
            ScalePx(74),
            ScalePx(24));
        y += cardH + gap;

        _gatewayCardRect = new Rectangle(pad, y, w - (2 * pad), cardH);
        _gatewayCycleRect = (_status?.Config.CustomProviders.Count ?? 0) > 1
            ? new Rectangle(_gatewayCardRect.Right - ScalePx(78), _gatewayCardRect.Top + ScalePx(9), ScalePx(68), ScalePx(24))
            : Rectangle.Empty;
        y += cardH + gap;

        _autoRestartRect = new Rectangle(pad, y, w - (2 * pad), checkH);
        y += checkH + ScalePx(4);

        _autoFailoverRect = new Rectangle(pad, y, w - (2 * pad), checkH);
        y += checkH + ScalePx(8);

        var btnGap = ScalePx(8);
        var halfW = (w - (2 * pad) - btnGap) / 2;
        _loginBtnRect = new Rectangle(pad, y, halfW, btnH);
        _restartBtnRect = new Rectangle(pad + halfW + btnGap, y, w - (2 * pad) - halfW - btnGap, btnH);
        y += btnH + pad;

        if (Width != w || Height != y)
        {
            Size = new Size(w, y);
            using var path = GraphicsPaths.RoundedRect(new Rectangle(0, 0, w, y), ScalePx(12));
            Region?.Dispose();
            Region = new Region(path);
        }
    }

    private HoverZone HitTestZone(Point pt)
    {
        if (_isBusy)
        {
            return HoverZone.None;
        }

        if (_refreshRect.Contains(pt)) return HoverZone.Refresh;
        if (_accountSwitchRect.Contains(pt)) return HoverZone.AccountSwitch;
        if (_accountCardRect.Contains(pt)) return HoverZone.AccountCard;
        if (!_gatewayCycleRect.IsEmpty && _gatewayCycleRect.Contains(pt)) return HoverZone.GatewayCycle;
        if (_gatewayCardRect.Contains(pt) && GetSelectedGateway() is not null) return HoverZone.GatewayCard;
        if (_autoRestartRect.Contains(pt)) return HoverZone.AutoRestart;
        if (_autoFailoverRect.Contains(pt)) return HoverZone.AutoQuotaFailover;
        if (_loginBtnRect.Contains(pt)) return HoverZone.ImportAuth;
        if (_restartBtnRect.Contains(pt)) return HoverZone.RestartDesktop;
        return HoverZone.None;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var nextZone = HitTestZone(e.Location);
        if (nextZone == _hoverZone)
        {
            return; // Zero redundant repaints on high-polling-rate mice!
        }

        _hoverZone = nextZone;
        Cursor = nextZone != HoverZone.None ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverZone != HoverZone.None)
        {
            _hoverZone = HoverZone.None;
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || _isBusy)
        {
            return;
        }

        switch (HitTestZone(e.Location))
        {
            case HoverZone.Refresh:
                RefreshRequested?.Invoke(this, EventArgs.Empty);
                break;

            case HoverZone.AccountSwitch:
                AccountSwitchMenuRequested?.Invoke(this, RectangleToScreen(_accountSwitchRect));
                break;

            case HoverZone.AccountCard:
                SwitchRequested?.Invoke(this, new ModeSwitchRequestEventArgs(CodexModeKind.ChatGptAccount, null));
                break;

            case HoverZone.GatewayCycle:
                if (_status is not null && _status.Config.CustomProviders.Count > 1)
                {
                    var providers = _status.Config.CustomProviders;
                    var idx = providers
                        .Select((p, index) => (p, index))
                        .FirstOrDefault(x => x.p.Id.Equals(_selectedGatewayId, StringComparison.OrdinalIgnoreCase)).index;
                    _selectedGatewayId = providers[(idx + 1) % providers.Count].Id;
                    Invalidate();
                }

                break;

            case HoverZone.GatewayCard:
                SwitchRequested?.Invoke(this, new ModeSwitchRequestEventArgs(CodexModeKind.CustomGateway, _selectedGatewayId));
                break;

            case HoverZone.AutoRestart:
                _autoRestartChecked = !_autoRestartChecked;
                AutoRestartChanged?.Invoke(this, _autoRestartChecked);
                Invalidate();
                break;

            case HoverZone.AutoQuotaFailover:
                _autoFailoverChecked = !_autoFailoverChecked;
                AutoFailoverChanged?.Invoke(this, _autoFailoverChecked);
                Invalidate();
                break;

            case HoverZone.ImportAuth:
                BrowserLoginRequested?.Invoke(this, EventArgs.Empty);
                break;

            case HoverZone.RestartDesktop:
                RestartDesktopRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        EnsureFonts();

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var pad = ScalePx(16);
        var radius = ScalePx(12);
        using var bgBrush = new SolidBrush(_palette.Surface);
        using var outerPath = GraphicsPaths.RoundedRect(new Rectangle(0, 0, Width, Height), radius);
        g.FillPath(bgBrush, outerPath);

        using var borderPen = new Pen(_palette.Border, Math.Max(1f, DeviceDpi / 96f));
        using var borderPath = GraphicsPaths.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), radius);
        g.DrawPath(borderPen, borderPath);

        // Header
        var headerBounds = new Rectangle(pad, pad, Width - (2 * pad) - _refreshRect.Width, ScalePx(28));
        TextRenderer.DrawText(
            g,
            "Codex 桌面端模式切换",
            _titleFont!,
            headerBounds,
            _palette.TextPrimary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

        DrawPillButton(
            g,
            _refreshRect,
            _isBusy ? "处理中…" : "刷新状态",
            _smallFont!,
            hovered: _hoverZone == HoverZone.Refresh,
            accentOutline: false);

        // Status summary box
        var statusTop = pad + ScalePx(28) + ScalePx(8);
        var statusBox = new Rectangle(pad, statusTop, Width - (2 * pad), ScalePx(54));
        using (var statusPath = GraphicsPaths.RoundedRect(statusBox, ScalePx(8)))
        using (var statusBrush = new SolidBrush(_palette.CardBackground))
        {
            g.FillPath(statusBrush, statusPath);
            g.DrawPath(borderPen, statusPath);
        }

        var statusLine1 = BuildPrimaryStatusLine();
        var statusLine2 = _bannerFeedback ?? BuildSecondaryDiagnosticLine();
        var dotColor = (_status?.IsCurrentModeHealthy ?? false) ? _palette.HealthyDot : _palette.WarningDot;
        var dotSz = ScalePx(8);
        using (var dotBrush = new SolidBrush(dotColor))
        {
            g.FillEllipse(dotBrush, statusBox.Left + ScalePx(12), statusBox.Top + ScalePx(13), dotSz, dotSz);
        }

        TextRenderer.DrawText(
            g,
            statusLine1,
            _cardTitleFont!,
            new Rectangle(statusBox.Left + ScalePx(26), statusBox.Top + ScalePx(6), statusBox.Width - ScalePx(36), ScalePx(22)),
            _palette.TextPrimary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        TextRenderer.DrawText(
            g,
            statusLine2,
            _smallFont!,
            new Rectangle(statusBox.Left + ScalePx(12), statusBox.Top + ScalePx(29), statusBox.Width - ScalePx(24), ScalePx(20)),
            _bannerFeedback is not null ? _palette.AccentGateway : _palette.TextSecondary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        // Card 1: ChatGPT Login Account + [切换账号 ▾] button
        var isAccountActive = _status?.Config.ActiveMode == CodexModeKind.ChatGptAccount;
        var accountSub = BuildAccountCardSubtitle();
        DrawModeCard(
            g,
            _accountCardRect,
            title: "ChatGPT 登录账号",
            subtitle: accountSub,
            badge: isAccountActive ? "当前使用" : "点击切换",
            isActive: isAccountActive,
            isHovered: _hoverZone == HoverZone.AccountCard,
            accentColor: _palette.AccentAccount,
            _cardTitleFont!,
            _smallFont!,
            reserveRightWidth: _accountSwitchRect.Width + ScalePx(8));

        DrawPillButton(
            g,
            _accountSwitchRect,
            "切换账号 ▾",
            _smallFont!,
            hovered: _hoverZone == HoverZone.AccountSwitch,
            accentOutline: false);

        // Card 2: Custom Gateway + optional [换网关 ↻] button
        var selectedGateway = GetSelectedGateway();
        var isGatewayActive = _status?.Config.ActiveMode == CodexModeKind.CustomGateway
            && (_selectedGatewayId is null
                || string.Equals(_status.Config.ActiveProviderId, _selectedGatewayId, StringComparison.OrdinalIgnoreCase));
        var gwTitle = selectedGateway is not null
            ? $"自定义网关 · {selectedGateway.DisplayName} ({selectedGateway.ProviderId})"
            : "自定义 API 网关 (未配置)";
        var gwSub = selectedGateway is not null
            ? $"{selectedGateway.BaseUrl ?? "默认地址"} · {selectedGateway.StatusText}"
            : "请在 ~/.codex/config.toml 中配置 [model_providers.<id>]";

        DrawModeCard(
            g,
            _gatewayCardRect,
            title: gwTitle,
            subtitle: gwSub,
            badge: isGatewayActive ? "当前使用" : (selectedGateway is not null ? "点击切换" : "不可用"),
            isActive: isGatewayActive,
            isHovered: _hoverZone == HoverZone.GatewayCard,
            accentColor: _palette.AccentGateway,
            _cardTitleFont!,
            _smallFont!,
            reserveRightWidth: _gatewayCycleRect.IsEmpty ? 0 : _gatewayCycleRect.Width + ScalePx(8));

        if (!_gatewayCycleRect.IsEmpty)
        {
            DrawPillButton(
                g,
                _gatewayCycleRect,
                "换网关 ↻",
                _smallFont!,
                hovered: _hoverZone == HoverZone.GatewayCycle,
                accentOutline: false);
        }

        // Auto-restart & Quota zero auto-failover checkbox rows
        DrawCheckboxRow(g, _autoRestartRect, "切换后自动重启运行中的 Codex 桌面端", _autoRestartChecked, _bodyFont!);
        DrawCheckboxRow(g, _autoFailoverRect, "5小时额度为 0 时自动切换可用账号或网关", _autoFailoverChecked, _bodyFont!);

        // Footer action buttons
        var highlightLogin = _status is { Account.HasVaultBackup: false, Account.IsLoggedIn: false }
            || _status is { Account.IsExpired: true }
            || _status is { Account.HasRefreshToken: false };
        DrawPillButton(
            g,
            _loginBtnRect,
            "浏览器登录账号",
            _bodyFont!,
            hovered: _hoverZone == HoverZone.ImportAuth,
            accentOutline: highlightLogin);

        var desktopBtnText = _status?.IsDesktopRunning == true ? "重启 Codex 桌面端" : "启动 Codex 桌面端";
        DrawPillButton(
            g,
            _restartBtnRect,
            desktopBtnText,
            _bodyFont!,
            hovered: _hoverZone == HoverZone.RestartDesktop,
            accentOutline: false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeCachedFonts();
            Region?.Dispose();
            Region = null;
        }

        base.Dispose(disposing);
    }

    private void DrawModeCard(
        Graphics g,
        Rectangle rect,
        string title,
        string subtitle,
        string badge,
        bool isActive,
        bool isHovered,
        Color accentColor,
        Font titleFont,
        Font subtitleFont,
        int reserveRightWidth = 0)
    {
        var radius = ScalePx(10);
        var bg = isActive
            ? _palette.CardActiveBackground
            : isHovered
                ? _palette.CardHover
                : _palette.CardBackground;
        var stroke = isActive ? accentColor : (isHovered ? accentColor : _palette.Border);
        var strokeW = isActive ? Math.Max(1.6f, 1.6f * DeviceDpi / 96f) : Math.Max(1f, DeviceDpi / 96f);

        using var path = GraphicsPaths.RoundedRect(rect, radius);
        using var fill = new SolidBrush(bg);
        using var pen = new Pen(stroke, strokeW);
        g.FillPath(fill, path);
        g.DrawPath(pen, path);

        var badgeW = ScalePx(64);
        var badgeH = ScalePx(24);
        var badgeRect = new Rectangle(
            rect.Right - ScalePx(10) - badgeW - reserveRightWidth,
            rect.Top + ScalePx(9),
            badgeW,
            badgeH);

        using (var badgePath = GraphicsPaths.RoundedRect(badgeRect, ScalePx(6)))
        using (var badgeFill = new SolidBrush(isActive ? accentColor : _palette.Surface))
        {
            g.FillPath(badgeFill, badgePath);
            if (!isActive)
            {
                using var badgeBorder = new Pen(_palette.Border, 1f);
                g.DrawPath(badgeBorder, badgePath);
            }
        }

        TextRenderer.DrawText(
            g,
            badge,
            subtitleFont,
            badgeRect,
            isActive ? Color.White : _palette.TextSecondary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

        var titleBounds = new Rectangle(
            rect.Left + ScalePx(14),
            rect.Top + ScalePx(9),
            Math.Max(40, badgeRect.Left - rect.Left - ScalePx(18)),
            ScalePx(24));
        TextRenderer.DrawText(
            g,
            title,
            titleFont,
            titleBounds,
            _palette.TextPrimary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        var subBounds = new Rectangle(
            rect.Left + ScalePx(14),
            rect.Top + ScalePx(38),
            rect.Width - ScalePx(28),
            ScalePx(22));
        TextRenderer.DrawText(
            g,
            subtitle,
            subtitleFont,
            subBounds,
            _palette.TextSecondary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    private void DrawCheckboxRow(Graphics g, Rectangle rect, string text, bool isChecked, Font font)
    {
        var boxSz = ScalePx(16);
        var boxRect = new Rectangle(rect.Left + ScalePx(2), rect.Top + ((rect.Height - boxSz) / 2), boxSz, boxSz);
        using var boxPath = GraphicsPaths.RoundedRect(boxRect, ScalePx(4));
        using var fill = new SolidBrush(isChecked ? _palette.AccentGateway : _palette.CardBackground);
        g.FillPath(fill, boxPath);

        if (!isChecked)
        {
            using var pen = new Pen(_palette.Border, 1f);
            g.DrawPath(pen, boxPath);
        }
        else
        {
            using var checkPen = new Pen(Color.White, Math.Max(1.6f, 1.6f * DeviceDpi / 96f))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawLine(
                checkPen,
                boxRect.Left + ScalePx(3.5),
                boxRect.Top + ScalePx(8.5),
                boxRect.Left + ScalePx(7),
                boxRect.Bottom - ScalePx(4));
            g.DrawLine(
                checkPen,
                boxRect.Left + ScalePx(7),
                boxRect.Bottom - ScalePx(4),
                boxRect.Right - ScalePx(3.5),
                boxRect.Top + ScalePx(4.5));
        }

        var labelBounds = new Rectangle(
            boxRect.Right + ScalePx(8),
            rect.Top,
            rect.Width - boxSz - ScalePx(12),
            rect.Height);
        TextRenderer.DrawText(
            g,
            text,
            font,
            labelBounds,
            _palette.TextPrimary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    private void DrawPillButton(
        Graphics g,
        Rectangle rect,
        string text,
        Font font,
        bool hovered,
        bool accentOutline)
    {
        using var path = GraphicsPaths.RoundedRect(rect, ScalePx(7));
        using var fill = new SolidBrush(hovered ? _palette.CardHover : _palette.CardBackground);
        using var pen = new Pen(accentOutline ? _palette.WarningDot : _palette.Border, Math.Max(1f, DeviceDpi / 96f));
        g.FillPath(fill, path);
        g.DrawPath(pen, path);

        TextRenderer.DrawText(
            g,
            text,
            font,
            rect,
            accentOutline ? _palette.WarningDot : _palette.TextPrimary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
    }

    private GatewayHealthSummary? GetSelectedGateway()
    {
        if (_status is null || _status.Gateways.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(_selectedGatewayId))
        {
            var match = _status.Gateways.FirstOrDefault(
                x => x.ProviderId.Equals(_selectedGatewayId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return _status.Gateways[0];
    }

    private string BuildPrimaryStatusLine()
    {
        if (_status is null)
        {
            return "正在检测当前 Codex 配置…";
        }

        var modeName = _status.Config.ActiveMode == CodexModeKind.CustomGateway
            ? $"自定义网关 ({_status.Config.ActiveProviderId})"
            : "ChatGPT 官方账号";
        var modelPart = string.IsNullOrWhiteSpace(_status.Config.ActiveModel)
            ? string.Empty
            : $" · {_status.Config.ActiveModel}";
        return $"当前：{modeName}{modelPart}";
    }

    private string BuildSecondaryDiagnosticLine()
    {
        if (_status is null)
        {
            return "请稍候…";
        }

        var desktopText = _status.IsDesktopRunning ? "桌面端运行中" : "桌面端未启动";
        if (_status.Config.ActiveMode == CodexModeKind.CustomGateway)
        {
            var gw = _status.ActiveGatewayHealth;
            return gw is not null
                ? $"{desktopText} · {gw.StatusText}"
                : $"{desktopText} · 未找到网关定义";
        }

        return $"{desktopText} · 已彻底隔离网关配置";
    }

    private string BuildAccountCardSubtitle()
    {
        if (_status is null)
        {
            return "正在读取登录状态…";
        }

        var quota = _status.ActiveQuota ?? CodexQuotaService.GetCachedQuota(_status.Account.SelectedAccountKey);
        if (quota is null)
        {
            return _status.Account.StatusText;
        }

        var who = !string.IsNullOrWhiteSpace(_status.Account.Email)
            ? _status.Account.Email
            : "已登录";
        return $"{who} · {quota.FormatDetailedSummary()}";
    }
}
