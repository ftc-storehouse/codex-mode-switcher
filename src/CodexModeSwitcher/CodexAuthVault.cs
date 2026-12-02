using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexModeSwitcher;

internal sealed record SavedChatGptAccount(
    string AccountKey,
    string DisplayLabel,
    string? Email,
    string? PlanType,
    bool IsExpired,
    bool IsSelected);

internal sealed record ChatGptAccountSummary(
    bool IsLoggedIn,
    bool IsExpired,
    string? Email,
    string? PlanType,
    bool HasRefreshToken,
    bool HasVaultBackup,
    string StatusText,
    string? SelectedAccountKey = null,
    IReadOnlyList<SavedChatGptAccount>? SavedAccounts = null);

internal sealed record GatewayHealthSummary(
    string ProviderId,
    string DisplayName,
    string? BaseUrl,
    string? EnvKeyName,
    bool EnvKeyPresent,
    bool? EndpointReachable,
    int? LatencyMs,
    string StatusText)
{
    public bool IsHealthy => (string.IsNullOrWhiteSpace(EnvKeyName) || EnvKeyPresent)
        && EndpointReachable != false;
}

internal sealed record VaultRestoreResult(
    bool IsAuthenticatedNow,
    bool RestoredFromBackup,
    bool NeedsBrowserLogin,
    ChatGptAccountSummary AccountSummary);

