using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace CodexModeSwitcher;

internal static class Program
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    internal static int Main(string[] args)
    {
        var parsed = CliOptions.Parse(args);
        if (parsed.IsCliCommand)
        {
            AttachConsole(AttachParentProcess);
            try { Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false); } catch { }
            try
            {
                return ExecuteCliAsync(parsed).GetAwaiter().GetResult();
            }
            catch
            {
                return 1;
            }
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var mutex = new Mutex(
            initiallyOwned: true,
            name: @"Local\CodexModeSwitcher.SingleInstance",
            createdNew: out var createdNew);

        if (!createdNew)
        {
            TrySignalExistingInstance();
            return 0;
        }

        Application.Run(new SwitcherTrayContext(parsed.CodexHome, parsed.AppDataRoot));
        GC.KeepAlive(mutex);
        return 0;
    }

    internal static async Task<int> ExecuteCliAsync(CliOptions options, TextWriter? output = null)
    {
        var writer = output ?? Console.Out;
        var jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var settings = SwitcherSettings.Load(options.AppDataRoot);

        if (options.ShowHelp)
        {
            writer.WriteLine("CodexModeSwitcher - Codex 桌面端模式切换工具");
            writer.WriteLine("用法:");
            writer.WriteLine("  CodexModeSwitcher.exe                         启动托盘与桌面悬浮胶囊界面");
            writer.WriteLine("  CodexModeSwitcher.exe --status                输出当前模式、5h 额度与网关/账号健康状态 JSON");
            writer.WriteLine("  CodexModeSwitcher.exe --switch chatgpt        切换到 ChatGPT 登录账号模式（自动退出 cc-switch 并彻底隔离网关）");
            writer.WriteLine("  CodexModeSwitcher.exe --switch <provider-id>  切换到指定自定义网关 (如 custom / company-gw)");
            writer.WriteLine("  CodexModeSwitcher.exe --toggle                在 ChatGPT 账号与默认网关间翻转");
            writer.WriteLine("  CodexModeSwitcher.exe --check-quota-failover  检测当前账号 5h 额度，为 0 时自动切换到可用账号或网关");
            writer.WriteLine("  CodexModeSwitcher.exe --import-auth <file>    导入新账号 auth.json 到多账号列表");
            writer.WriteLine("  CodexModeSwitcher.exe --repair-sessions       解锁所有旧对话并清理跨账号加密块");
            return 0;
        }

        if (options.CheckQuotaFailover)
        {
            var isIsolated = !string.IsNullOrWhiteSpace(options.CodexHome);
            var failover = await SwitchCoordinator.CheckAndFailoverIfQuotaExhaustedAsync(
                settings,
                restartRunningDesktop: options.RestartDesktop,
                options.CodexHome,
                options.AppDataRoot,
                syncRealSystemProcesses: !isIsolated).ConfigureAwait(false);

            try
            {
                writer.WriteLine(JsonSerializer.Serialize(new
                {
                    triggered = failover.Triggered,
                    switched = failover.Switched,
                    switchedToMode = failover.SwitchedToMode switch
                    {
                        CodexModeKind.CustomGateway => "gateway",
                        CodexModeKind.ChatGptAccount => "chatgpt",
                        _ => null
                    },
                    target = failover.TargetIdentifier,
                    message = failover.Message,
                    activeMode = failover.Status.Config.ActiveMode == CodexModeKind.CustomGateway ? "gateway" : "chatgpt",
                    activeProviderId = failover.Status.Config.ActiveProviderId
                }, jsonOptions));
            }
            catch
            {
            }

            return 0;
        }

        if (options.RepairSessions)
        {
            var snap = CodexConfigService.ReadSnapshot(options.CodexHome, options.AppDataRoot);
            CodexAuthVault.InspectAndSyncBackup(snap.CodexHome, options.AppDataRoot, allowEmbeddedSeed: null, settings);
            var targetProvider = snap.ActiveMode == CodexModeKind.CustomGateway && !string.IsNullOrWhiteSpace(snap.ActiveProviderId)
                ? snap.ActiveProviderId
                : "openai";

            var cleanedCount = 0;
            var desktopRestarted = false;
            if (options.RestartDesktop)
            {
                var outcome = await CodexDesktopController.RestartOrLaunchCodexDesktopAsync(
                    launchWhenNotRunning: false,
                    onAfterStoppedBeforeRelaunch: () =>
                    {
                        cleanedCount = CodexDesktopController.SyncLocalThreadProviders(snap.CodexHome, targetProvider);
                    }).ConfigureAwait(false);
                desktopRestarted = outcome.Launched;
            }
            else
            {
                cleanedCount = CodexDesktopController.SyncLocalThreadProviders(snap.CodexHome, targetProvider);
            }

            try
            {
                writer.WriteLine(JsonSerializer.Serialize(new
                {
                    success = true,
                    repairedRolloutFiles = cleanedCount,
                    targetProvider,
                    desktopRestarted
                }, jsonOptions));
            }
            catch
            {
            }

            return 0;
        }

        if (!string.IsNullOrWhiteSpace(options.ImportAuthPath))
        {
            var codexHome = CodexConfigService.ResolveCodexHome(options.CodexHome);
            var activeMode = CodexConfigService.ReadSnapshot(codexHome, options.AppDataRoot).ActiveMode;
            var ok = CodexAuthVault.TryImportAuthFile(
                options.ImportAuthPath,
                codexHome,
                activeMode,
                options.AppDataRoot,
                out var msg,
                settings);
            var summary = CodexAuthVault.InspectAndSyncBackup(codexHome, options.AppDataRoot, allowEmbeddedSeed: null, settings);
            writer.WriteLine(JsonSerializer.Serialize(new
            {
                success = ok,
                message = msg,
                savedAccountsCount = summary.SavedAccounts?.Count ?? 0,
                selectedAccountKey = summary.SelectedAccountKey
            }, jsonOptions));
            return ok ? 0 : 1;
        }

        if (options.StatusOnly)
        {
            var report = await SwitchCoordinator.QueryStatusAsync(
                settings,
                options.CodexHome,
                options.AppDataRoot,
                probeNetwork: !options.SkipNetworkProbe,
                probeQuotaLive: !options.SkipQuotaProbe).ConfigureAwait(false);

            var payload = new
            {
                activeMode = report.Config.ActiveMode == CodexModeKind.CustomGateway ? "gateway" : "chatgpt",
                activeProviderId = report.Config.ActiveProviderId,
                activeModel = report.Config.ActiveModel,
                reasoningEffort = report.Config.ReasoningEffort,
                codexHome = report.Config.CodexHome,
                isDesktopRunning = report.IsDesktopRunning,
                isHealthy = report.IsCurrentModeHealthy,
                autoFailoverOnQuotaZero = settings.AutoFailoverOnQuotaZero,
                account = new
                {
                    report.Account.IsLoggedIn,
                    report.Account.IsExpired,
                    report.Account.Email,
                    report.Account.PlanType,
                    report.Account.HasVaultBackup,
                    savedAccountsCount = report.Account.SavedAccounts?.Count ?? 0,
                    report.Account.StatusText
                },
                quota = report.ActiveQuota is null ? null : new
                {
                    fiveHourRemainingPercent = Math.Round(report.ActiveQuota.EffectiveFiveHourRemainingPercent, 1),
                    fiveHourUsedPercent = Math.Round(report.ActiveQuota.FiveHourUsedPercent, 1),
                    fiveHourResetsAtUnix = report.ActiveQuota.FiveHourResetsAtUnix,
                    weeklyRemainingPercent = report.ActiveQuota.EffectiveWeeklyRemainingPercent.HasValue
                        ? Math.Round(report.ActiveQuota.EffectiveWeeklyRemainingPercent.Value, 1)
                        : (double?)null,
                    isQuotaExhausted = report.ActiveQuota.IsQuotaExhausted,
                    summary = report.ActiveQuota.FormatDetailedSummary()
                },
                gateways = report.Gateways.Select(g => new
                {
                    g.ProviderId,
                    g.DisplayName,
                    g.BaseUrl,
                    g.EnvKeyName,
                    g.EnvKeyPresent,
                    g.EndpointReachable,
                    g.LatencyMs,
                    g.StatusText
                })
            };

            writer.WriteLine(JsonSerializer.Serialize(payload, jsonOptions));
            return 0;
        }

        CodexModeKind targetMode;
        string? targetProviderId = null;

        if (options.Toggle)
        {
            var current = CodexConfigService.ReadSnapshot(options.CodexHome, options.AppDataRoot);
            if (current.ActiveMode == CodexModeKind.CustomGateway)
            {
                targetMode = CodexModeKind.ChatGptAccount;
            }
            else
            {
                targetMode = CodexModeKind.CustomGateway;
                targetProviderId = SwitchCoordinator.SelectDefaultGatewayId(current, settings);
            }
        }
        else
        {
            var target = options.SwitchTarget?.Trim() ?? string.Empty;
            if (target.Equals("chatgpt", StringComparison.OrdinalIgnoreCase)
                || target.Equals("account", StringComparison.OrdinalIgnoreCase)
                || target.Equals("openai", StringComparison.OrdinalIgnoreCase))
            {
                targetMode = CodexModeKind.ChatGptAccount;
            }
            else
            {
                targetMode = CodexModeKind.CustomGateway;
                targetProviderId = target.Equals("api", StringComparison.OrdinalIgnoreCase)
                    || target.Equals("gateway", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : target;
            }
        }

        var isIsolatedTest = !string.IsNullOrWhiteSpace(options.CodexHome);
        var result = await SwitchCoordinator.ExecuteSwitchAsync(
            targetMode,
            targetProviderId,
            restartRunningDesktop: options.RestartDesktop,
            launchDesktopIfClosed: false,
            settings,
            options.CodexHome,
            options.AppDataRoot,
            validateWithCli: options.CliValidate,
            probeNetworkAfter: !options.SkipNetworkProbe,
            isolateGatewayBlocksInAccountMode: true,
            syncRealSystemProcesses: !isIsolatedTest).ConfigureAwait(false);

        var response = new
        {
            success = result.Success,
            message = result.Message,
            activeMode = result.UpdatedStatus.Config.ActiveMode == CodexModeKind.CustomGateway ? "gateway" : "chatgpt",
            activeProviderId = result.UpdatedStatus.Config.ActiveProviderId,
            activeModel = result.UpdatedStatus.Config.ActiveModel,
            stoppedCcSwitchCount = result.StoppedCcSwitchCount,
            needsChatGptBrowserLogin = result.NeedsChatGptBrowserLogin,
            desktopRestarted = result.DesktopRestarted
        };

        try { writer.WriteLine(JsonSerializer.Serialize(response, jsonOptions)); } catch { }
        return result.Success ? 0 : 1;
    }

    private static void TrySignalExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                SwitcherTrayContext.WakePipeName,
                PipeDirection.Out);
            client.Connect(400);
            client.WriteByte(1);
        }
        catch
        {
        }
    }
}

