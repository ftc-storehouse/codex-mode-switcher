namespace CodexModeSwitcher;

internal sealed record SwitcherStatusReport(
    CodexConfigSnapshot Config,
    ChatGptAccountSummary Account,
    IReadOnlyList<GatewayHealthSummary> Gateways,
    bool IsDesktopRunning,
    DateTime CheckedAtLocal)
{
    public GatewayHealthSummary? ActiveGatewayHealth =>
        Config.ActiveMode == CodexModeKind.CustomGateway && !string.IsNullOrWhiteSpace(Config.ActiveProviderId)
            ? Gateways.FirstOrDefault(g => g.ProviderId.Equals(Config.ActiveProviderId, StringComparison.OrdinalIgnoreCase))
            : null;

    public bool IsCurrentModeHealthy => Config.ActiveMode == CodexModeKind.CustomGateway
        ? (ActiveGatewayHealth?.IsHealthy ?? false)
        : (Account.IsLoggedIn && !Account.IsExpired);

    public string BadgeShortText => Config.ActiveMode == CodexModeKind.CustomGateway
        ? $"API · {Config.ActiveProviderId}"
        : (Account.IsLoggedIn ? "账号 · ChatGPT" : "账号 · 待登录");

    public string TrayTooltipText
    {
        get
        {
            var mode = Config.ActiveMode == CodexModeKind.CustomGateway
                ? $"API ({Config.ActiveProviderId})"
                : "ChatGPT 账号";
            var model = string.IsNullOrWhiteSpace(Config.ActiveModel) ? string.Empty : $" · {Config.ActiveModel}";
            var raw = $"Codex 模式：{mode}{model}";
            return raw.Length <= 63 ? raw : raw[..63];
        }
    }
}

internal sealed record SwitchExecutionResult(
    bool Success,
    string Message,
    bool NeedsChatGptBrowserLogin,
    bool DesktopRestarted,
    int StoppedCcSwitchCount,
    SwitcherStatusReport UpdatedStatus);

internal static class SwitchCoordinator
{
    public static async Task<SwitcherStatusReport> QueryStatusAsync(
        SwitcherSettings settings,
        string? codexHomeOverride = null,
        string? appDataOverride = null,
        bool probeNetwork = true,
        CancellationToken cancellationToken = default)
    {
        var config = CodexConfigService.ReadSnapshot(codexHomeOverride, appDataOverride);
        settings.RememberModel(config.ActiveModeKey, config.ActiveModel);

        var account = CodexAuthVault.InspectAndSyncBackup(
            config.CodexHome,
            appDataOverride,
            allowEmbeddedSeed: null,
            settings);

        // Only probe HTTP reachability for the active or preferred gateway to avoid unnecessary network overhead.
        var preferredId = config.ActiveProviderId ?? SelectDefaultGatewayId(config, settings);
        var gatewayTasks = config.CustomProviders
            .Select(p =>
            {
                var shouldPing = probeNetwork
                    && !string.IsNullOrWhiteSpace(preferredId)
                    && p.Id.Equals(preferredId, StringComparison.OrdinalIgnoreCase);
                return CodexAuthVault.ProbeGatewayHealthAsync(p, shouldPing, cancellationToken);
            })
            .ToArray();

        var gateways = gatewayTasks.Length > 0
            ? await Task.WhenAll(gatewayTasks).ConfigureAwait(false)
            : [];

        var desktopRunning = CodexDesktopController.IsCodexDesktopRunning();
        return new SwitcherStatusReport(
            config,
            account,
            gateways,
            desktopRunning,
            DateTime.Now);
    }

