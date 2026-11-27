using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CodexModeSwitcher;

internal sealed record CodexHostWindow(
    IntPtr Handle,
    uint ProcessId,
    Rectangle WindowBounds,
    Rectangle ExtendedFrameBounds,
    Rectangle? CaptionButtonBounds,
    Rectangle WorkingArea,
    uint Dpi)
{
    public Rectangle VisibleBounds =>
        ExtendedFrameBounds.Width > 0 && ExtendedFrameBounds.Height > 0
            ? ExtendedFrameBounds
            : WindowBounds;
}

internal sealed record SessionActivityCheck(
    bool IsLikelyBusy,
    double? SecondsSinceLastWrite,
    string? SessionFileName);

internal sealed record DesktopActionOutcome(
    bool Success,
    bool WasRunning,
    bool Launched,
    string Message);

/// <summary>
/// Event-driven Win32 window hook for zero-lag (120/144Hz) badge following with near-zero idle CPU.
/// </summary>
internal sealed class WinEventWindowTracker : IDisposable
{
    private const uint EventSystemForeground = 0x0003;
    private const uint EventSystemMoveSizeEnd = 0x000B;
    private const uint EventSystemMinimizeStart = 0x0016;
    private const uint EventSystemMinimizeEnd = 0x0017;
    private const uint EventObjectLocationChange = 0x800B;
    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;
    private const int ObjidWindow = 0;

    private delegate void WinEventProc(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventProc lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    // Hold strong reference to prevent delegate GC collection while hooked.
    private readonly WinEventProc _callback;
    private readonly Action _onWindowEvent;
    private IntPtr _foregroundHook;
    private IntPtr _locationHook;
    private int _disposed;

    public WinEventWindowTracker(Action onWindowEvent)
    {
        _onWindowEvent = onWindowEvent;
        _callback = HandleWinEvent;

        const uint flags = WinEventOutOfContext | WinEventSkipOwnProcess;
        _foregroundHook = SetWinEventHook(
            EventSystemForeground,
            EventSystemMinimizeEnd,
            IntPtr.Zero,
            _callback,
            0,
            0,
            flags);
        _locationHook = SetWinEventHook(
            EventObjectLocationChange,
            EventObjectLocationChange,
            IntPtr.Zero,
            _callback,
            0,
            0,
            flags);
    }

    private void HandleWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (eventType == EventObjectLocationChange && idObject != ObjidWindow)
        {
            return;
        }

        if (eventType is EventSystemForeground
            or EventSystemMoveSizeEnd
            or EventSystemMinimizeStart
            or EventSystemMinimizeEnd
            or EventObjectLocationChange)
        {
            _onWindowEvent();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }

        if (_locationHook != IntPtr.Zero)
        {
            UnhookWinEvent(_locationHook);
            _locationHook = IntPtr.Zero;
        }
    }
}

