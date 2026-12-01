using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CodexModeSwitcher;

internal sealed record AccountQuotaSnapshot(
    double FiveHourUsedPercent,
    long? FiveHourResetsAtUnix,
    double? WeeklyUsedPercent,
    long? WeeklyResetsAtUnix,
    bool? OrdinaryUsageAllowed,
    string? RateLimitReachedType,
    DateTime SampledAtUtc)
{
    public bool IsFiveHourWindowResetNow =>
        FiveHourResetsAtUnix.HasValue
        && DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= FiveHourResetsAtUnix.Value;

    public double EffectiveFiveHourRemainingPercent =>
        IsFiveHourWindowResetNow
            ? 100.0
            : Math.Clamp(100.0 - FiveHourUsedPercent, 0.0, 100.0);

    public double? EffectiveWeeklyRemainingPercent =>
        WeeklyUsedPercent.HasValue
            ? (WeeklyResetsAtUnix.HasValue && DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= WeeklyResetsAtUnix.Value
                ? 100.0
                : Math.Clamp(100.0 - WeeklyUsedPercent.Value, 0.0, 100.0))
            : null;

    public bool IsQuotaExhausted
    {
        get
        {
            if (IsFiveHourWindowResetNow && !(EffectiveWeeklyRemainingPercent <= 0.001))
            {
                return false;
            }

            if (OrdinaryUsageAllowed == false)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(RateLimitReachedType))
            {
                return true;
            }

            if (EffectiveFiveHourRemainingPercent <= 0.001)
            {
                return true;
            }

            if (EffectiveWeeklyRemainingPercent.HasValue && EffectiveWeeklyRemainingPercent.Value <= 0.001)
            {
                return true;
            }

            return false;
        }
    }

    public string FormatCompactBadgeSuffix() =>
        $"5h {EffectiveFiveHourRemainingPercent:0}%";

    public string FormatDetailedSummary()
    {
        var parts = new List<string>(3)
        {
            $"5h剩 {EffectiveFiveHourRemainingPercent:0}%"
        };

        if (FiveHourResetsAtUnix.HasValue && !IsFiveHourWindowResetNow)
        {
            var resetLocal = DateTimeOffset.FromUnixTimeSeconds(FiveHourResetsAtUnix.Value).ToLocalTime();
            parts[0] += $" ({resetLocal:HH:mm}重置)";
        }

        if (EffectiveWeeklyRemainingPercent.HasValue)
        {
            parts.Add($"周剩 {EffectiveWeeklyRemainingPercent.Value:0}%");
        }

        return string.Join(" · ", parts);
    }
}

internal static class CodexQuotaService
{
    private const int TailScanBytes = 192 * 1024;
    private static readonly ConcurrentDictionary<string, AccountQuotaSnapshot> CachedQuotasBySlot = new(StringComparer.OrdinalIgnoreCase);

    public static AccountQuotaSnapshot? GetCachedQuota(string? accountKey)
    {
        if (string.IsNullOrWhiteSpace(accountKey))
        {
            return null;
        }

        return CachedQuotasBySlot.TryGetValue(accountKey, out var q) ? q : null;
    }

    public static void UpdateCachedQuota(string? accountKey, AccountQuotaSnapshot snapshot)
    {
        if (!string.IsNullOrWhiteSpace(accountKey))
        {
            CachedQuotasBySlot[accountKey] = snapshot;
        }
    }

    /// <summary>
    /// Reads the latest `rate_limits` snapshot from the newest active `.jsonl` rollout file in `codexHome/sessions`,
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

        string? newestPath = null;
        var newestWriteUtc = DateTime.MinValue;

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

        try
        {
            var files = candidateDirs.Count > 0
                ? candidateDirs.SelectMany(d => Directory.EnumerateFiles(d, "*.jsonl", SearchOption.TopDirectoryOnly))
                : Directory.EnumerateFiles(sessionsRoot, "*.jsonl", SearchOption.AllDirectories);

            foreach (var file in files)
            {
                DateTime writeUtc;
                try { writeUtc = File.GetLastWriteTimeUtc(file); } catch { continue; }
                if (writeUtc > newestWriteUtc)
                {
                    newestWriteUtc = writeUtc;
                    newestPath = file;
                }
            }
        }
        catch
        {
            return null;
        }

        if (newestPath is null || (minEventTimestampUtc.HasValue && newestWriteUtc < minEventTimestampUtc.Value.AddSeconds(-2)))
        {
            return null;
        }

