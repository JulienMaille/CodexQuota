using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using CodexQuota.Diagnostics;
using CodexQuota.Interop;
using global::Interop.UIAutomationClient;

namespace CodexQuota.Services;

/// <summary>
/// Presses the send button of the running Codex desktop app via UI Automation, so a prompt the user
/// already typed gets submitted without stealing focus (the button is invoked, not clicked).
///
/// The host is an Electron/Chromium window whose accessibility tree is lazy: when the window sits in
/// the background the tree can collapse to just the top-level window + caption buttons (the Send
/// button only materializes once the window is foregrounded/realized, as seen with Inspect.exe).
/// There may also be several ChatGPT/codex processes with titled windows, so every candidate window
/// is enumerated, the exact "ChatGPT"/"Codex"-titled main window is tried first, and each window is
/// tried in turn. Only as a last resort — when no window yields Send and the tree looks collapsed
/// (a handful of caption-only buttons) — the best candidate is briefly restored/foregrounded once
/// (~800ms) to realize the tree, then the previous foreground window is restored. The fast path
/// never touches focus.
///
/// The exact control locators are app-version-dependent; set the environment variable
/// <c>CODEXQUOTA_DUMP_CODEX_UI=1</c> before launch to dump the Codex window's UI tree to the log so
/// the locator candidates below can be tightened.
/// </summary>
public sealed class CodexAppSender : ICodexAppSender
{
    // Process names that may host the Codex conversation (the desktop ChatGPT app 'ChatGPT', and the
    // 'codex' CLI, whose console window is filtered out by the visible-window + title requirement).
    private static readonly string[] ProcessNameCandidates = { "ChatGPT", "codex" };

    // Send-button locators, ranked: exact name match first, then automation-id/name fragment.
    // P1: the id fragment must not be the bare "send" substring (matches "sender", "sendgrid",
    // "transaction-send", hidden/disabled buttons). Fragments are matched on token boundaries.
    private static readonly string[] SendButtonNameCandidates = { "Send", "Send message", "Submit" };
    private static readonly string[] SendButtonIdFragments = { "send-button", "sendbutton", "send_message", "sendmessage", "composer-send", "prompt-send" };

    private const int ButtonNameCap = 20;
    private const int ForegroundRealizeDelayMs = 800;
    // Enter-key fallback timings: focus settle after SetFocus, key down→up hold, and the wait
    // before re-reading the composer to confirm the prompt was consumed.
    private const int EnterFocusSettleDelayMs = 200;
    private const int EnterKeyHoldMs = 50;
    private const int EnterVerifyDelayMs = 600;
    // P2: cap per-control text reads — the content-vs-empty decision only needs a prefix, and a
    // full GetText(-1) over a history Document can pull megabytes on every poll.
    private const int MaxInputTextChars = 4096;

    private readonly object _automationGate = new();
    private IUIAutomation? _automation;

    /// <summary>P2: the cached COM object is touched from the service thread and a
    /// <c>Task.Run</c> sender thread — serialize lazy-create/reset (cheap, small window).</summary>
    private IUIAutomation GetAutomation()
    {
        lock (_automationGate)
        {
            return _automation ??= new CUIAutomation();
        }
    }

    private void ResetAutomation()
    {
        lock (_automationGate)
        {
            _automation = null;
        }
    }

