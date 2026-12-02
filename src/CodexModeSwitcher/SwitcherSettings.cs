using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace CodexModeSwitcher;

internal enum BadgeAnchorCorner
{
    TitleBarRight = 0,
    TopLeft = 1,
    TopRight = 2,
    BottomRight = 3,
    BottomLeft = 4
}

internal sealed class SwitcherSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public const string ChatGptModeKey = "chatgpt";
    public const int DefaultTitleBarRightOffsetDip = 258;
    public const int DefaultTitleBarVerticalOffsetDip = 0;

    public int Version { get; set; } = 1;
    public bool AutoRestartDesktop { get; set; } = true;
    public bool AutoFailoverOnQuotaZero { get; set; } = true;
    public bool ShowWindowBadge { get; set; } = true;
    public string PreferredGatewayProviderId { get; set; } = "company-gw";
    public string? SelectedChatGptAccountKey { get; set; }
    public DateTime? LastAccountOrModeSwitchUtc { get; set; }
    public BadgeAnchorCorner BadgeAnchor { get; set; } = BadgeAnchorCorner.TitleBarRight;
    public double BadgeOffsetXDip { get; set; } = DefaultTitleBarRightOffsetDip;
    public double BadgeOffsetYDip { get; set; } = DefaultTitleBarVerticalOffsetDip;
    public Dictionary<string, string> LastModelByMode { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static string GetAppDataRoot(string? overrideRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            return Path.GetFullPath(overrideRoot);
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CodexModeSwitcher");
    }

    public static string GetSettingsPath(string? appDataRoot = null) =>
        Path.Combine(GetAppDataRoot(appDataRoot), "settings.json");

    public static SwitcherSettings Load(string? appDataRoot = null)
    {
        var path = GetSettingsPath(appDataRoot);
        try
        {
            if (!File.Exists(path))
            {
                return new SwitcherSettings();
            }

            var json = File.ReadAllText(path, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<SwitcherSettings>(json, JsonOptions);
            if (loaded is null)
            {
                return new SwitcherSettings();
            }

            loaded.LastModelByMode = loaded.LastModelByMode is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(loaded.LastModelByMode, StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(loaded.PreferredGatewayProviderId))
            {
                loaded.PreferredGatewayProviderId = "company-gw";
            }

            return loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new SwitcherSettings();
        }
    }

    public bool TrySave(string? appDataRoot = null)
    {
        var path = GetSettingsPath(appDataRoot);
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = path + ".tmp." + Guid.NewGuid().ToString("N");
            var json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void ResetBadgePlacement()
    {
        BadgeAnchor = BadgeAnchorCorner.TitleBarRight;
        BadgeOffsetXDip = DefaultTitleBarRightOffsetDip;
        BadgeOffsetYDip = DefaultTitleBarVerticalOffsetDip;
    }

    public void RememberModel(string modeKey, string? model)
    {
        if (string.IsNullOrWhiteSpace(modeKey) || string.IsNullOrWhiteSpace(model))
        {
            return;
        }

        LastModelByMode[modeKey.Trim()] = model.Trim();
    }

    public string? GetRememberedModel(string modeKey)
    {
        if (string.IsNullOrWhiteSpace(modeKey))
        {
            return null;
        }

        return LastModelByMode.TryGetValue(modeKey.Trim(), out var model) && !string.IsNullOrWhiteSpace(model)
            ? model
            : null;
    }

    public static bool IsRunAtStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);
            var value = key?.GetValue("CodexModeSwitcher") as string;
            return !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetRunAtStartup(bool enabled, string executablePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key is null)
            {
                return false;
            }

            if (enabled)
            {
                key.SetValue("CodexModeSwitcher", $"\"{executablePath}\"");
            }
            else
            {
                key.DeleteValue("CodexModeSwitcher", throwOnMissingValue: false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
