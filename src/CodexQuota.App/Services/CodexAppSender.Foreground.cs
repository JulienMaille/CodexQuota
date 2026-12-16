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
}
