using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace CodexModeSwitcher.Tests;

internal static class TestProgram
{
    private const string SampleConfig =
        "model = \"gpt-6.2-sol\"\r\n" +
        "model_provider = \"company-gw\"\r\n" +
        "model_reasoning_effort = \"medium\"\r\n" +
        "approval_policy = \"never\"\r\n" +
        "\r\n" +
        "notify = [ \"C:\\\\Program Files\\\\WindowsApps\\\\OpenAI.Codex_26.1120.6357.0_x64__2p2nqsd0c76g0\\\\app\\\\x.exe\", \"turn-ended\" ]\r\n" +
        "disable_response_storage = true\r\n" +
        "model_context_window = 1000000\r\n" +
        "model_auto_compact_token_limit = 900000\r\n" +
        "model_catalog_json = \"cc-switch-model-catalog.json\"\r\n" +
        "\r\n" +
        "[marketplaces.openai-bundled]\r\n" +
        "source_type = \"local\"\r\n" +
        "source = '\\\\?\\C:\\Users\\Demo\\.codex\\.tmp\\bundled-marketplaces\\openai-bundled'\r\n" +
        "\r\n" +
        "[plugins.\"pdf@openai-primary-runtime\"]\r\n" +
        "enabled = true\r\n" +
        "\r\n" +
        "[mcp_servers.playwright]\r\n" +
        "command = 'C:\\Program Files\\nodejs\\node.exe'\r\n" +
        "args = ['C:\\Users\\Demo\\cli.js', \"--browser\", \"msedge\"]\r\n" +
        "\r\n" +
        "[model_providers.company-gw]\r\n" +
        "name = \"Company Gateway\"\r\n" +
        "base_url = \"http://127.0.0.1:4000/v1\"\r\n" +
        "wire_api = \"responses\"\r\n" +
        "env_key = \"GATEWAY_API_KEY\"\r\n" +
        "\r\n" +
        "[model_providers.company-gw.http_headers]\r\n" +
        "X-Test = \"1\"\r\n" +
        "\r\n" +
        "[model_providers.backup-gw]\r\n" +
        "name = \"Backup Gateway\"\r\n" +
        "base_url = \"http://127.0.0.1:9/v1\"\r\n" +
        "env_key = \"BACKUP_GW_KEY\"\r\n" +
        "\r\n" +
        "[desktop]\r\n" +
        "localeOverride = \"zh-CN\"\r\n";

