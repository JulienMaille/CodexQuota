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
}