internal sealed class CliOptions
{
    public bool ShowHelp { get; private set; }
    public bool StatusOnly { get; private set; }
    public bool Toggle { get; private set; }
    public bool RepairSessions { get; private set; }
    public bool CheckQuotaFailover { get; private set; }
    public string? SwitchTarget { get; private set; }
    public string? ImportAuthPath { get; private set; }
    public bool RestartDesktop { get; private set; }
    public bool SkipNetworkProbe { get; private set; }
    public bool SkipQuotaProbe { get; private set; }
    public bool CliValidate { get; private set; }
    public string? CodexHome { get; private set; }
    public string? AppDataRoot { get; private set; }

    public bool IsCliCommand => ShowHelp || StatusOnly || Toggle || RepairSessions || CheckQuotaFailover
        || !string.IsNullOrWhiteSpace(SwitchTarget)
        || !string.IsNullOrWhiteSpace(ImportAuthPath);

    public static CliOptions Parse(IReadOnlyList<string> args)
    {
        var opts = new CliOptions();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.Equals("--help", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("-h", StringComparison.OrdinalIgnoreCase))
            {
                opts.ShowHelp = true;
            }
            else if (arg.Equals("--status", StringComparison.OrdinalIgnoreCase))
            {
                opts.StatusOnly = true;
            }
            else if (arg.Equals("--toggle", StringComparison.OrdinalIgnoreCase))
            {
                opts.Toggle = true;
            }
            else if (arg.Equals("--repair-sessions", StringComparison.OrdinalIgnoreCase))
            {
                opts.RepairSessions = true;
            }
            else if (arg.Equals("--check-quota-failover", StringComparison.OrdinalIgnoreCase))
            {
                opts.CheckQuotaFailover = true;
            }
            else if (arg.Equals("--switch", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                opts.SwitchTarget = args[++i];
            }
            else if (arg.Equals("--import-auth", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                opts.ImportAuthPath = args[++i];
            }
            else if (arg.Equals("--restart-desktop", StringComparison.OrdinalIgnoreCase))
            {
                opts.RestartDesktop = true;
            }
            else if (arg.Equals("--no-network-probe", StringComparison.OrdinalIgnoreCase))
            {
                opts.SkipNetworkProbe = true;
            }
            else if (arg.Equals("--no-quota-probe", StringComparison.OrdinalIgnoreCase))
            {
                opts.SkipQuotaProbe = true;
            }
            else if (arg.Equals("--cli-validate", StringComparison.OrdinalIgnoreCase))
            {
                opts.CliValidate = true;
            }
            else if (arg.Equals("--no-cli-validate", StringComparison.OrdinalIgnoreCase))
            {
                opts.CliValidate = false;
            }
            else if (arg.Equals("--codex-home", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                opts.CodexHome = args[++i];
            }
            else if (arg.Equals("--appdata", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                opts.AppDataRoot = args[++i];
            }
        }

        return opts;
    }
}
