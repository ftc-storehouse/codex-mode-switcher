using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CodexModeSwitcher;

internal sealed record AccountQuotaSnapshot(
    double? FiveHourUsedPercent,
    long? FiveHourResetsAtUnix,
    double? WeeklyUsedPercent,
    long? WeeklyResetsAtUnix,
    bool? OrdinaryUsageAllowed,
    string? RateLimitReachedType,
    DateTime SampledAtUtc)
{
    private static bool HasWindowReset(long? resetsAtUnix) =>
        resetsAtUnix is { } reset && reset <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public bool IsFiveHourWindowResetNow => HasWindowReset(FiveHourResetsAtUnix);

    public double? EffectiveFiveHourRemainingPercent =>
        FiveHourUsedPercent.HasValue
            ? (IsFiveHourWindowResetNow ? 100.0 : 100.0 - FiveHourUsedPercent.Value)
            : null;

    public double? EffectiveWeeklyRemainingPercent =>
        WeeklyUsedPercent.HasValue
            ? (HasWindowReset(WeeklyResetsAtUnix) ? 100.0 : 100.0 - WeeklyUsedPercent.Value)
            : null;

    public bool IsQuotaExhausted
    {
        get
        {
            if (EffectiveFiveHourRemainingPercent <= 0 || EffectiveWeeklyRemainingPercent <= 0)
            {
                return true;
            }

            return !IsFiveHourWindowResetNow
                && !HasWindowReset(WeeklyResetsAtUnix)
                && (OrdinaryUsageAllowed == false || !string.IsNullOrWhiteSpace(RateLimitReachedType));
        }
    }

    public string FormatCompactBadgeSuffix() => $"5h {FormatRemaining(EffectiveFiveHourRemainingPercent)}";

    private static string FormatRemaining(double? percent) =>
        percent is null ? "未知" : percent is > 0 and < 1 ? "<1%" : $"{percent:0}%";

    public string FormatDetailedSummary()
    {
        var parts = new List<string>(3)
        {
            EffectiveFiveHourRemainingPercent is { } remaining ? $"5h剩 {FormatRemaining(remaining)}" : "5h 未知"
        };

        if (FiveHourResetsAtUnix.HasValue && !IsFiveHourWindowResetNow)
        {
            var resetLocal = DateTimeOffset.FromUnixTimeSeconds(FiveHourResetsAtUnix.Value).ToLocalTime();
            parts[0] += $" ({resetLocal:HH:mm}重置)";
        }

        if (EffectiveWeeklyRemainingPercent.HasValue)
        {
            parts.Add($"周剩 {FormatRemaining(EffectiveWeeklyRemainingPercent)}");
        }

        return string.Join(" · ", parts);
    }
}

internal static class CodexQuotaService
{
    private const int TailScanBytes = 192 * 1024;
    private const int RecentRolloutFileCount = 8;
    private static readonly ConcurrentDictionary<string, AccountQuotaSnapshot> CachedQuotasBySlot = new(StringComparer.OrdinalIgnoreCase);

    public static AccountQuotaSnapshot? GetCachedQuota(string? accountKey)
    {
        if (string.IsNullOrWhiteSpace(accountKey))
        {
            return null;
        }

        return CachedQuotasBySlot.TryGetValue(accountKey, out var q) ? q : null;
    }

    public static AccountQuotaSnapshot UpdateCachedQuota(string? accountKey, AccountQuotaSnapshot snapshot)
    {
        return string.IsNullOrWhiteSpace(accountKey)
            ? snapshot
            : CachedQuotasBySlot.AddOrUpdate(accountKey, snapshot,
                (_, cached) => cached.SampledAtUtc >= snapshot.SampledAtUtc ? cached : snapshot);
    }

    /// <summary>
    /// Reads the latest account quota snapshot from recent `.jsonl` rollouts in `codexHome/sessions`,
    /// ignoring events older than `minEventTimestampUtc` (e.g. events generated before the most recent account switch).
    /// </summary>
    public static AccountQuotaSnapshot? TryReadLatestQuotaFromRollouts(
        string codexHome,
        DateTime? minEventTimestampUtc = null)
    {
        var sessionsRoot = Path.Combine(codexHome, "sessions");
        if (!Directory.Exists(sessionsRoot))
        {
            return null;
        }

        var candidateDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dt in new[] { DateTime.Now, DateTime.UtcNow, DateTime.Now.AddDays(-1) })
        {
            var dayDir = Path.Combine(
                sessionsRoot,
                dt.Year.ToString("0000"),
                dt.Month.ToString("00"),
                dt.Day.ToString("00"));
            if (Directory.Exists(dayDir))
            {
                candidateDirs.Add(dayDir);
            }
        }

