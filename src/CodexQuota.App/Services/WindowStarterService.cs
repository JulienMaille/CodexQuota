using System;
using System.Threading.Tasks;
using CodexQuota.Diagnostics;
using CodexQuota.Usage;

namespace CodexQuota.Services;

public enum WindowStarterState
{
    Disabled,
    /// <summary>Waiting for the configured local time of day (or a failed-send retry).</summary>
    Waiting,
    /// <summary>The scheduled time is due; checking usage and sending.</summary>
    Starting,
}

public enum WindowStarterOutcome
{
    None,
    /// <summary>The short message was sent, so a fresh session window has started.</summary>
    Sent,
    /// <summary>A session window was already running at the scheduled time, so nothing was sent.</summary>
    SkippedWindowActive,
    SkippedWeeklyLimit,
    NoUsageData,
    /// <summary>The Codex CLI was not found on PATH.</summary>
    CodexCliMissing,
    SendFailed,
    TimedOut,
}

/// <summary>Immutable status snapshot for the UI.</summary>
public sealed class WindowStarterStatus
{
    public WindowStarterState State { get; init; }
    public TimeSpan TimeOfDay { get; init; }
    public string Model { get; init; } = string.Empty;
    public DateTimeOffset? NextRunAt { get; init; }
    public WindowStarterOutcome Outcome { get; init; }
    public DateTimeOffset? OutcomeAt { get; init; }
    public string? OutcomeDetail { get; init; }
}