    public static async Task<SwitchExecutionResult> ExecuteSwitchAsync(
        CodexModeKind targetMode,
        string? providerId,
        bool restartRunningDesktop,
        bool launchDesktopIfClosed,
        SwitcherSettings settings,
        string? codexHomeOverride = null,
        string? appDataOverride = null,
        bool validateWithCli = false,
        bool probeNetworkAfter = false,
        bool isolateGatewayBlocksInAccountMode = true,
        bool syncRealSystemProcesses = true)
    {
        var codexHome = CodexConfigService.ResolveCodexHome(codexHomeOverride);
        var isDefaultRealHome = string.IsNullOrWhiteSpace(codexHomeOverride) && syncRealSystemProcesses;
        var stoppedCcSwitch = 0;

        // 1. When switching to ChatGPT Account mode, ALWAYS exit local cc-switch first so its watcher cannot revert config/threads!
        if (targetMode == CodexModeKind.ChatGptAccount && isDefaultRealHome)
        {
            stoppedCcSwitch = CodexDesktopController.StopCcSwitchProcesses();
        }

        CodexAuthVault.InspectAndSyncBackup(codexHome, appDataOverride, allowEmbeddedSeed: null, settings);

        if (targetMode == CodexModeKind.CustomGateway && string.IsNullOrWhiteSpace(providerId))
        {
            var initial = CodexConfigService.ReadSnapshot(codexHome, appDataOverride);
            providerId = SelectDefaultGatewayId(initial, settings);
            if (string.IsNullOrWhiteSpace(providerId))
            {
                var failedStatus = await QueryStatusAsync(settings, codexHome, appDataOverride, probeNetworkAfter).ConfigureAwait(false);
                return new SwitchExecutionResult(
                    false,
                    "config.toml 中尚未配置任何 [model_providers.*] 自定义网关。",
                    NeedsChatGptBrowserLogin: false,
                    DesktopRestarted: false,
                    stoppedCcSwitch,
                    failedStatus);
            }
        }

        var configOutcome = CodexConfigService.SwitchMode(
            targetMode,
            providerId,
            settings,
            codexHome,
            appDataOverride,
            validateWithCli,
            isolateGatewayBlocksInAccountMode);

        if (!configOutcome.Success)
        {
            var currentStatus = await QueryStatusAsync(settings, codexHome, appDataOverride, probeNetworkAfter).ConfigureAwait(false);
            return new SwitchExecutionResult(
                false,
                configOutcome.Message,
                NeedsChatGptBrowserLogin: false,
                DesktopRestarted: false,
                stoppedCcSwitch,
                currentStatus);
        }

        var needsLogin = false;
        var extraNotes = new List<string> { configOutcome.Message };
        if (stoppedCcSwitch > 0)
        {
            extraNotes.Add("已自动退出本地 CC Switch。");
        }

        if (targetMode == CodexModeKind.ChatGptAccount)
        {
            var vaultResult = CodexAuthVault.EnsureChatGptAuthReady(
                codexHome,
                appDataOverride,
                allowEmbeddedSeed: null,
                settings);
            needsLogin = vaultResult.NeedsBrowserLogin;
            if (vaultResult.NeedsBrowserLogin)
            {
                extraNotes.Add("请点「切换账号」导入或登录 ChatGPT。");
            }
        }
        else
        {
            CodexAuthVault.ParkChatGptAuthForGatewayMode(codexHome, appDataOverride);
        }

        var targetThreadProvider = targetMode == CodexModeKind.CustomGateway
            ? providerId!
            : "openai";

        var desktopRestarted = false;
        if (restartRunningDesktop || launchDesktopIfClosed)
        {
            var desktopOutcome = await CodexDesktopController.RestartOrLaunchCodexDesktopAsync(
                launchWhenNotRunning: launchDesktopIfClosed,
                onAfterStoppedBeforeRelaunch: isDefaultRealHome
                    ? () => CodexDesktopController.SyncLocalThreadProviders(codexHome, targetThreadProvider)
                    : null).ConfigureAwait(false);
            desktopRestarted = desktopOutcome.Launched;
            extraNotes.Add(desktopOutcome.Message);
        }
        else if (isDefaultRealHome)
        {
            CodexDesktopController.SyncLocalThreadProviders(codexHome, targetThreadProvider);
        }

        var updatedStatus = await QueryStatusAsync(settings, codexHome, appDataOverride, probeNetworkAfter).ConfigureAwait(false);
        return new SwitchExecutionResult(
            true,
            string.Join(" ", extraNotes),
            needsLogin,
            desktopRestarted,
            stoppedCcSwitch,
            updatedStatus);
    }

    public static string? SelectDefaultGatewayId(CodexConfigSnapshot snapshot, SwitcherSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.PreferredGatewayProviderId)
            && snapshot.CustomProviders.Any(p => p.Id.Equals(settings.PreferredGatewayProviderId, StringComparison.OrdinalIgnoreCase)))
        {
            return snapshot.CustomProviders
                .First(p => p.Id.Equals(settings.PreferredGatewayProviderId, StringComparison.OrdinalIgnoreCase))
                .Id;
        }

        return snapshot.CustomProviders.FirstOrDefault()?.Id;
    }
}