internal static class CodexAuthVault
{
    private const string EmbeddedAuthResourceName = "CodexModeSwitcher.EmbeddedAuth.json";
    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(1.5),
            AllowAutoRedirect = false,
            UseCookies = false
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(1.8)
        };
    }

    public static string GetAuthJsonPath(string codexHome) =>
        Path.Combine(codexHome, "auth.json");

    public static string GetBackupAuthPath(string? appDataRootOverride = null) =>
        Path.Combine(SwitcherSettings.GetAppDataRoot(appDataRootOverride), "vault", "auth.chatgpt.bak.json");

    public static string GetAccountsDir(string? appDataRootOverride = null) =>
        Path.Combine(SwitcherSettings.GetAppDataRoot(appDataRootOverride), "vault", "accounts");

    public static bool TrySeedVaultFromEmbeddedResource(string? appDataRootOverride = null)
    {
        var backupPath = GetBackupAuthPath(appDataRootOverride);
        if (File.Exists(backupPath) && ParseAuthFile(backupPath).IsChatGptAuthenticated)
        {
            EnsureAccountSlotStored(backupPath, appDataRootOverride);
            return true;
        }

        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedAuthResourceName);
            if (stream is null)
            {
                return false;
            }

            var vaultDir = Path.GetDirectoryName(backupPath);
            if (!string.IsNullOrWhiteSpace(vaultDir))
            {
                Directory.CreateDirectory(vaultDir);
            }

            var tempPath = backupPath + ".seed." + Guid.NewGuid().ToString("N");
            using (var outFs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.CopyTo(outFs);
            }

            if (!ParseAuthFile(tempPath).IsChatGptAuthenticated)
            {
                try { File.Delete(tempPath); } catch { }
                return false;
            }

            File.Move(tempPath, backupPath, overwrite: true);
            EnsureAccountSlotStored(backupPath, appDataRootOverride);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryImportAuthFile(
        string sourceFilePath,
        string codexHome,
        CodexModeKind activeMode,
        string? appDataRootOverride,
        out string message,
        SwitcherSettings? settings = null)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            message = "找不到指定的 auth.json 文件。";
            return false;
        }

        var parsed = ParseAuthFile(sourceFilePath);
        if (!parsed.IsChatGptAuthenticated)
        {
            message = "该文件不是有效的 ChatGPT 登录凭证（缺少 tokens 或 auth_mode=chatgpt）。";
            return false;
        }

        try
        {
            var slotKey = EnsureAccountSlotStored(sourceFilePath, appDataRootOverride);
            var backupPath = GetBackupAuthPath(appDataRootOverride);
            var vaultDir = Path.GetDirectoryName(backupPath);
            if (!string.IsNullOrWhiteSpace(vaultDir))
            {
                Directory.CreateDirectory(vaultDir);
            }

            AtomicCopyFile(sourceFilePath, backupPath);

            if (settings is not null && !string.IsNullOrWhiteSpace(slotKey))
            {
                if (!string.IsNullOrWhiteSpace(settings.SelectedChatGptAccountKey)
                    && !string.Equals(settings.SelectedChatGptAccountKey, slotKey, StringComparison.OrdinalIgnoreCase))
                {
                    settings.LastAccountOrModeSwitchUtc = DateTime.UtcNow;
                }

                settings.SelectedChatGptAccountKey = slotKey;
                settings.TrySave(appDataRootOverride);
            }

            if (activeMode == CodexModeKind.ChatGptAccount)
            {
                Directory.CreateDirectory(codexHome);
                AtomicCopyFile(backupPath, GetAuthJsonPath(codexHome));
            }

            var detail = FormatAccountDetail(parsed.Email, parsed.PlanType);
            var who = string.IsNullOrWhiteSpace(detail) ? "ChatGPT 账号" : detail;
            message = parsed.IsExpired
                ? $"已导入账号 ({who})，但令牌可能已过期。"
                : $"已导入并选中账号 ({who})。";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            message = $"导入 auth.json 失败：{ex.Message}";
            return false;
        }
    }

    public static bool TrySelectSavedAccount(
        string accountKey,
        string codexHome,
        SwitcherSettings settings,
        string? appDataRootOverride,
        out string message)
    {
        var slotPath = Path.Combine(GetAccountsDir(appDataRootOverride), accountKey + ".json");
        if (!File.Exists(slotPath))
        {
            message = "找不到已保存的账号凭证文件。";
            return false;
        }

        var parsed = ParseAuthFile(slotPath);
        if (!parsed.IsChatGptAuthenticated)
        {
            message = "该保存的账号凭证已损坏。";
            return false;
        }

        try
        {
            var backupPath = GetBackupAuthPath(appDataRootOverride);
            AtomicCopyFile(slotPath, backupPath);
            Directory.CreateDirectory(codexHome);
            AtomicCopyFile(slotPath, GetAuthJsonPath(codexHome));

            if (!string.Equals(settings.SelectedChatGptAccountKey, accountKey, StringComparison.OrdinalIgnoreCase))
            {
                settings.LastAccountOrModeSwitchUtc = DateTime.UtcNow;
            }

            settings.SelectedChatGptAccountKey = accountKey;
            settings.TrySave(appDataRootOverride);

            var detail = FormatAccountDetail(parsed.Email, parsed.PlanType);
            message = string.IsNullOrWhiteSpace(detail)
                ? "已切换 ChatGPT 账号。"
                : $"已切换到账号 {detail}。";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            message = $"切换账号文件失败：{ex.Message}";
            return false;
        }
    }

    public static bool RemoveSavedAccount(
        string accountKey,
        SwitcherSettings settings,
        string? appDataRootOverride)
    {
        var slotPath = Path.Combine(GetAccountsDir(appDataRootOverride), accountKey + ".json");
        try
        {
            if (File.Exists(slotPath))
            {
                File.Delete(slotPath);
            }

            if (string.Equals(settings.SelectedChatGptAccountKey, accountKey, StringComparison.OrdinalIgnoreCase))
            {
                settings.SelectedChatGptAccountKey = null;
                settings.TrySave(appDataRootOverride);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<SavedChatGptAccount> ListSavedAccounts(
        string? selectedAccountKey = null,
        string? appDataRootOverride = null)
    {
        var dir = GetAccountsDir(appDataRootOverride);
        if (!Directory.Exists(dir))
        {
            return [];
        }

        var list = new List<SavedChatGptAccount>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
        {
            var key = Path.GetFileNameWithoutExtension(file);
            var parsed = ParseAuthFile(file);
            if (!parsed.IsChatGptAuthenticated)
            {
                continue;
            }

            var label = FormatAccountDetail(parsed.Email, parsed.PlanType);
            if (string.IsNullOrWhiteSpace(label))
            {
                label = $"账号 ({key[..Math.Min(8, key.Length)]})";
            }

            if (parsed.IsExpired)
            {
                label += " [已过期]";
            }

            var isSelected = !string.IsNullOrWhiteSpace(selectedAccountKey)
                && key.Equals(selectedAccountKey, StringComparison.OrdinalIgnoreCase);

            list.Add(new SavedChatGptAccount(
                key,
                label,
                parsed.Email,
                parsed.PlanType,
                parsed.IsExpired,
                isSelected));
        }

        if (list.Count > 0 && !list.Any(a => a.IsSelected))
        {
            list[0] = list[0] with { IsSelected = true };
        }

        return list
            .OrderByDescending(a => a.IsSelected)
            .ThenBy(a => a.DisplayLabel, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static void ParkChatGptAuthForGatewayMode(
        string codexHome,
        string? appDataRootOverride = null)
    {
        var authPath = GetAuthJsonPath(codexHome);
        if (!File.Exists(authPath))
        {
            return;
        }

        var live = ParseAuthFile(authPath);
        if (!live.IsChatGptAuthenticated)
        {
            return;
        }

        EnsureAccountSlotStored(authPath, appDataRootOverride);
        var backupPath = GetBackupAuthPath(appDataRootOverride);
        TrySyncBackupFile(authPath, backupPath);

        if (File.Exists(backupPath))
        {
            try
            {
                File.Delete(authPath);
            }
            catch
            {
            }
        }
    }

    public static ChatGptAccountSummary InspectAndSyncBackup(
        string codexHome,
        string? appDataRootOverride = null,
        bool? allowEmbeddedSeed = null,
        SwitcherSettings? settings = null)
    {
        if (allowEmbeddedSeed ?? (appDataRootOverride is null))
        {
            TrySeedVaultFromEmbeddedResource(appDataRootOverride);
        }

        var authPath = GetAuthJsonPath(codexHome);
        var backupPath = GetBackupAuthPath(appDataRootOverride);

        var live = ParseAuthFile(authPath);
        string? liveSlotKey = null;
        if (live.IsChatGptAuthenticated && File.Exists(authPath))
        {
            TrySyncBackupFile(authPath, backupPath);
            liveSlotKey = EnsureAccountSlotStored(authPath, appDataRootOverride);
            if (settings is not null && !string.IsNullOrWhiteSpace(liveSlotKey))
            {
                if (!string.IsNullOrWhiteSpace(settings.SelectedChatGptAccountKey)
                    && !string.Equals(settings.SelectedChatGptAccountKey, liveSlotKey, StringComparison.OrdinalIgnoreCase))
                {
                    settings.SelectedChatGptAccountKey = liveSlotKey;
                    settings.LastAccountOrModeSwitchUtc = DateTime.UtcNow;
                    settings.TrySave(appDataRootOverride);
                }
                else if (string.IsNullOrWhiteSpace(settings.SelectedChatGptAccountKey))
                {
                    settings.SelectedChatGptAccountKey = liveSlotKey;
                    settings.TrySave(appDataRootOverride);
                }
            }
        }
        else if (File.Exists(backupPath) && ParseAuthFile(backupPath).IsChatGptAuthenticated)
        {
            EnsureAccountSlotStored(backupPath, appDataRootOverride);
        }

        var preferredKey = liveSlotKey ?? settings?.SelectedChatGptAccountKey;
        var savedAccounts = ListSavedAccounts(preferredKey, appDataRootOverride);
        var activeSaved = savedAccounts.FirstOrDefault(a => a.IsSelected);

        // Ensure primary backup file reflects selected account slot if backup was missing.
        if (!File.Exists(backupPath) && activeSaved is not null)
        {
            var slotFile = Path.Combine(GetAccountsDir(appDataRootOverride), activeSaved.AccountKey + ".json");
            if (File.Exists(slotFile))
            {
                try { AtomicCopyFile(slotFile, backupPath); } catch { }
            }
        }

        var backup = ParseAuthFile(backupPath);
        var hasBackup = backup.IsChatGptAuthenticated || savedAccounts.Count > 0;

        if (live.IsChatGptAuthenticated)
        {
            var detail = FormatAccountDetail(live.Email, live.PlanType);
            var noRefreshWarn = !live.HasRefreshToken ? " · 缺少刷新令牌(建议点浏览器登录)" : string.Empty;
            var countSuffix = savedAccounts.Count > 1 ? $" · 共 {savedAccounts.Count} 个账号" : string.Empty;
            var status = live.IsExpired
                ? $"令牌已过期 ({detail})，请切换或重新登录"
                : string.IsNullOrWhiteSpace(detail)
                    ? $"已登录 ChatGPT 账号{noRefreshWarn}{countSuffix}"
                    : $"已登录 ({detail}){noRefreshWarn}{countSuffix}";
            return new ChatGptAccountSummary(
                IsLoggedIn: true,
                IsExpired: live.IsExpired,
                live.Email,
                live.PlanType,
                live.HasRefreshToken,
                HasVaultBackup: hasBackup,
                StatusText: status,
                SelectedAccountKey: activeSaved?.AccountKey ?? liveSlotKey,
                SavedAccounts: savedAccounts);
        }

        if (hasBackup)
        {
            var email = activeSaved?.Email ?? backup.Email;
            var plan = activeSaved?.PlanType ?? backup.PlanType;
            var expired = activeSaved?.IsExpired ?? backup.IsExpired;
            var detail = FormatAccountDetail(email, plan);
            var suffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : $" ({detail})";
            var countSuffix = savedAccounts.Count > 1 ? $" · 共 {savedAccounts.Count} 个" : string.Empty;
            var status = expired
                ? $"凭证可能已过期{suffix}，请更新账号"
                : $"已就绪{suffix}{countSuffix} · 点击即切换";
            return new ChatGptAccountSummary(
                IsLoggedIn: false,
                IsExpired: expired,
                email,
                plan,
                backup.HasRefreshToken,
                HasVaultBackup: true,
                StatusText: status,
                SelectedAccountKey: activeSaved?.AccountKey,
                SavedAccounts: savedAccounts);
        }

        return new ChatGptAccountSummary(
            IsLoggedIn: false,
            IsExpired: false,
            Email: null,
            PlanType: null,
            HasRefreshToken: false,
            HasVaultBackup: false,
            StatusText: "未登录（点右侧「切换账号」导入或登录）",
            SelectedAccountKey: null,
            SavedAccounts: []);
    }

    public static VaultRestoreResult EnsureChatGptAuthReady(
        string codexHome,
        string? appDataRootOverride = null,
        bool? allowEmbeddedSeed = null,
        SwitcherSettings? settings = null)
    {
        if (allowEmbeddedSeed ?? (appDataRootOverride is null))
        {
            TrySeedVaultFromEmbeddedResource(appDataRootOverride);
        }

        var authPath = GetAuthJsonPath(codexHome);
        var backupPath = GetBackupAuthPath(appDataRootOverride);

        // If user explicitly selected a saved account slot, prefer that slot file!
        if (!string.IsNullOrWhiteSpace(settings?.SelectedChatGptAccountKey))
        {
            var selectedSlot = Path.Combine(
                GetAccountsDir(appDataRootOverride),
                settings.SelectedChatGptAccountKey + ".json");
            if (File.Exists(selectedSlot) && ParseAuthFile(selectedSlot).IsChatGptAuthenticated)
            {
                try
                {
                    AtomicCopyFile(selectedSlot, backupPath);
                    Directory.CreateDirectory(codexHome);
                    AtomicCopyFile(selectedSlot, authPath);
                    var selectedSummary = InspectAndSyncBackup(codexHome, appDataRootOverride, allowEmbeddedSeed, settings);
                    return new VaultRestoreResult(
                        IsAuthenticatedNow: true,
                        RestoredFromBackup: true,
                        NeedsBrowserLogin: false,
                        selectedSummary);
                }
                catch
                {
                }
            }
        }

        var live = ParseAuthFile(authPath);
        if (live.IsChatGptAuthenticated)
        {
            TrySyncBackupFile(authPath, backupPath);
            EnsureAccountSlotStored(authPath, appDataRootOverride);
            var summary = InspectAndSyncBackup(codexHome, appDataRootOverride, allowEmbeddedSeed, settings);
            return new VaultRestoreResult(
                IsAuthenticatedNow: true,
                RestoredFromBackup: false,
                NeedsBrowserLogin: false,
                summary);
        }

        var backup = ParseAuthFile(backupPath);
        if (backup.IsChatGptAuthenticated && File.Exists(backupPath))
        {
            try
            {
                Directory.CreateDirectory(codexHome);
                AtomicCopyFile(backupPath, authPath);

                var restoredSummary = InspectAndSyncBackup(codexHome, appDataRootOverride, allowEmbeddedSeed, settings);
                return new VaultRestoreResult(
                    IsAuthenticatedNow: true,
                    RestoredFromBackup: true,
                    NeedsBrowserLogin: false,
                    restoredSummary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var missingSummary = InspectAndSyncBackup(codexHome, appDataRootOverride, allowEmbeddedSeed, settings);
        return new VaultRestoreResult(
            IsAuthenticatedNow: false,
            RestoredFromBackup: false,
            NeedsBrowserLogin: true,
            missingSummary);
    }

    public static bool IsEnvironmentKeyPresent(string? envKeyName)
    {
        if (string.IsNullOrWhiteSpace(envKeyName))
        {
            return true;
        }

        var key = envKeyName.Trim();
        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key, EnvironmentVariableTarget.Process))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key, EnvironmentVariableTarget.User))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key, EnvironmentVariableTarget.Machine));
    }

    public static async Task<GatewayHealthSummary> ProbeGatewayHealthAsync(
        ModelProviderDefinition provider,
        bool probeNetwork = true,
        CancellationToken cancellationToken = default)
    {
        var envKeyPresent = IsEnvironmentKeyPresent(provider.EnvKey);
        bool? reachable = null;
        int? latencyMs = null;
        string? networkNote = null;

        if (probeNetwork && !string.IsNullOrWhiteSpace(provider.BaseUrl)
            && Uri.TryCreate(provider.BaseUrl.Trim(), UriKind.Absolute, out var baseUri))
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, baseUri);
                using var response = await SharedHttp.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);
                sw.Stop();
                reachable = true;
                latencyMs = (int)Math.Max(1, sw.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                sw.Stop();
                reachable = false;
                networkNote = "连接超时";
            }
            catch (HttpRequestException)
            {
                sw.Stop();
                reachable = false;
                networkNote = "网关不可达";
            }
        }

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(provider.EnvKey))
        {
            parts.Add(envKeyPresent ? $"{provider.EnvKey} 已就绪" : $"缺少环境变量 {provider.EnvKey}");
        }

        if (reachable == true)
        {
            parts.Add(latencyMs.HasValue ? $"在线 ({latencyMs.Value}ms)" : "在线");
        }
        else if (reachable == false)
        {
            parts.Add(networkNote ?? "离线");
        }

        return new GatewayHealthSummary(
            provider.Id,
            provider.DisplayName,
            provider.BaseUrl,
            provider.EnvKey,
            envKeyPresent,
            reachable,
            latencyMs,
            parts.Count > 0 ? string.Join(" · ", parts) : "已配置");
    }

    public static bool TryLaunchBrowserLoginForNewAccount(
        string codexHome,
        string? appDataRootOverride,
        out string message)
    {
        // Save any existing live auth into its slot first, then remove live auth.json so `codex login` starts fresh.
        var authPath = GetAuthJsonPath(codexHome);
        if (File.Exists(authPath) && ParseAuthFile(authPath).IsChatGptAuthenticated)
        {
            EnsureAccountSlotStored(authPath, appDataRootOverride);
            try { File.Delete(authPath); } catch { }
        }

        return TryLaunchBrowserLogin(codexHome, out message);
    }

    public static bool TryLaunchBrowserLogin(string? codexHome, out string message)
    {
        var codexExe = CodexConfigService.FindCodexCliExecutable();
        if (codexExe is null)
        {
            message = "未找到 codex CLI，请直接在重启后的 Codex 桌面端内点击 Sign in with ChatGPT。";
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = false
            };

            if (codexExe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || codexExe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                psi.FileName = "cmd.exe";
                psi.Arguments = $"/c \"\"{codexExe}\" login\"";
            }
            else
            {
                psi.FileName = codexExe;
                psi.ArgumentList.Add("login");
            }

            if (!string.IsNullOrWhiteSpace(codexHome))
            {
                psi.Environment["CODEX_HOME"] = codexHome;
            }

            Process.Start(psi);
            message = "已拉起浏览器登录，完成后将自动保存到账号列表并切换。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"启动 codex login 失败：{ex.Message}";
            return false;
        }
    }

    private static string? EnsureAccountSlotStored(string sourceAuthFile, string? appDataRootOverride)
    {
        try
        {
            var parsed = ParseAuthFile(sourceAuthFile);
            if (!parsed.IsChatGptAuthenticated)
            {
                return null;
            }

            var rawBytes = ReadAllBytesShared(sourceAuthFile);
            var identitySeed = !string.IsNullOrWhiteSpace(parsed.Email)
                ? $"{parsed.Email.Trim().ToLowerInvariant()}|{parsed.AccountId ?? string.Empty}"
                : !string.IsNullOrWhiteSpace(parsed.AccountId)
                    ? parsed.AccountId.Trim().ToLowerInvariant()
                    : Convert.ToHexString(SHA256.HashData(rawBytes))[..16].ToLowerInvariant();

            var hashShort = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identitySeed)))[..12].ToLowerInvariant();
            var safePrefix = SanitizeFileSlug(parsed.Email ?? parsed.AccountId ?? "account");
            var slotKey = $"{safePrefix}-{hashShort}";

            var dir = GetAccountsDir(appDataRootOverride);
            Directory.CreateDirectory(dir);
            var slotPath = Path.Combine(dir, slotKey + ".json");

            if (File.Exists(slotPath))
            {
                var existing = ReadAllBytesShared(slotPath);
                if (SHA256.HashData(existing).AsSpan().SequenceEqual(SHA256.HashData(rawBytes)))
                {
                    return slotKey;
                }
            }

            var temp = slotPath + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(temp, rawBytes);
            File.Move(temp, slotPath, overwrite: true);
            return slotKey;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeFileSlug(string input)
    {
        var sb = new StringBuilder(24);
        foreach (var ch in input)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')
            {
                sb.Append(char.ToLowerInvariant(ch));
                if (sb.Length >= 24) break;
            }
            else if (ch == '@')
            {
                sb.Append("_at_");
            }
        }

        return sb.Length > 0 ? sb.ToString() : "chatgpt";
    }

    private static void AtomicCopyFile(string sourcePath, string destinationPath)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = destinationPath + ".tmp." + Guid.NewGuid().ToString("N");
        File.Copy(sourcePath, temp, overwrite: true);
        File.Move(temp, destinationPath, overwrite: true);
    }

    private sealed record ParsedAuthInfo(
        bool IsChatGptAuthenticated,
        bool IsExpired,
        string? Email,
        string? PlanType,
        string? AccountId,
        bool HasRefreshToken);

    private static ParsedAuthInfo ParseAuthFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new ParsedAuthInfo(false, false, null, null, null, false);
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ParsedAuthInfo(false, false, null, null, null, false);
            }

            var authMode = TryGetString(root, "auth_mode");
            string? idToken = null;
            string? accessToken = null;
            string? accountId = TryGetString(root, "chatgpt_account_id") ?? TryGetString(root, "account_id");
            var hasRefreshToken = false;

            if (root.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Object)
            {
                idToken = TryGetString(tokens, "id_token");
                accessToken = TryGetString(tokens, "access_token");
                accountId ??= TryGetString(tokens, "account_id");
                hasRefreshToken = !string.IsNullOrWhiteSpace(TryGetString(tokens, "refresh_token"));
            }

            accessToken ??= TryGetString(root, "access_token");
            idToken ??= TryGetString(root, "id_token");
            if (!hasRefreshToken)
            {
                hasRefreshToken = !string.IsNullOrWhiteSpace(TryGetString(root, "refresh_token"));
            }

            var hasOAuthToken = !string.IsNullOrWhiteSpace(idToken)
                || !string.IsNullOrWhiteSpace(accessToken)
                || hasRefreshToken;

            var isExplicitApiKeyOnly = string.Equals(authMode, "apikey", StringComparison.OrdinalIgnoreCase)
                && !hasOAuthToken;
            if (isExplicitApiKeyOnly)
            {
                return new ParsedAuthInfo(false, false, null, null, null, false);
            }

            var isChatGpt = hasOAuthToken
                || string.Equals(authMode, "chatgpt", StringComparison.OrdinalIgnoreCase)
                || string.Equals(authMode, "chatgptAuthTokens", StringComparison.OrdinalIgnoreCase);
            if (!isChatGpt)
            {
                return new ParsedAuthInfo(false, false, null, null, null, false);
            }

            string? email = null;
            string? planType = TryGetString(root, "chatgpt_plan_type") ?? TryGetString(root, "plan_type");
            ExtractJwtDisplayClaims(idToken, ref email, ref planType, ref accountId, out var idExp);
            ExtractJwtDisplayClaims(accessToken, ref email, ref planType, ref accountId, out var accessExp);

            var expToCheck = accessExp ?? idExp;
            var isExpired = !hasRefreshToken
                && expToCheck.HasValue
                && DateTimeOffset.FromUnixTimeSeconds(expToCheck.Value) < DateTimeOffset.UtcNow.AddMinutes(-1);

            return new ParsedAuthInfo(true, isExpired, email, planType, accountId, hasRefreshToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new ParsedAuthInfo(false, false, null, null, null, false);
        }
    }

    private static void ExtractJwtDisplayClaims(
        string? jwt,
        ref string? email,
        ref string? planType,
        ref string? accountId,
        out long? expUnixSeconds)
    {
        expUnixSeconds = null;
        if (string.IsNullOrWhiteSpace(jwt))
        {
            return;
        }

        var segments = jwt.Split('.');
        if (segments.Length < 2)
        {
            return;
        }

        try
        {
            var payload = segments[1].Replace('-', '+').Replace('_', '/');
            var mod = payload.Length % 4;
            if (mod == 2) payload += "==";
            else if (mod == 3) payload += "=";
            else if (mod == 1) return;

            var bytes = Convert.FromBase64String(payload);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (root.TryGetProperty("exp", out var expProp) && expProp.TryGetInt64(out var expVal))
            {
                expUnixSeconds = expVal;
            }

            email ??= TryGetString(root, "email");
            if (root.TryGetProperty("https://api.openai.com/profile", out var profile)
                && profile.ValueKind == JsonValueKind.Object)
            {
                email ??= TryGetString(profile, "email");
            }

            if (root.TryGetProperty("https://api.openai.com/auth", out var authClaim)
                && authClaim.ValueKind == JsonValueKind.Object)
            {
                planType ??= TryGetString(authClaim, "chatgpt_plan_type");
                accountId ??= TryGetString(authClaim, "chatgpt_account_id");
            }
        }
        catch
        {
        }
    }

    private static void TrySyncBackupFile(string sourceAuthPath, string backupPath)
    {
        try
        {
            var sourceBytes = ReadAllBytesShared(sourceAuthPath);
            if (File.Exists(backupPath))
            {
                var existingBytes = ReadAllBytesShared(backupPath);
                if (SHA256.HashData(sourceBytes).AsSpan().SequenceEqual(SHA256.HashData(existingBytes)))
                {
                    return;
                }
            }

            var vaultDir = Path.GetDirectoryName(backupPath);
            if (!string.IsNullOrWhiteSpace(vaultDir))
            {
                Directory.CreateDirectory(vaultDir);
            }

            var tempPath = backupPath + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(tempPath, sourceBytes);
            File.Move(tempPath, backupPath, overwrite: true);
        }
        catch
        {
        }
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static string? TryGetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static string FormatAccountDetail(string? email, string? planType)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(email))
        {
            parts.Add(email);
        }

        if (!string.IsNullOrWhiteSpace(planType))
        {
            parts.Add(CultureUppercaseFirst(planType));
        }

        return string.Join(" · ", parts);
    }

    private static string CultureUppercaseFirst(string text) =>
        text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