/// <summary>
/// Daily window starter: at a chosen local time, sends one short prompt through the Codex CLI so a
/// fresh five-hour session window begins (typically early morning, before the first real prompt).
/// It never sends when a window is already running or the weekly allowance is exhausted, and it
/// retries transient send failures once a minute for a few attempts. Unlike
/// <see cref="AutoSendService"/> this does not touch the Codex desktop window and does not need it
/// to be open.
/// </summary>
public sealed class WindowStarterService
{
    /// <summary>Short and deliberately tool-free: it only needs to start the window.</summary>
    public const string DefaultMessage = "Reply OK. Do not use tools or inspect files.";

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);
    private const int MaxSendAttempts = 5;

    private readonly object _gate = new();
    private readonly IWindowStarterStore _store;
    private readonly ICodexPromptSender _sender;
    private readonly Func<UsageSnapshot?> _getSnapshot;
    private readonly Func<Task> _forceRefresh;
    private readonly Func<DateTimeOffset> _now;
    private readonly IAutoSendScheduler _scheduler;

    private bool _started;
    private WindowStarterState _state;
    private TimeSpan _timeOfDay;
    private string _model = string.Empty;
    private DateTimeOffset? _nextRunAt;
    private int _attempts;
    private WindowStarterOutcome _outcome;
    private DateTimeOffset? _outcomeAt;
    private string? _outcomeDetail;

    public event Action<WindowStarterStatus>? StatusChanged;

    public WindowStarterService(
        IWindowStarterStore store,
        ICodexPromptSender sender,
        Func<UsageSnapshot?> getSnapshot,
        Func<Task> forceRefresh,
        Func<DateTimeOffset> localNow,
        IAutoSendScheduler scheduler)
    {
        _store = store;
        _sender = sender;
        _getSnapshot = getSnapshot;
        _forceRefresh = forceRefresh;
        _now = localNow;
        _scheduler = scheduler;
    }

    public static WindowStarterService Instance { get; } = CreateDefault();

    private static WindowStarterService CreateDefault()
    {
        var coordinator = UsageCoordinator.Instance;
        return new WindowStarterService(
            new WindowStarterSettings(),
            new CodexCliPromptSender(),
            getSnapshot: () => coordinator.LastState is { Ok: true } result ? result.Fetch!.Usage : null,
            forceRefresh: () => coordinator.FetchAndPublishAsync(force: true),
            localNow: () => DateTimeOffset.Now,
            scheduler: new TimerAutoSendScheduler());
    }

    /// <summary>Loads the persisted schedule and (when enabled) arms the next daily trigger. Idempotent.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started)
                return;
            _started = true;
        }

        bool enabled;
        int minutes;
        string model;
        try
        {
            enabled = _store.Enabled;
            minutes = WindowStarterSettings.NormalizeMinutes(_store.TimeOfDayMinutes);
            model = WindowStarterSettings.NormalizeModel(_store.Model);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Window starter could not read its settings");
            enabled = false;
            minutes = WindowStarterSettings.DefaultTimeOfDayMinutes;
            model = string.Empty;
        }

        lock (_gate)
        {
            _timeOfDay = TimeSpan.FromMinutes(minutes);
            _model = model;
            _attempts = 0;
            if (enabled)
            {
                _state = WindowStarterState.Waiting;
                _nextRunAt = ComputeNextRun(_now());
            }
            else
            {
                _state = WindowStarterState.Disabled;
                _nextRunAt = null;
            }
        }

        if (!enabled)
            return;

        Log.Information($"Window starter armed for {_timeOfDay:hh\\:mm} local (next {_nextRunAt:O})");
        Reschedule();
        PublishStatus();
    }

    /// <summary>Detaches the timer. Idempotent.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (!_started)
                return;
            _started = false;
        }

        _scheduler.Cancel();
    }

    public WindowStarterStatus Status
    {
        get
        {
            lock (_gate)
            {
                return BuildStatusLocked();
            }
        }
    }

    /// <summary>Applies a new schedule. The time of day is local wall-clock time; a disabled
    /// schedule cancels the pending trigger (an in-flight send is allowed to finish).</summary>
    public void Configure(bool enabled, TimeSpan timeOfDay, string? model = null)
    {
        int minutes = WindowStarterSettings.NormalizeMinutes((int)timeOfDay.TotalMinutes);
        string normalizedModel = WindowStarterSettings.NormalizeModel(model);
        _store.Enabled = enabled;
        _store.TimeOfDayMinutes = minutes;
        _store.Model = normalizedModel;

        lock (_gate)
        {
            _timeOfDay = TimeSpan.FromMinutes(minutes);
            _model = normalizedModel;
            _attempts = 0;
            _outcome = WindowStarterOutcome.None;
            _outcomeAt = null;
            _outcomeDetail = null;

            if (enabled)
            {
                _state = WindowStarterState.Waiting;
                _nextRunAt = ComputeNextRun(_now());
            }
            else
            {
                _state = WindowStarterState.Disabled;
                _nextRunAt = null;
            }
        }

        if (enabled)
        {
            Log.Information($"Window starter configured for {_timeOfDay:hh\\:mm} local (next {_nextRunAt:O})");
            Reschedule();
        }
        else
        {
            Log.Information("Window starter disabled");
            _scheduler.Cancel();
        }

        PublishStatus();
    }

    /// <summary>Next occurrence of the local time of day, strictly after <paramref name="now"/>.</summary>
    internal static DateTimeOffset ComputeNextRun(DateTimeOffset now, TimeSpan timeOfDay)
    {
        var candidate = new DateTimeOffset(
            now.Year, now.Month, now.Day,
            timeOfDay.Hours, timeOfDay.Minutes, 0,
            now.Offset);
        return candidate <= now ? candidate.AddDays(1) : candidate;
    }

    private DateTimeOffset ComputeNextRun(DateTimeOffset now)
        => ComputeNextRun(now, _timeOfDay);

    private void Reschedule(TimeSpan? minDelay = null)
    {
        TimeSpan delay;
        lock (_gate)
        {
            if (_state != WindowStarterState.Waiting || _nextRunAt is not { } next)
                return;
            delay = next - _now();
        }

        if (delay < TimeSpan.Zero)
            delay = TimeSpan.Zero;
        if (minDelay is { } floor && delay < floor)
            delay = floor;

        _scheduler.Schedule(delay, OnDue);
    }

    private void OnDue()
    {
        TimeSpan prematureDelay = TimeSpan.Zero;
        lock (_gate)
        {
            // A disabled schedule or an in-flight attempt owns the trigger; only one attempt at a time.
            if (_state != WindowStarterState.Waiting)
                return;

            // Timer rounding can fire a few ticks before the local minute. Do not claim the day
            // early: that would send once now and again when the real minute arrives. Retries
            // (_attempts > 0) deliberately run ahead of the next day's trigger.
            if (_attempts == 0 && _nextRunAt is { } due && _now() < due)
            {
                prematureDelay = due - _now();
            }
            else
            {
                _state = WindowStarterState.Starting;
                _attempts++;
                // Reflect the upcoming day immediately so the UI never shows a past "next" time while
                // the attempt runs (or while a retry is pending).
                _nextRunAt = ComputeNextRun(_now());
            }
        }

        if (prematureDelay > TimeSpan.Zero)
        {
            _scheduler.Schedule(prematureDelay, OnDue);
            return;
        }

        PublishStatus();
        _ = AttemptAsync();
    }

    private async Task AttemptAsync()
    {
        UsageSnapshot? usage = null;
        try
        {
            await _forceRefresh().ConfigureAwait(false);
            usage = _getSnapshot();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Window starter usage refresh failed");
        }

        if (usage is null || !usage.HasPrimaryWindow)
        {
            Finish(WindowStarterOutcome.NoUsageData, "usage data is unavailable");
            return;
        }

        if (usage.Secondary is { UsedPercent: >= 100 })
        {
            Log.Information("Window starter skipped: weekly limit exhausted");
            Finish(WindowStarterOutcome.SkippedWeeklyLimit, "weekly limit exhausted");
            return;
        }

        // UsedPercent > 0 means a five-hour window is already running; sending would only spend
        // allowance, not start an earlier window. On a retry it can also mean an earlier attempt's
        // prompt did land (for example after a timeout), so the window was started successfully.
        if (usage.Primary.UsedPercent > 0)
        {
            int attempt;
            lock (_gate)
            {
                attempt = _attempts;
            }

            if (attempt > 1)
            {
                Finish(WindowStarterOutcome.Sent, "window started by a retried prompt");
            }
            else
            {
                Log.Information("Window starter skipped: a session window is already running");
                Finish(WindowStarterOutcome.SkippedWindowActive, "a session window is already running");
            }

            return;
        }

        string modelSnapshot;
        lock (_gate)
        {
            modelSnapshot = _model;
        }

        CodexPromptSendResult result;
        string detail;
        try
        {
            (result, detail) = await Task.Run(() =>
            {
                var sendResult = _sender.Send(DefaultMessage, modelSnapshot, out string sendDetail);
                return (sendResult, sendDetail);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Window starter sender threw");
            result = CodexPromptSendResult.Failed;
            detail = ex.Message;
        }

        switch (result)
        {
            case CodexPromptSendResult.Sent:
                Log.Information($"Window starter sent its prompt ({detail})");
                Finish(WindowStarterOutcome.Sent, detail);
                return;
            case CodexPromptSendResult.ExecutableNotFound:
                Log.Warning($"Window starter failed: {detail}");
                Finish(WindowStarterOutcome.CodexCliMissing, detail);
                return;
        }

        WindowStarterOutcome outcome = result == CodexPromptSendResult.TimedOut
            ? WindowStarterOutcome.TimedOut
            : WindowStarterOutcome.SendFailed;

        bool retry;
        int attemptNumber;
        lock (_gate)
        {
            retry = _state == WindowStarterState.Starting && _attempts < MaxSendAttempts;
            attemptNumber = _attempts;
            if (retry)
                _state = WindowStarterState.Waiting;
        }

        if (retry)
        {
            Log.Information($"Window starter: send failed ({result}), retrying in 1 min (attempt {attemptNumber}/{MaxSendAttempts})");
            _scheduler.Schedule(RetryDelay, OnDue);
            PublishStatus();
            return;
        }

        Log.Warning($"Window starter finished: {outcome} ({detail})");
        Finish(outcome, detail);
    }

    /// <summary>Terminal transition for one daily attempt: records the outcome and arms tomorrow.</summary>
    private void Finish(WindowStarterOutcome outcome, string? detail)
    {
        TimeSpan delay;
        lock (_gate)
        {
            _outcome = outcome;
            _outcomeAt = _now();
            _outcomeDetail = detail;
            _attempts = 0;

            if (_state == WindowStarterState.Disabled)
            {
                delay = TimeSpan.Zero;
            }
            else
            {
                _state = WindowStarterState.Waiting;
                _nextRunAt = ComputeNextRun(_now());
                delay = _nextRunAt.Value - _now();
            }
        }

        if (delay > TimeSpan.Zero)
            _scheduler.Schedule(delay, OnDue);

        PublishStatus();
    }

    /// <summary>Caller must hold <see cref="_gate"/>.</summary>
    private WindowStarterStatus BuildStatusLocked()
    {
        return new WindowStarterStatus
        {
            State = _state,
            TimeOfDay = _timeOfDay,
            Model = _model,
            NextRunAt = _state == WindowStarterState.Waiting ? _nextRunAt : null,
            Outcome = _outcome,
            OutcomeAt = _outcomeAt,
            OutcomeDetail = _outcomeDetail,
        };
    }

    private void PublishStatus()
    {
        WindowStarterStatus status;
        lock (_gate)
        {
            status = BuildStatusLocked();
        }

        try
        {
            StatusChanged?.Invoke(status);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Window starter status subscriber failed");
        }
    }
}