        return TryParseLatestQuotaFromRolloutFile(newestPath, minEventTimestampUtc);
    }

    internal static AccountQuotaSnapshot? TryParseLatestQuotaFromRolloutFile(
        string rolloutPath,
        DateTime? minEventTimestampUtc = null)
    {
        try
        {
            using var fs = new FileStream(rolloutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length == 0)
            {
                return null;
            }

            var startOffset = Math.Max(0, fs.Length - TailScanBytes);
            fs.Seek(startOffset, SeekOrigin.Begin);
            var buf = new byte[(int)(fs.Length - startOffset)];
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
            string? explicitLimitError = null;
            DateTime? explicitErrorTime = null;

            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                // Check for explicit 429 / usage limit reached errors on the most recent turn
                if (explicitLimitError is null
                    && (line.Contains("usage_limit_reached", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("rate_limit_reached", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("You've hit your usage limit", StringComparison.OrdinalIgnoreCase)))
                {
                    if (TryExtractLineTimestampUtc(line, out var errTs)
                        && (!minEventTimestampUtc.HasValue || errTs >= minEventTimestampUtc.Value))
                    {
                        explicitLimitError = "rate_limit_reached";
                        explicitErrorTime = errTs;
                    }
                }

                if (!line.Contains("\"rate_limits\"", StringComparison.Ordinal))
                {
                    continue;
                }

                if (TryParseRolloutRateLimitsLine(line, minEventTimestampUtc, out var parsed))
                {
                    if (explicitLimitError is not null && explicitErrorTime >= parsed!.SampledAtUtc)
                    {
                        parsed = parsed with
                        {
                            FiveHourUsedPercent = Math.Max(parsed.FiveHourUsedPercent, 100.0),
                            OrdinaryUsageAllowed = false,
                            RateLimitReachedType = explicitLimitError
                        };
                    }

                    return parsed;
                }
            }

            if (explicitLimitError is not null && explicitErrorTime.HasValue)
            {
                return new AccountQuotaSnapshot(
                    FiveHourUsedPercent: 100.0,
                    FiveHourResetsAtUnix: null,
                    WeeklyUsedPercent: null,
                    WeeklyResetsAtUnix: null,
                    OrdinaryUsageAllowed: false,
                    RateLimitReachedType: explicitLimitError,
                    SampledAtUtc: explicitErrorTime.Value);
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
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var eventUtc = DateTime.UtcNow;
            if (root.TryGetProperty("timestamp", out var tsProp)
                && tsProp.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(tsProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            {
                eventUtc = dto.UtcDateTime;
            }

            if (minEventTimestampUtc.HasValue && eventUtc < minEventTimestampUtc.Value)
            {
                return false;
            }

            if (!root.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("rate_limits", out var rl)
                || rl.ValueKind != JsonValueKind.Object)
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

    private static bool TryExtractLineTimestampUtc(string jsonLine, out DateTime timestampUtc)
    {
        timestampUtc = DateTime.MinValue;
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            if (doc.RootElement.TryGetProperty("timestamp", out var ts)
                && ts.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            {
                timestampUtc = dto.UtcDateTime;
                return true;
            }
        }
        catch
        {
        }

        return false;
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

            const string initReq = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"codex-mode-switcher\",\"version\":\"0.2.0\"}}}";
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
                UpdateCachedQuota(accountKey, snapshot);
            }

            return snapshot;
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

            JsonElement rlElement = default;
            var foundRl = false;
            if (result.TryGetProperty("rateLimitsByLimitId", out var byId)
                && byId.ValueKind == JsonValueKind.Object
                && byId.TryGetProperty("codex", out var codexBucket)
                && codexBucket.ValueKind == JsonValueKind.Object)
            {
                rlElement = codexBucket;
                foundRl = true;
            }
            else if (result.TryGetProperty("rateLimits", out var singleRl)
                     && singleRl.ValueKind == JsonValueKind.Object)
            {
                rlElement = singleRl;
                foundRl = true;
            }

            return foundRl && TryParseRateLimitSnapshotElement(rlElement, ordinaryAllowed, DateTime.UtcNow, out snapshot);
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
        if (!TryReadWindow(rl, "primary", out var primaryUsed, out var primaryReset))
        {
            return false;
        }

        double? secondaryUsed = null;
        long? secondaryReset = null;
        if (TryReadWindow(rl, "secondary", out var secUsedVal, out var secResetVal))
        {
            secondaryUsed = secUsedVal;
            secondaryReset = secResetVal;
        }

        string? reachedType = null;
        if (rl.TryGetProperty("rateLimitReachedType", out var rtCamel) && rtCamel.ValueKind == JsonValueKind.String)
        {
            reachedType = rtCamel.GetString();
        }
        else if (rl.TryGetProperty("rate_limit_reached_type", out var rtSnake) && rtSnake.ValueKind == JsonValueKind.String)
        {
            reachedType = rtSnake.GetString();
        }

        snapshot = new AccountQuotaSnapshot(
            primaryUsed,
            primaryReset,
            secondaryUsed,
            secondaryReset,
            ordinaryAllowed,
            reachedType,
            sampledAtUtc);
        return true;
    }

    private static bool TryReadWindow(
        JsonElement rl,
        string propertyName,
        out double usedPercent,
        out long? resetsAtUnix)
    {
        usedPercent = 0;
        resetsAtUnix = null;

        if (!rl.TryGetProperty(propertyName, out var win) || win.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var hasUsed = false;
        if (win.TryGetProperty("usedPercent", out var upCamel) && upCamel.TryGetDouble(out usedPercent))
        {
            hasUsed = true;
        }
        else if (win.TryGetProperty("used_percent", out var upSnake) && upSnake.TryGetDouble(out usedPercent))
        {
            hasUsed = true;
        }

        if (!hasUsed)
        {
            return false;
        }

        if (win.TryGetProperty("resetsAt", out var raCamel) && raCamel.TryGetInt64(out var ra1))
        {
            resetsAtUnix = ra1;
        }
        else if (win.TryGetProperty("resets_at", out var raSnake) && raSnake.TryGetInt64(out var ra2))
        {
            resetsAtUnix = ra2;
        }

        return true;
    }
}