    private static int _passed;
    private static int _failed;

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length >= 2 && args[0].Equals("--render-preview", StringComparison.OrdinalIgnoreCase))
        {
            RenderPreview(args[1]);
            return 0;
        }

        Run("解析：识别顶层模式、模型与网关定义（忽略子表）", ParseSnapshotDetectsGatewayAndProviders);
        Run("彻底隔离：切到账号模式清空网关段与代理项，切回完整恢复", FullIsolationStripsAndRestoresGateways);
        Run("分模式记忆 model", RemembersModelPerMode);
        Run("切换到另一个网关只改 model_provider", SwitchBetweenGateways);
        Run("未知网关 ID：拒绝且不改文件", UnknownProviderIsRejected);
        Run("保留 model_provider 行内注释", PreservesInlineComment);
        Run("空 / 不存在的 config.toml 也能切到网关", EmptyConfigGetsProviderInserted);
        Run("多行数组顶层值不误判为表头", MultilineRootArrayDoesNotBreakParsing);
        Run("auth.json 自动备份 + 删除后切回自动恢复", AuthVaultBackupAndRestore);
        Run("多账号保存、枚举与一键切换账号", MultiAccountSaveListAndSwitch);
        Run("导入外部 auth.json + 切到网关自动收纳凭证", ImportAuthAndParkOnGateway);
        Run("内置 EmbeddedAuth 种子释放校验", EmbeddedSeedExtractsIntoFreshVault);
        Run("会话历史同步：SQLite 与 JSONL model_provider 同步切换", SyncThreadProvidersUpdatesSqliteAndJsonl);
        Run("无凭证无备份：提示需要浏览器登录", NoAuthNeedsBrowserLogin);
        Run("apikey 型 auth.json 不当作 ChatGPT 登录态", ApiKeyAuthIsNotChatGpt);
        Run("备份写入 app-data，不在 .codex 堆 .bak", BackupGoesToAppData);
        Run("CLI --status 输出 JSON", CliStatusOutputsJson);
        Run("CLI --toggle 往返隔离与恢复", CliToggleRoundTrip);
        Run("CLI --switch 未知网关返回码 1", CliSwitchUnknownReturnsError);
        Run("额度解析：JSONL 与 app-server 5h/周额度及窗口重置判定", QuotaParsingFromRolloutAndAppServer);
        Run("额度解析：会话日志的空限额字段和普通文本不会误报 0%", RolloutQuotaIgnoresUnrelatedLimitMarkers);
        Run("额度来源：跳过没有额度的新会话，缓存保留较新的结果", QuotaUsesLatestAvailableSample);
        Run("额度来源：NTFS 长连接冻结 LastWriteTimeUtc 时仍读取最新活跃会话而非旧 0%", QuotaReadsOpenHandleRolloutDespiteFrozenLastWriteTime);
        Run("跨账号隔离：重启或 CLI 调用后不把旧账号 0% 会话归给新账号，且拦截异窗口在途 0%", CrossAccountSwitchPersistsCutoffAndBlocksForeignZeroWindow);
        Run("额度解析：按窗口时长和账号额度桶识别 5h 与周额度", QuotaRequiresTheAccountWindow);
        Run("额度耗尽自动切换：优先切到剩余 5h 额度最高的保存账号", AutoFailoverSwitchesToHighestQuotaAccount);
        Run("额度耗尽自动切换：所有账号均无额度时自动回退可用网关", AutoFailoverFallsBackToCustomGatewayWhenAllAccountsExhausted);
        Run("CLI --check-quota-failover：检测到 0% 自动切回网关", CliCheckQuotaFailoverSwitchesToGateway);
        Run("集成：真实 codex CLI 校验切换后的配置", RealCodexCliValidatesSwitchedConfig);

        Console.WriteLine();
        Console.WriteLine($"结果：{_passed} 通过，{_failed} 失败");
        return _failed == 0 ? 0 : 1;
    }

    private static void ParseSnapshotDetectsGatewayAndProviders()
    {
        var snap = CodexConfigService.ParseSnapshot("h", "h\\config.toml", SampleConfig);
        Assert(snap.ActiveMode == CodexModeKind.CustomGateway, "应为网关模式");
        AssertEq("company-gw", snap.ActiveProviderId);
        AssertEq("gpt-6.2-sol", snap.ActiveModel);
        AssertEq("medium", snap.ReasoningEffort);
        AssertEq(2, snap.CustomProviders.Count);
        AssertEq("company-gw", snap.CustomProviders[0].Id);
        AssertEq("backup-gw", snap.CustomProviders[1].Id);
    }

    private static void FullIsolationStripsAndRestoresGateways()
    {
        using var env = new TestEnv(SampleConfig);
        var settings = new SwitcherSettings();

        var r1 = CodexConfigService.SwitchMode(CodexModeKind.ChatGptAccount, null, settings, env.CodexHome, env.AppData);
        Assert(r1.Success, r1.Message);
        Assert(r1.Snapshot.ActiveMode == CodexModeKind.ChatGptAccount, "应为账号模式");

        var accountConfigText = env.ReadConfig();
        Assert(!accountConfigText.Contains("127.0.0.1:4000", StringComparison.Ordinal), "账号模式下 config.toml 不得残留网关地址");
        Assert(!accountConfigText.Contains("[model_providers.", StringComparison.Ordinal), "账号模式下不得残留 [model_providers.*]");
        Assert(!accountConfigText.Contains("disable_response_storage", StringComparison.Ordinal), "账号模式下不得残留 disable_response_storage");
        Assert(!accountConfigText.Contains("cc-switch-model-catalog", StringComparison.Ordinal), "账号模式下不得残留第三方模型目录覆盖");
        Assert(accountConfigText.Contains("[plugins.\"pdf@openai-primary-runtime\"]", StringComparison.Ordinal), "插件配置应完整保留");
        Assert(accountConfigText.Contains("source = '\\\\?\\C:\\Users\\Demo\\", StringComparison.Ordinal), "单引号路径应原样保留");

        // Even while stashed, ReadSnapshot still lists both gateways for one-click switch back!
        var snapInAccountMode = CodexConfigService.ReadSnapshot(env.CodexHome, env.AppData);
        AssertEq(2, snapInAccountMode.CustomProviders.Count);

        // Switch back to company-gw -> restores providers and root gateway settings!
        var r2 = CodexConfigService.SwitchMode(CodexModeKind.CustomGateway, "company-gw", settings, env.CodexHome, env.AppData);
        Assert(r2.Success, r2.Message);
        AssertEq("company-gw", r2.Snapshot.ActiveProviderId);
        var restoredText = env.ReadConfig();
        Assert(restoredText.Contains("http://127.0.0.1:4000/v1", StringComparison.Ordinal), "切回网关应恢复 base_url");
        Assert(restoredText.Contains("[model_providers.company-gw.http_headers]", StringComparison.Ordinal), "子表也应完整恢复");
        Assert(restoredText.Contains("disable_response_storage = true", StringComparison.Ordinal), "应恢复代理根配置项");
    }

    private static void RemembersModelPerMode()
    {
        using var env = new TestEnv(SampleConfig);
        var settings = new SwitcherSettings();
        settings.RememberModel(SwitcherSettings.ChatGptModeKey, "gpt-6.2-codex");

        var r1 = CodexConfigService.SwitchMode(CodexModeKind.ChatGptAccount, null, settings, env.CodexHome, env.AppData);
        Assert(r1.Success, r1.Message);
        AssertEq("gpt-6.2-codex", r1.Snapshot.ActiveModel);
        AssertEq("gpt-6.2-sol", settings.GetRememberedModel("company-gw"));

        var r2 = CodexConfigService.SwitchMode(CodexModeKind.CustomGateway, "company-gw", settings, env.CodexHome, env.AppData);
        Assert(r2.Success, r2.Message);
        AssertEq("gpt-6.2-sol", r2.Snapshot.ActiveModel);
    }

    private static void SwitchBetweenGateways()
    {
        using var env = new TestEnv(SampleConfig);
        var r = CodexConfigService.SwitchMode(CodexModeKind.CustomGateway, "backup-gw", new SwitcherSettings(), env.CodexHome, env.AppData);
        Assert(r.Success, r.Message);
        AssertEq("backup-gw", r.Snapshot.ActiveProviderId);
    }

    private static void UnknownProviderIsRejected()
    {
        using var env = new TestEnv(SampleConfig);
        var r = CodexConfigService.SwitchMode(CodexModeKind.CustomGateway, "nope-gw", new SwitcherSettings(), env.CodexHome, env.AppData);
        Assert(!r.Success, "未知网关应失败");
        AssertEq(SampleConfig, env.ReadConfig());
    }

    private static void PreservesInlineComment()
    {
        var text = "model = \"m1\"\nmodel_provider = \"company-gw\"  # 公司网关\n\n[model_providers.company-gw]\nname = \"A\"\n[model_providers.other]\nname = \"B\"\n";
        var updated = CodexConfigService.ApplyRootConfigEdits(text, CodexModeKind.CustomGateway, "other", null);
        AssertEq(text.Replace("model_provider = \"company-gw\"  # 公司网关", "model_provider = \"other\"  # 公司网关", StringComparison.Ordinal), updated);
    }

    private static void EmptyConfigGetsProviderInserted()
    {
        using var env = new TestEnv(null);
        var r = CodexConfigService.SwitchMode(CodexModeKind.CustomGateway, "my-gw", new SwitcherSettings(), env.CodexHome, env.AppData);
        Assert(r.Success, r.Message);
        AssertEq("model_provider = \"my-gw\"" + Environment.NewLine, env.ReadConfig());

        var r2 = CodexConfigService.SwitchMode(CodexModeKind.ChatGptAccount, null, new SwitcherSettings(), env.CodexHome, env.AppData);
        Assert(r2.Success, r2.Message);
        Assert(r2.Snapshot.ActiveMode == CodexModeKind.ChatGptAccount, "应回到账号模式");
        Assert(!env.ReadConfig().Contains("model_provider", StringComparison.Ordinal), "model_provider 应被移除");
    }

    private static void MultilineRootArrayDoesNotBreakParsing()
    {
        var text = "notify = [\n  \"a\",\n  \"[not.a.table]\",\n]\nmodel_provider = \"gw\"\n\n[model_providers.gw]\nname = \"G\"\n";
        var snap = CodexConfigService.ParseSnapshot("h", "c", text);
        AssertEq("gw", snap.ActiveProviderId);
        AssertEq(1, snap.CustomProviders.Count);
    }

    private static void AuthVaultBackupAndRestore()
    {
        using var env = new TestEnv(SampleConfig);
        var authJson = BuildChatGptAuthJson("tester@example.com", "plus", "acc-1");
        File.WriteAllText(env.AuthPath, authJson, new UTF8Encoding(false));

        var summary = CodexAuthVault.InspectAndSyncBackup(env.CodexHome, env.AppData);
        Assert(summary.IsLoggedIn, "应识别为已登录");
        AssertEq("tester@example.com", summary.Email);
        File.Delete(env.AuthPath);

        var result = SwitchCoordinator.ExecuteSwitchAsync(
            CodexModeKind.ChatGptAccount, null, false, false,
            new SwitcherSettings(), env.CodexHome, env.AppData,
            syncRealSystemProcesses: false).GetAwaiter().GetResult();

        Assert(result.Success && !result.NeedsChatGptBrowserLogin, result.Message);
        Assert(File.Exists(env.AuthPath), "auth.json 应被恢复");
    }

    private static void MultiAccountSaveListAndSwitch()
    {
        using var env = new TestEnv(SampleConfig);
        var settings = new SwitcherSettings();

        var f1 = Path.Combine(env.Root, "acc1.json");
        var f2 = Path.Combine(env.Root, "acc2.json");
        File.WriteAllText(f1, BuildChatGptAuthJson("first@example.com", "plus", "id-1"), new UTF8Encoding(false));
        File.WriteAllText(f2, BuildChatGptAuthJson("second@example.com", "pro", "id-2"), new UTF8Encoding(false));

        Assert(CodexAuthVault.TryImportAuthFile(f1, env.CodexHome, CodexModeKind.ChatGptAccount, env.AppData, out _, settings), "导入账号1");
        Assert(CodexAuthVault.TryImportAuthFile(f2, env.CodexHome, CodexModeKind.ChatGptAccount, env.AppData, out _, settings), "导入账号2");

        var saved = CodexAuthVault.ListSavedAccounts(settings.SelectedChatGptAccountKey, env.AppData);
        AssertEq(2, saved.Count);
        AssertEq("second@example.com", saved.First(a => a.IsSelected).Email);

        var firstSlot = saved.First(a => a.Email == "first@example.com");
        Assert(CodexAuthVault.TrySelectSavedAccount(firstSlot.AccountKey, env.CodexHome, settings, env.AppData, out _), "切换到账号1");

        var check = CodexAuthVault.InspectAndSyncBackup(env.CodexHome, env.AppData, allowEmbeddedSeed: false, settings);
        AssertEq("first@example.com", check.Email);
    }

    private static void ImportAuthAndParkOnGateway()
    {
        using var env = new TestEnv(SampleConfig);
        var externalFile = Path.Combine(env.Root, "imported-auth.json");
        File.WriteAllText(externalFile, BuildChatGptAuthJson("import@example.com", "pro", "id-9"), new UTF8Encoding(false));

        var ok = CodexAuthVault.TryImportAuthFile(externalFile, env.CodexHome, CodexModeKind.CustomGateway, env.AppData, out var msg);
        Assert(ok, msg);
        Assert(!File.Exists(env.AuthPath), "网关模式下不应污染 live auth.json");

        var toAcc = SwitchCoordinator.ExecuteSwitchAsync(
            CodexModeKind.ChatGptAccount, null, false, false,
            new SwitcherSettings(), env.CodexHome, env.AppData,
            syncRealSystemProcesses: false).GetAwaiter().GetResult();
        Assert(toAcc.Success && File.Exists(env.AuthPath), toAcc.Message);

        var toGw = SwitchCoordinator.ExecuteSwitchAsync(
            CodexModeKind.CustomGateway, "company-gw", false, false,
            new SwitcherSettings(), env.CodexHome, env.AppData,
            syncRealSystemProcesses: false).GetAwaiter().GetResult();
        Assert(toGw.Success && !File.Exists(env.AuthPath), "切回网关应收纳 auth.json");
    }

    private static void EmbeddedSeedExtractsIntoFreshVault()
    {
        using var env = new TestEnv(SampleConfig);
        var seeded = CodexAuthVault.TrySeedVaultFromEmbeddedResource(env.AppData);
        if (!seeded)
        {
            throw new SkipException("当前构建未包含 EmbeddedAuth.json");
        }

        var summary = CodexAuthVault.InspectAndSyncBackup(env.CodexHome, env.AppData, allowEmbeddedSeed: true);
        Assert(summary.HasVaultBackup, "内置种子应成功释放到保险箱");
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2(byte[] filenameUtf8, out IntPtr ppDb, int flags, IntPtr zVfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_exec(IntPtr db, byte[] sqlUtf8, IntPtr callback, IntPtr arg, out IntPtr errMsg);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr db);

    private static void SyncThreadProvidersUpdatesSqliteAndJsonl()
    {
        using var env = new TestEnv(SampleConfig);
        const string tid = "01a20b30-218e-7462-9652-64ca1b61dab1";

        var dbPath = Path.Combine(env.CodexHome, "state_5.sqlite");
        if (sqlite3_open_v2(Encoding.UTF8.GetBytes(dbPath + "\0"), out var db, 0x06, IntPtr.Zero) == 0)
        {
            var initSql =
                "CREATE TABLE threads (id TEXT PRIMARY KEY, model_provider TEXT, creator_user_id TEXT, creator_account_id TEXT); " +
                $"INSERT INTO threads VALUES ('{tid}', 'custom', 'user-old', 'acc-old');\0";
            sqlite3_exec(db, Encoding.UTF8.GetBytes(initSql), IntPtr.Zero, IntPtr.Zero, out _);
            sqlite3_close(db);
        }

        var thDbPath = Path.Combine(env.CodexHome, "thread_history_1.sqlite");
        if (sqlite3_open_v2(Encoding.UTF8.GetBytes(thDbPath + "\0"), out var thDb, 0x06, IntPtr.Zero) == 0)
        {
            var initThSql =
                "CREATE TABLE thread_history_projection_state (thread_id TEXT PRIMARY KEY, next_rollout_byte_offset INTEGER, next_rollout_ordinal INTEGER); " +
                $"INSERT INTO thread_history_projection_state VALUES ('{tid}', 999999, 10);\0";
            sqlite3_exec(thDb, Encoding.UTF8.GetBytes(initThSql), IntPtr.Zero, IntPtr.Zero, out _);
            sqlite3_close(thDb);
        }

        var sessionsDay = Path.Combine(env.CodexHome, "sessions", "2026", "11", "26");
        Directory.CreateDirectory(sessionsDay);
        var rollout = Path.Combine(sessionsDay, $"rollout-2026-11-26T00-00-00-{tid}.jsonl");
        var initialJsonl =
            $"{{\"type\":\"session_meta\",\"payload\":{{\"id\":\"{tid}\",\"account_scoped\":true,\"creator_user_id\":\"user-old\",\"creator_account_id\":\"acc-old\",\"model_provider\":\"custom\"}}}}\n" +
            "{\"type\":\"event_msg\",\"payload\":{\"type\":\"Reasoning\",\"id\":\"rs_1\"}}\n" +
            "{\"type\":\"response_item\",\"payload\":{\"type\":\"reasoning\",\"id\":\"rs_1\",\"summary\":[],\"encrypted_content\":\"gAAAA_OLD_ORG_KEY\"}}\n" +
            "{\"type\":\"response_item\",\"payload\":{\"type\":\"agent_message\",\"content\":[{\"type\":\"input_text\",\"text\":\"hi\"},{\"type\":\"encrypted_content\",\"encrypted_content\":\"gAAAA_SUB\"}]}}\n" +
            "{\"type\":\"compacted\",\"payload\":{\"message\":\"summary\",\"replacement_history\":[{\"type\":\"reasoning\",\"id\":\"rs_0\",\"encrypted_content\":\"gAAAA_COMP\"},{\"type\":\"message\",\"content\":[{\"type\":\"input_text\",\"text\":\"kept\"}]}]}}\n";
        File.WriteAllText(rollout, initialJsonl, new UTF8Encoding(false));

        var repaired = CodexDesktopController.SyncLocalThreadProviders(env.CodexHome, "openai");
        AssertEq(1, repaired);

        var updatedText = File.ReadAllText(rollout);
        Assert(!updatedText.Contains("gAAAA_", StringComparison.Ordinal), "所有跨账号 encrypted_content 均应被清除");
        Assert(!updatedText.Contains("creator_account_id", StringComparison.Ordinal), "session_meta 应解除 creator_account_id 绑定");
        Assert(updatedText.Contains("\"account_scoped\":false", StringComparison.Ordinal), "account_scoped 应设为 false");
        Assert(updatedText.Contains("\"model_provider\":\"openai\"", StringComparison.Ordinal), "model_provider 应更新为 openai");
        Assert(updatedText.Contains("\"type\":\"Reasoning\"", StringComparison.Ordinal), "UI 展示用 event_msg Reasoning 必须保留");
        Assert(updatedText.Contains("\"text\":\"hi\"", StringComparison.Ordinal), "agent_message 文本内容必须保留");
        Assert(updatedText.Contains("\"text\":\"kept\"", StringComparison.Ordinal), "compacted 保留历史必须保留");

        // Second pass should be a fast no-op (0 files rewritten)
        var secondPass = CodexDesktopController.SyncLocalThreadProviders(env.CodexHome, "openai");
        AssertEq(0, secondPass);
    }

    private static void NoAuthNeedsBrowserLogin()
    {
        using var env = new TestEnv(SampleConfig);
        var result = SwitchCoordinator.ExecuteSwitchAsync(
            CodexModeKind.ChatGptAccount, null, false, false,
            new SwitcherSettings(), env.CodexHome, env.AppData,
            syncRealSystemProcesses: false).GetAwaiter().GetResult();

        Assert(result.Success, result.Message);
        Assert(result.NeedsChatGptBrowserLogin, "无凭证时应提示登录");
    }

    private static void ApiKeyAuthIsNotChatGpt()
    {
        using var env = new TestEnv(SampleConfig);
        File.WriteAllText(env.AuthPath, "{\"auth_mode\":\"apikey\",\"OPENAI_API_KEY\":\"sk-test\"}", new UTF8Encoding(false));
        var summary = CodexAuthVault.InspectAndSyncBackup(env.CodexHome, env.AppData);
        Assert(!summary.IsLoggedIn, "apikey 不应视为 ChatGPT 登录");
    }

    private static void BackupGoesToAppData()
    {
        using var env = new TestEnv(SampleConfig);
        var r = CodexConfigService.SwitchMode(CodexModeKind.ChatGptAccount, null, new SwitcherSettings(), env.CodexHome, env.AppData);
        Assert(r.Success, r.Message);
        Assert(r.BackupPath is not null && r.BackupPath.StartsWith(env.AppData, StringComparison.OrdinalIgnoreCase), "备份应在 app-data");
    }

    private static void CliStatusOutputsJson()
    {
        using var env = new TestEnv(SampleConfig);
        var (code, json) = RunCli("--status", "--no-network-probe", "--no-quota-probe", "--codex-home", env.CodexHome, "--appdata", env.AppData);
        AssertEq(0, code);
        using var doc = JsonDocument.Parse(json);
        AssertEq("gateway", doc.RootElement.GetProperty("activeMode").GetString());
        AssertEq("company-gw", doc.RootElement.GetProperty("activeProviderId").GetString());
        Assert(doc.RootElement.GetProperty("autoFailoverOnQuotaZero").GetBoolean(), "默认应开启 5h 额度归零自动切换");
    }

    private static void CliToggleRoundTrip()
    {
        using var env = new TestEnv(SampleConfig);
        var common = new[] { "--no-network-probe", "--codex-home", env.CodexHome, "--appdata", env.AppData };

        var (c1, j1) = RunCli(["--toggle", .. common]);
        AssertEq(0, c1);
        using (var d1 = JsonDocument.Parse(j1))
        {
            AssertEq("chatgpt", d1.RootElement.GetProperty("activeMode").GetString());
        }
        Assert(!env.ReadConfig().Contains("127.0.0.1:4000", StringComparison.Ordinal), "账号模式应剥离网关配置");

        var (c2, j2) = RunCli(["--toggle", .. common]);
        AssertEq(0, c2);
        using (var d2 = JsonDocument.Parse(j2))
        {
            AssertEq("gateway", d2.RootElement.GetProperty("activeMode").GetString());
            AssertEq("company-gw", d2.RootElement.GetProperty("activeProviderId").GetString());
        }
        Assert(env.ReadConfig().Contains("127.0.0.1:4000", StringComparison.Ordinal), "切回网关应恢复网关配置");
    }

    private static void CliSwitchUnknownReturnsError()
    {
        using var env = new TestEnv(SampleConfig);
        var (code, _) = RunCli("--switch", "ghost-gw", "--no-network-probe", "--codex-home", env.CodexHome, "--appdata", env.AppData);
        AssertEq(1, code);
    }

    private static void QuotaParsingFromRolloutAndAppServer()
    {
        var futureReset = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        var futureWeekReset = DateTimeOffset.UtcNow.AddDays(4).ToUnixTimeSeconds();
        var eventTime = DateTime.UtcNow;

        var rolloutLine = JsonSerializer.Serialize(new
        {
            timestamp = eventTime.ToString("O"),
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                rate_limits = new
                {
                    limit_id = "codex",
                    primary = new { used_percent = 48.0, window_minutes = 300, resets_at = futureReset },
                    secondary = new { used_percent = 35.0, window_minutes = 10080, resets_at = futureWeekReset },
                    plan_type = "plus",
                    rate_limit_reached_type = (string?)null
                }
            }
        });

        Assert(CodexQuotaService.TryParseRolloutRateLimitsLine(rolloutLine, eventTime.AddSeconds(-5), out var snap1) && snap1 is not null, "应解析出 rollout 额度");
        AssertEq(52.0, snap1!.EffectiveFiveHourRemainingPercent);
        AssertEq(65.0, snap1.EffectiveWeeklyRemainingPercent);
        Assert(!snap1.IsQuotaExhausted, "52% 剩余不应视为耗尽");
        AssertEq("5h 52%", snap1.FormatCompactBadgeSuffix());

        // Event older than account switch timestamp must be ignored
        Assert(!CodexQuotaService.TryParseRolloutRateLimitsLine(rolloutLine, eventTime.AddSeconds(10), out _), "切换账号前的旧事件应被过滤");

        // Expired 5h window (used_percent=100 but resets_at in the past) recovers to 100% remaining
        var pastReset = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
        var resetSnap = new AccountQuotaSnapshot(100.0, pastReset, 20.0, futureWeekReset, true, null, DateTime.UtcNow.AddHours(-5));
        Assert(resetSnap.IsFiveHourWindowResetNow, "过去时间的窗口应判定为已重置");
        AssertEq(100.0, resetSnap.EffectiveFiveHourRemainingPercent);
        Assert(!resetSnap.IsQuotaExhausted, "已过重置时间后不应误判耗尽");

        // App-server JSON-RPC response with 0% remaining
        var rpcLine = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 2,
            result = new
            {
                ordinaryUsageAllowed = false,
                rateLimitsByLimitId = new
                {
                    codex = new
                    {
                        primary = new { usedPercent = 100.0, windowDurationMins = 300, resetsAt = futureReset },
                        secondary = new { usedPercent = 60.0, windowDurationMins = 10080, resetsAt = futureWeekReset },
                        rateLimitReachedType = "five_hour_limit"
                    }
                }
            }
        });
        Assert(CodexQuotaService.TryParseAppServerRateLimitsResponse(rpcLine, out var rpcSnap) && rpcSnap is not null, "应解析出 app-server 响应");
        AssertEq(0.0, rpcSnap!.EffectiveFiveHourRemainingPercent);
        Assert(rpcSnap.IsQuotaExhausted, "100% used + ordinaryUsageAllowed=false 应判定耗尽");

        // Rollout file ending with explicit usage_limit_reached error
        using var env = new TestEnv(null);
        var rolloutFile = Path.Combine(env.Root, "rollout-limit.jsonl");
        var lines =
            rolloutLine + "\n" +
            JsonSerializer.Serialize(new
            {
                timestamp = eventTime.AddSeconds(3).ToString("O"),
                type = "event_msg",
                payload = new { type = "error", message = "usage_limit_reached: You've hit your usage limit" }
            }) + "\n";
        File.WriteAllText(rolloutFile, lines, new UTF8Encoding(false));
        var fileSnap = CodexQuotaService.TryParseLatestQuotaFromRolloutFile(rolloutFile);
        Assert(fileSnap is not null && fileSnap.IsQuotaExhausted, "出现 usage_limit_reached 报错行时应立即判定耗尽");
        AssertEq(52.0, fileSnap!.EffectiveFiveHourRemainingPercent);
    }

    private static void RolloutQuotaIgnoresUnrelatedLimitMarkers()
    {
        using var env = new TestEnv(null);
        var rolloutFile = Path.Combine(env.Root, "rollout.jsonl");
        var now = DateTime.UtcNow;
        var sample = $$$$$"""
            {"timestamp":"{{{{{now:O}}}}}","type":"event_msg","payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"used_percent":42,"window_minutes":300},"rate_limit_reached_type":null}}}
            """;
        var chat = $$$$$"""
            {"timestamp":"{{{{{now.AddSeconds(1):O}}}}}","type":"event_msg","payload":{"type":"user_message","message":"usage_limit_reached"}}
            """;
        var throttling = $$$$$"""
            {"timestamp":"{{{{{now.AddSeconds(2):O}}}}}","type":"event_msg","payload":{"type":"error","message":"rate_limit_reached: Too many requests"}}
            """;
        var modelQuota = $$$$$"""
            {"timestamp":"{{{{{now.AddSeconds(3):O}}}}}","type":"event_msg","payload":{"type":"token_count","rate_limits":{"limit_id":"premium","primary":{"used_percent":100,"window_minutes":300}}}}
            """;
        File.WriteAllText(rolloutFile, sample + "\n");
        var quota = CodexQuotaService.TryParseLatestQuotaFromRolloutFile(rolloutFile);
        AssertEq(58.0, quota?.EffectiveFiveHourRemainingPercent);
        File.AppendAllLines(rolloutFile, [chat, throttling, modelQuota]);
        quota = CodexQuotaService.TryParseLatestQuotaFromRolloutFile(rolloutFile);
        AssertEq(58.0, quota?.EffectiveFiveHourRemainingPercent);
        Assert(quota?.IsQuotaExhausted == false, "普通文本、限流及模型额度均不应触发账号切换");
        Assert(!CodexQuotaService.TryParseRolloutRateLimitsLine(
            sample.Replace(now.ToString("O"), "invalid"), now, out _), "缺少有效时间的日志不能归给切换后的账号");

        File.WriteAllText(rolloutFile, $$"""
            {"timestamp":"{{now:O}}","type":"event_msg","payload":{"type":"error","codex_error_info":"usage_limit_exceeded"} }
            """);
        quota = CodexQuotaService.TryParseLatestQuotaFromRolloutFile(rolloutFile);
        Assert(quota?.IsQuotaExhausted == true, "结构化的使用额度错误应识别为已限制");
        AssertEq<double?>(null, quota?.EffectiveFiveHourRemainingPercent);
    }

    private static void QuotaUsesLatestAvailableSample()
    {
        using var env = new TestEnv(null);
        var now = DateTime.UtcNow;
        var dir = Path.Combine(env.CodexHome, "sessions", now.ToString("yyyy"), now.ToString("MM"), now.ToString("dd"));
        Directory.CreateDirectory(dir);
        var existing = Path.Combine(dir, "rollout-existing.jsonl");
        File.WriteAllText(existing, $$$$$"""
            {"timestamp":"{{{{{now.AddSeconds(-3):O}}}}}","type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":42,"window_minutes":300}}}}
            """);
        File.SetLastWriteTimeUtc(existing, now.AddSeconds(-2));
        var newChat = Path.Combine(dir, "rollout-new.jsonl");
        File.WriteAllText(newChat, "{}");
        File.SetLastWriteTimeUtc(newChat, now);
        var quota = CodexQuotaService.TryReadLatestQuotaFromRollouts(env.CodexHome, now.AddSeconds(-5));
        AssertEq(58.0, quota?.EffectiveFiveHourRemainingPercent);
        Assert(CodexQuotaService.TryReadLatestQuotaFromRollouts(env.CodexHome, now) is null, "换账号后应忽略旧日志");

        var key = Guid.NewGuid().ToString("N");
        var live = quota! with { FiveHourUsedPercent = 20, SampledAtUtc = now };
        CodexQuotaService.UpdateCachedQuota(key, live);
        CodexQuotaService.UpdateCachedQuota(key, quota);
        AssertEq(live, CodexQuotaService.GetCachedQuota(key));
    }

    private static void QuotaReadsOpenHandleRolloutDespiteFrozenLastWriteTime()
    {
        using var env = new TestEnv(null);
        var now = DateTime.UtcNow;
        var dir = Path.Combine(env.CodexHome, "sessions", now.ToString("yyyy"), now.ToString("MM"), now.ToString("dd"));
        Directory.CreateDirectory(dir);
        var futureReset = DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds();

        // Closed session from an earlier exhausted account has a NEWER NTFS LastWriteTimeUtc (now - 10s), reporting 0% remaining
        var closedExhausted = Path.Combine(dir, "rollout-closed-zero.jsonl");
        File.WriteAllText(closedExhausted, JsonSerializer.Serialize(new
        {
            timestamp = now.AddSeconds(-10).ToString("O"),
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                rate_limits = new
                {
                    limit_id = "codex",
                    primary = new { used_percent = 100.0, window_minutes = 300, resets_at = futureReset }
                }
            }
        }) + "\n");
        File.SetLastWriteTimeUtc(closedExhausted, now.AddSeconds(-10));

        // Open active session has a FROZEN NTFS LastWriteTimeUtc from 30 minutes ago,
        // but contains a NEWER JSON event (now - 1s) showing 75% remaining!
        var openActive = Path.Combine(dir, "rollout-open-active.jsonl");
        File.WriteAllText(openActive, JsonSerializer.Serialize(new
        {
            timestamp = now.AddSeconds(-1).ToString("O"),
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                rate_limits = new
                {
                    limit_id = "codex",
                    primary = new { used_percent = 25.0, window_minutes = 300, resets_at = futureReset }
                }
            }
        }) + "\n");
        File.SetLastWriteTimeUtc(openActive, now.AddMinutes(-30));

        var quota = CodexQuotaService.TryReadLatestQuotaFromRollouts(env.CodexHome, now.AddMinutes(-5));
        Assert(quota is not null && !quota.IsQuotaExhausted, "不应被 LastWriteTimeUtc 较新的旧 0% 文件遮蔽");
        AssertEq(75.0, quota!.EffectiveFiveHourRemainingPercent);
    }

    private static void CrossAccountSwitchPersistsCutoffAndBlocksForeignZeroWindow()
    {
        using var env = new TestEnv(SampleConfig);
        var f1 = Path.Combine(env.Root, "acc-zero.json");
        var f2 = Path.Combine(env.Root, "acc-healthy.json");
        File.WriteAllText(f1, BuildChatGptAuthJson("zero@example.com", "plus", "acc-z"), new UTF8Encoding(false));
        File.WriteAllText(f2, BuildChatGptAuthJson("healthy@example.com", "plus", "acc-h"), new UTF8Encoding(false));

        var settings = SwitcherSettings.Load(env.AppData);
        CodexAuthVault.TryImportAuthFile(f2, env.CodexHome, CodexModeKind.ChatGptAccount, env.AppData, out _, settings);
        CodexAuthVault.TryImportAuthFile(f1, env.CodexHome, CodexModeKind.ChatGptAccount, env.AppData, out _, settings);
        SwitchCoordinator.ExecuteSwitchAsync(
            CodexModeKind.ChatGptAccount, null, false, false, settings, env.CodexHome, env.AppData,
            syncRealSystemProcesses: false).GetAwaiter().GetResult();

        // Account 1 writes 0% remaining into sessions
        var eventBeforeSwitch = DateTime.UtcNow;
        var dayDir = Path.Combine(env.CodexHome, "sessions", eventBeforeSwitch.ToString("yyyy"), eventBeforeSwitch.ToString("MM"), eventBeforeSwitch.ToString("dd"));
        Directory.CreateDirectory(dayDir);
        var resetA = DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds();
        File.WriteAllText(Path.Combine(dayDir, "rollout-a.jsonl"), JsonSerializer.Serialize(new
        {
            timestamp = eventBeforeSwitch.ToString("O"),
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                rate_limits = new
                {
                    limit_id = "codex",
                    primary = new { used_percent = 100.0, window_minutes = 300, resets_at = resetA }
                }
            }
        }) + "\n");

        Thread.Sleep(25);

        // User switches to Account 2
        var saved = CodexAuthVault.ListSavedAccounts(settings.SelectedChatGptAccountKey, env.AppData);
        var healthySlot = saved.First(a => a.Email == "healthy@example.com");
        Assert(CodexAuthVault.TrySelectSavedAccount(healthySlot.AccountKey, env.CodexHome, settings, env.AppData, out _), "切换到 healthy 账号");

        // Simulate app restart (reloading settings from disk, no live probe yet): Account 1's 0% rollout must NOT leak onto Account 2!
        var reloadedSettings = SwitcherSettings.Load(env.AppData);
        var statusAfterRestart = SwitchCoordinator.QueryStatusAsync(
            reloadedSettings, env.CodexHome, env.AppData, probeNetwork: false, probeQuotaLive: false).GetAwaiter().GetResult();
        Assert(statusAfterRestart.ActiveQuota is null, "切号并重启后不应读取切号前旧账号的 0% 日志");

        // Authoritative live probe for Account 2 records 70% remaining with reset window resetB (differs from resetA by > 10 minutes)
        var resetB = resetA - 900;
        var liveHealthy = new AccountQuotaSnapshot(
            FiveHourUsedPercent: 30.0,
            FiveHourResetsAtUnix: resetB,
            WeeklyUsedPercent: 20.0,
            WeeklyResetsAtUnix: null,
            OrdinaryUsageAllowed: true,
            RateLimitReachedType: null,
            SampledAtUtc: DateTime.UtcNow,
            IsAuthoritativeLive: true);
        CodexQuotaService.UpdateCachedQuota(healthySlot.AccountKey, liveHealthy);

        // An in-flight turn from Account 1 finishes 1 second later and flushes 0% (with Account 1's resetA)
        var foreignZero = new AccountQuotaSnapshot(
            FiveHourUsedPercent: 100.0,
            FiveHourResetsAtUnix: resetA,
            WeeklyUsedPercent: 86.0,
            WeeklyResetsAtUnix: null,
            OrdinaryUsageAllowed: false,
            RateLimitReachedType: "rate_limit_reached",
            SampledAtUtc: DateTime.UtcNow.AddSeconds(1),
            IsAuthoritativeLive: false);
        var merged = CodexQuotaService.UpdateCachedQuota(healthySlot.AccountKey, foreignZero);
        AssertEq(70.0, merged.EffectiveFiveHourRemainingPercent);
        Assert(!merged.IsQuotaExhausted, "异账号窗口的在途 0% 日志不得覆盖当前账号已核验的可用额度");
    }

    private static void QuotaRequiresTheAccountWindow()
    {
        const string swappedWindows = """
            {"id":2,"result":{"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":100,"windowDurationMins":10080,"resetsAt":null},"secondary":{"usedPercent":32,"windowDurationMins":300,"resetsAt":null}}}}}
            """;
        Assert(CodexQuotaService.TryParseAppServerRateLimitsResponse(swappedWindows, out var quota), "两个真实窗口应可解析");
        AssertEq(68.0, quota?.EffectiveFiveHourRemainingPercent);
        AssertEq(0.0, quota?.EffectiveWeeklyRemainingPercent);
        Assert(quota?.IsQuotaExhausted == true, "周额度耗尽仍应支持自动切换");

        const string weeklyOnly = """
            {"id":2,"result":{"rateLimits":{"limitId":"codex","primary":{"usedPercent":100,"windowDurationMins":10080}}}}
            """;
        Assert(CodexQuotaService.TryParseAppServerRateLimitsResponse(weeklyOnly, out quota), "只有周额度时仍应展示已知数据");
        AssertEq<double?>(null, quota?.EffectiveFiveHourRemainingPercent);
        AssertEq(0.0, quota?.EffectiveWeeklyRemainingPercent);
        AssertEq("5h 未知", quota?.FormatCompactBadgeSuffix());

        const string otherBucket = """
            {"id":2,"result":{"rateLimits":{"limitId":"premium","primary":{"usedPercent":100,"windowDurationMins":300}}}}
            """;
        Assert(!CodexQuotaService.TryParseAppServerRateLimitsResponse(otherBucket, out _), "模型专属额度不能替代账号额度");

        const string almostExhausted = """
            {"id":2,"result":{"rateLimits":{"primary":{"usedPercent":99.9,"windowDurationMins":300}}}}
            """;
        Assert(CodexQuotaService.TryParseAppServerRateLimitsResponse(almostExhausted, out quota), "应保留小数精度");
        AssertEq("5h <1%", quota?.FormatCompactBadgeSuffix());
        Assert(quota?.IsQuotaExhausted == false, "不足 1% 时仍有额度");
    }

    private static void AutoFailoverSwitchesToHighestQuotaAccount()
    {
        using var env = new TestEnv(SampleConfig);
        var settings = new SwitcherSettings();

        var f1 = Path.Combine(env.Root, "a1.json");
        var f2 = Path.Combine(env.Root, "a2.json");
        var f3 = Path.Combine(env.Root, "a3.json");
        File.WriteAllText(f1, BuildChatGptAuthJson("exhausted1@example.com", "plus", "acc-1"), new UTF8Encoding(false));
        File.WriteAllText(f2, BuildChatGptAuthJson("exhausted2@example.com", "plus", "acc-2"), new UTF8Encoding(false));
        File.WriteAllText(f3, BuildChatGptAuthJson("plenty3@example.com", "pro", "acc-3"), new UTF8Encoding(false));

        Assert(CodexAuthVault.TryImportAuthFile(f2, env.CodexHome, CodexModeKind.ChatGptAccount, env.AppData, out _, settings), "导入 acc2");
        Assert(CodexAuthVault.TryImportAuthFile(f3, env.CodexHome, CodexModeKind.ChatGptAccount, env.AppData, out _, settings), "导入 acc3");
        Assert(CodexAuthVault.TryImportAuthFile(f1, env.CodexHome, CodexModeKind.ChatGptAccount, env.AppData, out _, settings), "导入并选中 acc1");

        var initSwitch = SwitchCoordinator.ExecuteSwitchAsync(
            CodexModeKind.ChatGptAccount, null, false, false, settings, env.CodexHome, env.AppData,
            syncRealSystemProcesses: false).GetAwaiter().GetResult();
        Assert(initSwitch.Success, initSwitch.Message);
        AssertEq("exhausted1@example.com", initSwitch.UpdatedStatus.Account.Email);

        var futureReset = DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds();
        var acc1Zero = new AccountQuotaSnapshot(100.0, futureReset, 50.0, null, false, "five_hour", DateTime.UtcNow);

        var saved = CodexAuthVault.ListSavedAccounts(settings.SelectedChatGptAccountKey, env.AppData);
        var key2 = saved.First(a => a.Email == "exhausted2@example.com").AccountKey;
        var key3 = saved.First(a => a.Email == "plenty3@example.com").AccountKey;

        var failover = SwitchCoordinator.CheckAndFailoverIfQuotaExhaustedAsync(
            settings,
            restartRunningDesktop: false,
            env.CodexHome,
            env.AppData,
            syncRealSystemProcesses: false,
            preObservedQuota: acc1Zero,
            vaultAccountProber: (slotKey, _) =>
            {
                if (slotKey.Equals(key2, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult<AccountQuotaSnapshot?>(
                        new AccountQuotaSnapshot(100.0, futureReset, 40.0, null, false, "five_hour", DateTime.UtcNow));
                }

                if (slotKey.Equals(key3, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult<AccountQuotaSnapshot?>(
                        new AccountQuotaSnapshot(28.0, futureReset, 15.0, null, true, null, DateTime.UtcNow));
                }

                return Task.FromResult<AccountQuotaSnapshot?>(null);
            }).GetAwaiter().GetResult();

        Assert(failover.Triggered && failover.Switched, failover.Message);
        Assert(failover.SwitchedToMode == CodexModeKind.ChatGptAccount, "应优先切换到仍有额度的保存账号");
        AssertEq("plenty3@example.com", failover.Status.Account.Email);
        AssertEq("ChatGPT · 5h 72%", failover.Status.BadgeShortText);
    }

    private static void AutoFailoverFallsBackToCustomGatewayWhenAllAccountsExhausted()
    {
        using var env = new TestEnv(SampleConfig);
        var settings = new SwitcherSettings { PreferredGatewayProviderId = "company-gw" };

        var f1 = Path.Combine(env.Root, "a1.json");
        var f2 = Path.Combine(env.Root, "a2.json");
        File.WriteAllText(f1, BuildChatGptAuthJson("zero1@example.com", "plus", "acc-z1"), new UTF8Encoding(false));
        File.WriteAllText(f2, BuildChatGptAuthJson("zero2@example.com", "plus", "acc-z2"), new UTF8Encoding(false));

        CodexAuthVault.TryImportAuthFile(f2, env.CodexHome, CodexModeKind.ChatGptAccount, env.AppData, out _, settings);
        CodexAuthVault.TryImportAuthFile(f1, env.CodexHome, CodexModeKind.ChatGptAccount, env.AppData, out _, settings);

        // Switch to ChatGPT account mode first (stashes [model_providers.*] into gateway-stash.json)
        var toAcc = SwitchCoordinator.ExecuteSwitchAsync(
            CodexModeKind.ChatGptAccount, null, false, false, settings, env.CodexHome, env.AppData,
            syncRealSystemProcesses: false).GetAwaiter().GetResult();
        Assert(toAcc.Success, toAcc.Message);
        Assert(!env.ReadConfig().Contains("[model_providers.", StringComparison.Ordinal), "网关配置应已隔离收纳");

        var futureReset = DateTimeOffset.UtcNow.AddHours(4).ToUnixTimeSeconds();
        var zeroQuota = new AccountQuotaSnapshot(100.0, futureReset, 80.0, null, false, "five_hour", DateTime.UtcNow);

        var failover = SwitchCoordinator.CheckAndFailoverIfQuotaExhaustedAsync(
            settings,
            restartRunningDesktop: false,
            env.CodexHome,
            env.AppData,
            syncRealSystemProcesses: false,
            preObservedQuota: zeroQuota,
            vaultAccountProber: (_, _) => Task.FromResult<AccountQuotaSnapshot?>(zeroQuota),
            gatewayProber: (prov, _) => Task.FromResult(new GatewayHealthSummary(
                prov.Id,
                prov.DisplayName,
                prov.BaseUrl,
                prov.EnvKey,
                EnvKeyPresent: true,
                EndpointReachable: prov.Id == "company-gw",
                LatencyMs: 12,
                StatusText: "连通正常"))).GetAwaiter().GetResult();

        Assert(failover.Triggered && failover.Switched, failover.Message);
        Assert(failover.SwitchedToMode == CodexModeKind.CustomGateway, "所有账号无额度时应自动切换到自定义网关");
        AssertEq("company-gw", failover.TargetIdentifier);
        AssertEq("company-gw", failover.Status.Config.ActiveProviderId);
        Assert(env.ReadConfig().Contains("http://127.0.0.1:4000/v1", StringComparison.Ordinal), "config.toml 应恢复网关段");
        Assert(!File.Exists(env.AuthPath), "切到网关后应收纳 auth.json");
    }

    private static void CliCheckQuotaFailoverSwitchesToGateway()
    {
        using var env = new TestEnv(SampleConfig);
        var f1 = Path.Combine(env.Root, "cli-acc.json");
        File.WriteAllText(f1, BuildChatGptAuthJson("cli-zero@example.com", "plus", "acc-cli"), new UTF8Encoding(false));

        RunCli("--import-auth", f1, "--codex-home", env.CodexHome, "--appdata", env.AppData);
        RunCli("--switch", "chatgpt", "--no-network-probe", "--codex-home", env.CodexHome, "--appdata", env.AppData);

        // Write a session rollout event indicating 5h quota is 100% used (0% remaining)
        var now = DateTime.UtcNow;
        var dayDir = Path.Combine(env.CodexHome, "sessions", now.ToString("yyyy"), now.ToString("MM"), now.ToString("dd"));
        Directory.CreateDirectory(dayDir);
        var rolloutLine = JsonSerializer.Serialize(new
        {
            timestamp = now.AddSeconds(2).ToString("O"),
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                rate_limits = new
                {
                    limit_id = "codex",
                    primary = new
                    {
                        used_percent = 100.0,
                        window_minutes = 300,
                        resets_at = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds()
                    }
                }
            }
        });
        File.WriteAllText(Path.Combine(dayDir, "rollout-exhausted.jsonl"), rolloutLine + "\n", new UTF8Encoding(false));

        var (code, json) = RunCli("--check-quota-failover", "--codex-home", env.CodexHome, "--appdata", env.AppData);
        AssertEq(0, code);
        using var doc = JsonDocument.Parse(json);
        Assert(doc.RootElement.GetProperty("triggered").GetBoolean(), "应触发耗尽检测");
        Assert(doc.RootElement.GetProperty("switched").GetBoolean(), "应成功切换");
        AssertEq("gateway", doc.RootElement.GetProperty("switchedToMode").GetString());
        AssertEq("company-gw", doc.RootElement.GetProperty("target").GetString());
    }

    private static void RealCodexCliValidatesSwitchedConfig()
    {
        if (CodexConfigService.FindCodexCliExecutable() is null)
        {
            throw new SkipException("未找到 codex CLI");
        }

        using var env = new TestEnv(SampleConfig);
        var settings = new SwitcherSettings();
        var r1 = CodexConfigService.SwitchMode(CodexModeKind.ChatGptAccount, null, settings, env.CodexHome, env.AppData, validateWithCodexCli: true);
        Assert(r1.Success, r1.Message);
        var r2 = CodexConfigService.SwitchMode(CodexModeKind.CustomGateway, "company-gw", settings, env.CodexHome, env.AppData, validateWithCodexCli: true);
        Assert(r2.Success, r2.Message);
    }

    private static (int Code, string Output) RunCli(params string[] args)
    {
        var options = CliOptions.Parse(args);
        Assert(options.IsCliCommand, "应识别为 CLI 命令");
        using var sw = new StringWriter();
        var code = Program.ExecuteCliAsync(options, sw).GetAwaiter().GetResult();
        return (code, sw.ToString());
    }

    private static string BuildChatGptAuthJson(string email, string plan, string accountId)
    {
        static string B64Url(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var payload = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["email"] = email,
            ["exp"] = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds(),
            ["https://api.openai.com/auth"] = new Dictionary<string, string>
            {
                ["chatgpt_plan_type"] = plan,
                ["chatgpt_account_id"] = accountId
            }
        });
        var jwt = $"{B64Url("{\"alg\":\"none\"}")}.{B64Url(payload)}.sig";
        return JsonSerializer.Serialize(new
        {
            auth_mode = "chatgpt",
            OPENAI_API_KEY = (string?)null,
            tokens = new { id_token = jwt, access_token = jwt, refresh_token = "rt-fake", account_id = accountId },
            last_refresh = "2026-11-26T00:00:00Z"
        });
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (SkipException skip)
        {
            _passed++;
            Console.WriteLine($"  [SKIP] {name}（{skip.Message}）");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}\n         {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void AssertEq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"期望 <{Show(expected)}>，实际 <{Show(actual)}>");
        }
    }

    private static void RenderPreview(string outputPath)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var env = new TestEnv(SampleConfig);
        var settings = new SwitcherSettings();
        var f = Path.Combine(env.Root, "demo-auth.json");
        File.WriteAllText(f, BuildChatGptAuthJson("my-account@gmail.com", "plus", "demo-1"), new UTF8Encoding(false));
        CodexAuthVault.TryImportAuthFile(f, env.CodexHome, CodexModeKind.ChatGptAccount, env.AppData, out _, settings);
        var switched = SwitchCoordinator.ExecuteSwitchAsync(
            CodexModeKind.ChatGptAccount, null, false, false, settings, env.CodexHome, env.AppData,
            syncRealSystemProcesses: false).GetAwaiter().GetResult();

        var demoQuota = new AccountQuotaSnapshot(
            FiveHourUsedPercent: 32.0,
            FiveHourResetsAtUnix: DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds(),
            WeeklyUsedPercent: 24.0,
            WeeklyResetsAtUnix: DateTimeOffset.UtcNow.AddDays(4).ToUnixTimeSeconds(),
            OrdinaryUsageAllowed: true,
            RateLimitReachedType: null,
            SampledAtUtc: DateTime.UtcNow);
        var status = switched.UpdatedStatus with
        {
            IsDesktopRunning = true,
            ActiveQuota = demoQuota
        };
        var palette = SwitcherPalette.Dark;

        using var badge = new ModeBadgeForm();
        _ = badge.Handle;
        badge.UpdateState(status.Config.ActiveMode, status.BadgeShortText, status.IsCurrentModeHealthy, false, palette, 96);

        using var flyout = new SwitcherFlyoutForm();
        _ = flyout.Handle;
        flyout.BindState(status, settings, palette, isBusy: false);

        var onPaint = typeof(Control).GetMethod("OnPaint", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var w = flyout.Width + 48;
        var h = badge.Height + 12 + flyout.Height + 48;
        using var canvas = new Bitmap(w, h);
        using var g = Graphics.FromImage(canvas);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Color.FromArgb(16, 18, 23));

        using (var bBmp = new Bitmap(badge.Width, badge.Height))
        using (var bg = Graphics.FromImage(bBmp))
        using (var pe = new PaintEventArgs(bg, new Rectangle(0, 0, badge.Width, badge.Height)))
        {
            onPaint.Invoke(badge, [pe]);
            g.DrawImage(bBmp, 24 + flyout.Width - badge.Width, 20);
        }

        using (var fBmp = new Bitmap(flyout.Width, flyout.Height))
        using (var fg = Graphics.FromImage(fBmp))
        using (var pe = new PaintEventArgs(fg, new Rectangle(0, 0, flyout.Width, flyout.Height)))
        {
            onPaint.Invoke(flyout, [pe]);
            g.DrawImage(fBmp, 24, 20 + badge.Height + 12);
        }

        canvas.Save(outputPath, System.Drawing.Imaging.ImageFormat.Png);
        Console.WriteLine($"Rendered preview: {outputPath}");
    }

    private static string Show<T>(T value) =>
        value is string s ? s.Replace("\r", "\\r").Replace("\n", "\\n\n") : value?.ToString() ?? "null";

    private sealed class SkipException(string message) : Exception(message);

    private sealed class TestEnv : IDisposable
    {
        public string Root { get; }
        public string CodexHome { get; }
        public string AppData { get; }
        public string ConfigPath => Path.Combine(CodexHome, "config.toml");
        public string AuthPath => Path.Combine(CodexHome, "auth.json");

        public TestEnv(string? config)
        {
            Root = Path.Combine(Path.GetTempPath(), "cms-test-" + Guid.NewGuid().ToString("N"));
            CodexHome = Path.Combine(Root, "codex-home");
            AppData = Path.Combine(Root, "appdata");
            Directory.CreateDirectory(CodexHome);
            Directory.CreateDirectory(AppData);
            if (config is not null)
            {
                File.WriteAllText(ConfigPath, config, new UTF8Encoding(false));
            }
        }

        public string ReadConfig() => File.ReadAllText(ConfigPath);

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }
}
