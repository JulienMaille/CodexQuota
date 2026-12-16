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
public sealed partial class CodexAppSender : ICodexAppSender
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
