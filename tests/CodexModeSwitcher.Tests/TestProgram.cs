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
        var (code, json) = RunCli("--status", "--no-network-probe", "--codex-home", env.CodexHome, "--appdata", env.AppData);
        AssertEq(0, code);
        using var doc = JsonDocument.Parse(json);
        AssertEq("gateway", doc.RootElement.GetProperty("activeMode").GetString());
        AssertEq("company-gw", doc.RootElement.GetProperty("activeProviderId").GetString());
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

        var status = switched.UpdatedStatus with { IsDesktopRunning = true };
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
