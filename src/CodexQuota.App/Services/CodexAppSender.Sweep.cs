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

public sealed partial class CodexAppSender
{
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
}
