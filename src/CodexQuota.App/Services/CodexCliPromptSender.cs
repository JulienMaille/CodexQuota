using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace CodexQuota.Services;

public enum CodexPromptSendResult
{
    Sent,
    /// <summary>No <c>codex</c> executable was found on PATH (or via CODEX_EXECUTABLE).</summary>
    ExecutableNotFound,
    TimedOut,
    Failed,
}

/// <summary>Sends a prompt through the Codex CLI without the desktop app being involved.</summary>
public interface ICodexPromptSender
{
    /// <param name="model">Optional model override; null/empty means the CLI default.</param>
    CodexPromptSendResult Send(string message, string? model, out string detail);
}

/// <summary>
/// Runs <c>codex exec</c> headlessly (the same approach as codex-5h-limit-starter) so a short
/// message can start a fresh session window even when the Codex desktop window is closed. The
/// run is sandboxed read-only, skips user config (no MCP servers) and skips the git-repo check;
/// it only confirms success when the CLI reports a completed turn and exits cleanly.
/// </summary>
public sealed class CodexCliPromptSender : ICodexPromptSender
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromMinutes(2);
    private const int MaxDetailChars = 400;

    private readonly Func<string?> _resolveExecutable;

    public CodexCliPromptSender()
        : this(ResolveExecutable)
    {
    }

    internal CodexCliPromptSender(Func<string?> resolveExecutable)
    {
        _resolveExecutable = resolveExecutable;
    }

    public CodexPromptSendResult Send(string message, string? model, out string detail)
    {
        detail = string.Empty;

        string? executable = _resolveExecutable();
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
        {
            detail = "codex executable not found (install the Codex CLI or set CODEX_EXECUTABLE)";
            return CodexPromptSendResult.ExecutableNotFound;
        }

        string stateDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CodexQuota",
            "window-starter");
        try
        {
            Directory.CreateDirectory(stateDirectory);
        }
        catch (Exception ex)
        {
            // --cd needs an existing directory; fall back to the user profile.
            Diagnostics.Log.Warning(ex, "Window starter could not create its working directory");
            stateDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        var arguments = BuildArguments(message, model, stateDirectory);

        var startInfo = new ProcessStartInfo
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = stateDirectory,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        string extension = Path.GetExtension(executable);
        bool viaCommandShell = extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase);
        if (viaCommandShell)
        {
            // CreateProcess cannot start a batch file directly; cmd /c runs it. /s keeps the outer
            // quotes intact so an executable path with spaces is not split.
            startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } comSpec
                ? comSpec
                : "cmd.exe";
            startInfo.Arguments = $"/d /s /c \"\"{executable}\" {JoinQuoted(arguments)}\"";
        }
        else
        {
            startInfo.FileName = executable;
            foreach (string argument in arguments)
                startInfo.ArgumentList.Add(argument);
        }

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                detail = "codex process could not be started";
                return CodexPromptSendResult.Failed;
            }

            // Drain both pipes before waiting: a full stderr buffer could otherwise deadlock.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            // Non-interactive: closing stdin gives the child EOF instead of leaving a pipe open.
            try { process.StandardInput.Close(); } catch { /* best effort */ }

            if (!process.WaitForExit((int)SendTimeout.TotalMilliseconds))
            {
                TryKill(process);
                detail = $"codex exec timed out after {SendTimeout.TotalMinutes:0} min";
                return CodexPromptSendResult.TimedOut;
            }

            string stdout = stdoutTask.GetAwaiter().GetResult();
            string stderr = stderrTask.GetAwaiter().GetResult();

            bool completed = HasCompletedTurn(stdout);
            if (process.ExitCode == 0 && completed)
            {
                detail = "turn.completed";
                return CodexPromptSendResult.Sent;
            }

            detail = DescribeFailure(process.ExitCode, stderr, stdout, completed);
            return CodexPromptSendResult.Failed;
        }
        catch (Exception ex)
        {
            TryKill(process);
            detail = ex.Message;
            return CodexPromptSendResult.Failed;
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>Headless <c>codex exec</c> arguments. A non-empty normalized model adds <c>--model</c>;
    /// empty leaves the CLI built-in default (user config is skipped, so it is not the configured model).</summary>
    internal static List<string> BuildArguments(string message, string? model, string stateDirectory)
    {
        var arguments = new List<string>
        {
            "exec",
            "--ignore-user-config",
            "--sandbox", "read-only",
            "--skip-git-repo-check",
            "--json",
        };

        string normalizedModel = WindowStarterSettings.NormalizeModel(model);
        if (normalizedModel.Length > 0)
        {
            arguments.Add("--model");
            arguments.Add(normalizedModel);
        }

        arguments.Add("--cd");
        arguments.Add(stateDirectory);
        arguments.Add(message);
        return arguments;
    }

    /// <summary>Codex emits one JSON event per line; the CLI run is only successful once the turn completed.</summary>
    internal static bool HasCompletedTurn(string stdout)
    {
        foreach (string line in stdout.Split('\n'))
        {
            if (line.Trim().Length == 0)
                continue;

            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String
                    && type.GetString() == "turn.completed")
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // Diagnostics or partial lines mixed into stdout are not events; keep scanning.
            }
        }

        return false;
    }

    private static string DescribeFailure(int exitCode, string stderr, string stdout, bool completed)
    {
        string line = FirstLine(stderr);
        if (string.IsNullOrWhiteSpace(line))
            line = FirstLine(stdout);

        string reason = string.IsNullOrWhiteSpace(line)
            ? (completed ? $"codex exited with code {exitCode}" : "codex did not report a completed turn")
            : line;
        return reason.Length <= MaxDetailChars ? reason : reason.Substring(0, MaxDetailChars);
    }

    private static string FirstLine(string text)
    {
        foreach (string line in text.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length > 0)
                return trimmed;
        }

        return string.Empty;
    }

    internal static string JoinQuoted(IEnumerable<string> arguments)
    {
        var builder = new StringBuilder();
        foreach (string argument in arguments)
        {
            if (builder.Length > 0)
                builder.Append(' ');
            builder.Append('"').Append(argument.Replace("\"", "\\\"")).Append('"');
        }

        return builder.ToString();
    }

    private static void TryKill(Process? process)
    {
        if (process is null)
            return;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort: the process may have exited between the check and the kill.
        }
    }

    /// <summary>Finds the Codex CLI: CODEX_EXECUTABLE first, then PATH (preferring a real exe over npm's .cmd shim).</summary>
    internal static string? ResolveExecutable()
    {
        string? configured = Environment.GetEnvironmentVariable("CODEX_EXECUTABLE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string trimmed = configured.Trim().Trim('"');
            return File.Exists(trimmed) ? trimmed : null;
        }

        string[] names = { "codex.exe", "codex.cmd", "codex.bat", "codex" };
        string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string rawDirectory in path.Split(Path.PathSeparator))
        {
            string directory = rawDirectory.Trim().Trim('"');
            if (directory.Length == 0)
                continue;

            foreach (string name in names)
            {
                try
                {
                    string candidate = Path.Combine(directory, name);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch
                {
                    // An invalid PATH entry must not abort the search.
                }
            }
        }

        // The Codex desktop app bundles codex.exe under %LOCALAPPDATA%\OpenAI\Codex\bin\<hash>\
        // and rotates the hash directory over time, leaving PATH entries that point at a
        // since-removed folder. Fall back to the newest bundled CLI.
        try
        {
            string binRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OpenAI", "Codex", "bin");
            if (Directory.Exists(binRoot))
            {
                string? bundled = Directory
                    .EnumerateFiles(binRoot, "codex.exe", SearchOption.AllDirectories)
                    .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(bundled))
                    return bundled;
            }
        }
        catch
        {
            // An unreadable bin directory must not abort the search.
        }

        return null;
    }

    private static readonly object CatalogGate = new();
    private static CodexModelCatalog? _catalogCache;

    /// <summary>Loads (once per process) the model catalog reported by <c>codex debug models</c>:
    /// visible models ordered by catalog priority, with the priority-1 model as the default the CLI
    /// runs when no model is configured. Any failure yields an empty catalog (free-text entry still works).</summary>
    internal static CodexModelCatalog LoadModelCatalog()
    {
        lock (CatalogGate)
        {
            if (_catalogCache is { } cached)
                return cached;
        }

        CodexModelCatalog loaded = TryLoadModelCatalog();

        lock (CatalogGate)
        {
            _catalogCache = loaded;
            return loaded;
        }
    }

    private static CodexModelCatalog TryLoadModelCatalog()
    {
        string? executable = ResolveExecutable();
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            return CodexModelCatalog.Empty;

        var startInfo = new ProcessStartInfo
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        string extension = Path.GetExtension(executable);
        bool viaCommandShell = extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase);
        string[] catalogArgs = { "debug", "models" };
        if (viaCommandShell)
        {
            startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } comSpec
                ? comSpec
                : "cmd.exe";
            startInfo.Arguments = $"/d /s /c \"\"{executable}\" {JoinQuoted(catalogArgs)}\"";
        }
        else
        {
            startInfo.FileName = executable;
            foreach (string argument in catalogArgs)
                startInfo.ArgumentList.Add(argument);
        }

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
                return CodexModelCatalog.Empty;

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            try { process.StandardInput.Close(); } catch { /* best effort */ }

            if (!process.WaitForExit((int)TimeSpan.FromSeconds(15).TotalMilliseconds))
            {
                TryKill(process);
                return CodexModelCatalog.Empty;
            }

            string stdout = stdoutTask.GetAwaiter().GetResult();
            _ = stderrTask.GetAwaiter().GetResult();
            return process.ExitCode == 0 ? ParseModelCatalog(stdout) : CodexModelCatalog.Empty;
        }
        catch (Exception ex)
        {
            Diagnostics.Log.Warning(ex, "Window starter model catalog load failed");
            return CodexModelCatalog.Empty;
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>Parses <c>codex debug models</c> JSON (<c>{"models":[{slug, visibility, priority, ...}]}</c>).
    /// Only <c>list</c>-visibility models are offered, ordered by priority; the first is the catalog default.</summary>
    internal static CodexModelCatalog ParseModelCatalog(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            JsonElement models;
            if (root.ValueKind == JsonValueKind.Array)
                models = root;
            else if (root.ValueKind == JsonValueKind.Object
                     && root.TryGetProperty("models", out JsonElement modelsProperty)
                     && modelsProperty.ValueKind == JsonValueKind.Array)
                models = modelsProperty;
            else
                return CodexModelCatalog.Empty;

            var entries = new List<(int Priority, string Slug)>();
            foreach (JsonElement model in models.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object
                    || !model.TryGetProperty("slug", out JsonElement slugElement)
                    || slugElement.ValueKind != JsonValueKind.String)
                    continue;

                string? slug = slugElement.GetString();
                if (string.IsNullOrWhiteSpace(slug))
                    continue;

                if (model.TryGetProperty("visibility", out JsonElement visibilityElement)
                    && visibilityElement.ValueKind == JsonValueKind.String
                    && !string.Equals(visibilityElement.GetString(), "list", StringComparison.OrdinalIgnoreCase))
                    continue;

                int priority = model.TryGetProperty("priority", out JsonElement priorityElement)
                    && priorityElement.TryGetInt32(out int parsedPriority)
                    ? parsedPriority
                    : int.MaxValue;
                entries.Add((priority, slug));
            }

            List<string> slugs = entries
                .OrderBy(entry => entry.Priority)
                .ThenBy(entry => entry.Slug, StringComparer.Ordinal)
                .Select(entry => entry.Slug)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return new CodexModelCatalog(slugs, slugs.FirstOrDefault());
        }
        catch (JsonException)
        {
            return CodexModelCatalog.Empty;
        }
    }
}

/// <summary>Visible models from <c>codex debug models</c>, in catalog priority order.</summary>
internal sealed class CodexModelCatalog
{
    public static readonly CodexModelCatalog Empty = new(Array.Empty<string>(), null);

    public CodexModelCatalog(IReadOnlyList<string> slugs, string? defaultSlug)
    {
        Slugs = slugs;
        DefaultSlug = defaultSlug;
    }

    public IReadOnlyList<string> Slugs { get; }

    /// <summary>The priority-1 catalog model the CLI runs when no model is configured, if known.</summary>
    public string? DefaultSlug { get; }
}
