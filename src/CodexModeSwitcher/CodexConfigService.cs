using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexModeSwitcher;

internal enum CodexModeKind
{
    ChatGptAccount = 0,
    CustomGateway = 1
}

internal sealed record ModelProviderDefinition(
    string Id,
    string DisplayName,
    string? BaseUrl,
    string? WireApi,
    string? EnvKey);

internal sealed record CodexConfigSnapshot(
    string CodexHome,
    string ConfigPath,
    bool ConfigExists,
    CodexModeKind ActiveMode,
    string? ActiveProviderId,
    string? ActiveModel,
    string? ReasoningEffort,
    IReadOnlyList<ModelProviderDefinition> CustomProviders)
{
    public string ActiveModeKey => ActiveMode == CodexModeKind.CustomGateway && !string.IsNullOrWhiteSpace(ActiveProviderId)
        ? ActiveProviderId
        : SwitcherSettings.ChatGptModeKey;

    public ModelProviderDefinition? GetActiveProvider() =>
        ActiveMode == CodexModeKind.CustomGateway && !string.IsNullOrWhiteSpace(ActiveProviderId)
            ? CustomProviders.FirstOrDefault(p => p.Id.Equals(ActiveProviderId, StringComparison.OrdinalIgnoreCase))
            : null;
}

internal sealed record ConfigSwitchOutcome(
    bool Success,
    string Message,
    CodexConfigSnapshot Snapshot,
    string? BackupPath = null);

internal sealed class GatewayConfigStash
{
    public List<string> RootGatewayLines { get; set; } = [];
    public Dictionary<string, List<string>> ProviderBlocks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> ProviderOrder { get; set; } = [];
}

internal static class CodexConfigService
{
    // Root keys injected by cc-switch or third-party proxy setups that interfere with official ChatGPT mode.
    private static readonly HashSet<string> GatewayOnlyRootKeys = new(StringComparer.Ordinal)
    {
        "disable_response_storage",
        "model_context_window",
        "model_auto_compact_token_limit",
        "model_catalog_json"
    };

    private static readonly JsonSerializerOptions StashJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Regex KeyValueLineRegex = new(
        @"^(?<indent>\s*)(?<key>[A-Za-z0-9_-]+)\s*=\s*(?<rest>.+)$",
        RegexOptions.Compiled);

    private static readonly Regex SectionHeaderRegex = new(
        @"^\s*\[(?:\[(?<arrayTable>[^\[\]]+)\]|(?<table>[^\[\]]+))\]\s*(?:#.*)?$",
        RegexOptions.Compiled);