internal static class CodexDesktopController
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint GaRoot = 2;
    private const uint GwOwner = 4;
    private const int DwmwaCaptionButtonBounds = 5;
    private const int DwmwaExtendedFrameBounds = 9;
    private const uint WmClose = 0x0010;
    private const int SwRestore = 9;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private static readonly IntPtr HwndTopMost = new(-1);
    private const string DefaultCodexAumid = "OpenAI.Codex_2p2nqsd0c76g0!App";

    private static readonly ConcurrentDictionary<uint, (long CachedTick, bool IsUi, bool IsPkg)> ProcessKindCache = new();

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex ThreadIdFromPathRegex = new(
        @"(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\.jsonl$",
        RegexOptions.Compiled);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        out NativeRect pvAttribute,
        int cbAttribute);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(
        IntPtr hProcess,
        uint dwFlags,
        StringBuilder lpExeName,
        ref uint lpdwSize);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    // Built-in Windows 10/11 winsqlite3.dll for sub-millisecond thread provider sync
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2(byte[] filenameUtf8, out IntPtr ppDb, int flags, IntPtr zVfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_exec(IntPtr db, byte[] sqlUtf8, IntPtr callback, IntPtr arg, out IntPtr errMsg);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sqlite3_free(IntPtr ptr);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr db);

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    public static void MoveTopMostNoActivate(IntPtr hwnd, int x, int y)
    {
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(hwnd, HwndTopMost, x, y, 0, 0, SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder);
        }
    }

    /// <summary>
    /// Exits local CC Switch (`cc-switch.exe`) completely. Note: CC Switch sets `minimizeToTrayOnClose=true`,
    /// so `CloseMainWindow` only hides its window while its background session-sync keeps overwriting Codex!
    /// </summary>
    public static int StopCcSwitchProcesses()
    {
        var stopped = 0;
        foreach (var proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    var name = proc.ProcessName;
                    var isCcSwitch = name.Equals("cc-switch", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("CC Switch", StringComparison.OrdinalIgnoreCase);

                    if (!isCcSwitch)
                    {
                        continue;
                    }

                    var path = TryGetProcessImagePath((uint)proc.Id);
                    if (path is not null
                        && !path.EndsWith("cc-switch.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1000);
                    stopped++;
                }
                catch
                {
                }
            }
        }

        return stopped;
    }

    /// <summary>
    /// Unlocks all local conversations across accounts/gateways:
    /// 1) Clears `creator_user_id` and `creator_account_id` and updates `model_provider` in `state_*.sqlite`
    ///    so threads created under another account/gateway remain visible and editable.
    /// 2) Strips incompatible per-account/per-org `encrypted_content` items (`reasoning`, `compacted`, etc.)
    ///    and unlocks `session_meta` (`account_scoped = false`) in `.jsonl` rollout files.
    /// 3) Updates `next_rollout_byte_offset` in `thread_history_*.sqlite` for any modified `.jsonl` file
    ///    so UI chat bubble pagination stays aligned with EOF.
    /// </summary>
    public static int SyncLocalThreadProviders(string codexHome, string targetProviderId)
    {
        if (string.IsNullOrWhiteSpace(codexHome) || !Directory.Exists(codexHome))
        {
            return 0;
        }

        var safeProvider = targetProviderId.Replace("'", "''", StringComparison.Ordinal);

        // 1. Update state_*.sqlite: sync model_provider AND clear creator_user_id / creator_account_id locks!
        try
        {
            var sql =
                $"UPDATE threads SET model_provider = '{safeProvider}', creator_user_id = NULL, creator_account_id = NULL " +
                $"WHERE model_provider IS NOT '{safeProvider}' OR creator_user_id IS NOT NULL OR creator_account_id IS NOT NULL;";
            foreach (var dbPath in Directory.EnumerateFiles(codexHome, "state_*.sqlite", SearchOption.TopDirectoryOnly))
            {
                TryExecSqlite(dbPath, sql);
            }
        }
        catch
        {
        }

        // 2. Sanitize session `.jsonl` rollouts in parallel (unlock session_meta + strip org-bound encrypted_content)
        var modifiedOffsets = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var subDirName in new[] { "sessions", "archived_sessions" })
        {
            var sessionsDir = Path.Combine(codexHome, subDirName);
            if (!Directory.Exists(sessionsDir))
            {
                continue;
            }

            try
            {
                var allRollouts = Directory.EnumerateFiles(sessionsDir, "*.jsonl", SearchOption.AllDirectories).ToArray();
                Parallel.ForEach(allRollouts, filePath =>
                {
                    if (TrySanitizeRolloutForCrossAccount(filePath, targetProviderId, out var threadId, out var newByteLength)
                        && !string.IsNullOrWhiteSpace(threadId))
                    {
                        modifiedOffsets[threadId] = newByteLength;
                    }
                });
            }
            catch
            {
            }
        }

        // 3. Keep paginated thread_history_*.sqlite EOF byte offsets aligned for modified rollouts
        if (!modifiedOffsets.IsEmpty)
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append("BEGIN TRANSACTION;");
                foreach (var kv in modifiedOffsets)
                {
                    var safeId = kv.Key.Replace("'", "''", StringComparison.Ordinal);
                    sb.Append($"UPDATE thread_history_projection_state SET next_rollout_byte_offset = {kv.Value} WHERE thread_id = '{safeId}';");
                }
                sb.Append("COMMIT;");
                var updateProjectionSql = sb.ToString();

                foreach (var thDb in Directory.EnumerateFiles(codexHome, "thread_history_*.sqlite", SearchOption.TopDirectoryOnly))
                {
                    TryExecSqlite(thDb, updateProjectionSql);
                }
            }
            catch
            {
            }
        }

        return modifiedOffsets.Count;
    }

    private static void TryExecSqlite(string dbPath, string sqlStatement)
    {
        const int SqliteOpenReadWrite = 0x00000002;
        var pathBytes = Encoding.UTF8.GetBytes(dbPath + "\0");
        var db = IntPtr.Zero;
        try
        {
            if (sqlite3_open_v2(pathBytes, out db, SqliteOpenReadWrite, IntPtr.Zero) != 0 || db == IntPtr.Zero)
            {
                return;
            }

            sqlite3_busy_timeout(db, 1500);
            var sqlBytes = Encoding.UTF8.GetBytes(sqlStatement + "\0");
            if (sqlite3_exec(db, sqlBytes, IntPtr.Zero, IntPtr.Zero, out var errPtr) != 0 && errPtr != IntPtr.Zero)
            {
                sqlite3_free(errPtr);
            }
        }
        catch
        {
        }
        finally
        {
            if (db != IntPtr.Zero)
            {
                try { sqlite3_close(db); } catch { }
            }
        }
    }

    internal static bool TrySanitizeRolloutForCrossAccount(
        string path,
        string targetProvider,
        out string? threadId,
        out long newByteLength)
    {
        threadId = null;
        newByteLength = 0;

        var idMatch = ThreadIdFromPathRegex.Match(path);
        if (idMatch.Success)
        {
            threadId = idMatch.Groups["id"].Value;
        }

        try
        {
            // Fast pre-scan: read file lines streaming; only rewrite if line 0 needs unlocking/provider change
            // OR any line contains non-null `encrypted_content`.
            var needsRewrite = false;
            using (var checkFs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(checkFs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536))
            {
                var lineIdx = 0;
                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    if (lineIdx == 0)
                    {
                        if (LineZeroNeedsUpdate(line, targetProvider, ref threadId))
                        {
                            needsRewrite = true;
                            break;
                        }
                    }
                    else if (line.Contains("\"encrypted_content\"", StringComparison.Ordinal)
                             && !line.Contains("\"encrypted_content\":null", StringComparison.Ordinal)
                             && !line.Contains("\"encrypted_content\": null", StringComparison.Ordinal))
                    {
                        needsRewrite = true;
                        break;
                    }

                    lineIdx++;
                }
            }

            if (!needsRewrite)
            {
                return false;
            }

            var tempPath = path + ".cms." + Guid.NewGuid().ToString("N") + ".tmp";
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var actuallyModified = false;

            try
            {
                using (var srcFs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(srcFs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536))
                using (var dstFs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536))
                using (var writer = new StreamWriter(dstFs, utf8NoBom, bufferSize: 65536))
                {
                    writer.NewLine = "\n";
                    var idx = 0;
                    string? rawLine;
                    while ((rawLine = reader.ReadLine()) is not null)
                    {
                        if (idx == 0)
                        {
                            var updatedMeta = TransformSessionMetaLine(rawLine, targetProvider, ref threadId, out var metaChanged);
                            if (metaChanged) actuallyModified = true;
                            writer.WriteLine(updatedMeta);
                        }
                        else if (rawLine.Contains("\"encrypted_content\"", StringComparison.Ordinal))
                        {
                            if (TransformEncryptedContentLine(rawLine, out var transformedLine, out var lineChanged))
                            {
                                if (lineChanged) actuallyModified = true;
                                writer.WriteLine(transformedLine);
                            }
                            else
                            {
                                // Line was an encrypted reasoning/compaction response_item and was intentionally dropped
                                actuallyModified = true;
                            }
                        }
                        else
                        {
                            writer.WriteLine(rawLine);
                        }

                        idx++;
                    }

                    writer.Flush();
                    newByteLength = dstFs.Length;
                }

                if (!actuallyModified)
                {
                    try { File.Delete(tempPath); } catch { }
                    return false;
                }

                var originalWriteUtc = File.GetLastWriteTimeUtc(path);
                File.Move(tempPath, path, overwrite: true);
                File.SetLastWriteTimeUtc(path, originalWriteUtc);
                return true;
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool LineZeroNeedsUpdate(string line0, string targetProvider, ref string? threadId)
    {
        try
        {
            if (JsonNode.Parse(line0) is not JsonObject root
                || root["type"]?.GetValue<string>() != "session_meta"
                || root["payload"] is not JsonObject payload)
            {
                return false;
            }

            threadId ??= payload["id"]?.GetValue<string>() ?? payload["session_id"]?.GetValue<string>();
            var mp = payload["model_provider"]?.GetValue<string>();
            var accountScoped = payload["account_scoped"]?.GetValue<bool>() ?? false;
            var hasCreator = payload["creator_user_id"] is not null || payload["creator_account_id"] is not null;

            return !string.Equals(mp, targetProvider, StringComparison.Ordinal)
                || accountScoped
                || hasCreator;
        }
        catch
        {
            return false;
        }
    }

    private static string TransformSessionMetaLine(
        string line0,
        string targetProvider,
        ref string? threadId,
        out bool changed)
    {
        changed = false;
        try
        {
            if (JsonNode.Parse(line0) is not JsonObject root
                || root["type"]?.GetValue<string>() != "session_meta"
                || root["payload"] is not JsonObject payload)
            {
                return line0;
            }

            threadId ??= payload["id"]?.GetValue<string>() ?? payload["session_id"]?.GetValue<string>();

            if (!string.Equals(payload["model_provider"]?.GetValue<string>(), targetProvider, StringComparison.Ordinal))
            {
                payload["model_provider"] = targetProvider;
                changed = true;
            }

            if (payload["account_scoped"]?.GetValue<bool>() == true)
            {
                payload["account_scoped"] = false;
                changed = true;
            }

            if (payload.Remove("creator_user_id"))
            {
                changed = true;
            }

            if (payload.Remove("creator_account_id"))
            {
                changed = true;
            }

            return changed ? root.ToJsonString(CompactJsonOptions) : line0;
        }
        catch
        {
            return line0;
        }
    }

    /// <summary>
    /// Returns false if the entire JSONL line should be dropped (e.g. encrypted `reasoning` `response_item`),
    /// or true with `transformedLine` to emit.
    /// </summary>
    private static bool TransformEncryptedContentLine(
        string line,
        out string transformedLine,
        out bool changed)
    {
        transformedLine = line;
        changed = false;

        try
        {
            if (JsonNode.Parse(line) is not JsonObject root)
            {
                return true;
            }

            var topType = root["type"]?.GetValue<string>();
            if (root["payload"] is not JsonObject payload)
            {
                return true;
            }

            if (topType == "response_item")
            {
                var itemType = payload["type"]?.GetValue<string>();
                var hasEncrypted = payload["encrypted_content"] is JsonValue encVal
                    && encVal.TryGetValue<string>(out var encStr)
                    && !string.IsNullOrEmpty(encStr);

                if (hasEncrypted && itemType is "reasoning" or "compaction" or "compaction_summary")
                {
                    // Drop org-key-encrypted reasoning/compaction API items; UI event_msg items remain intact.
                    changed = true;
                    return false;
                }

                if (SanitizeContentBlocksArray(payload["content"] as JsonArray))
                {
                    changed = true;
                }

                if (hasEncrypted)
                {
                    payload["encrypted_content"] = null;
                    changed = true;
                }

                if (changed)
                {
                    transformedLine = root.ToJsonString(CompactJsonOptions);
                }

                return true;
            }

            if (topType == "compacted" && payload["replacement_history"] is JsonArray historyArr)
            {
                if (SanitizeReplacementHistoryArray(historyArr))
                {
                    changed = true;
                    transformedLine = root.ToJsonString(CompactJsonOptions);
                }

                return true;
            }

            return true;
        }
        catch
        {
            return true;
        }
    }

    private static bool SanitizeReplacementHistoryArray(JsonArray historyArr)
    {
        var modified = false;
        for (var i = historyArr.Count - 1; i >= 0; i--)
        {
            if (historyArr[i] is not JsonObject item)
            {
                continue;
            }

            var t = item["type"]?.GetValue<string>();
            var hasEnc = item["encrypted_content"] is JsonValue ev
                && ev.TryGetValue<string>(out var es)
                && !string.IsNullOrEmpty(es);

            if (hasEnc && t is "reasoning" or "compaction" or "compaction_summary")
            {
                historyArr.RemoveAt(i);
                modified = true;
                continue;
            }

            if (SanitizeContentBlocksArray(item["content"] as JsonArray))
            {
                modified = true;
            }

            if (hasEnc)
            {
                item["encrypted_content"] = null;
                modified = true;
            }
        }

        return modified;
    }

    private static bool SanitizeContentBlocksArray(JsonArray? contentArr)
    {
        if (contentArr is null)
        {
            return false;
        }

        var modified = false;
        for (var i = contentArr.Count - 1; i >= 0; i--)
        {
            if (contentArr[i] is JsonObject block
                && block["type"]?.GetValue<string>() == "encrypted_content")
            {
                contentArr.RemoveAt(i);
                modified = true;
            }
        }

        return modified;
    }

    public static bool TryGetForegroundOrRetainedCodexWindow(
        IntPtr retainedHandle,
        out CodexHostWindow hostWindow)
    {
        hostWindow = null!;
        var fg = GetAncestor(GetForegroundWindow(), GaRoot);
        if (fg == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(fg, out var fgPid);
        if (fgPid == 0)
        {
            return false;
        }

        if (fgPid == (uint)Environment.ProcessId && retainedHandle != IntPtr.Zero)
        {
            if (TryReadCodexWindow(retainedHandle, out hostWindow))
            {
                return true;
            }
        }

        if (!IsCodexDesktopUiProcessCached(fgPid))
        {
            return false;
        }

        if (TryReadCodexWindow(fg, out hostWindow))
        {
            return true;
        }

        var bestHandle = FindBestCodexMainWindow(fgPid);
        return bestHandle != IntPtr.Zero && TryReadCodexWindow(bestHandle, out hostWindow);
    }

    public static bool IsCodexDesktopRunning()
    {
        foreach (var proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    if (IsCodexDesktopUiProcessCached((uint)proc.Id))
                    {
                        return true;
                    }
                }
                catch
                {
                }
            }
        }

        return false;
    }

    public static SessionActivityCheck CheckRecentSessionActivity(
        string codexHome,
        TimeSpan activeThreshold)
    {
        var sessionsRoot = Path.Combine(codexHome, "sessions");
        if (!Directory.Exists(sessionsRoot))
        {
            return new SessionActivityCheck(false, null, null);
        }

        DateTime newestUtc = DateTime.MinValue;
        string? newestFile = null;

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
                try
                {
                    writeUtc = File.GetLastWriteTimeUtc(file);
                }
                catch
                {
                    continue;
                }

                if (writeUtc > newestUtc)
                {
                    newestUtc = writeUtc;
                    newestFile = Path.GetFileName(file);
                }
            }
        }
        catch
        {
            return new SessionActivityCheck(false, null, null);
        }

        if (newestUtc == DateTime.MinValue)
        {
            return new SessionActivityCheck(false, null, null);
        }

        var elapsed = DateTime.UtcNow - newestUtc;
        var seconds = Math.Max(0, elapsed.TotalSeconds);
        return new SessionActivityCheck(
            elapsed <= activeThreshold,
            seconds,
            newestFile);
    }

    public static async Task<DesktopActionOutcome> RestartOrLaunchCodexDesktopAsync(
        bool launchWhenNotRunning = false,
        Action? onAfterStoppedBeforeRelaunch = null)
    {
        ProcessKindCache.Clear();
        var uiPids = GetCodexDesktopProcessIds(includePackageHelpers: false);
        var pkgPids = GetCodexDesktopProcessIds(includePackageHelpers: true);
        var wasRunning = uiPids.Count > 0 || pkgPids.Count > 0;

        if (!wasRunning && !launchWhenNotRunning)
        {
            onAfterStoppedBeforeRelaunch?.Invoke();
            return new DesktopActionOutcome(
                Success: true,
                WasRunning: false,
                Launched: false,
                Message: "Codex 桌面端当前未运行，下次打开即按新模式生效。");
        }

        if (wasRunning)
        {
            foreach (var hwnd in FindTopLevelWindowsForProcesses(uiPids))
            {
                PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
            }

            // Fast graceful wait (max 850ms) for UI windows to close cleanly.
            var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(850);
            while (DateTime.UtcNow < deadline)
            {
                if (GetCodexDesktopProcessIds(includePackageHelpers: false).Count == 0)
                {
                    break;
                }

                await Task.Delay(50).ConfigureAwait(false);
            }

            // Immediately terminate any remaining OpenAI.Codex package processes (including cached codex.exe app-servers!).
            var remainingPids = GetCodexDesktopProcessIds(includePackageHelpers: true);
            foreach (var pid in remainingPids)
            {
                try
                {
                    if (!IsCodexDesktopPackageProcessUncached(pid))
                    {
                        continue;
                    }

                    using var proc = Process.GetProcessById((int)pid);
                    proc.Kill(entireProcessTree: false);
                }
                catch
                {
                }
            }

            var killDeadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(900);
            while (DateTime.UtcNow < killDeadline && GetCodexDesktopProcessIds(includePackageHelpers: true).Count > 0)
            {
                await Task.Delay(50).ConfigureAwait(false);
            }

            await Task.Delay(80).ConfigureAwait(false);
        }

        // Run DB / rollout synchronization right when all Codex processes are stopped (zero SQLite lock contention!).
        onAfterStoppedBeforeRelaunch?.Invoke();

        if (!wasRunning)
        {
            // Only helper was running, or launchWhenNotRunning == true
            if (!launchWhenNotRunning && uiPids.Count == 0)
            {
                return new DesktopActionOutcome(true, false, false, "已清理后台残留 Codex 服务进程。");
            }
        }

        if (!TryLaunchCodexDesktopApp(out var launchError))
        {
            return new DesktopActionOutcome(
                Success: false,
                WasRunning: wasRunning,
                Launched: false,
                Message: $"重新启动 Codex 桌面端失败：{launchError}");
        }

        return new DesktopActionOutcome(
            Success: true,
            WasRunning: wasRunning,
            Launched: true,
            Message: uiPids.Count > 0 ? "已重启 Codex 桌面端。" : "已启动 Codex 桌面端。");
    }

    public static Point CalculateBadgeLocation(
        CodexHostWindow host,
        Size badgeSize,
        SwitcherSettings settings)
    {
        var dpi = host.Dpi == 0 ? 96u : host.Dpi;
        int ScaleDip(double dip) => (int)Math.Round(dip * dpi / 96d, MidpointRounding.AwayFromZero);

        var visible = host.VisibleBounds;
        var work = host.WorkingArea;
        int x;
        int y;

        switch (settings.BadgeAnchor)
        {
            case BadgeAnchorCorner.TitleBarRight:
            {
                var captionLeft = host.CaptionButtonBounds?.Left
                    ?? (visible.Right - ScaleDip(138));
                var captionTop = host.CaptionButtonBounds?.Top ?? visible.Top;
                var captionHeight = host.CaptionButtonBounds is { Height: > 0 } cb
                    ? cb.Height
                    : ScaleDip(36);

                x = captionLeft - ScaleDip(settings.BadgeOffsetXDip) - badgeSize.Width;
                y = captionTop + ((captionHeight - badgeSize.Height) / 2) + ScaleDip(settings.BadgeOffsetYDip);
                break;
            }
            case BadgeAnchorCorner.TopLeft:
                x = visible.Left + ScaleDip(settings.BadgeOffsetXDip);
                y = visible.Top + ScaleDip(settings.BadgeOffsetYDip);
                break;
            case BadgeAnchorCorner.TopRight:
                x = visible.Right - ScaleDip(settings.BadgeOffsetXDip) - badgeSize.Width;
                y = visible.Top + ScaleDip(settings.BadgeOffsetYDip);
                break;
            case BadgeAnchorCorner.BottomRight:
                x = visible.Right - ScaleDip(settings.BadgeOffsetXDip) - badgeSize.Width;
                y = visible.Bottom - ScaleDip(settings.BadgeOffsetYDip) - badgeSize.Height;
                break;
            case BadgeAnchorCorner.BottomLeft:
                x = visible.Left + ScaleDip(settings.BadgeOffsetXDip);
                y = visible.Bottom - ScaleDip(settings.BadgeOffsetYDip) - badgeSize.Height;
                break;
            default:
                x = visible.Left + ScaleDip(180);
                y = visible.Top + ScaleDip(6);
                break;
        }

        var minX = Math.Max(work.Left, visible.Left + ScaleDip(8));
        var maxX = Math.Min(work.Right, visible.Right - ScaleDip(8)) - badgeSize.Width;
        var minY = Math.Max(work.Top, visible.Top + ScaleDip(2));
        var maxY = Math.Min(work.Bottom, visible.Bottom - ScaleDip(8)) - badgeSize.Height;

        if (maxX >= minX) x = Math.Clamp(x, minX, maxX);
        if (maxY >= minY) y = Math.Clamp(y, minY, maxY);

        return new Point(x, y);
    }

    public static void CaptureDraggedPlacement(
        CodexHostWindow host,
        Point badgeTopLeft,
        Size badgeSize,
        SwitcherSettings settings)
    {
        var dpi = host.Dpi == 0 ? 96u : host.Dpi;
        double ToDip(double px) => Math.Round(px * 96d / dpi, 1);

        var visible = host.VisibleBounds;
        var captionHeight = host.CaptionButtonBounds is { Height: > 0 } cb
            ? cb.Height
            : (int)Math.Round(36 * dpi / 96d);
        var captionTop = host.CaptionButtonBounds?.Top ?? visible.Top;

        if (badgeTopLeft.Y <= visible.Top + Math.Max(captionHeight + (int)(20 * dpi / 96d), (int)(56 * dpi / 96d)))
        {
            var captionLeft = host.CaptionButtonBounds?.Left
                ?? (visible.Right - (int)Math.Round(138 * dpi / 96d));
            var defaultCenterY = captionTop + ((captionHeight - badgeSize.Height) / 2.0);
            settings.BadgeAnchor = BadgeAnchorCorner.TitleBarRight;
            settings.BadgeOffsetXDip = Math.Max(-120, ToDip(captionLeft - (badgeTopLeft.X + badgeSize.Width)));
            settings.BadgeOffsetYDip = ToDip(badgeTopLeft.Y - defaultCenterY);
            return;
        }

        var centerX = badgeTopLeft.X + (badgeSize.Width / 2.0);
        var centerY = badgeTopLeft.Y + (badgeSize.Height / 2.0);
        var midX = visible.Left + (visible.Width / 2.0);
        var midY = visible.Top + (visible.Height / 2.0);

        if (centerY < midY)
        {
            if (centerX < midX)
            {
                settings.BadgeAnchor = BadgeAnchorCorner.TopLeft;
                settings.BadgeOffsetXDip = Math.Max(4, ToDip(badgeTopLeft.X - visible.Left));
                settings.BadgeOffsetYDip = Math.Max(4, ToDip(badgeTopLeft.Y - visible.Top));
            }
            else
            {
                settings.BadgeAnchor = BadgeAnchorCorner.TopRight;
                settings.BadgeOffsetXDip = Math.Max(4, ToDip(visible.Right - (badgeTopLeft.X + badgeSize.Width)));
                settings.BadgeOffsetYDip = Math.Max(4, ToDip(badgeTopLeft.Y - visible.Top));
            }
        }
        else
        {
            if (centerX < midX)
            {
                settings.BadgeAnchor = BadgeAnchorCorner.BottomLeft;
                settings.BadgeOffsetXDip = Math.Max(4, ToDip(badgeTopLeft.X - visible.Left));
                settings.BadgeOffsetYDip = Math.Max(4, ToDip(visible.Bottom - (badgeTopLeft.Y + badgeSize.Height)));
            }
            else
            {
                settings.BadgeAnchor = BadgeAnchorCorner.BottomRight;
                settings.BadgeOffsetXDip = Math.Max(4, ToDip(visible.Right - (badgeTopLeft.X + badgeSize.Width)));
                settings.BadgeOffsetYDip = Math.Max(4, ToDip(visible.Bottom - (badgeTopLeft.Y + badgeSize.Height)));
            }
        }
    }

    private static bool TryLaunchCodexDesktopApp(out string error)
    {
        error = string.Empty;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"shell:AppsFolder\\{DefaultCodexAumid}",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        var codexCli = CodexConfigService.FindCodexCliExecutable();
        if (codexCli is not null)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                };
                if (codexCli.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                {
                    psi.FileName = "cmd.exe";
                    psi.Arguments = $"/d /s /c \"\"{codexCli}\" app\"";
                }
                else
                {
                    psi.FileName = codexCli;
                    psi.ArgumentList.Add("app");
                }

                Process.Start(psi);
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }

        return false;
    }

    private static HashSet<uint> GetCodexDesktopProcessIds(bool includePackageHelpers)
    {
        var result = new HashSet<uint>();
        foreach (var proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    var pid = (uint)proc.Id;
                    if (includePackageHelpers
                        ? IsCodexDesktopPackageProcessUncached(pid)
                        : IsCodexDesktopUiProcessUncached(pid))
                    {
                        result.Add(pid);
                    }
                }
                catch
                {
                }
            }
        }

        return result;
    }

    private static List<IntPtr> FindTopLevelWindowsForProcesses(HashSet<uint> targetPids)
    {
        var handles = new List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
            {
                return true;
            }

            GetWindowThreadProcessId(hwnd, out var pid);
            if (targetPids.Contains(pid) && GetWindow(hwnd, GwOwner) == IntPtr.Zero)
            {
                handles.Add(hwnd);
            }

            return true;
        }, IntPtr.Zero);
        return handles;
    }

    private static IntPtr FindBestCodexMainWindow(uint processId)
    {
        IntPtr best = IntPtr.Zero;
        var bestArea = 0L;

        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != processId || !IsWindowVisible(hwnd) || GetWindow(hwnd, GwOwner) != IntPtr.Zero)
            {
                return true;
            }

            if (!GetWindowRect(hwnd, out var rect))
            {
                return true;
            }

            var r = rect.ToRectangle();
            var area = (long)Math.Max(0, r.Width) * Math.Max(0, r.Height);
            if (area > bestArea)
            {
                bestArea = area;
                best = hwnd;
            }

            return true;
        }, IntPtr.Zero);

        return best;
    }

    private static bool TryReadCodexWindow(IntPtr hwnd, out CodexHostWindow info)
    {
        info = null!;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
        {
            return false;
        }

        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || !IsCodexDesktopUiProcessCached(pid))
        {
            return false;
        }

        if (!GetWindowRect(hwnd, out var rawRect))
        {
            return false;
        }

        var windowBounds = rawRect.ToRectangle();
        var extendedBounds = DwmGetWindowAttribute(
            hwnd,
            DwmwaExtendedFrameBounds,
            out var extRect,
            Marshal.SizeOf<NativeRect>()) == 0
            ? extRect.ToRectangle()
            : windowBounds;

        if (extendedBounds.Width < 480 || extendedBounds.Height < 360)
        {
            return false;
        }

        Rectangle? captionButtons = null;
        if (DwmGetWindowAttribute(
                hwnd,
                DwmwaCaptionButtonBounds,
                out var capRect,
                Marshal.SizeOf<NativeRect>()) == 0)
        {
            var rel = capRect.ToRectangle();
            if (rel.Width > 0 && rel.Height > 0 && rel.Right <= windowBounds.Width && rel.Bottom <= windowBounds.Height)
            {
                captionButtons = new Rectangle(
                    windowBounds.X + rel.X,
                    windowBounds.Y + rel.Y,
                    rel.Width,
                    rel.Height);
            }
        }

        uint dpi = 96;
        try
        {
            var readDpi = GetDpiForWindow(hwnd);
            if (readDpi > 0)
            {
                dpi = readDpi;
            }
        }
        catch
        {
        }

        var workingArea = Screen.FromHandle(hwnd).WorkingArea;
        info = new CodexHostWindow(
            hwnd,
            pid,
            windowBounds,
            extendedBounds,
            captionButtons,
            workingArea,
            dpi);
        return true;
    }

    private static bool IsCodexDesktopUiProcessCached(uint processId)
    {
        var nowTick = Environment.TickCount64;
        if (ProcessKindCache.TryGetValue(processId, out var entry) && nowTick - entry.CachedTick < 4000)
        {
            return entry.IsUi;
        }

        if (ProcessKindCache.Count > 256)
        {
            ProcessKindCache.Clear();
        }

        var isUi = IsCodexDesktopUiProcessUncached(processId);
        var isPkg = isUi || IsCodexDesktopPackageProcessUncached(processId);
        ProcessKindCache[processId] = (nowTick, isUi, isPkg);
        return isUi;
    }

    private static bool IsCodexDesktopUiProcessUncached(uint processId)
    {
        var path = TryGetProcessImagePath(processId);
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var fileName = Path.GetFileName(path);
        if (path.Contains(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase))
        {
            return fileName.Equals("ChatGPT.exe", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("Codex.exe", StringComparison.OrdinalIgnoreCase);
        }

        if (fileName.Equals("Codex.exe", StringComparison.OrdinalIgnoreCase)
            && !path.Contains(@"\node_modules\", StringComparison.OrdinalIgnoreCase)
            && !path.Contains(@"\npm\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool IsCodexDesktopPackageProcessUncached(uint processId)
    {
        var path = TryGetProcessImagePath(processId);
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return path.Contains(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)
            || IsCodexDesktopUiProcessUncached(processId);
    }

    private static string? TryGetProcessImagePath(uint processId)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, bInheritHandle: false, processId);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var size = 2048u;
            var sb = new StringBuilder((int)size);
            return QueryFullProcessImageName(handle, 0, sb, ref size)
                ? sb.ToString()
                : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }
}