        AccountQuotaSnapshot? latest = null;
        try
        {
            var files = candidateDirs.Count > 0
                ? candidateDirs.SelectMany(d => Directory.EnumerateFiles(d, "*.jsonl", SearchOption.TopDirectoryOnly))
                : Directory.EnumerateFiles(sessionsRoot, "*.jsonl", SearchOption.AllDirectories);

            var recentFiles = files
                .Select(path => (Path: path, WriteUtc: File.GetLastWriteTimeUtc(path)))
                .OrderByDescending(file => file.WriteUtc)
                .Take(RecentRolloutFileCount);
            foreach (var file in recentFiles)
            {
                var oldestRelevantTime = latest?.SampledAtUtc ?? minEventTimestampUtc;
                if (oldestRelevantTime.HasValue && file.WriteUtc < oldestRelevantTime.Value.AddSeconds(-2))
                {
                    break;
                }

                var snapshot = TryParseLatestQuotaFromRolloutFile(file.Path, minEventTimestampUtc);
                if (snapshot is not null && (latest is null || snapshot.SampledAtUtc > latest.SampledAtUtc))
                {
                    latest = snapshot;
                }
            }
        }
        catch
        {
        }

        return latest;
    }

    internal static AccountQuotaSnapshot? TryParseLatestQuotaFromRolloutFile(
        string rolloutPath,
        DateTime? minEventTimestampUtc = null)
    {
        try
        {
            using var fs = new FileStream(rolloutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var fileLength = fs.Length;
            if (fileLength == 0)
            {
                return null;
            }

            var startOffset = Math.Max(0, fileLength - TailScanBytes);
            fs.Seek(startOffset, SeekOrigin.Begin);
            var buf = new byte[(int)(fileLength - startOffset)];
            var totalRead = 0;
            while (totalRead < buf.Length)
            {
                var r = fs.Read(buf, totalRead, buf.Length - totalRead);
                if (r == 0) break;
                totalRead += r;
            }

            var tailText = Encoding.UTF8.GetString(buf, 0, totalRead);
            if (startOffset > 0)
            {
                var firstNl = tailText.IndexOf('\n');
                if (firstNl >= 0)
                {
                    tailText = tailText[(firstNl + 1)..];
                }
            }

            var lines = tailText.Split('\n');
            DateTime? usageLimitErrorAtUtc = null;

            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                // A limit error can block usage without identifying the exhausted window.
                if (usageLimitErrorAtUtc is null
                    && line.Contains("\"error\"", StringComparison.Ordinal)
                    && TryParseRolloutUsageLimitError(line, minEventTimestampUtc, out var errTs))
                {
                    usageLimitErrorAtUtc = errTs;
                }

                if (!line.Contains("\"rate_limits\"", StringComparison.Ordinal))
                {
                    continue;
                }

                if (TryParseRolloutRateLimitsLine(line, minEventTimestampUtc, out var parsed))
                {
                    if (usageLimitErrorAtUtc is { } errorAtUtc && errorAtUtc >= parsed!.SampledAtUtc)
                    {
                        parsed = parsed with
                        {
                            OrdinaryUsageAllowed = false,
                            RateLimitReachedType = "rate_limit_reached",
                            SampledAtUtc = errorAtUtc
                        };
                    }

                    return parsed;
                }
            }

            if (usageLimitErrorAtUtc is { } usageLimitErrorAt)
            {
                return new AccountQuotaSnapshot(
                    FiveHourUsedPercent: null,
                    FiveHourResetsAtUnix: null,
                    WeeklyUsedPercent: null,
                    WeeklyResetsAtUnix: null,
                    OrdinaryUsageAllowed: false,
                    RateLimitReachedType: "rate_limit_reached",
                    SampledAtUtc: usageLimitErrorAt);
            }
        }
        catch
        {
        }

        return null;
    }

    internal static bool TryParseRolloutRateLimitsLine(
        string jsonLine,
        DateTime? minEventTimestampUtc,
        out AccountQuotaSnapshot? snapshot)
    {
        snapshot = null;
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            if (!TryReadRolloutEvent(doc.RootElement, minEventTimestampUtc, out var eventUtc, out var payload)
                || ReadString(payload, "type") != "token_count"
                || !payload.TryGetProperty("rate_limits", out var rl))
            {
                return false;
            }

            return TryParseRateLimitSnapshotElement(rl, ordinaryAllowed: null, eventUtc, out snapshot);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseRolloutUsageLimitError(
        string jsonLine,
        DateTime? minEventTimestampUtc,
        out DateTime timestampUtc)
    {
        timestampUtc = DateTime.MinValue;
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            if (!TryReadRolloutEvent(doc.RootElement, minEventTimestampUtc, out timestampUtc, out var payload)
                || ReadString(payload, "type") != "error")
            {
                return false;
            }

            var errorType = ReadString(payload, "codex_error_info");
            var message = ReadString(payload, "message");
            return errorType is "usage_limit_exceeded" or "usageLimitExceeded"
                || (errorType is null
                    && (message?.StartsWith("usage_limit_reached", StringComparison.OrdinalIgnoreCase) == true
                        || message?.StartsWith("You've hit your usage limit", StringComparison.OrdinalIgnoreCase) == true));
        }
        catch
        {
        }

        return false;
    }

    private static bool TryReadRolloutEvent(
        JsonElement root,
        DateTime? minEventTimestampUtc,
        out DateTime timestampUtc,
        out JsonElement payload)
    {
        timestampUtc = default;
        payload = default;
        if (root.ValueKind != JsonValueKind.Object
            || ReadString(root, "type") != "event_msg"
            || !DateTimeOffset.TryParse(ReadString(root, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp)
            || !root.TryGetProperty("payload", out payload)
            || payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        timestampUtc = timestamp.UtcDateTime;
        return !minEventTimestampUtc.HasValue || timestampUtc >= minEventTimestampUtc.Value;
    }

    /// <summary>
    /// Queries OpenAI's authoritative `account/rateLimits/read` via `codex app-server` JSON-RPC for `codexHome`.
    /// </summary>
    public static async Task<AccountQuotaSnapshot?> ProbeLiveQuotaAsync(
        string codexHome,
        CancellationToken cancellationToken = default)
    {
        var authPath = CodexAuthVault.GetAuthJsonPath(codexHome);
        if (!File.Exists(authPath))
        {
            return null;
        }

        var codexExe = CodexConfigService.FindCodexCliExecutable();
        if (codexExe is null)
        {
            return null;
        }

        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (codexExe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || codexExe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = "cmd.exe";
            psi.Arguments = $"/d /s /c \"\"{codexExe}\" app-server\"";
        }
        else
        {
            psi.FileName = codexExe;
            psi.ArgumentList.Add("app-server");
        }

        psi.Environment["CODEX_HOME"] = codexHome;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(6));

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            const string initReq = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"codex-mode-switcher\",\"version\":\"0.2.1\"}}}";
            const string initNotif = "{\"jsonrpc\":\"2.0\",\"method\":\"initialized\",\"params\":{}}";
            const string readReq = "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"account/rateLimits/read\",\"params\":{\"excludeResetCreditDetails\":true}}";

            await proc.StandardInput.WriteLineAsync(initReq.AsMemory(), cts.Token).ConfigureAwait(false);
            await proc.StandardInput.WriteLineAsync(initNotif.AsMemory(), cts.Token).ConfigureAwait(false);
            await proc.StandardInput.WriteLineAsync(readReq.AsMemory(), cts.Token).ConfigureAwait(false);
            await proc.StandardInput.FlushAsync(cts.Token).ConfigureAwait(false);

            for (var lineCount = 0; lineCount < 25 && !cts.IsCancellationRequested; lineCount++)
            {
                var line = await proc.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (!line.Contains("\"id\":2", StringComparison.Ordinal)
                    && !line.Contains("\"id\": 2", StringComparison.Ordinal))
                {
                    continue;
                }

                if (TryParseAppServerRateLimitsResponse(line, out var snapshot))
                {
                    return snapshot;
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (proc is not null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
            }
        }

        return null;
    }

    /// <summary>
    /// Queries live 5-hour quota for a background saved account slot in `vault/accounts/<accountKey>.json`
    /// using an isolated probe directory under `%LOCALAPPDATA%\CodexModeSwitcher\probe-homes\<accountKey>`,
    /// and syncs back any refreshed OAuth token.
    /// </summary>
    public static async Task<AccountQuotaSnapshot?> ProbeSavedVaultAccountQuotaAsync(
        string accountKey,
        string? appDataRootOverride = null,
        CancellationToken cancellationToken = default)
    {
        var slotFile = Path.Combine(CodexAuthVault.GetAccountsDir(appDataRootOverride), accountKey + ".json");
        if (!File.Exists(slotFile))
        {
            return null;
        }

        var probeHome = Path.Combine(
            SwitcherSettings.GetAppDataRoot(appDataRootOverride),
            "probe-homes",
            accountKey);

        try
        {
            Directory.CreateDirectory(probeHome);
            var probeAuth = Path.Combine(probeHome, "auth.json");
            var probeConfig = Path.Combine(probeHome, "config.toml");

            File.Copy(slotFile, probeAuth, overwrite: true);
            if (!File.Exists(probeConfig))
            {
                File.WriteAllText(probeConfig, "cli_auth_credentials_store = \"file\"\n", new UTF8Encoding(false));
            }

            var beforeWriteUtc = File.GetLastWriteTimeUtc(probeAuth);
            var snapshot = await ProbeLiveQuotaAsync(probeHome, cancellationToken).ConfigureAwait(false);

            // If codex refreshed the token during the probe, sync the updated auth.json back to the vault slot!
            if (File.Exists(probeAuth) && File.GetLastWriteTimeUtc(probeAuth) > beforeWriteUtc)
            {
                try
                {
                    var temp = slotFile + ".refresh." + Guid.NewGuid().ToString("N");
                    File.Copy(probeAuth, temp, overwrite: true);
                    File.Move(temp, slotFile, overwrite: true);
                }
                catch
                {
                }
            }

            if (snapshot is not null)
            {
                return UpdateCachedQuota(accountKey, snapshot);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    internal static bool TryParseAppServerRateLimitsResponse(
        string rpcJsonLine,
        out AccountQuotaSnapshot? snapshot)
    {
        snapshot = null;
        try
        {
            using var doc = JsonDocument.Parse(rpcJsonLine);
            var root = doc.RootElement;
            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool? ordinaryAllowed = null;
            if (result.TryGetProperty("ordinaryUsageAllowed", out var allowedProp)
                && allowedProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                ordinaryAllowed = allowedProp.GetBoolean();
            }

            var sampledAtUtc = DateTime.UtcNow;
            if (result.TryGetProperty("rateLimitsByLimitId", out var byId)
                && byId.ValueKind == JsonValueKind.Object
                && byId.TryGetProperty("codex", out var codexBucket)
                && TryParseRateLimitSnapshotElement(codexBucket, ordinaryAllowed, sampledAtUtc, out snapshot))
            {
                return true;
            }

            return result.TryGetProperty("rateLimits", out var singleRl)
                && TryParseRateLimitSnapshotElement(singleRl, ordinaryAllowed, sampledAtUtc, out snapshot);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseRateLimitSnapshotElement(
        JsonElement rl,
        bool? ordinaryAllowed,
        DateTime sampledAtUtc,
        out AccountQuotaSnapshot? snapshot)
    {
        snapshot = null;
        if (rl.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var limitId = ReadString(rl, "limitId") ?? ReadString(rl, "limit_id");
        if (limitId is not null && !limitId.Equals("codex", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var primary = ReadWindow(rl, "primary");
        var secondary = ReadWindow(rl, "secondary");
        // Older snapshots without a duration used primary for 5h and secondary for weekly.
        var fiveHour = primary?.Minutes == 300 ? primary
            : secondary?.Minutes == 300 ? secondary
            : primary?.Minutes is null ? primary : null;
        var weekly = primary?.Minutes == 10080 ? primary
            : secondary?.Minutes == 10080 ? secondary
            : secondary?.Minutes is null ? secondary : null;
        var reachedType = ReadString(rl, "rateLimitReachedType") ?? ReadString(rl, "rate_limit_reached_type");
        if (fiveHour is null && weekly is null && ordinaryAllowed != false && string.IsNullOrWhiteSpace(reachedType))
        {
            return false;
        }

        snapshot = new AccountQuotaSnapshot(
            fiveHour?.UsedPercent,
            fiveHour?.ResetsAtUnix,
            weekly?.UsedPercent,
            weekly?.ResetsAtUnix,
            ordinaryAllowed,
            reachedType,
            sampledAtUtc);
        return true;
    }

    private static (double UsedPercent, long? ResetsAtUnix, long? Minutes)? ReadWindow(JsonElement rl, string propertyName)
    {
        if (!rl.TryGetProperty(propertyName, out var win) || win.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (!(win.TryGetProperty("usedPercent", out var used) || win.TryGetProperty("used_percent", out used))
            || used.ValueKind != JsonValueKind.Number
            || !used.TryGetDouble(out var usedPercent)
            || usedPercent is < 0 or > 100)
        {
            return null;
        }

        var resetsAt = ReadInt64(win, "resetsAt") ?? ReadInt64(win, "resets_at");
        var duration = ReadInt64(win, "windowDurationMins") ?? ReadInt64(win, "window_minutes");
        return (usedPercent, resetsAt > 0 && resetsAt <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() ? resetsAt : null, duration);
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static long? ReadInt64(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt64(out var value)
            ? value
            : null;
}
