namespace CodexModeSwitcher;

internal sealed record SwitcherStatusReport(
    CodexConfigSnapshot Config,
    ChatGptAccountSummary Account,
    AccountQuotaSnapshot? ActiveQuota,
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
        : (Account.IsLoggedIn
           && !Account.IsExpired
           && ActiveQuota?.IsQuotaExhausted != true
           && !(ActiveQuota?.EffectiveFiveHourRemainingPercent <= 10.0));

    public string BadgeShortText => Config.ActiveMode == CodexModeKind.CustomGateway
        ? $"API · {Config.ActiveProviderId}"
        : !Account.IsLoggedIn
            ? "账号 · 待登录"
            : ActiveQuota is not null
                ? $"ChatGPT · {ActiveQuota.FormatCompactBadgeSuffix()}"
                : "账号 · ChatGPT";

    public string TrayTooltipText
    {
        get
        {
            var mode = Config.ActiveMode == CodexModeKind.CustomGateway
                ? $"API ({Config.ActiveProviderId})"
                : ActiveQuota is not null
                    ? $"ChatGPT ({ActiveQuota.FormatCompactBadgeSuffix()})"
                    : "ChatGPT 账号";
            var model = string.IsNullOrWhiteSpace(Config.ActiveModel) ? string.Empty : $" · {Config.ActiveModel}";
            var raw = $"Codex：{mode}{model}";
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

internal sealed record QuotaFailoverResult(
    bool Triggered,
    bool Switched,
    CodexModeKind? SwitchedToMode,
    string? TargetIdentifier,
    string Message,
    SwitcherStatusReport Status);

internal static class SwitchCoordinator
{
    public static async Task<SwitcherStatusReport> QueryStatusAsync(
        SwitcherSettings settings,
        string? codexHomeOverride = null,
        string? appDataOverride = null,
        bool probeNetwork = true,
        bool probeQuotaLive = false,
        DateTime? minRolloutEventUtc = null,
        CancellationToken cancellationToken = default)
    {
        var config = CodexConfigService.ReadSnapshot(codexHomeOverride, appDataOverride);
        settings.RememberModel(config.ActiveModeKey, config.ActiveModel);

        var account = CodexAuthVault.InspectAndSyncBackup(
            config.CodexHome,
            appDataOverride,
            allowEmbeddedSeed: null,
            settings);

        var effectiveMinRolloutUtc = minRolloutEventUtc ?? settings.LastAccountOrModeSwitchUtc;
        AccountQuotaSnapshot? activeQuota = CodexQuotaService.GetCachedQuota(account.SelectedAccountKey);

        if (config.ActiveMode == CodexModeKind.ChatGptAccount && account.IsLoggedIn)
        {
            if (probeQuotaLive)
            {
                var liveQuota = await CodexQuotaService.ProbeLiveQuotaAsync(config.CodexHome, cancellationToken)
                    .ConfigureAwait(false);
                if (liveQuota is not null)
                {
                    activeQuota = CodexQuotaService.UpdateCachedQuota(account.SelectedAccountKey, liveQuota);
                }
            }

            if (!probeQuotaLive || activeQuota is null)
            {
                var rolloutQuota = CodexQuotaService.TryReadLatestQuotaFromRollouts(config.CodexHome, effectiveMinRolloutUtc);
                if (rolloutQuota is not null)
                {
                    activeQuota = CodexQuotaService.UpdateCachedQuota(account.SelectedAccountKey, rolloutQuota);
                }
            }
        }
        else if (probeQuotaLive && !string.IsNullOrWhiteSpace(account.SelectedAccountKey))
        {
            var vaultQuota = await CodexQuotaService.ProbeSavedVaultAccountQuotaAsync(
                    account.SelectedAccountKey,
                    appDataOverride,
                    cancellationToken)
                .ConfigureAwait(false);
            if (vaultQuota is not null)
            {
                activeQuota = vaultQuota;
            }
        }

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
            activeQuota,
            gateways,
            desktopRunning,
            DateTime.Now);
    }

    /// <summary>
    /// Checks whether the currently active ChatGPT account's 5-hour (or weekly) quota is exhausted (0%),
    /// and if so:
    /// 1) Probes all other saved ChatGPT accounts and switches to the one with the highest remaining 5h quota (> 0%);
    /// 2) If no saved ChatGPT account has remaining quota, automatically falls back to an available API gateway!
    /// </summary>
    public static async Task<QuotaFailoverResult> CheckAndFailoverIfQuotaExhaustedAsync(
        SwitcherSettings settings,
        bool restartRunningDesktop,
        string? codexHomeOverride = null,
        string? appDataOverride = null,
        bool syncRealSystemProcesses = true,
        AccountQuotaSnapshot? preObservedQuota = null,
        Func<string, CancellationToken, Task<AccountQuotaSnapshot?>>? vaultAccountProber = null,
        Func<ModelProviderDefinition, CancellationToken, Task<GatewayHealthSummary>>? gatewayProber = null,
        CancellationToken cancellationToken = default)
    {
        var codexHome = CodexConfigService.ResolveCodexHome(codexHomeOverride);
        var snapshot = CodexConfigService.ReadSnapshot(codexHome, appDataOverride);

        if (snapshot.ActiveMode != CodexModeKind.ChatGptAccount)
        {
            var nonAccStatus = await QueryStatusAsync(settings, codexHome, appDataOverride, probeNetwork: false, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return new QuotaFailoverResult(false, false, null, null, "当前处于网关模式，无需检测账号额度。", nonAccStatus);
        }

        var account = CodexAuthVault.InspectAndSyncBackup(codexHome, appDataOverride, allowEmbeddedSeed: false, settings);
        if (!account.IsLoggedIn)
        {
            var unauthStatus = await QueryStatusAsync(settings, codexHome, appDataOverride, probeNetwork: false, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return new QuotaFailoverResult(false, false, null, null, "当前尚未登录 ChatGPT 账号。", unauthStatus);
        }

        // Confirm current account's quota (live probe when running against real system, with rollout fallback)
        var activeQuota = preObservedQuota;
        if (syncRealSystemProcesses
            && vaultAccountProber is null
            && CodexConfigService.FindCodexCliExecutable() is not null)
        {
            var liveVerify = await CodexQuotaService.ProbeLiveQuotaAsync(codexHome, cancellationToken).ConfigureAwait(false);
            if (liveVerify is not null)
            {
                activeQuota = liveVerify;
            }
        }

        activeQuota ??= CodexQuotaService.TryReadLatestQuotaFromRollouts(codexHome, settings.LastAccountOrModeSwitchUtc);

        if (activeQuota is not null)
        {
            activeQuota = CodexQuotaService.UpdateCachedQuota(account.SelectedAccountKey, activeQuota);
        }

        if (activeQuota is null || !activeQuota.IsQuotaExhausted)
        {
            var okStatus = await QueryStatusAsync(
                    settings,
                    codexHome,
                    appDataOverride,
                    probeNetwork: false,
                    probeQuotaLive: false,
                    minRolloutEventUtc: settings.LastAccountOrModeSwitchUtc,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (activeQuota is not null)
            {
                okStatus = okStatus with { ActiveQuota = activeQuota };
            }

            var message = activeQuota?.EffectiveFiveHourRemainingPercent is > 0
                ? $"当前账号额度可用（{activeQuota.FormatDetailedSummary()}）。"
                : "当前账号的 5h 额度未知。";
            return new QuotaFailoverResult(false, false, null, null, message, okStatus);
        }

        // Current account's 5-hour (or weekly) quota IS exhausted (0%)!
        // Step 1: Search other saved ChatGPT accounts in vault for one with remaining quota > 0%.
        var savedAccounts = account.SavedAccounts ?? CodexAuthVault.ListSavedAccounts(account.SelectedAccountKey, appDataOverride);
        var currentKey = account.SelectedAccountKey;
        var prober = vaultAccountProber
            ?? ((slotKey, ct) => CodexQuotaService.ProbeSavedVaultAccountQuotaAsync(slotKey, appDataOverride, ct));

        SavedChatGptAccount? bestCandidate = null;
        AccountQuotaSnapshot? bestCandidateQuota = null;

        foreach (var candidate in savedAccounts)
        {
            if (candidate.IsExpired
                || (!string.IsNullOrWhiteSpace(currentKey) && candidate.AccountKey.Equals(currentKey, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var candidateQuota = await prober(candidate.AccountKey, cancellationToken).ConfigureAwait(false);
            if (candidateQuota is null || candidateQuota.IsQuotaExhausted || candidateQuota.EffectiveFiveHourRemainingPercent is not > 0)
            {
                continue;
            }

            if (bestCandidateQuota is null
                || candidateQuota.EffectiveFiveHourRemainingPercent > bestCandidateQuota.EffectiveFiveHourRemainingPercent)
            {
                bestCandidate = candidate;
                bestCandidateQuota = candidateQuota;
            }
        }

        if (bestCandidate is not null && bestCandidateQuota is not null)
        {
            if (CodexAuthVault.TrySelectSavedAccount(bestCandidate.AccountKey, codexHome, settings, appDataOverride, out _))
            {
                CodexQuotaService.UpdateCachedQuota(bestCandidate.AccountKey, bestCandidateQuota);
                var sw = await ExecuteSwitchAsync(
                    CodexModeKind.ChatGptAccount,
                    providerId: null,
                    restartRunningDesktop: restartRunningDesktop,
                    launchDesktopIfClosed: false,
                    settings,
                    codexHome,
                    appDataOverride,
                    validateWithCli: false,
                    probeNetworkAfter: false,
                    isolateGatewayBlocksInAccountMode: true,
                    syncRealSystemProcesses: syncRealSystemProcesses).ConfigureAwait(false);

                if (sw.Success)
                {
                    var msg = $"原账号额度受限，已自动切换到账号 {bestCandidate.DisplayLabel}（{bestCandidateQuota.FormatCompactBadgeSuffix()}）。";
                    return new QuotaFailoverResult(
                        Triggered: true,
                        Switched: true,
                        CodexModeKind.ChatGptAccount,
                        bestCandidate.DisplayLabel,
                        msg,
                        sw.UpdatedStatus with { ActiveQuota = bestCandidateQuota });
                }
            }
        }

        // Step 2: No other ChatGPT account has quota -> Fall back to Custom API Gateway!
        if (snapshot.CustomProviders.Count > 0)
        {
            var gwProber = gatewayProber
                ?? ((prov, ct) => CodexAuthVault.ProbeGatewayHealthAsync(prov, probeNetwork: true, ct));

            var orderedProviders = snapshot.CustomProviders
                .OrderByDescending(p => p.Id.Equals(settings.PreferredGatewayProviderId, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            ModelProviderDefinition? chosenGateway = null;
            foreach (var prov in orderedProviders)
            {
                var health = await gwProber(prov, cancellationToken).ConfigureAwait(false);
                if (health.IsHealthy)
                {
                    chosenGateway = prov;
                    break;
                }
            }

            // Even if HTTP ping timed out transiently, fall back to the preferred gateway whose env_key is present.
            chosenGateway ??= orderedProviders.FirstOrDefault(p => CodexAuthVault.IsEnvironmentKeyPresent(p.EnvKey))
                ?? orderedProviders[0];

            var gwSwitch = await ExecuteSwitchAsync(
                CodexModeKind.CustomGateway,
                chosenGateway.Id,
                restartRunningDesktop: restartRunningDesktop,
                launchDesktopIfClosed: false,
                settings,
                codexHome,
                appDataOverride,
                validateWithCli: false,
                probeNetworkAfter: false,
                isolateGatewayBlocksInAccountMode: true,
                syncRealSystemProcesses: syncRealSystemProcesses).ConfigureAwait(false);

            if (gwSwitch.Success)
            {
                var msg = $"当前账号额度受限，未找到其他可用账号，已自动切换到自定义网关 {chosenGateway.DisplayName} ({chosenGateway.Id})。";
                return new QuotaFailoverResult(
                    Triggered: true,
                    Switched: true,
                    CodexModeKind.CustomGateway,
                    chosenGateway.Id,
                    msg,
                    gwSwitch.UpdatedStatus);
            }
        }

        var exhaustedStatus = await QueryStatusAsync(settings, codexHome, appDataOverride, probeNetwork: false, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return new QuotaFailoverResult(
            Triggered: true,
            Switched: false,
            null,
            null,
            $"当前账号额度受限（{activeQuota.FormatDetailedSummary()}），未找到其他有额度的账号或可用网关。",
            exhaustedStatus);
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
                extraNotes.Add("请点「浏览器登录账号」完成首次授权。");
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

        var switchCompletedUtc = DateTime.UtcNow;
        settings.LastAccountOrModeSwitchUtc = switchCompletedUtc;
        settings.TrySave(appDataOverride);

        var updatedStatus = await QueryStatusAsync(
            settings,
            codexHome,
            appDataOverride,
            probeNetworkAfter,
            probeQuotaLive: false,
            minRolloutEventUtc: switchCompletedUtc).ConfigureAwait(false);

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