    public SendPromptResult TrySend(out string detail)
    {
        detail = string.Empty;
        try
        {
            var candidates = FindCandidateWindows();
            if (candidates.Count == 0)
            {
                detail = "no Codex desktop window found";
                return SendPromptResult.NoWindow;
            }

            _automation = GetAutomation();
            bool dumpTree = Environment.GetEnvironmentVariable("CODEXQUOTA_DUMP_CODEX_UI") == "1";

            bool sawEmptyPrompt = false;
            bool sawNonEmptyWindow = false;
            bool sawQuotaWall = false;
            IntPtr contentHwnd = IntPtr.Zero; // first window with typed content: Enter-fallback target
            string contentTitle = string.Empty;
            var perWindowDiagnostics = new List<string>(candidates.Count);
            IntPtr bestHwnd = IntPtr.Zero;
            string bestTitle = string.Empty;
            int bestButtonCount = int.MaxValue;
            List<string>? bestButtonNames = null;

            for (int i = 0; i < candidates.Count; i++)
            {
                var (hwnd, title) = candidates[i];
                var probe = ProbeOneWindow(hwnd, title, i, dumpTree: dumpTree && i == 0, includeInputState: false);
                perWindowDiagnostics.Add(probe.Diag);
                if (!probe.HasElement)
                    continue;
                sawQuotaWall |= probe.QuotaBlocked;

                // Never send an empty prompt: if we can see edit/document inputs and all of them are
                // blank, skip invoking from this window (but keep trying other windows that may hold
                // the real conversation with typed content). Total-unknown (null: no readable
                // composer content) blocks like empty — never sendable.
                if (probe.InputsEmpty != false)
                    sawEmptyPrompt = true;
                else
                {
                    sawNonEmptyWindow = true;
                    if (contentHwnd == IntPtr.Zero)
                    {
                        contentHwnd = hwnd;
                        contentTitle = title;
                    }
                }

                // P2: prefer the exact-title (i==0, post-rank) window for the collapsed-tree retry;
                // the fewest-buttons heuristic only applies to the retry path and must not prefer a
                // small dialog over the main window when counts tie or the tree is collapsed.
                if (i == 0 || probe.TotalButtons < bestButtonCount)
                {
                    bestHwnd = hwnd;
                    bestTitle = title;
                    bestButtonCount = probe.TotalButtons;
                    bestButtonNames = probe.ButtonNames;
                }

                if (probe.InputsEmpty != false)
                    continue; // empty or unreadable input on this window: never invoke here, try the next window.

                var sendCandidates = probe.SendCandidates.Count > 0
                    ? probe.SendCandidates
                    : (probe.Button is not null ? new List<IUIAutomationElement> { probe.Button } : new List<IUIAutomationElement>());
                if (sendCandidates.Count > 0)
                {
                    // P1: one disabled pick must not veto the window — a disabled decoy (menu/popover)
                    // can shadow the real composer Send. Iterate rank-ordered candidates; only invoke
                    // enabled, on-screen buttons. Extra diag lines are capped to a single aggregate
                    // note per window. Each window's probe+invoke is isolated: a COMException from
                    // Invoke (e.g. UIA_E_ELEMENTNOTENABLED 0x80040200 when Chromium disables the
                    // button between probe and invoke) must not abort remaining windows.
                    int notActionable = 0;
                    string firstSkippedName = string.Empty;
                    string firstSkipReason = string.Empty;
                    int noInvoke = 0;
                    string firstNoInvokeName = string.Empty;
                    bool windowDone = false;
                    foreach (var candidate in sendCandidates)
                    {
                        string buttonName = SafeName(candidate);
                        try
                        {
                            // Re-validate immediately before GetCurrentPattern (TOCTOU: the
                            // Chromium tree can disable the button between ProbeOneWindow and here).
                            if (!IsActionable(candidate, out string skipReason))
                            {
                                if (notActionable == 0)
                                {
                                    firstSkippedName = buttonName;
                                    firstSkipReason = skipReason;
                                }
                                notActionable++;
                                continue; // try the next same-name candidate in this window.
                            }

                            if (candidate.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) is not IUIAutomationInvokePattern invoke)
                            {
                                if (noInvoke == 0)
                                    firstNoInvokeName = buttonName;
                                noInvoke++;
                                continue; // try the next candidate in this window.
                            }

                            invoke.Invoke();
                            Log.Information("Codex auto-send: send button invoked");
                            return SendPromptResult.Sent;
                        }
                        catch (COMException invokeEx)
                        {
                            string hr = $"0x{(uint)invokeEx.HResult:X8}";
                            perWindowDiagnostics.Add($"win{i} hwnd=0x{hwnd.ToInt64():X} title='{title}' skip: send button '{buttonName}' invoke failed: {hr} {invokeEx.Message}");
                            Log.Warning(invokeEx, $"Codex auto-send: invoke failed on window '{title}' (hwnd=0x{hwnd.ToInt64():X}) button '{buttonName}' hr={hr}");
                            windowDone = true;
                            break; // invoke failure stays per-window isolated: next window.
                        }
                        catch (Exception invokeEx)
                        {
                            perWindowDiagnostics.Add($"win{i} hwnd=0x{hwnd.ToInt64():X} title='{title}' skip: send button '{buttonName}' invoke failed: {invokeEx.Message}");
                            Log.Warning(invokeEx, $"Codex auto-send: invoke failed on window '{title}' (hwnd=0x{hwnd.ToInt64():X}) button '{buttonName}'");
                            windowDone = true;
                            break; // next window.
                        }
                    }

                    if (windowDone)
                        continue;
                    if (notActionable > 0 && notActionable == sendCandidates.Count)
                        perWindowDiagnostics.Add($"win{i} hwnd=0x{hwnd.ToInt64():X} title='{title}' skip: all {sendCandidates.Count} send candidates not actionable (first: '{firstSkippedName}' {firstSkipReason})");
                    else if (notActionable > 0 || noInvoke > 0)
                        perWindowDiagnostics.Add($"win{i} hwnd=0x{hwnd.ToInt64():X} title='{title}' skip: {notActionable + noInvoke} of {sendCandidates.Count} send candidates skipped (not actionable: {notActionable}{(notActionable > 0 ? $" first: '{firstSkippedName}' {firstSkipReason}" : string.Empty)}; no Invoke: {noInvoke}{(noInvoke > 0 ? $" first: '{firstNoInvokeName}'" : string.Empty)})");
                    continue;
                }
            }

            // Collapsed-tree fallback (once): the Chromium a11y tree stays collapsed while the window
            // is in the background (only caption buttons visible). Briefly restore/foreground the
            // exact-title main window (i==0 post-rank) once to realize the tree, then restore the
            // previous foreground. Never steals focus on the fast path above — only here. The
            // fewest-buttons tracking above is only a tiebreak signal for this retry path; the
            // exact-title window stays preferred when counts tie or the tree is collapsed.
            string retryNote = string.Empty;
            bool retrySawContent = false;
            if (bestHwnd != IntPtr.Zero && TreeLooksCollapsed(bestButtonNames))
            {
                retryNote = RetryWithForegroundRealization(bestHwnd, bestTitle, dumpTree, out var retryResult, out var retryDetail, out retrySawContent, out bool retryQuotaBlocked);
                sawQuotaWall |= retryQuotaBlocked;
                if (retryResult == SendPromptResult.Sent)
                    return SendPromptResult.Sent;
                if (retryResult == SendPromptResult.EmptyPrompt)
                {
                    detail = retryDetail;
                    return SendPromptResult.EmptyPrompt;
                }
                if (retryResult == SendPromptResult.Failed)
                {
                    detail = retryDetail;
                    return SendPromptResult.Failed;
                }
                // ButtonNotFound after retry falls through to the aggregate detail below.

                // The collapsed tree hid the inputs from the fast-path probe; the retry just read
                // typed content after realizing it — that window becomes the Enter-fallback target
                // and must not hit the all-empty check below.
                if (retrySawContent && contentHwnd == IntPtr.Zero)
                {
                    sawNonEmptyWindow = true;
                    contentHwnd = bestHwnd;
                    contentTitle = bestTitle;
                }
            }

            // Enter-key fallback (last resort): a window holds a typed prompt but no Send button
            // could be invoked — disabled by stale client state (the observed lingering
            // out-of-credits banner after the quota already reset), Invoke-less, or the locator
            // found nothing. Mirrors the collapsed-tree retry's single foreground steal, but
            // verifies focus sits on a composer control of the target process before injecting a
            // key, and re-reads the composer afterwards to confirm the prompt was consumed.
            string enterNote = string.Empty;
            if (contentHwnd != IntPtr.Zero)
            {
                enterNote = EnterKeyFallback(contentHwnd, contentTitle, out var enterResult, out var enterDetail);
                if (enterResult == SendPromptResult.Sent)
                    return SendPromptResult.Sent;
                if (enterResult == SendPromptResult.EmptyPrompt)
                {
                    detail = enterDetail;
                    return SendPromptResult.EmptyPrompt;
                }
                // ButtonNotFound (focus verification failed, Enter rejected, …) stays retryable
                // and falls through to the aggregate detail below.
            }

            if (sawEmptyPrompt && !sawNonEmptyWindow)
            {
                // Single-window-compatible semantics: every probed window with readable inputs was
                // empty and no window showed typed content, so report EmptyPrompt, not ButtonNotFound.
                detail = "chat input is empty";
                return SendPromptResult.EmptyPrompt;
            }

            if (sawQuotaWall)
            {
                // The new Codex client disables Send behind an out-of-credits/usage wall. That is a
                // real, self-clearing block (quota reset) — not a locator regression — so it gets
                // its own outcome and stays retryable instead of reading as "button not found".
                detail = $"send disabled: Codex is out of credits / usage (windows={candidates.Count}; {string.Join("; ", perWindowDiagnostics)}{retryNote}{enterNote})";
                return SendPromptResult.QuotaBlocked;
            }

            detail = $"send button not found in Codex UI tree (windows={candidates.Count}; {string.Join("; ", perWindowDiagnostics)}{retryNote}{enterNote})";
            return SendPromptResult.ButtonNotFound;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Codex auto-send failed");
            detail = ex.Message;
            ResetAutomation();
            return SendPromptResult.Failed;
        }
    }

    /// <summary>
    /// Multi-chat send: with <paramref name="allChats"/> set, sweeps every sidebar chat (see
    /// <see cref="SweepAllChats"/>); otherwise delegates to the single-chat <see cref="TrySend"/>.
    /// </summary>
    public SendPromptResult TrySendAll(bool allChats, out string detail, out int sentCount, out int skippedEmptyCount, out int failedCount)
    {
        if (!allChats)
        {
            var single = TrySend(out detail);
            sentCount = single == SendPromptResult.Sent ? 1 : 0;
            skippedEmptyCount = single == SendPromptResult.EmptyPrompt ? 1 : 0;
            failedCount = single is SendPromptResult.Failed or SendPromptResult.ButtonNotFound ? 1 : 0;
            return single;
        }

        return SweepAllChats(dryRun: false, maxChats: int.MaxValue, onlyNames: null, out detail, out sentCount, out skippedEmptyCount, out failedCount, out _);
    }

    /// <summary>Dry-run diagnostic (CODEXQUOTA_PROBE_ALL_CHATS): sweeps sidebar chats switching to
    /// each and reading its composer, but NEVER invokes Send. Value is either a count limit
    /// ("5") or "names:Title A,Title B" to sweep only those exact chat titles. Logs per-chat
    /// draft lengths (counts only, never draft content) and restores the originally open chat.</summary>
    public static void ProbeAllChatsOnce(string raw)
    {
        try
        {
            int limit = int.MaxValue;
            HashSet<string>? onlyNames = null;
            if (raw.StartsWith("names:", StringComparison.Ordinal))
            {
                onlyNames = new HashSet<string>(
                    raw["names:".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    StringComparer.Ordinal);
                if (onlyNames.Count == 0)
                {
                    Log.Warning("Multi-chat probe: names: filter is empty, aborting");
                    return;
                }
            }
            else if (int.TryParse(raw, out int parsed) && parsed > 0)
            {
                limit = parsed;
            }
            else
            {
                limit = 5;
            }

            var sender = new CodexAppSender();
            var result = sender.SweepAllChats(dryRun: true, maxChats: limit, onlyNames: onlyNames, out string detail, out int sent, out int skipped, out int failed, out int withDraft);
            Log.Information($"Multi-chat probe (dry-run): result={result} sent={sent} withDraft={withDraft} empty={skipped} failed={failed} ({detail})");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Multi-chat probe failed");
        }
    }

    /// <summary>Parses one <c>thread/list</c> response page: id/name/preview/updatedAt per thread
    /// plus the next cursor. Tolerant of malformed payloads (empty result).</summary>
    internal static (List<(string Id, string? Name, string? Preview, double UpdatedAt)> Threads, string? NextCursor) ParseThreadListResponse(string responseJson)
    {
        var threads = new List<(string Id, string? Name, string? Preview, double UpdatedAt)>();
        try
        {
            using var doc = JsonDocument.Parse(responseJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("result", out var result)
                || result.ValueKind != JsonValueKind.Object)
            {
                return (threads, null);
            }

            string? nextCursor = result.TryGetProperty("nextCursor", out var cursorEl) && cursorEl.ValueKind == JsonValueKind.String
                ? cursorEl.GetString()
                : null;
            if (result.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in data.EnumerateArray())
                {
                    if (t.ValueKind != JsonValueKind.Object
                        || !t.TryGetProperty("id", out var idEl)
                        || idEl.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }
                    string? id = idEl.GetString();
                    if (string.IsNullOrWhiteSpace(id))
                        continue;
                    string? name = t.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() : null;
                    string? preview = t.TryGetProperty("preview", out var previewEl) && previewEl.ValueKind == JsonValueKind.String ? previewEl.GetString() : null;
                    double updatedAt = t.TryGetProperty("updatedAt", out var updatedEl) && updatedEl.ValueKind == JsonValueKind.Number && updatedEl.TryGetDouble(out double parsed) ? parsed : 0;
                    threads.Add((id, name, preview, updatedAt));
                }
            }
            return (threads, nextCursor);
        }
        catch (JsonException)
        {
            return (threads, null);
        }
    }

    private static void KeepLatestThreadId(
        Dictionary<string, (string Id, double UpdatedAt)> map,
        Dictionary<string, HashSet<string>> idsByKey,
        string key, string id, double updatedAt)
    {
        if (!map.TryGetValue(key, out var current) || updatedAt >= current.UpdatedAt)
            map[key] = (id, updatedAt);
        if (!idsByKey.TryGetValue(key, out var ids))
        {
            ids = new HashSet<string>(StringComparer.Ordinal);
            idsByKey[key] = ids;
        }
        ids.Add(id);
    }

    // Ambiguous keys (one title/preview shared by several threads) are excluded: resolving them
    // by latest-wins could navigate to the wrong chat and send a prompt there. Callers fall back
    // to UI activation for excluded titles, which acts on the exact sidebar row.
    private static Dictionary<string, string> FreezeThreadIdMap(
        Dictionary<string, (string Id, double UpdatedAt)> best,
        Dictionary<string, HashSet<string>> idsByKey)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in best)
        {
            if (idsByKey.TryGetValue(kv.Key, out var ids) && ids.Count == 1)
                map[kv.Key] = kv.Value.Id;
        }
        return map;
    }

    /// <summary>Builds exact-name and preview maps from <c>thread/list</c> entries. Titles or
    /// previews shared by multiple threads are ambiguous and excluded (never guessed).</summary>
    internal static (Dictionary<string, string> ByName, Dictionary<string, string> ByPreview) BuildThreadNameMap(
        IEnumerable<(string Id, string? Name, string? Preview, double UpdatedAt)> threads)
    {
        var bestByName = new Dictionary<string, (string Id, double UpdatedAt)>(StringComparer.Ordinal);
        var bestByPreview = new Dictionary<string, (string Id, double UpdatedAt)>(StringComparer.Ordinal);
        var idsByName = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var idsByPreview = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var t in threads)
        {
            if (!string.IsNullOrWhiteSpace(t.Name))
                KeepLatestThreadId(bestByName, idsByName, t.Name, t.Id, t.UpdatedAt);
            if (!string.IsNullOrWhiteSpace(t.Preview))
                KeepLatestThreadId(bestByPreview, idsByPreview, t.Preview, t.Id, t.UpdatedAt);
        }

        return (FreezeThreadIdMap(bestByName, idsByName), FreezeThreadIdMap(bestByPreview, idsByPreview));
    }

    private static class SqliteNative
    {
        [DllImport("winsqlite3.dll")]
        public static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr zvfs);

        [DllImport("winsqlite3.dll")]
        public static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, IntPtr tail);

        [DllImport("winsqlite3.dll")]
        public static extern int sqlite3_step(IntPtr stmt);

        [DllImport("winsqlite3.dll")]
        public static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);

        [DllImport("winsqlite3.dll")]
        public static extern double sqlite3_column_double(IntPtr stmt, int col);

        [DllImport("winsqlite3.dll")]
        public static extern int sqlite3_finalize(IntPtr stmt);

        [DllImport("winsqlite3.dll")]
        public static extern int sqlite3_close(IntPtr db);
    }

    internal static Dictionary<string, string> BuildCatalogMap(
        IEnumerable<(string? Title, string? ThreadId, double UpdatedAt)> rows)
    {
        var best = new Dictionary<string, (string Id, double UpdatedAt)>(StringComparer.Ordinal);
        var idsByTitle = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (title, threadId, updatedAt) in rows)
        {
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(threadId))
                continue;
            KeepLatestThreadId(best, idsByTitle, title, threadId, updatedAt);
        }

        return FreezeThreadIdMap(best, idsByTitle);
    }

    /// <summary>Maps sidebar titles to thread UUIDs from the desktop app's local thread catalog
    /// (<c>~/.codex/sqlite/codex.db</c>: <c>local_thread_catalog</c> display_title -> thread_id,
    /// read-only via the inbox winsqlite3). This covers desktop threads that the CLI app-server's
    /// <c>thread/list</c> does not return. Empty on any failure.</summary>
    private static Dictionary<string, string> LoadThreadIdsFromCatalog()
    {
        var empty = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            string codexHome = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } configured
                ? configured
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            string dbPath = Path.Combine(codexHome, "sqlite", "codex.db");
            if (!File.Exists(dbPath))
            {
                Log.Warning($"Multi-chat: thread catalog not found at {dbPath}");
                return empty;
            }

            var rows = new List<(string? Title, string? ThreadId, double UpdatedAt)>();
            IntPtr db = IntPtr.Zero;
            IntPtr stmt = IntPtr.Zero;
            try
            {
                int openRc = SqliteNative.sqlite3_open_v2(Encoding.UTF8.GetBytes(dbPath + "\0"), out db, 0x00000001, IntPtr.Zero);
                if (openRc != 0 || db == IntPtr.Zero)
                {
                    Log.Warning($"Multi-chat: could not open thread catalog (sqlite rc={openRc})");
                    return empty;
                }

                byte[] sql = Encoding.UTF8.GetBytes(
                    "SELECT display_title, thread_id, source_updated_at FROM local_thread_catalog WHERE display_title IS NOT NULL\0");
                int prepareRc = SqliteNative.sqlite3_prepare_v2(db, sql, sql.Length, out stmt, IntPtr.Zero);
                if (prepareRc != 0 || stmt == IntPtr.Zero)
                {
                    Log.Warning($"Multi-chat: thread catalog query failed (sqlite rc={prepareRc})");
                    return empty;
                }

                while (SqliteNative.sqlite3_step(stmt) == 100)
                {
                    IntPtr titlePtr = SqliteNative.sqlite3_column_text(stmt, 0);
                    IntPtr idPtr = SqliteNative.sqlite3_column_text(stmt, 1);
                    string? title = titlePtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(titlePtr) : null;
                    string? threadId = idPtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(idPtr) : null;
                    double updatedAt = SqliteNative.sqlite3_column_double(stmt, 2);
                    rows.Add((title, threadId, updatedAt));
                }
            }
            finally
            {
                if (stmt != IntPtr.Zero) SqliteNative.sqlite3_finalize(stmt);
                if (db != IntPtr.Zero) SqliteNative.sqlite3_close(db);
            }

            var map = BuildCatalogMap(rows);
            Log.Information($"Multi-chat: thread catalog mapped {map.Count} titles");
            return map;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Multi-chat: thread catalog load failed");
            return empty;
        }
    }

    /// <summary>Maps sidebar titles to thread UUIDs via a spawned app-server <c>thread/list</c>
    /// (the discovery Schedex/Codex Queue use). Empty maps on any failure — callers fall back to
    /// UI activation per chat. Spawns one <c>codex app-server --listen stdio://</c> process and
    /// paginates with the cursor, mirroring Schedex's client (initialize + notifications).</summary>
    private static (Dictionary<string, string> ByName, Dictionary<string, string> ByPreview) LoadThreadIdsViaAppServer()
    {
        var empty = (new Dictionary<string, string>(StringComparer.Ordinal), new Dictionary<string, string>(StringComparer.Ordinal));
        string? executable = CodexCliPromptSender.ResolveExecutable();
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
        {
            Log.Warning("Multi-chat: codex executable not found for thread/list mapping");
            return empty;
        }

        Process? process = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            string[] serverArgs = { "app-server", "--listen", "stdio://" };
            if (Path.GetExtension(executable).Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                || Path.GetExtension(executable).Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } comSpec ? comSpec : "cmd.exe";
                startInfo.Arguments = $"/d /s /c \"\"{executable}\" {CodexCliPromptSender.JoinQuoted(serverArgs)}\"";
            }
            else
            {
                startInfo.FileName = executable;
                foreach (string a in serverArgs)
                    startInfo.ArgumentList.Add(a);
            }

            process = Process.Start(startInfo);
            if (process is null)
                return empty;

            var lines = new BlockingCollection<string>();
            var reader = new Thread(() =>
            {
                try
                {
                    string? line;
                    while ((line = process.StandardOutput.ReadLine()) is not null)
                        lines.Add(line);
                }
                catch { /* process exiting */ }
                finally { lines.CompleteAdding(); }
            })
            { IsBackground = true, Name = "CodexAppServerReader" };
            reader.Start();
            var stderrReader = new Thread(() =>
            {
                try { while (process.StandardError.ReadLine() is not null) { } }
                catch { /* process exiting */ }
            })
            { IsBackground = true };
            stderrReader.Start();

            int nextId = 0;
            string? SendAndWait(string method, string paramsJson, int timeoutMs)
            {
                int id = ++nextId;
                process.StandardInput.WriteLine($"{{\"id\":{id},\"method\":\"{method}\",\"params\":{paramsJson}}}");
                process.StandardInput.Flush();
                var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
                while (DateTime.UtcNow < deadline)
                {
                    int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (remaining <= 0 || !lines.TryTake(out string? line, remaining))
                        return null;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object
                            && doc.RootElement.TryGetProperty("id", out var idEl)
                            && idEl.ValueKind == JsonValueKind.Number
                            && idEl.GetInt32() == id)
                        {
                            return line;
                        }
                    }
                    catch (JsonException) { /* keep waiting for our id */ }
                }
                return null;
            }

            string? initResponse = SendAndWait("initialize",
                """{"clientInfo":{"name":"codexquota","title":"CodexQuota","version":"1"},"capabilities":{"experimentalApi":true}}""",
                15000);
            if (initResponse is null)
            {
                Log.Warning("Multi-chat: app-server initialize timed out");
                return empty;
            }
            process.StandardInput.WriteLine("{\"method\":\"initialized\"}");
            process.StandardInput.Flush();

            var allThreads = new List<(string Id, string? Name, string? Preview, double UpdatedAt)>();
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            for (int page = 0; page < 20; page++)
            {
                string paramsJson = cursor is null
                    ? """{"limit":50,"archived":false,"sortKey":"recency_at","sortDirection":"desc"}"""
                    : $"{{\"limit\":50,\"archived\":false,\"sortKey\":\"recency_at\",\"sortDirection\":\"desc\",\"cursor\":{JsonSerializer.Serialize(cursor)}}}";
                string? responseLine = SendAndWait("thread/list", paramsJson, 15000);
                if (responseLine is null)
                    break;
                var (threads, nextCursor) = ParseThreadListResponse(responseLine);
                allThreads.AddRange(threads);
                if (string.IsNullOrEmpty(nextCursor) || !seenCursors.Add(nextCursor))
                    break;
                cursor = nextCursor;
            }

            var maps = BuildThreadNameMap(allThreads);
            Log.Information($"Multi-chat: app-server thread/list mapped {maps.ByName.Count} named threads ({maps.ByPreview.Count} previews)");
            return maps;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Multi-chat: app-server thread/list mapping failed");
            return empty;
        }
        finally
        {
            try { process?.StandardInput.Close(); } catch { /* best effort */ }
            if (process is not null)
            {
                try
                {
                    if (!process.WaitForExit(3000))
                        process.Kill(entireProcessTree: true);
                }
                catch { /* best effort */ }
                process.Dispose();
            }
        }
    }

    /// <summary>Navigates the desktop app to a thread via its <c>codex://threads/&lt;uuid&gt;</c>
    /// deeplink (the same link Schedex extracts from the clipboard). No mouse, no UIA activation.</summary>
    private static bool TryNavigateViaDeeplink(string threadId)
    {
        if (!Guid.TryParse(threadId, out _))
        {
            Log.Warning($"Multi-chat: ignoring deeplink for non-UUID thread id '{threadId}'");
            return false;
        }

        try
        {
            using var started = Process.Start(new ProcessStartInfo($"codex://threads/{threadId}") { UseShellExecute = true });
            return started is not null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, $"Multi-chat: deeplink navigation failed for thread {threadId}");
            return false;
        }
    }

    /// <summary>Runs the sweep on a dedicated STA thread when the caller is not already on one:
    /// focus-dependent activation (SetFocus/LegacyIAccessible) needs a thread with an input queue,
    /// and threadpool threads cannot foreground the Codex window. Joins before returning.</summary>
    private SendPromptResult SweepAllChats(bool dryRun, int maxChats, HashSet<string>? onlyNames, out string detail, out int sentCount, out int skippedEmptyCount, out int failedCount, out int withDraftCount)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return SweepAllChatsCore(dryRun, maxChats, onlyNames, out detail, out sentCount, out skippedEmptyCount, out failedCount, out withDraftCount);
        }

        SendPromptResult result = SendPromptResult.Failed;
        string threadDetail = string.Empty;
        int sent = 0, skipped = 0, failed = 0, withDraft = 0;
        Exception? threadError = null;
        var sweepThread = new Thread(() =>
        {
            try
            {
                result = SweepAllChatsCore(dryRun, maxChats, onlyNames, out threadDetail, out sent, out skipped, out failed, out withDraft);
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "CodexMultiChatSweep",
        };
        _ = sweepThread.TrySetApartmentState(ApartmentState.STA);
        sweepThread.Start();
        sweepThread.Join();
        detail = threadDetail;
        sentCount = sent;
        skippedEmptyCount = skipped;
        failedCount = failed;
        withDraftCount = withDraft;
        if (threadError is not null)
            throw threadError;
        return result;
    }

    /// <summary>
    /// Sweeps sidebar chats in the best Codex window: expands "Show more" rows, then per chat
    /// scrolls it into view if needed, switches via focus + ExpandCollapse/LegacyIAccessible (no mouse clicks),
    /// verifies the switch by exact header-title match, reads the composer, and (unless dry-run)
    /// invokes Send and confirms the composer cleared. Already-sent chats read empty on a retry
    /// sweep, so re-running only retries the failures. Restores the originally open chat and the
    /// previous foreground window. Collapsed project sections are not expanded (their chats are
    /// counted in the detail's chats= total only when present in the tree).
    /// </summary>
    private SendPromptResult SweepAllChatsCore(bool dryRun, int maxChats, HashSet<string>? onlyNames, out string detail, out int sentCount, out int skippedEmptyCount, out int failedCount, out int withDraftCount)
    {
        detail = string.Empty;
        sentCount = 0;
        skippedEmptyCount = 0;
        failedCount = 0;
        withDraftCount = 0;
        try
        {
            var candidates = FindCandidateWindows();
            if (candidates.Count == 0)
            {
                detail = "no Codex desktop window found";
                return SendPromptResult.NoWindow;
            }

            _automation = GetAutomation();
            IntPtr hwnd = IntPtr.Zero;
            string title = string.Empty;
            for (int i = 0; i < candidates.Count; i++)
            {
                var probe = ProbeOneWindow(candidates[i].Hwnd, candidates[i].Title, i, dumpTree: false, includeInputState: false);
                if (probe.HasElement)
                {
                    hwnd = candidates[i].Hwnd;
                    title = candidates[i].Title;
                    break;
                }
            }

            if (hwnd == IntPtr.Zero)
            {
                detail = "no Codex desktop window with automation element";
                failedCount++;
                return SendPromptResult.Failed;
            }

            IntPtr prevForeground = IntPtr.Zero;
            bool wasIconic = false;
            try { prevForeground = User32.GetForegroundWindow(); } catch { /* best effort */ }
            try
            {
                try
                {
                    wasIconic = User32.IsIconic(hwnd);
                    if (wasIconic)
                        User32.ShowWindow(hwnd, User32.SW_RESTORE);
                }
                catch { /* best effort */ }

                // Switching chats needs keyboard focus inside the window, so foreground once for
                // the sweep (and realize a collapsed Chromium tree), then restore afterwards.
                BringToFront(hwnd);
                Thread.Sleep(ForegroundRealizeDelayMs);
                Log.Information($"Multi-chat: Codex window foreground={User32.GetForegroundWindow() == hwnd}");

                // No foreground gate: deeplink navigation, composer reads and Send invocation all
                // work with the window in the background (proven live). Only the Legacy/Enter
                // activation fallbacks need foreground, and they are gated per activation.

                var root = GetAutomation().ElementFromHandle(hwnd);
                if (root is null)
                {
                    detail = "no automation element for Codex window";
                    failedCount++;
                    return SendPromptResult.Failed;
                }

                ExpandShowMoreRows(root, hwnd);
                var rows = FindChatRows(root);
                if (rows.Count == 0)
                {
                    detail = "no sidebar chats found";
                    return SendPromptResult.ButtonNotFound;
                }

                string[] names = rows.Select(r => r.Name)
                    .Where(n => onlyNames is null || onlyNames.Contains(n))
                    .Take(maxChats)
                    .ToArray();
                if (onlyNames is not null && names.Length == 0)
                {
                    Log.Warning($"Multi-chat probe: name filter matched no sidebar chats ({string.Join(", ", onlyNames)})");
                }
                var nameSet = new HashSet<string>(rows.Select(r => r.Name), StringComparer.Ordinal);
                int sidebarRight = rows.Max(r => r.Item.CurrentBoundingRectangle.right);
                var threadIdsByName = LoadThreadIdsFromCatalog();
                Dictionary<string, string> threadIdsByPreview;
                if (names.Any(n => !threadIdsByName.ContainsKey(n)))
                {
                    var (srvByName, srvByPreview) = LoadThreadIdsViaAppServer();
                    foreach (var kv in srvByName)
                    {
                        if (!threadIdsByName.ContainsKey(kv.Key))
                            threadIdsByName[kv.Key] = kv.Value;
                    }
                    threadIdsByPreview = srvByPreview;
                }
                else
                {
                    threadIdsByPreview = new Dictionary<string, string>(StringComparer.Ordinal);
                }

                string? ResolveThreadId(string chatName)
                {
                    if (threadIdsByName.TryGetValue(chatName, out string? byName))
                        return byName;
                    foreach (var kv in threadIdsByPreview)
                    {
                        if (kv.Key.StartsWith(chatName, StringComparison.Ordinal) || chatName.StartsWith(kv.Key, StringComparison.Ordinal))
                            return kv.Value;
                    }
                    return null;
                }

                string? originalTitle = DetectCurrentChatTitle(root, nameSet, sidebarRight);
                string currentTitle = originalTitle ?? string.Empty;
                Log.Information($"Multi-chat {(dryRun ? "probe" : "sweep")}: window '{title}' chats={rows.Count} sweeping={names.Length} current='{originalTitle ?? "?"}' dryRun={dryRun}");

                foreach (string name in names)
                {
                    try
                    {
                        bool switchedThisChat = false;
                        if (name != currentTitle)
                        {
                            bool confirmed = false;
                            string? threadId = ResolveThreadId(name);
                            if (threadId is not null && TryNavigateViaDeeplink(threadId))
                            {
                                confirmed = WaitForHeaderTitle(root, name, sidebarRight, TimeSpan.FromSeconds(15));
                                if (confirmed)
                                    Log.Information($"Multi-chat: navigated via deeplink to '{name}'");
                            }
                            if (!confirmed)
                            {
                                var row = FindChatRow(root, name);
                                if (row is null) { failedCount++; continue; }
                                ScrollIntoViewIfNeeded(row.Value.Item);
                                row = FindChatRow(root, name);
                                if (row is null) { failedCount++; continue; }
                                if (!ActivateChatRow(row.Value.Button, row.Value.Item, hwnd))
                                {
                                    failedCount++;
                                    Log.Warning($"Multi-chat: switch activation failed for '{name}'");
                                    continue;
                                }
                                // Switches to heavy threads can take far longer than a few seconds to
                                // render. An unconfirmed switch may still be pending navigation, so
                                // abort the sweep instead of queueing another activation on top of it.
                                if (!WaitForHeaderTitle(root, name, sidebarRight, TimeSpan.FromSeconds(30)))
                                {
                                    failedCount++;
                                    Log.Warning($"Multi-chat: header did not change to '{name}' within 30s; aborting sweep (never sends in the wrong chat, never queues another switch)");
                                    break;
                                }
                            }
                            currentTitle = name;
                            switchedThisChat = true;
                        }

                        int draftLen = ComposerDraftLength(root);
                        if (switchedThisChat)
                        {
                            // The composer can still show the previous chat's draft while the new
                            // thread renders: poll until the trimmed length stops changing.
                            for (int attempt = 0; attempt < 12; attempt++)
                            {
                                Thread.Sleep(500);
                                int nextLen = ComposerDraftLength(root);
                                if (nextLen == draftLen)
                                    break;
                                draftLen = nextLen;
                            }
                        }
                        if (draftLen == 0) { skippedEmptyCount++; continue; }
                        if (draftLen < 0) { failedCount++; continue; }
                        withDraftCount++;

                        if (dryRun)
                        {
                            Log.Information($"Multi-chat probe: '{name}' draftTrimmedChars={draftLen} (not sent)");
                            continue;
                        }

                        if (!TryInvokeSend(root, out string sendFail))
                        {
                            failedCount++;
                            Log.Warning($"Multi-chat: send failed in '{name}': {sendFail}");
                            continue;
                        }

                        if (WaitForComposerEmpty(root, TimeSpan.FromSeconds(3)))
                        {
                            sentCount++;
                            Log.Information($"Codex auto-send: prompt sent in '{name}'");
                        }
                        else
                        {
                            failedCount++;
                            Log.Warning($"Multi-chat: composer did not clear after send in '{name}'");
                        }
                    }
                    catch (Exception ex)
                    {
                        failedCount++;
                        Log.Warning(ex, $"Multi-chat per-chat failure '{name}'");
                    }
                }

                if (originalTitle is not null && originalTitle != currentTitle)
                {
                    try
                    {
                        bool restored = false;
                        string? originalThreadId = ResolveThreadId(originalTitle);
                        if (originalThreadId is not null && TryNavigateViaDeeplink(originalThreadId))
                        {
                            restored = WaitForHeaderTitle(root, originalTitle, sidebarRight, TimeSpan.FromSeconds(15));
                        }
                        if (!restored)
                        {
                            var row = FindChatRow(root, originalTitle);
                            if (row is not null)
                            {
                                ScrollIntoViewIfNeeded(row.Value.Item);
                                row = FindChatRow(root, originalTitle);
                                if (row is not null
                                    && ActivateChatRow(row.Value.Button, row.Value.Item, hwnd))
                                {
                                    WaitForHeaderTitle(root, originalTitle, sidebarRight, TimeSpan.FromSeconds(30));
                                }
                            }
                        }
                    }
                    catch { /* best effort restore */ }
                }

                detail = $"chats={rows.Count} sweeping={names.Length} sent={sentCount} withDraft={withDraftCount} empty={skippedEmptyCount} failed={failedCount} dryRun={dryRun}";
                if (sentCount > 0)
                    return SendPromptResult.Sent;
                if (failedCount > 0)
                    return SendPromptResult.Failed;
                return SendPromptResult.EmptyPrompt;
            }
            finally
            {
                if (prevForeground != IntPtr.Zero && prevForeground != hwnd)
                {
                    try { BringToFront(prevForeground); } catch { /* best effort */ }
                }
                if (wasIconic)
                {
                    try { User32.ShowWindowMinimized(hwnd); } catch { /* best effort */ }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Codex multi-chat sweep failed");
            detail = ex.Message;
            ResetAutomation();
            failedCount = Math.Max(1, failedCount);
            return SendPromptResult.Failed;
        }
    }

    /// <summary>Sidebar chat rows: ListItems whose first Button descendant carries the exact item
    /// title. Project containers fail this (item name is concatenated chat titles, button name is
    /// the project name), as do main-pane message list items and the "Dot"/"Show more" nav rows.</summary>
    private List<(string Name, IUIAutomationElement Item, IUIAutomationElement Button)> FindChatRows(IUIAutomationElement root)
    {
        var rows = new List<(string Name, IUIAutomationElement Item, IUIAutomationElement Button)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        IUIAutomationElementArray? items;
        try
        {
            items = root.FindAll(TreeScope.TreeScope_Descendants,
                GetAutomation().CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_ListItemControlTypeId));
        }
        catch { return rows; }
        if (items is null)
            return rows;

        for (int i = 0; i < items.Length; i++)
        {
            var item = items.GetElement(i);
            string name = SafeName(item);
            if (string.IsNullOrWhiteSpace(name) || name == "Show more" || name == "Dot")
                continue;
            var button = FirstButtonDescendant(item);
            if (button is null || SafeName(button) != name)
                continue;
            if (!seen.Add(name))
                continue;
            rows.Add((name, item, button));
        }
        return rows;
    }

    private (string Name, IUIAutomationElement Item, IUIAutomationElement Button)? FindChatRow(IUIAutomationElement root, string name)
    {
        foreach (var row in FindChatRows(root))
        {
            if (row.Name == name)
                return row;
        }
        return null;
    }

    private IUIAutomationElement? FirstButtonDescendant(IUIAutomationElement from)
    {
        try
        {
            var all = from.FindAll(TreeScope.TreeScope_Descendants,
                GetAutomation().CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_ButtonControlTypeId));
            return all is { Length: > 0 } ? all.GetElement(0) : null;
        }
        catch { return null; }
    }

    /// <summary>Repeatedly activates on-screen "Show more" rows (max 30) so chats collapsed
    /// behind them enter the tree before the row snapshot is taken.</summary>
    private void ExpandShowMoreRows(IUIAutomationElement root, IntPtr windowHandle)
    {
        for (int iter = 0; iter < 30; iter++)
        {
            IUIAutomationElement? item = null;
            try
            {
                var items = root.FindAll(TreeScope.TreeScope_Descendants,
                    GetAutomation().CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_ListItemControlTypeId));
                if (items is null)
                    return;
                for (int i = 0; i < items.Length; i++)
                {
                    var el = items.GetElement(i);
                    if (SafeName(el) == "Show more" && el.CurrentIsOffscreen == 0)
                    {
                        item = el;
                        break;
                    }
                }
            }
            catch { return; }

            if (item is null)
                return;
            var button = FirstButtonDescendant(item) ?? item;
            if (!ActivateChatRow(button, item, windowHandle))
                return;
            Thread.Sleep(600);
        }
    }

    /// <summary>No-mouse row activation: focus the title button, then LegacyIAccessible
    /// DoDefaultAction (button first, then the list item). Bare DoDefaultAction without focus
    /// fails with 0x80040200 on this Chromium tree; after SetFocus it succeeds.</summary>
    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    }

    private static bool ActivateChatRow(IUIAutomationElement button, IUIAutomationElement item, IntPtr windowHandle)
    {
        bool focused = false;
        try { button.SetFocus(); focused = true; }
        catch (Exception ex)
        {
            Log.Warning($"Multi-chat: SetFocus(title button) failed: {ex.Message}");
            try { item.SetFocus(); focused = true; }
            catch (Exception itemEx) { Log.Warning($"Multi-chat: SetFocus(list item) failed: {itemEx.Message}"); }
        }
        Thread.Sleep(400);

        // Proven on this Chromium tree: ExpandCollapse.Expand on the title button switches chats
        // even while the window is in the background (LegacyIAccessible fails there with 0x80040200).
        try
        {
            if (button.GetCurrentPattern(UIA_PatternIds.UIA_ExpandCollapsePatternId) is IUIAutomationExpandCollapsePattern expand)
            {
                expand.Expand();
                Log.Information("Multi-chat: activation via ExpandCollapse.Expand on title button");
                return true;
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Multi-chat: ExpandCollapse.Expand failed: {ex.Message}");
        }

        foreach (var el in new[] { button, item })
        {
            try
            {
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_LegacyIAccessiblePatternId) is IUIAutomationLegacyIAccessiblePattern legacy)
                {
                    legacy.DoDefaultAction();
                    return true;
                }
            }
            catch (Exception ex)
            {
                string hr = ex is COMException com ? $"0x{(uint)com.HResult:X8} " : "";
                Log.Warning($"Multi-chat: LegacyIAccessible DoDefaultAction failed ({(el == button ? "button" : "item")}): {hr}{ex.Message}");
            }
        }

        // Fallback: Enter on the focused row (keyboard automation, no mouse). Only when the Codex
        // window actually owns the foreground — otherwise the keystroke would land in another app.
        if (!focused || User32.GetForegroundWindow() != windowHandle)
        {
            Log.Warning($"Multi-chat: Enter fallback skipped (focused={focused}, codexForeground={User32.GetForegroundWindow() == windowHandle})");
            return false;
        }
        try
        {
            NativeMethods.keybd_event(0x0D, 0, 0, UIntPtr.Zero);
            Thread.Sleep(80);
            NativeMethods.keybd_event(0x0D, 0, 2, UIntPtr.Zero);
            Log.Information("Multi-chat: activation via Enter key after focus (LegacyIAccessible unavailable)");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Multi-chat: Enter-key activation failed");
            return false;
        }
    }

    private static void ScrollIntoViewIfNeeded(IUIAutomationElement item)
    {
        try
        {
            if (item.CurrentIsOffscreen != 0
                && item.GetCurrentPattern(UIA_PatternIds.UIA_ScrollItemPatternId) is IUIAutomationScrollItemPattern scroll)
            {
                scroll.ScrollIntoView();
                Thread.Sleep(500);
            }
        }
        catch { /* best effort */ }
    }

    private List<string> HeaderButtonNames(IUIAutomationElement root, int sidebarRight)
    {
        var names = new List<string>();
        try
        {
            var win = root.CurrentBoundingRectangle;
            var buttons = root.FindAll(TreeScope.TreeScope_Descendants,
                GetAutomation().CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_ButtonControlTypeId));
            if (buttons is null)
                return names;
            for (int i = 0; i < buttons.Length; i++)
            {
                var b = buttons.GetElement(i);
                var r = b.CurrentBoundingRectangle;
                if (r.top >= win.top && r.top < win.top + 90 && r.left > sidebarRight)
                    names.Add(SafeName(b));
            }
        }
        catch { /* best effort */ }
        return names;
    }

    private string? DetectCurrentChatTitle(IUIAutomationElement root, HashSet<string> sidebarNames, int sidebarRight)
    {
        foreach (string name in HeaderButtonNames(root, sidebarRight))
        {
            if (sidebarNames.Contains(name))
                return name;
        }
        return null;
    }

    private bool WaitForHeaderTitle(IUIAutomationElement root, string target, int sidebarRight, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (HeaderButtonNames(root, sidebarRight).Contains(target))
                return true;
            Thread.Sleep(100);
        }
        return HeaderButtonNames(root, sidebarRight).Contains(target);
    }

    /// <summary>Trimmed composer draft length (0 = empty, -1 = unreadable/no composer). Content is
    /// never logged — only the length crosses out of this helper.</summary>
    private int ComposerDraftLength(IUIAutomationElement root)
    {
        var automation = GetAutomation();
        var condition = automation.CreateOrCondition(
            automation.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_EditControlTypeId),
            automation.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_DocumentControlTypeId));
        IUIAutomationElementArray? inputs;
        try { inputs = root.FindAll(TreeScope.TreeScope_Descendants, condition); }
        catch { return -1; }
        if (inputs is null || inputs.Length == 0)
            return -1;

        for (int i = 0; i < inputs.Length; i++)
        {
            var input = inputs.GetElement(i);
            if (!IsComposerInput(input))
                continue;

            string? text = null;
            if (input.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) is IUIAutomationValuePattern value)
            {
                try
                {
                    if (value.CurrentIsReadOnly != 0)
                        continue;
                    text = CapText(value.CurrentValue);
                }
                catch { continue; }
            }
            else if (input.GetCurrentPattern(UIA_PatternIds.UIA_TextPatternId) is IUIAutomationTextPattern textPattern)
            {
                try { text = CapText(textPattern.DocumentRange.GetText(MaxInputTextChars)); }
                catch { continue; }
            }
            else
            {
                continue;
            }

            return text?.Trim().Length ?? -1;
        }
        return -1;
    }

    private bool TryInvokeSend(IUIAutomationElement root, out string reason)
    {
        reason = string.Empty;
        var candidates = FindSendButtons(root, out _, out _);
        foreach (var candidate in candidates)
        {
            if (!IsActionable(candidate, out string skip))
            {
                reason = skip;
                continue;
            }
            try
            {
                if (candidate.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) is IUIAutomationInvokePattern invoke)
                {
                    invoke.Invoke();
                    return true;
                }
                reason = "no Invoke pattern";
            }
            catch (COMException ex)
            {
                reason = $"invoke failed 0x{(uint)ex.HResult:X8} {ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }
        if (reason.Length == 0)
            reason = "send button not found";
        return false;
    }

    private bool WaitForComposerEmpty(IUIAutomationElement root, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (ComposerDraftLength(root) == 0)
                return true;
            Thread.Sleep(200);
        }
        return ComposerDraftLength(root) == 0;
    }

    /// <summary>
    /// Dry-run probe for the auto-send settings "Test" button: reuses the same candidate-window
    /// enumeration, input-emptiness guard and Send-button locator as <see cref="TrySend"/>, with
    /// the same per-window diagnostics format — but NEVER invokes the button and NEVER touches
    /// the foreground (no SetForegroundWindow/ShowWindow, no collapsed-tree realization retry;
    /// a collapsed tree is only reported in the detail string).
    /// </summary>
    public SendButtonProbeResult TryDetect(out string detail, out string foundTitle)
    {
        detail = string.Empty;
        foundTitle = string.Empty;
        try
        {
            var candidates = FindCandidateWindows();
            if (candidates.Count == 0)
            {
                detail = "no Codex desktop window found";
                return SendButtonProbeResult.NoWindow;
            }

            _automation = GetAutomation();

            bool sawEmptyPrompt = false;
            bool sawNonEmptyWindow = false;
            bool sawQuotaWall = false;
            string quotaWindowTitle = string.Empty;
            string quotaFirstDisabled = string.Empty;
            var perWindowDiagnostics = new List<string>(candidates.Count);
            bool bestProbed = false;
            string bestTitle = string.Empty;
            List<string>? bestButtonNames = null;

            for (int i = 0; i < candidates.Count; i++)
            {
                var (hwnd, title) = candidates[i];
                var probe = ProbeOneWindow(hwnd, title, i, dumpTree: false, includeInputState: true);
                perWindowDiagnostics.Add(probe.Diag);
                if (!probe.HasElement)
                    continue;

                if (probe.QuotaBlocked)
                {
                    sawQuotaWall = true;
                    if (string.IsNullOrEmpty(quotaWindowTitle))
                        quotaWindowTitle = title;
                }

                // Same empty-prompt guard as a real send: report whether this window holds typed
                // content, an empty input, or inputs we cannot read (unknown blocks like empty).
                if (probe.InputsEmpty != false)
                    sawEmptyPrompt = true;
                else
                    sawNonEmptyWindow = true;

                if (i == 0)
                {
                    bestProbed = true;
                    bestTitle = title;
                    bestButtonNames = probe.ButtonNames;
                }

                if (probe.InputsEmpty != false)
                    continue; // a real send would skip this window (empty or unreadable); keep probing the others.

                var detectCandidates = probe.SendCandidates.Count > 0
                    ? probe.SendCandidates
                    : (probe.Button is not null ? new List<IUIAutomationElement> { probe.Button } : new List<IUIAutomationElement>());
                if (detectCandidates.Count > 0)
                {
                    // Never Invoke, never touch foreground — observed only. An actionable
                    // candidate must exist for Found; all-disabled windows keep probing the
                    // remaining windows (a disabled decoy must not read as Found).
                    int disabledHere = 0;
                    string firstDisabledReason = string.Empty;
                    string firstDisabledName = string.Empty;
                    foreach (var candidate in detectCandidates)
                    {
                        if (!IsActionable(candidate, out string actionableReason))
                        {
                            if (disabledHere == 0)
                            {
                                firstDisabledName = SafeName(candidate);
                                firstDisabledReason = actionableReason;
                            }
                            disabledHere++;
                            continue;
                        }

                        // Parity check with TrySend (which would report Failed here) — observed
                        // only, never invoked.
                        bool invokeSupported;
                        try { invokeSupported = candidate.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) is IUIAutomationInvokePattern; }
                        catch { invokeSupported = false; }

                        if (!invokeSupported)
                        {
                            detail = $"send button '{SafeName(candidate)}' in '{title}' does not support Invoke (windows={candidates.Count}; {string.Join("; ", perWindowDiagnostics)})";
                            return SendButtonProbeResult.Failed;
                        }

                        foundTitle = title;
                        detail = $"send button '{SafeName(candidate)}' found (buttons={probe.CountText}; windows={candidates.Count}; input={probe.InputState}; {string.Join("; ", perWindowDiagnostics)})";
                        return SendButtonProbeResult.Found;
                    }

                    if (disabledHere > 0)
                    {
                        if (string.IsNullOrEmpty(quotaFirstDisabled))
                            quotaFirstDisabled = firstDisabledName;
                        perWindowDiagnostics.Add($"win{i} hwnd=0x{hwnd.ToInt64():X} title='{title}' note: found {detectCandidates.Count} send candidate(s) but disabled (first: '{firstDisabledName}' {firstDisabledReason})");
                    }
                    continue;
                }
            }

            if (sawQuotaWall)
            {
                // The composer is walled off by Codex's out-of-credits/usage state. Probed here so
                // the Test button explains the real blocker instead of "send button not detected".
                string disabledNote = string.IsNullOrEmpty(quotaFirstDisabled)
                    ? "no actionable send button"
                    : $"send button '{quotaFirstDisabled}' is disabled";
                detail = $"{disabledNote}: Codex is out of credits / usage on '{quotaWindowTitle}' (windows={candidates.Count}; {string.Join("; ", perWindowDiagnostics)})";
                return SendButtonProbeResult.QuotaBlocked;
            }

            if (sawEmptyPrompt && !sawNonEmptyWindow)
            {
                // Matches TrySend semantics: nothing readable holds typed content, so a real send
                // would be skipped as EmptyPrompt.
                detail = $"chat input is empty (windows={candidates.Count}; {string.Join("; ", perWindowDiagnostics)})";
                return SendButtonProbeResult.EmptyPrompt;
            }

            // No foreground steal attempted here — just note when the tree looks collapsed (a
            // background Chromium window exposing only caption buttons).
            string collapsedNote = bestProbed && TreeLooksCollapsed(bestButtonNames)
                ? $"; note: tree looks collapsed on '{bestTitle}' (only caption buttons while Codex is in the background) — no foreground steal attempted"
                : string.Empty;
            detail = $"send button not found in Codex UI tree (windows={candidates.Count}; {string.Join("; ", perWindowDiagnostics)}{collapsedNote})";
            return SendButtonProbeResult.ButtonNotFound;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Codex send-button probe failed");
            detail = ex.Message;
            ResetAutomation();
            return SendButtonProbeResult.Failed;
        }
    }

    internal static IntPtr FindCodexWindow()
    {
        var candidates = FindCandidateWindows();
        return candidates.Count == 0 ? IntPtr.Zero : candidates[0].Hwnd;
    }

    /// <summary>Enumerates all visible, titled windows owned by a ChatGPT/codex process, ranked with
    /// the exact "ChatGPT"/"Codex"-titled main window first. Console hosts
    /// (<c>ConsoleWindowClass</c>) are excluded explicitly — a `codex` CLI console shares the
    /// process name but can never host a Send button.</summary>
    internal static List<(IntPtr Hwnd, string Title)> FindCandidateWindows()
    {
        var found = new List<(IntPtr Hwnd, string Title)>();
        User32.EnumWindows((hwnd, _) =>
        {
            if (!User32.IsWindowVisible(hwnd))
                return true;

            // P2: exclude console windows explicitly (codex CLI console shares the process name).
            try
            {
                var className = new StringBuilder(64);
                if (User32.GetClassName(hwnd, className, className.Capacity) > 0
                    && string.Equals(className.ToString(), "ConsoleWindowClass", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch
            {
                // Best effort: a failed class check must not hide a candidate window.
            }

            User32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (!IsCodexProcess(pid))
                return true;

            var title = new StringBuilder(256);
            User32.GetWindowText(hwnd, title, title.Capacity);
            if (title.Length == 0)
                return true;

            found.Add((hwnd, title.ToString()));
            return true; // keep enumerating: the first window may be the wrong one
        }, IntPtr.Zero);

        found.Sort((a, b) => RankTitle(a.Title).CompareTo(RankTitle(b.Title)));
        return found;

        static int RankTitle(string title)
        {
            if (string.Equals(title, "ChatGPT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(title, "Codex", StringComparison.OrdinalIgnoreCase))
                return 0;
            return 1;
        }
    }

    /// <summary>Shared per-window scan for <see cref="TrySend"/> and <see cref="TryDetect"/>:
    /// element lookup, input-emptiness guard, Send-button locator and the win{i} diagnostics line.
    /// Never invokes and never touches the foreground.</summary>
    private readonly struct WindowProbe
    {
        public bool HasElement { get; init; }
        public bool? InputsEmpty { get; init; }
        public IUIAutomationElement? Button { get; init; }
        public List<IUIAutomationElement> SendCandidates { get; init; }
        public List<string> ButtonNames { get; init; }
        public int TotalButtons { get; init; }
        public string CountText { get; init; }
        public string InputState { get; init; }
        public bool QuotaBlocked { get; init; }
        public string Diag { get; init; }
    }

    private static WindowProbe ProbeFailure(IntPtr hwnd, string title, int index, string tail)
        => new()
        {
            HasElement = false,
            ButtonNames = new List<string>(),
            SendCandidates = new List<IUIAutomationElement>(),
            TotalButtons = int.MaxValue,
            CountText = FormatButtonCount(int.MaxValue),
            InputState = string.Empty,
            QuotaBlocked = false,
            Diag = $"win{index} hwnd=0x{hwnd.ToInt64():X} title='{title}' {tail}",
        };

    private WindowProbe ProbeOneWindow(IntPtr hwnd, string title, int index, bool dumpTree, bool includeInputState)
    {
        IUIAutomationElement? root;
        IUIAutomation automation;
        try
        {
            automation = GetAutomation();
        }
        catch (Exception ex)
        {
            return ProbeFailure(hwnd, title, index, $"error='{ex.Message}'");
        }

        try
        {
            root = automation.ElementFromHandle(hwnd);
        }
        catch (Exception ex)
        {
            return ProbeFailure(hwnd, title, index, $"error='{ex.Message}'");
        }

        if (root is null)
        {
            return ProbeFailure(hwnd, title, index, "no automation element");
        }

        if (dumpTree)
            DumpTree(root);

        bool? inputsEmpty = null;
        try { inputsEmpty = AreAllInputsEmpty(root); }
        catch { inputsEmpty = null; }

        // Collect button names for diagnostics (cap ~20) and try the Send match.
        List<string> buttonNames;
        int totalButtons;
        List<IUIAutomationElement> sendCandidates;
        try
        {
            sendCandidates = FindSendButtons(root, out buttonNames, out totalButtons);
        }
        catch
        {
            buttonNames = new List<string>();
            totalButtons = int.MaxValue;
            sendCandidates = new List<IUIAutomationElement>();
        }

        string countText = FormatButtonCount(totalButtons);
        string inputState = InputStateText(inputsEmpty);
        bool quotaBlocked = false;
        try { quotaBlocked = HasQuotaWall(root); } catch { /* best effort */ }
        return new WindowProbe
        {
            HasElement = true,
            InputsEmpty = inputsEmpty,
            Button = sendCandidates.Count > 0 ? sendCandidates[0] : null,
            SendCandidates = sendCandidates,
            ButtonNames = buttonNames,
            TotalButtons = totalButtons,
            CountText = countText,
            InputState = inputState,
            QuotaBlocked = quotaBlocked,
            Diag = FormatDiag(hwnd, title, index, countText, buttonNames, includeInputState ? inputState : null),
        };
    }

    private static string FormatDiag(IntPtr hwnd, string title, int index, string countText, List<string> buttonNames, string? inputState)
    {
        string names = buttonNames.Count == 0
            ? "none"
            : string.Join(", ", buttonNames);
        string diag = $"win{index} hwnd=0x{hwnd.ToInt64():X} title='{title}' buttons={countText} [{names}]";
        return inputState is null ? diag : $"{diag} input={inputState}";
    }

    private static string FormatButtonCount(int totalButtons)
        => totalButtons >= 0 && totalButtons != int.MaxValue ? totalButtons.ToString() : "?";

    private static string InputStateText(bool? inputsEmpty)
        => inputsEmpty == true ? "empty" : inputsEmpty == false ? "content" : "unknown";

    /// <summary>Diagnostic: logs the Codex/ChatGPT window's UI tree once. Used with the
    /// <c>CODEXQUOTA_DUMP_CODEX_UI=1</c> environment variable to pin the send-button locator.</summary>
    public static void LogUiTreeOnce(out string summary)
    {
        summary = string.Empty;
        try
        {
            IntPtr hwnd = FindCodexWindow();
            if (hwnd == IntPtr.Zero)
            {
                Log.Warning("Codex UI dump: no Codex/ChatGPT window found");
                summary = "no window";
                return;
            }

            var automation = new CUIAutomation();
            var root = automation.ElementFromHandle(hwnd);
            if (root is null)
            {
                Log.Warning("Codex UI dump: window has no automation element");
                summary = "no automation element";
                return;
            }

            new CodexAppSender { _automation = automation }.DumpTree(root);
            summary = "dumped";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Codex UI dump failed");
            summary = $"failed: {ex.Message}";
        }
    }

    private static bool IsCodexProcess(uint pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            foreach (var candidate in ProcessNameCandidates)
            {
                if (string.Equals(process.ProcessName, candidate, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch
        {
            // Process exited between EnumWindows and here.
        }

        return false;
    }

    private static bool TreeLooksCollapsed(List<string>? buttonNames)
    {
        if (buttonNames is null)
            return true;
        if (buttonNames.Count == 0)
            return true;
        if (buttonNames.Count > 5)
            return false;
        // P2: count alone is not enough — a small dialog also has <=5 buttons. Only treat the
        // tree as collapsed when every visible button looks like window chrome (caption-only
        // names), so a small dialog never triggers a focus steal.
        foreach (var name in buttonNames)
        {
            if (!IsCaptionLikeName(name))
                return false;
        }

        return true;
    }

    /// <summary>Caption/chrome button names across locales (Minimize/Maximize/Close et al).
    /// A realized Chromium composer exposes dozens of buttons, so <=5 caption-only buttons means
    /// the accessibility tree never materialized.</summary>
    private static bool IsCaptionLikeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return true; // unnamed buttons in a tiny tree read as chrome, not composer controls.
        if (name.StartsWith("id='", StringComparison.OrdinalIgnoreCase))
            return false; // automation-id-only entries came from non-caption controls.
        string n = name.Trim();
        string[] captionTokens =
        {
            "minimize", "maximize", "restore", "close",
            "minimiser", "minimizar", "reduire", "réduire", "reduzir", "minimieren", "ridurre",
            "agrandir", "maximizar", "maximieren", "ingrandire", "restaur", "fermer", "fechar",
            "schlie", "chiudi", "cerrar",
        };
        foreach (var token in captionTokens)
        {
            if (n.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Single-glyph caption symbols (— ▢ ✕ × ─ ━ ╳) with no other text.
        if (n.Length <= 2)
            return true;

        return false;
    }

    /// <summary>Realizes a collapsed Chromium tree: restore if minimized, foreground once,
    /// re-query the Send button a single time, then restore the previous foreground window.
    /// <paramref name="sawContent"/> reports that the realized tree showed a typed prompt (so the
    /// caller's Enter fallback has a target even when the fast-path probe saw only a collapsed tree).</summary>
    private string RetryWithForegroundRealization(
        IntPtr hwnd, string title, bool dumpTree, out SendPromptResult result, out string detail, out bool sawContent, out bool quotaBlocked)
    {
        result = SendPromptResult.ButtonNotFound;
        detail = string.Empty;
        sawContent = false;
        quotaBlocked = false;
        IntPtr previousForeground = IntPtr.Zero;
        try
        {
            previousForeground = User32.GetForegroundWindow();
        }
        catch { /* best effort */ }

        bool wasIconic = false;
        try
        {
            GetAutomation();
            try
            {
                wasIconic = User32.IsIconic(hwnd);
                if (wasIconic && !User32.ShowWindow(hwnd, User32.SW_RESTORE))
                    Log.Debug($"Codex auto-send: ShowWindow(SW_RESTORE) failed for '{title}'");
            }
            catch (Exception ex)
            {
                Log.Debug($"Codex auto-send: restore check failed for '{title}': {ex.Message}");
            }

            BringToFront(hwnd, title);
            Thread.Sleep(ForegroundRealizeDelayMs);

            IUIAutomationElement? root;
            try
            {
                // GetAutomation() above already ensured the cached instance; re-read under the
                // gate so a concurrent ResetAutomation() cannot null it mid-path.
                root = GetAutomation().ElementFromHandle(hwnd);
            }
            catch (Exception ex)
            {
                return $"; collapsed-tree retry on '{title}': no automation element ({ex.Message})";
            }

            if (root is null)
                return $"; collapsed-tree retry on '{title}': no automation element";

            try { quotaBlocked = HasQuotaWall(root); } catch { /* best effort */ }

            if (dumpTree)
            {
                try { DumpTree(root); } catch { /* best effort */ }
            }

            bool? inputsEmpty = null;
            try { inputsEmpty = AreAllInputsEmpty(root); }
            catch { inputsEmpty = true; } // P0: unreadable input state blocks, never sendable.

            if (inputsEmpty != false)
            {
                result = SendPromptResult.EmptyPrompt;
                detail = "chat input is empty";
                return $"; collapsed-tree retry on '{title}': input empty";
            }

            sawContent = true; // realized tree holds a typed prompt: eligible for the Enter fallback.

            var retryButtons = FindSendButtons(root, out var buttonNames, out int totalButtons);
            string names = buttonNames.Count == 0
                ? "none"
                : string.Join(", ", buttonNames);
            string countText = FormatButtonCount(totalButtons);
            if (retryButtons.Count == 0)
                return $"; collapsed-tree retry on '{title}': buttons={countText} [{names}]";

            // P1 mirror of the fast path, isolated per candidate: iterate the rank-ordered
            // candidates so a disabled decoy does not veto the real composer Send. A
            // COMException from Invoke (e.g. UIA_E_ELEMENTNOTENABLED 0x80040200 when Chromium
            // disables the button between probe and invoke) stays ButtonNotFound with a
            // diagnostic note — never Failed — so the caller falls through to aggregate
            // diagnostics. Only truly unexpected errors (outside the invoke try below) reach
            // the outer catch, which likewise keeps ButtonNotFound semantics.
            int retryNotActionable = 0;
            string retryFirstSkippedName = string.Empty;
            string retryFirstSkip = string.Empty;
            int retryNoInvoke = 0;
            string retryFirstNoInvokeName = string.Empty;
            string? retryLastInvokeError = null;
            string retryLastInvokeName = string.Empty;
            foreach (var retryButton in retryButtons)
            {
                string retryButtonName = SafeName(retryButton);
                try
                {
                    // Re-validate immediately before GetCurrentPattern (TOCTOU: the Chromium
                    // tree can disable the button between FindSendButtons and here).
                    if (!IsActionable(retryButton, out string retrySkip))
                    {
                        if (retryNotActionable == 0)
                        {
                            retryFirstSkippedName = retryButtonName;
                            retryFirstSkip = retrySkip;
                        }
                        retryNotActionable++;
                        continue; // try the next candidate.
                    }

                    if (retryButton.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) is not IUIAutomationInvokePattern invoke)
                    {
                        // P1: an Invoke-less button must not read as a hard failure — keep the
                        // ButtonNotFound aggregate semantics so other windows stay eligible.
                        if (retryNoInvoke == 0)
                            retryFirstNoInvokeName = retryButtonName;
                        retryNoInvoke++;
                        continue; // try the next candidate.
                    }

                    invoke.Invoke();
                    Log.Information("Codex auto-send: send button invoked after foreground realization");
                    result = SendPromptResult.Sent;
                    return $"; collapsed-tree retry on '{title}': sent";
                }
                catch (COMException invokeEx)
                {
                    // 0x80040200 (UIA_E_ELEMENTNOTENABLED) / 0x80040201 and friends read as
                    // not-actionable/skip, not Failed: result stays ButtonNotFound.
                    string hr = $"0x{(uint)invokeEx.HResult:X8}";
                    Log.Warning(invokeEx, $"Codex auto-send: retry invoke failed on window '{title}' button '{retryButtonName}' hr={hr}");
                    retryLastInvokeError = $"{hr} {invokeEx.Message}";
                    retryLastInvokeName = retryButtonName;
                    continue; // try the next candidate before giving up.
                }
                catch (Exception invokeEx)
                {
                    Log.Warning(invokeEx, $"Codex auto-send: retry invoke failed on window '{title}' button '{retryButtonName}'");
                    retryLastInvokeError = invokeEx.Message;
                    retryLastInvokeName = retryButtonName;
                    continue; // try the next candidate.
                }
            }

            if (retryLastInvokeError is not null)
                return $"; collapsed-tree retry on '{title}': send button '{retryLastInvokeName}' invoke failed: {retryLastInvokeError}; buttons={countText} [{names}]";
            if (retryNotActionable > 0 && retryNotActionable + retryNoInvoke == retryButtons.Count && retryNoInvoke == 0)
                return $"; collapsed-tree retry on '{title}': all {retryButtons.Count} send candidates not actionable (first: '{retryFirstSkippedName}' {retryFirstSkip}); buttons={countText} [{names}]";
            if (retryNoInvoke > 0 && retryNotActionable == 0 && retryNoInvoke == retryButtons.Count)
                return $"; collapsed-tree retry on '{title}': send button '{retryFirstNoInvokeName}' does not support Invoke; buttons={countText} [{names}]";
            return $"; collapsed-tree retry on '{title}': {retryNotActionable + retryNoInvoke} of {retryButtons.Count} send candidates skipped (not actionable: {retryNotActionable}; no Invoke: {retryNoInvoke}); buttons={countText} [{names}]";
        }
        catch (Exception ex)
        {
            return $"; collapsed-tree retry on '{title}': {ex.Message}";
        }
        finally
        {
            // Restore the previous foreground window; never leave focus stolen.
            if (previousForeground != IntPtr.Zero && previousForeground != hwnd)
            {
                try { BringToFront(previousForeground); }
                catch { /* best effort */ }
            }

            if (wasIconic)
            {
                try { User32.ShowWindowMinimized(hwnd); }
                catch { /* best effort */ }
            }
        }
    }

    /// <summary>
    /// Enter-key fallback (last resort): a window holds a typed prompt but no Send button could be
    /// invoked — disabled by stale client state (the observed lingering out-of-credits banner
    /// after the quota had already reset), Invoke-less, or simply not located. Mirrors the
    /// collapsed-tree retry's single foreground steal: foreground the window, focus the composer,
    /// and only inject Enter after verifying the focused element really is that composer inside
    /// the target process (runtime id, else same-name composer input in the same pid) — a key must
    /// never land on an unconfirmed control. Afterwards the composer is re-read: consumed → Sent,
    /// still holding the prompt → retryable ButtonNotFound (a retry that races a successful send
    /// sees an empty composer and finishes as EmptyPrompt, so no double-send).
    /// </summary>
    private string EnterKeyFallback(
        IntPtr hwnd, string title, out SendPromptResult result, out string detail)
    {
        result = SendPromptResult.ButtonNotFound;
        detail = string.Empty;
        IntPtr previousForeground = IntPtr.Zero;
        try { previousForeground = User32.GetForegroundWindow(); }
        catch { /* best effort */ }

        bool wasIconic = false;
        try
        {
            GetAutomation();
            User32.GetWindowThreadProcessId(hwnd, out uint pid);

            try
            {
                wasIconic = User32.IsIconic(hwnd);
                if (wasIconic && !User32.ShowWindow(hwnd, User32.SW_RESTORE))
                    Log.Debug($"Codex auto-send: ShowWindow(SW_RESTORE) failed for '{title}'");
            }
            catch (Exception ex)
            {
                Log.Debug($"Codex auto-send: restore check failed for '{title}': {ex.Message}");
            }

            BringToFront(hwnd, title);
            for (int fgAttempt = 0; fgAttempt < 2 && User32.GetForegroundWindow() != hwnd; fgAttempt++)
            {
                Thread.Sleep(400);
                if (User32.GetForegroundWindow() == hwnd)
                    break;
                BringToFront(hwnd, title);
            }
            Thread.Sleep(ForegroundRealizeDelayMs);

            if (User32.GetForegroundWindow() != hwnd)
            {
                // Foreground steal failed (lock screen, elevated foreground owner,
                // foreground lock timeout). Best-effort background path: focus the
                // composer via UIA (works without foreground) and PostMessage Enter
                // straight to the target window — the key can never land elsewhere
                // because it is never injected into the system input queue.
                string bgNote = TryBackgroundPostEnter(hwnd, title, out bool bgSent);
                if (bgSent)
                    result = SendPromptResult.Sent;
                return $"; enter-fallback on '{title}': window did not come to foreground (key not pressed via foreground ladder){bgNote}";
            }

            IUIAutomationElement? root;
            try { root = GetAutomation().ElementFromHandle(hwnd); }
            catch (Exception ex) { return $"; enter-fallback on '{title}': no automation element ({ex.Message})"; }
            if (root is null)
                return $"; enter-fallback on '{title}': no automation element";

            IUIAutomationElement? composer = null;
            try { composer = FindComposerWithContent(root); }
            catch { composer = null; } // P0: unreadable content blocks like empty — never send.
            if (composer is null)
            {
                result = SendPromptResult.EmptyPrompt;
                detail = "chat input is empty";
                return $"; enter-fallback on '{title}': input empty";
            }

            try { composer.SetFocus(); }
            catch (Exception ex) { return $"; enter-fallback on '{title}': SetFocus failed ({ex.Message})"; }
            Thread.Sleep(EnterFocusSettleDelayMs);

            // P0: confirm focus landed on the composer in the target process before injecting a
            // key — an Enter into an unconfirmed control (sidebar search, another app) could
            // trigger an unrelated action.
            bool focusOk = false;
            string focusWhy = "unknown";
            try
            {
                var focused = GetAutomation().GetFocusedElement();
                if (focused is null)
                    focusWhy = "no focused element";
                else if (SameRuntimeId(composer.GetRuntimeId(), focused.GetRuntimeId()))
                {
                    focusOk = true;
                    focusWhy = "runtime id matched";
                }
                else
                {
                    focusWhy = $"focused '{SafeName(focused)}'";
                    focusOk = IsComposerInput(focused)
                        && focused.CurrentProcessId == pid
                        && string.Equals(SafeName(focused), SafeName(composer), StringComparison.Ordinal);
                }
            }
            catch (Exception ex) { focusWhy = ex.Message; }

            if (!focusOk)
                return $"; enter-fallback on '{title}': focus verification failed ({focusWhy}), key not pressed";

            if (User32.GetForegroundWindow() != hwnd)
                return $"; enter-fallback on '{title}': lost foreground before key press";

            NativeMethods.keybd_event(0x0D, 0, 0, UIntPtr.Zero);
            Thread.Sleep(EnterKeyHoldMs);
            NativeMethods.keybd_event(0x0D, 0, 2, UIntPtr.Zero);
            Log.Information($"Codex auto-send: composer Enter pressed on '{title}' (send button was unusable)");
            Thread.Sleep(EnterVerifyDelayMs);

            bool? emptyAfter = null;
            try
            {
                var rootAfter = GetAutomation().ElementFromHandle(hwnd);
                if (rootAfter is not null)
                    emptyAfter = AreAllInputsEmpty(rootAfter);
            }
            catch { /* unverifiable */ }

            if (emptyAfter == true)
            {
                result = SendPromptResult.Sent;
                return $"; enter-fallback on '{title}': sent (composer consumed the prompt)";
            }
            if (emptyAfter == false)
                return $"; enter-fallback on '{title}': Enter pressed but the composer still holds the prompt";
            return $"; enter-fallback on '{title}': Enter pressed, prompt state unreadable afterwards";
        }
        catch (Exception ex)
        {
            return $"; enter-fallback on '{title}': {ex.Message}";
        }
        finally
        {
            // Restore the previous foreground window; never leave focus stolen.
            if (previousForeground != IntPtr.Zero && previousForeground != hwnd)
            {
                try { BringToFront(previousForeground); }
                catch { /* best effort */ }
            }

            if (wasIconic)
            {
                try { User32.ShowWindowMinimized(hwnd); }
                catch { /* best effort */ }
            }
        }
    }

    /// <summary>Best-effort background send when the window refuses the foreground:
    /// UIA-focus the composer (works unfocused) then PostMessage Enter directly to the
    /// target window. Never touches the system input queue, so the key cannot land
    /// elsewhere. Returns a diagnostic note for the aggregate detail string.</summary>
    private string TryBackgroundPostEnter(IntPtr hwnd, string title, out bool sent)
    {
        sent = false;
        try
        {
            IUIAutomationElement? root;
            try { root = GetAutomation().ElementFromHandle(hwnd); }
            catch (Exception ex) { return $"; background-post on '{title}': no automation element ({ex.Message})"; }
            if (root is null)
                return $"; background-post on '{title}': no automation element";

            IUIAutomationElement? composer;
            try { composer = FindComposerWithContent(root); }
            catch { composer = null; }
            if (composer is null)
                return $"; background-post on '{title}': input empty";

            try { composer.SetFocus(); }
            catch (Exception ex) { return $"; background-post on '{title}': SetFocus failed ({ex.Message})"; }
            Thread.Sleep(EnterFocusSettleDelayMs);

            if (!User32.PostMessage(hwnd, User32.WM_KEYDOWN, (IntPtr)User32.VK_RETURN, IntPtr.Zero))
                return $"; background-post on '{title}': PostMessage KEYDOWN failed err={Marshal.GetLastWin32Error()}";
            Thread.Sleep(EnterKeyHoldMs);
            if (!User32.PostMessage(hwnd, User32.WM_KEYUP, (IntPtr)User32.VK_RETURN, IntPtr.Zero))
                return $"; background-post on '{title}': PostMessage KEYUP failed err={Marshal.GetLastWin32Error()}";
            Log.Information($"Codex auto-send: background PostMessage Enter sent to '{title}' (no foreground)");
            Thread.Sleep(EnterVerifyDelayMs);

            bool? emptyAfter = null;
            try
            {
                var rootAfter = GetAutomation().ElementFromHandle(hwnd);
                if (rootAfter is not null)
                    emptyAfter = AreAllInputsEmpty(rootAfter);
            }
            catch { /* unverifiable */ }

            if (emptyAfter == true)
            {
                sent = true;
                return $"; background-post on '{title}': sent (composer consumed the prompt)";
            }
            if (emptyAfter == false)
                return $"; background-post on '{title}': Enter posted but the composer still holds the prompt";
            return $"; background-post on '{title}': Enter posted, prompt state unreadable afterwards";
        }
        catch (Exception ex)
        {
            return $"; background-post on '{title}': {ex.Message}";
        }
    }

    private static bool SameRuntimeId(int[]? a, int[]? b)
    {
        if (a is null || b is null || a.Length == 0 || a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }

    private static bool BringToFront(IntPtr hwnd, string title)
    {
        // Hardened foreground steal: plain SetForegroundWindow routinely fails with
        // ERROR_ACCESS_DENIED (5) when called from a background process, so walk the
        // standard escalation ladder and log each step. Returns true when the window
        // actually owns the foreground; callers must check the return value.
        string Describe(IntPtr h)
        {
            if (h == IntPtr.Zero)
                return "none";
            try
            {
                var sb = new StringBuilder(256);
                User32.GetWindowText(h, sb, sb.Capacity);
                User32.GetWindowThreadProcessId(h, out uint pid);
                string proc = string.Empty;
                try
                {
                    using var p = System.Diagnostics.Process.GetProcessById((int)pid);
                    proc = p.ProcessName;
                }
                catch { /* exited */ }
                return $"hwnd=0x{h.ToInt64():X} title='{sb}' pid={pid} proc='{proc}'";
            }
            catch
            {
                return $"hwnd=0x{h.ToInt64():X}";
            }
        }

        // Plain SetForegroundWindow fails when called from a background process; walk the
        // escalation ladder below and verify the foreground actually moved.
        try
        {
            if (!User32.IsWindow(hwnd))
            {
                Log.Debug($"Codex auto-send: BringToFront '{title}': not a window anymore");
                return false;
            }
            if (!User32.IsWindowVisible(hwnd))
                Log.Debug($"Codex auto-send: BringToFront '{title}': window not visible");
        }
        catch { /* best effort */ }

        // Ensure the window is shown (not just restored from iconic): a window that
        // was minimized-to-tray or hidden behind ShowWindow(SW_HIDE) ignores
        // SetForegroundWindow until it is shown again.
        try
        {
            bool iconic = false;
            try { iconic = User32.IsIconic(hwnd); } catch { /* best effort */ }
            if (iconic)
            {
                if (!User32.ShowWindow(hwnd, User32.SW_RESTORE))
                    Log.Debug($"Codex auto-send: BringToFront '{title}': ShowWindow(SW_RESTORE) failed err={Marshal.GetLastWin32Error()}");
            }
            else
            {
                User32.ShowWindowAsync(hwnd, User32.SW_SHOW);
            }
        }
        catch { /* best effort */ }

        IntPtr Foreground() { try { return User32.GetForegroundWindow(); } catch { return IntPtr.Zero; } }

        // Step 1: plain SetForegroundWindow.
        try
        {
            if (User32.SetForegroundWindow(hwnd) && Foreground() == hwnd)
                return true;
        }
        catch { /* fall through */ }
        if (Foreground() == hwnd)
            return true;

        // Step 2: BringWindowToTop + SetActiveWindow (works when the window is
        // already in our input queue or the foreground lock has expired).
        try
        {
            User32.BringWindowToTop(hwnd);
            try { User32.SetActiveWindow(hwnd); } catch { /* best effort */ }
            if (Foreground() == hwnd)
                return true;
        }
        catch { /* fall through */ }

        // Step 3: AttachThreadInput trick — attach our queue to the foreground and target
        // threads, retry SetForegroundWindow, always detach. Callers that need focus-dependent
        // activation (the multi-chat sweep) run on a dedicated STA thread: threadpool threads have
        // no input queue to attach, so the trick silently does nothing there.
        try
        {
            IntPtr foreground = Foreground();
            uint foregroundThread = foreground != IntPtr.Zero
                ? User32.GetWindowThreadProcessId(foreground, out _)
                : 0;
            uint targetThread = User32.GetWindowThreadProcessId(hwnd, out _);
            uint currentThread = User32.GetCurrentThreadId();
            bool attachedFg = false;
            bool attachedTarget = false;
            try
            {
                if (foregroundThread != 0 && foregroundThread != currentThread)
                {
                    attachedFg = User32.AttachThreadInput(currentThread, foregroundThread, true);
                }
                if (targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread)
                    attachedTarget = User32.AttachThreadInput(currentThread, targetThread, true);
                User32.SetForegroundWindow(hwnd);
                User32.BringWindowToTop(hwnd);
            }
            finally
            {
                if (attachedTarget)
                {
                    try { User32.AttachThreadInput(currentThread, targetThread, false); }
                    catch { /* best effort */ }
                }
                if (attachedFg)
                {
                    try { User32.AttachThreadInput(currentThread, foregroundThread, false); }
                    catch { /* best effort */ }
                }
            }
            if (Foreground() == hwnd)
                return true;
        }
        catch { /* fall through */ }

        // Step 4: AllowSetForegroundWindow(ASFW_ANY) lifts the foreground-lockout
        // for this call, then retry. Harmless when already allowed.
        try
        {
            User32.AllowSetForegroundWindow(User32.ASFW_ANY);
            User32.SetForegroundWindow(hwnd);
            if (Foreground() == hwnd)
                return true;
        }
        catch { /* fall through */ }

        // Step 5: SwitchToThisWindow ignores much of the lockout (ALT+TAB path).
        try
        {
            User32.SwitchToThisWindow(hwnd, true);
            if (Foreground() == hwnd)
                return true;
        }
        catch { /* best effort */ }

        int err = Marshal.GetLastWin32Error();
        Log.Debug($"Codex auto-send: BringToFront '{title}' failed err={err} fg={Describe(Foreground())} target=0x{hwnd.ToInt64():X}");
        return Foreground() == hwnd;
    }

    private static void BringToFront(IntPtr hwnd)
        => BringToFront(hwnd, "");

    private bool? AreAllInputsEmpty(IUIAutomationElement root)
        // Content found ⇒ false (non-empty); no readable content (no inputs, no composer, blank
        // or unreadable values) ⇒ true — total-unknown blocks, never sendable. Exactly the
        // null-check semantics of FindComposerWithContent.
        => FindComposerWithContent(root) is null;

    /// <summary>Returns the first enabled, on-screen composer input that holds non-blank text —
    /// the element to focus before the Enter fallback — or null when nothing sendable is typed.
    /// Same P0 filter as the empty-guard: only editable composer controls count; read-only
    /// history Documents, disabled inputs and off-screen phantoms are ignored; unreadable
    /// content records nothing (blocks).</summary>
    private IUIAutomationElement? FindComposerWithContent(IUIAutomationElement root)
    {
        // P2: snapshot the cached COM instance so a concurrent ResetAutomation() cannot null it.
        var automation = GetAutomation();
        var condition = automation.CreateOrCondition(
            automation.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_EditControlTypeId),
            automation.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_DocumentControlTypeId));
        var inputs = root.FindAll(TreeScope.TreeScope_Descendants, condition);
        if (inputs is null || inputs.Length == 0)
            return null; // P0: total failure (no readable composer input) blocks, never sendable.

        for (int i = 0; i < inputs.Length; i++)
        {
            var input = inputs.GetElement(i);

            // P0: only editable, enabled, on-screen composer controls count. Read-only history
            // Documents, disabled inputs and off-screen phantoms are ignored — their text is
            // conversation history, not a typed prompt.
            if (!IsComposerInput(input))
                continue;

            string? text = null;

            if (input.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) is IUIAutomationValuePattern value)
            {
                try
                {
                    if (value.CurrentIsReadOnly != 0)
                        continue; // read-only: history, not the composer.
                    text = CapText(value.CurrentValue);
                }
                catch { continue; } // unreadable: records no content, so the read below blocks.
            }
            else if (input.GetCurrentPattern(UIA_PatternIds.UIA_TextPatternId) is IUIAutomationTextPattern textPattern)
            {
                // P2: cap the read — the content-vs-empty decision only needs a prefix.
                try { text = CapText(textPattern.DocumentRange.GetText(MaxInputTextChars)); } catch { continue; } // unreadable: blocks.
            }
            else
            {
                // An input whose content we simply cannot read (rich editors that expose neither
                // Value nor Text) — records no content, so the read below blocks.
                continue;
            }

            // Null (unreadable) or blank reads record no content; any typed composer content
            // means there is a prompt to send — this is the element the Enter fallback focuses.
            if (!string.IsNullOrWhiteSpace(text))
                return input;
        }

        return null;
    }

    /// <summary>P0 composer filter: an input only counts toward the empty-guard when it is enabled
    /// and on-screen. Edit controls are composer candidates outright; Document controls additionally
    /// need a composer hint (name/id mentioning prompt/composer/chatbox/input) so read-only history
    /// Documents never masquerade as typed content. Unreadable state blocks (returns false).</summary>
    private static bool IsComposerInput(IUIAutomationElement input)
    {
        try
        {
            if (input.CurrentIsEnabled == 0)
                return false;
        }
        catch { return false; }

        try
        {
            if (input.CurrentIsOffscreen != 0)
                return false;
        }
        catch { return false; }

        int controlType;
        try { controlType = input.CurrentControlType; }
        catch { return false; }

        if (controlType == UIA_ControlTypeIds.UIA_EditControlTypeId)
            return true;

        if (controlType == UIA_ControlTypeIds.UIA_DocumentControlTypeId)
        {
            string name = SafeName(input);
            string automationId = SafeAutomationId(input);
            if (name.Contains("prompt", StringComparison.OrdinalIgnoreCase)
                || name.Contains("composer", StringComparison.OrdinalIgnoreCase)
                || name.Contains("chatbox", StringComparison.OrdinalIgnoreCase)
                || name.Contains("messagebox", StringComparison.OrdinalIgnoreCase)
                || name.Contains("input", StringComparison.OrdinalIgnoreCase)
                || name.Contains("ask ", StringComparison.OrdinalIgnoreCase)
                || name.Contains("type ", StringComparison.OrdinalIgnoreCase)
                || automationId.Contains("prompt", StringComparison.OrdinalIgnoreCase)
                || automationId.Contains("composer", StringComparison.OrdinalIgnoreCase)
                || automationId.Contains("chatbox", StringComparison.OrdinalIgnoreCase)
                || automationId.Contains("messagebox", StringComparison.OrdinalIgnoreCase)
                || automationId.Contains("input", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        return false;
    }

    private IUIAutomationElement? FindSendButton(IUIAutomationElement root, out List<string> buttonNames, out int totalButtons)
    {
        var all = FindSendButtons(root, out buttonNames, out totalButtons);
        return all.Count == 0 ? null : all[0];
    }

    /// <summary>Returns ALL Send-button matches ordered by the existing rank (exact-name index,
    /// then fragment index, composer-hinted first) with tree-order tie-break. Callers iterate in
    /// rank order and skip non-actionable picks (a disabled decoy in a menu/popover can shadow
    /// the real composer Send) instead of letting the first pick veto the window.</summary>
    private List<IUIAutomationElement> FindSendButtons(IUIAutomationElement root, out List<string> buttonNames, out int totalButtons)
    {
        buttonNames = new List<string>();
        totalButtons = 0;
        var buttons = root.FindAll(
            TreeScope.TreeScope_Descendants,
            GetAutomation().CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_ButtonControlTypeId));
        if (buttons is null || buttons.Length == 0)
            return new List<IUIAutomationElement>();

        totalButtons = buttons.Length;

        var candidates = new List<(IUIAutomationElement Element, string Name, string AutomationId)>();
        for (int i = 0; i < buttons.Length; i++)
        {
            var button = buttons.GetElement(i);
            string name = SafeName(button);
            string automationId = SafeAutomationId(button);
            candidates.Add((button, name, automationId));
            if (buttonNames.Count < ButtonNameCap)
                buttonNames.Add(string.IsNullOrEmpty(name) ? $"id='{automationId}'" : name);
        }

        // Rank each candidate with the original formula (per-name exact hinted/plain, then
        // per-fragment hinted/plain) and return ALL matches ordered by rank with tree-order
        // tie-break (stable sort by rank, tree index).
        var ranked = new List<(IUIAutomationElement Element, int Rank, int Index)>();
        for (int i = 0; i < candidates.Count; i++)
        {
            var (element, name, automationId) = candidates[i];
            bool hinted = IsComposerHinted(name, automationId);
            int rank;
            int exactIndex = Array.FindIndex(SendButtonNameCandidates,
                exact => string.Equals(name, exact, StringComparison.OrdinalIgnoreCase));
            if (exactIndex >= 0)
            {
                rank = exactIndex * 2 + (hinted ? 0 : 1);
            }
            else
            {
                int fragmentIndex = Array.FindIndex(SendButtonIdFragments,
                    fragment => automationId.Contains(fragment, StringComparison.OrdinalIgnoreCase)
                        || name.Contains(fragment, StringComparison.OrdinalIgnoreCase));
                if (fragmentIndex < 0)
                    continue;
                rank = SendButtonNameCandidates.Length * 2 + fragmentIndex * 2 + (hinted ? 0 : 1);
            }

            ranked.Add((element, rank, i));
        }

        ranked.Sort((a, b) =>
        {
            int c = a.Rank.CompareTo(b.Rank);
            return c != 0 ? c : a.Index.CompareTo(b.Index);
        });

        var ordered = new List<IUIAutomationElement>(ranked.Count);
        foreach (var (element, _, _) in ranked)
            ordered.Add(element);
        return ordered;
    }

    private static string SafeName(IUIAutomationElement element)
    {
        try { return element.CurrentName ?? string.Empty; } catch { return string.Empty; }
    }

    private static string SafeAutomationId(IUIAutomationElement element)
    {
        try { return element.CurrentAutomationId ?? string.Empty; } catch { return string.Empty; }
    }

    /// <summary>P2: truncate a control-text read to the decision prefix. A null/empty read stays
    /// null/empty so unknown-vs-empty semantics are preserved.</summary>
    private static string? CapText(string? text)
        => text is null || text.Length <= MaxInputTextChars ? text : text.Substring(0, MaxInputTextChars);

    /// <summary>P0/P1 guard: only enabled, on-screen buttons with a non-empty rect may be invoked.
    /// Hidden/disabled/offscreen matches (background-tree phantoms, "sender"/"sendgrid" lookalikes)
    /// are skipped with a diagnostic, never invoked and never veto the remaining windows.</summary>
    private static bool IsActionable(IUIAutomationElement element, out string reason)
    {
        reason = string.Empty;
        try
        {
            if (element.CurrentIsEnabled == 0)
            {
                reason = "disabled";
                return false;
            }
        }
        catch { reason = "IsEnabled unreadable"; return false; }

        try
        {
            if (element.CurrentIsOffscreen != 0)
            {
                reason = "offscreen";
                return false;
            }
        }
        catch { reason = "IsOffscreen unreadable"; return false; }

        try
        {
            var rect = element.CurrentBoundingRectangle;
            if (rect.right <= rect.left || rect.bottom <= rect.top)
            {
                reason = "empty rect";
                return false;
            }
        }
        catch { reason = "rect unreadable"; return false; }

        return true;
    }

    // Codex walls the composer off while the workspace has no usage left: a visible banner
    // ("You're out of Codex and Work usage", "Your workspace is out of credits…") plus an
    // "Add Credits" action, and Send is disabled by design. Reading that state is observation
    // only — no click, no focus change — and lets the flyout explain the real blocker instead
    // of reporting a locator regression.
    private static readonly string[] QuotaWallTextHints =
    {
        "out of credits",
        "out of codex",
        "add credits to continue",
        "hit your usage limit",
        "plus de crédits",
        "sin créditos",
        "keine credits",
        "sem créditos",
        "non ha più crediti",
    };

    private static readonly string[] QuotaWallButtonHints =
    {
        "add credit",
        "ajouter des crédits",
        "créditos",
        "credits hinzufügen",
    };

    private bool HasQuotaWall(IUIAutomationElement root)
    {
        IUIAutomation automation;
        try { automation = GetAutomation(); }
        catch { return false; }

        try
        {
            var texts = root.FindAll(
                TreeScope.TreeScope_Descendants,
                automation.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_TextControlTypeId));
            if (texts is not null)
            {
                for (int i = 0; i < texts.Length; i++)
                {
                    var text = texts.GetElement(i);
                    if (IsOnScreen(text) && IsQuotaWallText(SafeName(text)))
                        return true;
                }
            }
        }
        catch { /* best effort: a failed scan must not turn into a send result */ }

        try
        {
            var buttons = root.FindAll(
                TreeScope.TreeScope_Descendants,
                automation.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_ButtonControlTypeId));
            if (buttons is not null)
            {
                for (int i = 0; i < buttons.Length; i++)
                {
                    var button = buttons.GetElement(i);
                    if (!IsOnScreen(button))
                        continue;
                    string name = SafeName(button);
                    foreach (string hint in QuotaWallButtonHints)
                    {
                        if (name.Contains(hint, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }
        }
        catch { /* best effort */ }

        return false;
    }

    private static bool IsOnScreen(IUIAutomationElement element)
    {
        try { return element.CurrentIsOffscreen == 0; } catch { return false; }
    }

    private static bool IsQuotaWallText(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        foreach (string hint in QuotaWallTextHints)
        {
            if (name.Contains(hint, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Composer hint: a send-button id/name tied to the composer ("composer", "prompt",
    /// "chat") is preferred over chrome lookalikes when several buttons share the Send name.</summary>
    private static bool IsComposerHinted(string name, string automationId)
        => name.Contains("composer", StringComparison.OrdinalIgnoreCase)
        || name.Contains("prompt", StringComparison.OrdinalIgnoreCase)
        || name.Contains("chat", StringComparison.OrdinalIgnoreCase)
        || automationId.Contains("composer", StringComparison.OrdinalIgnoreCase)
        || automationId.Contains("prompt", StringComparison.OrdinalIgnoreCase)
        || automationId.Contains("chat", StringComparison.OrdinalIgnoreCase);

    /// <summary>Logs the Codex window's control tree (type, name, automation id) to help pin the
    /// send-button locator. Only runs when <c>CODEXQUOTA_DUMP_CODEX_UI=1</c>.</summary>
    private void DumpTree(IUIAutomationElement root)
    {
        IUIAutomationTreeWalker walker;
        var automation = GetAutomation();
        try { walker = automation.RawViewWalker; }
        catch { walker = automation.ControlViewWalker; }

        var lines = new List<string>();
        void Walk(IUIAutomationElement element, int depth)
        {
            if (depth > 30 || lines.Count > 2000)
                return;
            string type;
            try { type = element.CurrentLocalizedControlType ?? "?"; } catch { type = "?"; }
            lines.Add($"{new string(' ', depth * 2)}{element.CurrentControlType} name='{SafeName(element)}' id='{SafeAutomationId(element)}' (\"{type}\")");

            try
            {
                var child = walker.GetFirstChildElement(element);
                int siblings = 0;
                while (child is not null && siblings < 200)
                {
                    Walk(child, depth + 1);
                    child = walker.GetNextSiblingElement(child);
                    siblings++;
                }
            }
            catch { /* subtree not navigable -- continue up */ }
        }

        try { Walk(root, 0); } catch { /* best effort */ }
        Log.Information("Codex UI tree dump:\n" + string.Join(Environment.NewLine, lines));

        int buttonCount = -1;
        try
        {
            var buttons = root.FindAll(
                TreeScope.TreeScope_Descendants,
                GetAutomation().CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_ButtonControlTypeId));
            buttonCount = buttons?.Length ?? -1;
        }
        catch { /* best effort */ }

        Log.Information($"Codex UI dump summary: {lines.Count} elements logged"
            + (buttonCount >= 0 ? $", {buttonCount} buttons" : string.Empty));
    }
}