    public static string ResolveCodexHome(string? overrideHome = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideHome))
        {
            return ExpandPath(overrideHome);
        }

        var envHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(envHome))
        {
            return ExpandPath(envHome);
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".codex");
    }

    public static string GetGatewayStashPath(string? appDataRootOverride = null) =>
        Path.Combine(SwitcherSettings.GetAppDataRoot(appDataRootOverride), "vault", "gateway-stash.json");

    public static CodexConfigSnapshot ReadSnapshot(
        string? codexHomeOverride = null,
        string? appDataRootOverride = null)
    {
        var codexHome = ResolveCodexHome(codexHomeOverride);
        var configPath = Path.Combine(codexHome, "config.toml");
        var stash = LoadGatewayStash(appDataRootOverride);

        if (!File.Exists(configPath))
        {
            var stashedOnlyProviders = ParseProvidersFromStash(stash);
            return new CodexConfigSnapshot(
                codexHome,
                configPath,
                ConfigExists: false,
                CodexModeKind.ChatGptAccount,
                ActiveProviderId: null,
                ActiveModel: null,
                ReasoningEffort: null,
                CustomProviders: stashedOnlyProviders);
        }

        var rawText = ReadAllTextShared(configPath);
        return ParseSnapshot(codexHome, configPath, rawText, stash);
    }

    internal static CodexConfigSnapshot ParseSnapshot(
        string codexHome,
        string configPath,
        string rawText,
        GatewayConfigStash? stash = null)
    {
        var lines = SplitLinesPreservingContent(rawText, out _);
        var firstSectionIndex = FindFirstSectionHeaderLineIndex(lines);
        var rootEnd = firstSectionIndex >= 0 ? firstSectionIndex : lines.Count;

        string? model = null;
        string? modelProvider = null;
        string? reasoningEffort = null;

        for (var i = 0; i < rootEnd; i++)
        {
            if (!TryParseSimpleKeyStringValue(lines[i], out var key, out var value))
            {
                continue;
            }

            if (key.Equals("model", StringComparison.Ordinal))
            {
                model = value;
            }
            else if (key.Equals("model_provider", StringComparison.Ordinal))
            {
                modelProvider = value;
            }
            else if (key.Equals("model_reasoning_effort", StringComparison.Ordinal))
            {
                reasoningEffort = value;
            }
        }

        var providers = ParseModelProviders(lines, firstSectionIndex).ToList();
        if (stash is not null)
        {
            foreach (var stashedProvider in ParseProvidersFromStash(stash))
            {
                if (!providers.Any(p => p.Id.Equals(stashedProvider.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    providers.Add(stashedProvider);
                }
            }
        }

        var isCustomGateway = !string.IsNullOrWhiteSpace(modelProvider)
            && !modelProvider.Equals("openai", StringComparison.OrdinalIgnoreCase);

        return new CodexConfigSnapshot(
            codexHome,
            configPath,
            ConfigExists: true,
            isCustomGateway ? CodexModeKind.CustomGateway : CodexModeKind.ChatGptAccount,
            isCustomGateway ? modelProvider : null,
            model,
            reasoningEffort,
            providers);
    }

    public static ConfigSwitchOutcome SwitchMode(
        CodexModeKind targetMode,
        string? targetProviderId,
        SwitcherSettings settings,
        string? codexHomeOverride = null,
        string? appDataRootOverride = null,
        bool validateWithCodexCli = false,
        bool isolateGatewayBlocksInAccountMode = true)
    {
        var codexHome = ResolveCodexHome(codexHomeOverride);
        Directory.CreateDirectory(codexHome);
        var configPath = Path.Combine(codexHome, "config.toml");
        var hadOriginalFile = File.Exists(configPath);
        var originalText = hadOriginalFile ? ReadAllTextShared(configPath) : string.Empty;
        var stash = LoadGatewayStash(appDataRootOverride);
        var beforeSnapshot = ParseSnapshot(codexHome, configPath, originalText, stash);

        if (targetMode == CodexModeKind.CustomGateway)
        {
            if (string.IsNullOrWhiteSpace(targetProviderId))
            {
                return new ConfigSwitchOutcome(false, "未指定要切换的自定义网关 ID。", beforeSnapshot);
            }

            targetProviderId = targetProviderId.Trim();
            if (beforeSnapshot.CustomProviders.Count > 0
                && !beforeSnapshot.CustomProviders.Any(p => p.Id.Equals(targetProviderId, StringComparison.OrdinalIgnoreCase)))
            {
                return new ConfigSwitchOutcome(
                    false,
                    $"config.toml 及缓存中未找到 [model_providers.{targetProviderId}] 配置段。",
                    beforeSnapshot);
            }
        }

        settings.RememberModel(beforeSnapshot.ActiveModeKey, beforeSnapshot.ActiveModel);

        var targetModeKey = targetMode == CodexModeKind.CustomGateway
            ? targetProviderId!
            : SwitcherSettings.ChatGptModeKey;
        var rememberedTargetModel = settings.GetRememberedModel(targetModeKey);

        string updatedText;
        if (isolateGatewayBlocksInAccountMode)
        {
            updatedText = ApplyFullModeTransition(
                originalText,
                targetMode,
                targetProviderId,
                rememberedTargetModel,
                stash,
                codexHome,
                out var stashModified);
            if (stashModified)
            {
                SaveGatewayStash(stash, appDataRootOverride);
            }
        }
        else
        {
            updatedText = ApplyRootConfigEdits(
                originalText,
                targetMode,
                targetProviderId,
                rememberedTargetModel);
        }

        string? backupPath = null;
        if (hadOriginalFile)
        {
            backupPath = WriteBackupCopy(originalText, appDataRootOverride);
        }

        var tempPath = Path.Combine(codexHome, $".config.toml.switcher.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, updatedText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, configPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteQuietly(tempPath);
            return new ConfigSwitchOutcome(false, $"写入 config.toml 失败：{ex.Message}", beforeSnapshot, backupPath);
        }

        if (validateWithCodexCli && !TryValidateStartupConfig(codexHome, out var validationError))
        {
            try
            {
                if (hadOriginalFile)
                {
                    File.WriteAllText(configPath, originalText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }
                else
                {
                    TryDeleteQuietly(configPath);
                }
            }
            catch
            {
            }

            return new ConfigSwitchOutcome(
                false,
                $"Codex 配置语法校验未通过，已自动回滚：{validationError}",
                beforeSnapshot,
                backupPath);
        }

        if (targetMode == CodexModeKind.CustomGateway && !string.IsNullOrWhiteSpace(targetProviderId))
        {
            settings.PreferredGatewayProviderId = targetProviderId;
        }

        var afterSnapshot = ParseSnapshot(codexHome, configPath, updatedText, stash);
        settings.RememberModel(afterSnapshot.ActiveModeKey, afterSnapshot.ActiveModel);
        settings.TrySave(appDataRootOverride);

        var label = targetMode == CodexModeKind.CustomGateway
            ? $"自定义网关 ({targetProviderId})"
            : "ChatGPT 登录账号";
        return new ConfigSwitchOutcome(true, $"已切换到 {label}。", afterSnapshot, backupPath);
    }

    /// <summary>
    /// In ChatGPT Account mode, stashes [model_providers.*] sections and proxy-only root keys out of config.toml
    /// so existing threads bound to custom/company-gw can NEVER silently route tokens to the gateway.
    /// In Custom Gateway mode, restores them verbatim back into config.toml.
    /// </summary>
    internal static string ApplyFullModeTransition(
        string rawText,
        CodexModeKind targetMode,
        string? targetProviderId,
        string? targetModel,
        GatewayConfigStash stash,
        string? codexHome,
        out bool stashModified)
    {
        stashModified = false;
        if (targetMode == CodexModeKind.ChatGptAccount)
        {
            var stripped = StripAndStashGatewaySections(rawText, stash, out stashModified);
            return ApplyRootConfigEdits(stripped, CodexModeKind.ChatGptAccount, null, targetModel);
        }
        else
        {
            var restored = RestoreStashedGatewaySections(rawText, stash, codexHome);
            CaptureGatewaySectionsReadOnly(restored, stash, out stashModified);
            return ApplyRootConfigEdits(restored, CodexModeKind.CustomGateway, targetProviderId, targetModel);
        }
    }

    private static string StripAndStashGatewaySections(
        string rawText,
        GatewayConfigStash stash,
        out bool stashModified)
    {
        stashModified = false;
        var lines = SplitLinesPreservingContent(rawText, out var newline);
        if (lines.Count == 0 || (lines.Count == 1 && lines[0].Length == 0))
        {
            return rawText;
        }

        var firstSectionIndex = FindFirstSectionHeaderLineIndex(lines);
        var rootEnd = firstSectionIndex >= 0 ? firstSectionIndex : lines.Count;

        var keptLines = new List<string>(lines.Count);
        var harvestedRootLines = new List<string>();

        for (var i = 0; i < rootEnd; i++)
        {
            if (TryMatchRootKey(lines[i], out var key, out _) && GatewayOnlyRootKeys.Contains(key))
            {
                harvestedRootLines.Add(lines[i]);
                continue;
            }

            keptLines.Add(lines[i]);
        }

        if (harvestedRootLines.Count > 0)
        {
            // Merge harvested root gateway lines by key name so updates overwrite older values.
            var existingByKey = new Dictionary<string, string>(StringComparer.Ordinal);
            var keyOrder = new List<string>();
            foreach (var oldLine in stash.RootGatewayLines)
            {
                if (TryMatchRootKey(oldLine, out var k, out _))
                {
                    if (!existingByKey.ContainsKey(k)) keyOrder.Add(k);
                    existingByKey[k] = oldLine;
                }
            }

            foreach (var newLine in harvestedRootLines)
            {
                if (TryMatchRootKey(newLine, out var k, out _))
                {
                    if (!existingByKey.ContainsKey(k)) keyOrder.Add(k);
                    existingByKey[k] = newLine;
                }
            }

            stash.RootGatewayLines = keyOrder.Select(k => existingByKey[k]).ToList();
            stashModified = true;
        }

        if (firstSectionIndex >= 0)
        {
            var sections = SplitSectionBlocks(lines, firstSectionIndex);
            foreach (var sec in sections)
            {
                if (TryExtractModelProviderRootId(sec.TableName, out var providerRootId))
                {
                    if (!stash.ProviderBlocks.ContainsKey(providerRootId))
                    {
                        stash.ProviderOrder.Add(providerRootId);
                    }

                    // If multiple subtables belong to same provider (e.g. [model_providers.x.http_headers]),
                    // collect them together on first encounter per sweep.
                    if (!harvestedProvidersThisSweep(sec, providerRootId, sections, stash))
                    {
                        // Handled inside helper below.
                    }

                    stashModified = true;
                }
                else
                {
                    keptLines.AddRange(sec.Lines);
                }
            }
        }

        var joined = string.Join(newline, keptLines);
        if (rawText.EndsWith("\n", StringComparison.Ordinal) && !joined.EndsWith(newline, StringComparison.Ordinal) && joined.Length > 0)
        {
            joined += newline;
        }

        return joined;

        static bool harvestedProvidersThisSweep(
            SectionBlock current,
            string providerId,
            List<SectionBlock> allSections,
            GatewayConfigStash targetStash)
        {
            var firstMatch = allSections.First(s =>
                TryExtractModelProviderRootId(s.TableName, out var id)
                && id.Equals(providerId, StringComparison.OrdinalIgnoreCase));
            if (!ReferenceEquals(current, firstMatch))
            {
                return true;
            }

            var combined = new List<string>();
            foreach (var block in allSections)
            {
                if (TryExtractModelProviderRootId(block.TableName, out var id)
                    && id.Equals(providerId, StringComparison.OrdinalIgnoreCase))
                {
                    // Trim trailing blank lines inside block before joining cleanly
                    var trimmedBlock = TrimTrailingEmptyLines(block.Lines);
                    if (combined.Count > 0)
                    {
                        combined.Add(string.Empty);
                    }

                    combined.AddRange(trimmedBlock);
                }
            }

            targetStash.ProviderBlocks[providerId] = combined;
            return true;
        }
    }

    private static void CaptureGatewaySectionsReadOnly(
        string rawText,
        GatewayConfigStash stash,
        out bool modified)
    {
        var clone = new GatewayConfigStash
        {
            RootGatewayLines = [.. stash.RootGatewayLines],
            ProviderOrder = [.. stash.ProviderOrder],
            ProviderBlocks = stash.ProviderBlocks.ToDictionary(k => k.Key, v => new List<string>(v.Value), StringComparer.OrdinalIgnoreCase)
        };
        _ = StripAndStashGatewaySections(rawText, clone, out modified);
        if (modified)
        {
            stash.RootGatewayLines = clone.RootGatewayLines;
            stash.ProviderOrder = clone.ProviderOrder;
            stash.ProviderBlocks = clone.ProviderBlocks;
        }
    }

    private static string RestoreStashedGatewaySections(string rawText, GatewayConfigStash stash, string? codexHome)
    {
        if (stash.RootGatewayLines.Count == 0 && stash.ProviderBlocks.Count == 0)
        {
            return rawText;
        }

        var lines = SplitLinesPreservingContent(rawText, out var newline);
        if (lines.Count == 1 && lines[0].Length == 0)
        {
            lines.Clear();
        }

        var firstSectionIndex = FindFirstSectionHeaderLineIndex(lines);
        var rootEnd = firstSectionIndex >= 0 ? firstSectionIndex : lines.Count;

        // 1. Restore any stashed gateway-only root keys not currently present in root.
        var presentRootKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < rootEnd; i++)
        {
            if (TryMatchRootKey(lines[i], out var k, out _))
            {
                presentRootKeys.Add(k);
            }
        }

        var rootInsertPos = rootEnd;
        while (rootInsertPos > 0 && string.IsNullOrWhiteSpace(lines[rootInsertPos - 1]))
        {
            rootInsertPos--;
        }

        var insertedCount = 0;
        foreach (var stashedRootLine in stash.RootGatewayLines)
        {
            if (!TryMatchRootKey(stashedRootLine, out var k, out _) || presentRootKeys.Contains(k))
            {
                continue;
            }

            if (k.Equals("model_catalog_json", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(codexHome)
                && TryParseSimpleKeyStringValue(stashedRootLine, out _, out var catalogPath)
                && !string.IsNullOrWhiteSpace(catalogPath))
            {
                var resolvedCatalog = Path.IsPathRooted(catalogPath)
                    ? catalogPath
                    : Path.Combine(codexHome, catalogPath);
                if (!File.Exists(resolvedCatalog))
                {
                    continue;
                }
            }

            lines.Insert(rootInsertPos + insertedCount, stashedRootLine);
            insertedCount++;
        }

        if (insertedCount > 0 && firstSectionIndex >= 0)
        {
            firstSectionIndex += insertedCount;
            // Ensure a blank line before the first [section]
            if (rootInsertPos + insertedCount == firstSectionIndex)
            {
                lines.Insert(firstSectionIndex, string.Empty);
                firstSectionIndex++;
            }
        }

        // 2. Restore any stashed [model_providers.<id>] blocks not currently present in sections.
        var existingProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (firstSectionIndex >= 0)
        {
            foreach (var sec in SplitSectionBlocks(lines, firstSectionIndex))
            {
                if (TryExtractModelProviderRootId(sec.TableName, out var pid))
                {
                    existingProviders.Add(pid);
                }
            }
        }

        var orderedIds = stash.ProviderOrder
            .Concat(stash.ProviderBlocks.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var pid in orderedIds)
        {
            if (existingProviders.Contains(pid) || !stash.ProviderBlocks.TryGetValue(pid, out var blockLines) || blockLines.Count == 0)
            {
                continue;
            }

            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
            {
                lines.Add(string.Empty);
            }

            lines.AddRange(blockLines);
        }

        var result = string.Join(newline, lines);
        if ((rawText.EndsWith("\n", StringComparison.Ordinal) || rawText.Length == 0)
            && result.Length > 0
            && !result.EndsWith(newline, StringComparison.Ordinal))
        {
            result += newline;
        }

        return result;
    }

    internal static string ApplyRootConfigEdits(
        string rawText,
        CodexModeKind targetMode,
        string? targetProviderId,
        string? targetModel)
    {
        var lines = SplitLinesPreservingContent(rawText, out var newline);
        if (lines.Count == 1 && lines[0].Length == 0)
        {
            lines.Clear();
        }

        var firstSectionIndex = FindFirstSectionHeaderLineIndex(lines);
        var rootEnd = firstSectionIndex >= 0 ? firstSectionIndex : lines.Count;

        var modelLineIndex = -1;
        var providerLineIndex = -1;
        var forcedLoginLineIndex = -1;

        for (var i = 0; i < rootEnd; i++)
        {
            if (!TryMatchRootKey(lines[i], out var key, out _))
            {
                continue;
            }

            if (key.Equals("model", StringComparison.Ordinal) && modelLineIndex < 0)
            {
                modelLineIndex = i;
            }
            else if (key.Equals("model_provider", StringComparison.Ordinal) && providerLineIndex < 0)
            {
                providerLineIndex = i;
            }
            else if (key.Equals("forced_login_method", StringComparison.Ordinal) && forcedLoginLineIndex < 0)
            {
                forcedLoginLineIndex = i;
            }
        }

        if (!string.IsNullOrWhiteSpace(targetModel))
        {
            var formattedModel = $"model = \"{EscapeTomlBasicString(targetModel)}\"";
            if (modelLineIndex >= 0)
            {
                lines[modelLineIndex] = ReplaceKeyAssignmentPreservingInlineComment(lines[modelLineIndex], "model", formattedModel);
            }
            else
            {
                lines.Insert(0, formattedModel);
                rootEnd++;
                if (firstSectionIndex >= 0) firstSectionIndex++;
                if (providerLineIndex >= 0) providerLineIndex++;
                if (forcedLoginLineIndex >= 0) forcedLoginLineIndex++;
                modelLineIndex = 0;
            }
        }

        if (targetMode == CodexModeKind.CustomGateway)
        {
            var providerValue = EscapeTomlBasicString(targetProviderId ?? string.Empty);
            var formattedProvider = $"model_provider = \"{providerValue}\"";
            if (providerLineIndex >= 0)
            {
                lines[providerLineIndex] = ReplaceKeyAssignmentPreservingInlineComment(
                    lines[providerLineIndex],
                    "model_provider",
                    formattedProvider);
            }
            else
            {
                var insertIndex = modelLineIndex >= 0 ? modelLineIndex + 1 : 0;
                lines.Insert(insertIndex, formattedProvider);
                if (firstSectionIndex >= 0 && insertIndex == firstSectionIndex)
                {
                    lines.Insert(insertIndex + 1, string.Empty);
                }
            }
        }
        else
        {
            var indicesToRemove = new List<int>(2);
            if (providerLineIndex >= 0)
            {
                indicesToRemove.Add(providerLineIndex);
            }

            if (forcedLoginLineIndex >= 0
                && TryParseSimpleKeyStringValue(lines[forcedLoginLineIndex], out _, out var forcedValue)
                && forcedValue.Equals("api", StringComparison.OrdinalIgnoreCase))
            {
                indicesToRemove.Add(forcedLoginLineIndex);
            }

            foreach (var removeIndex in indicesToRemove.OrderByDescending(x => x))
            {
                lines.RemoveAt(removeIndex);
            }
        }

        if (lines.Count == 0)
        {
            return string.Empty;
        }

        var result = string.Join(newline, lines);
        if (rawText.EndsWith("\n", StringComparison.Ordinal) || rawText.Length == 0)
        {
            if (!result.EndsWith(newline, StringComparison.Ordinal))
            {
                result += newline;
            }
        }

        return result;
    }

    private sealed record SectionBlock(string TableName, List<string> Lines);

    private static List<SectionBlock> SplitSectionBlocks(List<string> lines, int firstSectionIndex)
    {
        var blocks = new List<SectionBlock>();
        if (firstSectionIndex < 0 || firstSectionIndex >= lines.Count)
        {
            return blocks;
        }

        var bracketDepth = 0;
        var inMultilineBasic = false;
        var inMultilineLiteral = false;

        string? currentTable = null;
        var currentLines = new List<string>();

        for (var i = firstSectionIndex; i < lines.Count; i++)
        {
            var line = lines[i];
            if (bracketDepth == 0 && !inMultilineBasic && !inMultilineLiteral)
            {
                var headerMatch = SectionHeaderRegex.Match(line);
                if (headerMatch.Success)
                {
                    if (currentTable is not null)
                    {
                        blocks.Add(new SectionBlock(currentTable, currentLines));
                    }

                    currentTable = headerMatch.Groups["table"].Success
                        ? headerMatch.Groups["table"].Value.Trim()
                        : headerMatch.Groups["arrayTable"].Value.Trim();
                    currentLines = [line];
                    continue;
                }
            }

            currentLines.Add(line);
            AdvanceLineState(line, ref bracketDepth, ref inMultilineBasic, ref inMultilineLiteral);
        }

        if (currentTable is not null)
        {
            blocks.Add(new SectionBlock(currentTable, currentLines));
        }

        return blocks;
    }

    private static bool TryExtractModelProviderRootId(string tablePath, out string providerId)
    {
        providerId = string.Empty;
        const string prefix = "model_providers.";
        if (!tablePath.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var remainder = tablePath[prefix.Length..].Trim();
        if (remainder.Length == 0)
        {
            return false;
        }

        if (remainder.StartsWith('"'))
        {
            var closeQuote = remainder.IndexOf('"', 1);
            if (closeQuote > 1)
            {
                providerId = remainder[1..closeQuote];
                return true;
            }
        }
        else if (remainder.StartsWith('\''))
        {
            var closeQuote = remainder.IndexOf('\'', 1);
            if (closeQuote > 1)
            {
                providerId = remainder[1..closeQuote];
                return true;
            }
        }

        var dot = remainder.IndexOf('.');
        providerId = (dot >= 0 ? remainder[..dot] : remainder).Trim();
        return providerId.Length > 0;
    }

    private static List<string> TrimTrailingEmptyLines(List<string> lines)
    {
        var end = lines.Count;
        while (end > 0 && string.IsNullOrWhiteSpace(lines[end - 1]))
        {
            end--;
        }

        return lines.GetRange(0, end);
    }

    private static IReadOnlyList<ModelProviderDefinition> ParseProvidersFromStash(GatewayConfigStash stash)
    {
        if (stash.ProviderBlocks.Count == 0)
        {
            return [];
        }

        var combinedLines = new List<string>();
        foreach (var pid in stash.ProviderOrder.Concat(stash.ProviderBlocks.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (stash.ProviderBlocks.TryGetValue(pid, out var block))
            {
                combinedLines.AddRange(block);
            }
        }

        return combinedLines.Count == 0 ? [] : ParseModelProviders(combinedLines, 0);
    }

    private static GatewayConfigStash LoadGatewayStash(string? appDataRootOverride)
    {
        var path = GetGatewayStashPath(appDataRootOverride);
        try
        {
            if (!File.Exists(path))
            {
                return new GatewayConfigStash();
            }

            var loaded = JsonSerializer.Deserialize<GatewayConfigStash>(
                File.ReadAllText(path, Encoding.UTF8),
                StashJsonOptions);
            if (loaded is null)
            {
                return new GatewayConfigStash();
            }

            loaded.ProviderBlocks = loaded.ProviderBlocks is null
                ? new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, List<string>>(loaded.ProviderBlocks, StringComparer.OrdinalIgnoreCase);
            loaded.RootGatewayLines ??= [];
            loaded.ProviderOrder ??= [];
            return loaded;
        }
        catch
        {
            return new GatewayConfigStash();
        }
    }

    private static void SaveGatewayStash(GatewayConfigStash stash, string? appDataRootOverride)
    {
        var path = GetGatewayStashPath(appDataRootOverride);
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var temp = path + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, JsonSerializer.Serialize(stash, StashJsonOptions), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
        }
    }

    private static IReadOnlyList<ModelProviderDefinition> ParseModelProviders(List<string> lines, int firstSectionIndex)
    {
        if (firstSectionIndex < 0)
        {
            return [];
        }

        var providers = new List<ModelProviderDefinition>();
        var bracketDepth = 0;
        var inMultilineBasic = false;
        var inMultilineLiteral = false;

        string? currentProviderId = null;
        string? name = null;
        string? baseUrl = null;
        string? wireApi = null;
        string? envKey = null;

        void FlushCurrent()
        {
            if (!string.IsNullOrWhiteSpace(currentProviderId))
            {
                providers.Add(new ModelProviderDefinition(
                    currentProviderId,
                    string.IsNullOrWhiteSpace(name) ? currentProviderId : name,
                    baseUrl,
                    wireApi,
                    envKey));
            }

            currentProviderId = null;
            name = null;
            baseUrl = null;
            wireApi = null;
            envKey = null;
        }

        for (var i = firstSectionIndex; i < lines.Count; i++)
        {
            var line = lines[i];
            if (bracketDepth == 0 && !inMultilineBasic && !inMultilineLiteral)
            {
                var headerMatch = SectionHeaderRegex.Match(line);
                if (headerMatch.Success)
                {
                    FlushCurrent();
                    var tablePath = headerMatch.Groups["table"].Success
                        ? headerMatch.Groups["table"].Value.Trim()
                        : null;
                    if (tablePath is not null && TryParseDirectModelProviderHeader(tablePath, out var parsedId))
                    {
                        currentProviderId = parsedId;
                    }

                    continue;
                }
            }

            if (currentProviderId is not null && bracketDepth == 0 && !inMultilineBasic && !inMultilineLiteral)
            {
                if (TryParseSimpleKeyStringValue(line, out var key, out var value))
                {
                    switch (key)
                    {
                        case "name":
                            name = value;
                            break;
                        case "base_url":
                            baseUrl = value;
                            break;
                        case "wire_api":
                            wireApi = value;
                            break;
                        case "env_key":
                            envKey = value;
                            break;
                    }
                }
            }

            AdvanceLineState(line, ref bracketDepth, ref inMultilineBasic, ref inMultilineLiteral);
        }

        FlushCurrent();
        return providers;
    }

    private static bool TryParseDirectModelProviderHeader(string tablePath, out string providerId)
    {
        providerId = string.Empty;
        const string prefix = "model_providers.";
        if (!tablePath.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var remainder = tablePath[prefix.Length..].Trim();
        if (remainder.Length == 0)
        {
            return false;
        }

        if ((remainder.StartsWith('"') && remainder.EndsWith('"') && remainder.Length >= 2)
            || (remainder.StartsWith('\'') && remainder.EndsWith('\'') && remainder.Length >= 2))
        {
            providerId = remainder[1..^1];
            return providerId.Length > 0;
        }

        if (remainder.Contains('.', StringComparison.Ordinal))
        {
            return false;
        }

        providerId = remainder;
        return true;
    }

    private static int FindFirstSectionHeaderLineIndex(List<string> lines)
    {
        var bracketDepth = 0;
        var inMultilineBasic = false;
        var inMultilineLiteral = false;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (bracketDepth == 0 && !inMultilineBasic && !inMultilineLiteral && SectionHeaderRegex.IsMatch(line))
            {
                return i;
            }

            AdvanceLineState(line, ref bracketDepth, ref inMultilineBasic, ref inMultilineLiteral);
        }

        return -1;
    }

    private static void AdvanceLineState(
        string line,
        ref int bracketDepth,
        ref bool inMultilineBasic,
        ref bool inMultilineLiteral)
    {
        var inBasic = false;
        var inLiteral = false;

        for (var i = 0; i < line.Length; i++)
        {
            if (inMultilineBasic)
            {
                if (line[i] == '\\')
                {
                    i++;
                    continue;
                }

                if (i + 2 < line.Length && line[i] == '"' && line[i + 1] == '"' && line[i + 2] == '"')
                {
                    inMultilineBasic = false;
                    i += 2;
                }

                continue;
            }

            if (inMultilineLiteral)
            {
                if (i + 2 < line.Length && line[i] == '\'' && line[i + 1] == '\'' && line[i + 2] == '\'')
                {
                    inMultilineLiteral = false;
                    i += 2;
                }

                continue;
            }

            if (inBasic)
            {
                if (line[i] == '\\')
                {
                    i++;
                    continue;
                }

                if (line[i] == '"')
                {
                    inBasic = false;
                }

                continue;
            }

            if (inLiteral)
            {
                if (line[i] == '\'')
                {
                    inLiteral = false;
                }

                continue;
            }

            var ch = line[i];
            if (ch == '#')
            {
                break;
            }

            if (ch == '"')
            {
                if (i + 2 < line.Length && line[i + 1] == '"' && line[i + 2] == '"')
                {
                    inMultilineBasic = true;
                    i += 2;
                }
                else
                {
                    inBasic = true;
                }

                continue;
            }

            if (ch == '\'')
            {
                if (i + 2 < line.Length && line[i + 1] == '\'' && line[i + 2] == '\'')
                {
                    inMultilineLiteral = true;
                    i += 2;
                }
                else
                {
                    inLiteral = true;
                }

                continue;
            }

            if (ch == '[')
            {
                bracketDepth++;
            }
            else if (ch == ']' && bracketDepth > 0)
            {
                bracketDepth--;
            }
        }
    }

    private static bool TryMatchRootKey(string line, out string key, out string rest)
    {
        key = string.Empty;
        rest = string.Empty;
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0 || trimmed.StartsWith('#'))
        {
            return false;
        }

        var match = KeyValueLineRegex.Match(line);
        if (!match.Success)
        {
            return false;
        }

        key = match.Groups["key"].Value;
        rest = match.Groups["rest"].Value;
        return true;
    }

    private static bool TryParseSimpleKeyStringValue(string line, out string key, out string value)
    {
        value = string.Empty;
        if (!TryMatchRootKey(line, out key, out var rest))
        {
            return false;
        }

        var trimmed = rest.TrimStart();
        if (trimmed.StartsWith('"') && !(trimmed.Length >= 3 && trimmed.StartsWith("\"\"\"", StringComparison.Ordinal)))
        {
            var sb = new StringBuilder();
            for (var i = 1; i < trimmed.Length; i++)
            {
                var c = trimmed[i];
                if (c == '\\' && i + 1 < trimmed.Length)
                {
                    i++;
                    sb.Append(trimmed[i] switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        '"' => '"',
                        '\\' => '\\',
                        _ => trimmed[i]
                    });
                    continue;
                }

                if (c == '"')
                {
                    value = sb.ToString();
                    return true;
                }

                sb.Append(c);
            }
        }
        else if (trimmed.StartsWith('\'') && !(trimmed.Length >= 3 && trimmed.StartsWith("'''", StringComparison.Ordinal)))
        {
            var closeIdx = trimmed.IndexOf('\'', 1);
            if (closeIdx >= 1)
            {
                value = trimmed[1..closeIdx];
                return true;
            }
        }

        return false;
    }

    private static string ReplaceKeyAssignmentPreservingInlineComment(string existingLine, string expectedKey, string replacementAssignment)
    {
        var match = KeyValueLineRegex.Match(existingLine);
        if (!match.Success || !match.Groups["key"].Value.Equals(expectedKey, StringComparison.Ordinal))
        {
            return replacementAssignment;
        }

        var indent = match.Groups["indent"].Value;
        var rest = match.Groups["rest"].Value;
        var commentSuffix = ExtractTrailingCommentSuffix(rest);
        return indent + replacementAssignment + commentSuffix;
    }

    private static string ExtractTrailingCommentSuffix(string valueAndOptionalComment)
    {
        var inBasic = false;
        var inLiteral = false;
        var commentIndex = -1;

        for (var i = 0; i < valueAndOptionalComment.Length; i++)
        {
            var ch = valueAndOptionalComment[i];
            if (inBasic)
            {
                if (ch == '\\')
                {
                    i++;
                    continue;
                }

                if (ch == '"')
                {
                    inBasic = false;
                }

                continue;
            }

            if (inLiteral)
            {
                if (ch == '\'')
                {
                    inLiteral = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inBasic = true;
            }
            else if (ch == '\'')
            {
                inLiteral = true;
            }
            else if (ch == '#')
            {
                commentIndex = i;
                break;
            }
        }

        if (commentIndex < 0)
        {
            return string.Empty;
        }

        var whitespaceStart = commentIndex;
        while (whitespaceStart > 0 && (valueAndOptionalComment[whitespaceStart - 1] == ' ' || valueAndOptionalComment[whitespaceStart - 1] == '\t'))
        {
            whitespaceStart--;
        }

        return valueAndOptionalComment[whitespaceStart..];
    }

    private static string EscapeTomlBasicString(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static List<string> SplitLinesPreservingContent(string rawText, out string dominantNewline)
    {
        dominantNewline = rawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" :
            rawText.Contains('\n') ? "\n" : Environment.NewLine;

        var normalized = rawText.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalized.EndsWith('\n'))
        {
            normalized = normalized[..^1];
        }

        return normalized.Length == 0
            ? new List<string>()
            : normalized.Split('\n').ToList();
    }

    private static string? WriteBackupCopy(string originalText, string? appDataRootOverride)
    {
        try
        {
            var backupDir = Path.Combine(SwitcherSettings.GetAppDataRoot(appDataRootOverride), "backups");
            Directory.CreateDirectory(backupDir);

            var latestBackup = Path.Combine(backupDir, "config.toml.last.bak");
            File.WriteAllText(latestBackup, originalText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            return latestBackup;
        }
        catch
        {
            return null;
        }
    }

    internal static bool TryValidateStartupConfig(string codexHome, out string error)
    {
        error = string.Empty;
        var codexExe = FindCodexCliExecutable();
        if (codexExe is null)
        {
            return true;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            if (codexExe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || codexExe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                psi.FileName = "cmd.exe";
                psi.Arguments = $"/d /s /c \"\"{codexExe}\" app-server --print-startup-config\"";
            }
            else
            {
                psi.FileName = codexExe;
                psi.ArgumentList.Add("app-server");
                psi.ArgumentList.Add("--print-startup-config");
            }

            psi.Environment["CODEX_HOME"] = codexHome;

            using var process = Process.Start(psi);
            if (process is null)
            {
                return true;
            }

            var stderrTask = process.StandardError.ReadToEndAsync();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(4500))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return true;
            }

            if (process.ExitCode == 0)
            {
                return true;
            }

            var stderr = stderrTask.GetAwaiter().GetResult().Trim();
            var stdout = stdoutTask.GetAwaiter().GetResult().Trim();
            error = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
            return false;
        }
        catch
        {
            return true;
        }
    }

    public static string? FindCodexCliExecutable()
    {
        var npmVendorExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "npm",
            "node_modules",
            "@openai",
            "codex",
            "node_modules",
            "@openai",
            "codex-win32-x64",
            "vendor",
            "x86_64-pc-windows-msvc",
            "bin",
            "codex.exe");

        if (File.Exists(npmVendorExe))
        {
            return npmVendorExe;
        }

        var flatNpmVendorExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "npm",
            "node_modules",
            "@openai",
            "codex-win32-x64",
            "vendor",
            "x86_64-pc-windows-msvc",
            "bin",
            "codex.exe");
        if (File.Exists(flatNpmVendorExe))
        {
            return flatNpmVendorExe;
        }

        // Check Windows Store AppModel package registry (works without elevation even when WindowsApps dir listing is denied)
        try
        {
            using var pkgRoot = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages",
                writable: false);
            if (pkgRoot is not null)
            {
                foreach (var subName in pkgRoot.GetSubKeyNames()
                             .Where(n => n.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase))
                             .OrderByDescending(n => n, StringComparer.OrdinalIgnoreCase))
                {
                    using var subKey = pkgRoot.OpenSubKey(subName, writable: false);
                    if (subKey?.GetValue("PackageRootFolder") is string folder && !string.IsNullOrWhiteSpace(folder))
                    {
                        var candidate = Path.Combine(folder, "app", "resources", "codex.exe");
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        // Also check Windows Store Codex Desktop bundled codex.exe if running or installed
        try
        {
            var winApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            if (Directory.Exists(winApps))
            {
                var bundled = Directory.EnumerateDirectories(winApps, "OpenAI.Codex_*", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                    .Select(d => Path.Combine(d, "app", "resources", "codex.exe"))
                    .FirstOrDefault(File.Exists);
                if (bundled is not null)
                {
                    return bundled;
                }
            }
        }
        catch
        {
        }

        var npmCmd = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "npm",
            "codex.cmd");
        if (File.Exists(npmCmd))
        {
            return npmCmd;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var exeCandidate = Path.Combine(segment.Trim(), "codex.exe");
                if (File.Exists(exeCandidate))
                {
                    return exeCandidate;
                }

                var cmdCandidate = Path.Combine(segment.Trim(), "codex.cmd");
                if (File.Exists(cmdCandidate))
                {
                    return cmdCandidate;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string ExpandPath(string rawPath)
    {
        var expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
        if (expanded.Equals("~", StringComparison.Ordinal)
            || expanded.StartsWith($"~{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || expanded.StartsWith("~/", StringComparison.Ordinal))
        {
            expanded = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                expanded.Length == 1 ? string.Empty : expanded[2..]);
        }

        return Path.GetFullPath(expanded);
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
