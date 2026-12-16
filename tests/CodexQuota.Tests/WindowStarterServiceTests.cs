using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CodexQuota.Services;
using CodexQuota.Usage;
using Xunit;

namespace CodexQuota.Tests;

/// <summary>
/// Pins the daily window starter: schedule the next local time, send only from an idle window,
/// honour the weekly limit, retry transient failures and never leave a second trigger armed.
/// </summary>
public class WindowStarterServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 8, 6, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan SevenAm = TimeSpan.FromHours(7);

    private sealed class FakeSender : ICodexPromptSender
    {
        public CodexPromptSendResult Result = CodexPromptSendResult.Sent;
        public string Detail = "turn.completed";
        public int InvokeCount;
        public string? LastMessage;
        public string? LastModel;
        public readonly Queue<CodexPromptSendResult> Sequence = new();
        public bool ThrowOnce;

        public CodexPromptSendResult Send(string message, string? model, out string detail)
        {
            InvokeCount++;
            LastMessage = message;
            LastModel = model;
            if (ThrowOnce)
            {
                ThrowOnce = false;
                throw new InvalidOperationException("boom");
            }

            detail = Detail;
            return Sequence.Count > 0 ? Sequence.Dequeue() : Result;
        }
    }

    private sealed class FakeStore : IWindowStarterStore
    {
        public bool Enabled { get; set; }
        public int TimeOfDayMinutes { get; set; } = WindowStarterSettings.DefaultTimeOfDayMinutes;
        public string Model { get; set; } = string.Empty;
    }

    private sealed class ManualScheduler : IAutoSendScheduler
    {
        public TimeSpan? LastDelay;
        public int ScheduleCount;
        public int CancelCount;
        private Action? _pending;

        public void Schedule(TimeSpan delay, Action callback)
        {
            LastDelay = delay;
            ScheduleCount++;
            _pending = callback;
        }

        public void Cancel()
        {
            CancelCount++;
            _pending = null;
        }

        /// <summary>Runs the pending trigger if any (and only once per schedule), like a real timer.</summary>
        public void Fire()
        {
            var callback = _pending;
            _pending = null;
            callback?.Invoke();
        }
    }

    private sealed class Harness
    {
        public FakeSender Sender = new();
        public FakeStore Store = new();
        public ManualScheduler Scheduler = new();
        public UsageSnapshot? Snapshot;
        public int ForceFetchCount;
        public DateTimeOffset Now = WindowStarterServiceTests.Now;

        public WindowStarterService Create()
        {
            var service = new WindowStarterService(
                Store,
                Sender,
                getSnapshot: () => Snapshot,
                forceRefresh: () =>
                {
                    ForceFetchCount++;
                    return Task.CompletedTask;
                },
                localNow: () => Now,
                scheduler: Scheduler);
            return service;
        }
    }

    private static UsageSnapshot Snapshot(double primaryUsed = 0, double weeklyUsed = 40)
        => new UsageSnapshot(new RateWindow(primaryUsed, 300, Now.AddHours(3), "reset"))
        {
            HasPrimaryWindow = true,
        }.WithSecondary(new RateWindow(weeklyUsed, 10080, Now.AddDays(2), "resets weekly"));

    [Fact]
    public void ConfigureSchedulesNextLocalTime()
    {
        var h = new Harness();
        var service = h.Create();

        service.Configure(enabled: true, SevenAm);

        Assert.Equal(WindowStarterState.Waiting, service.Status.State);
        Assert.Equal(Now.AddHours(1), service.Status.NextRunAt);
        Assert.Equal(TimeSpan.FromHours(1), h.Scheduler.LastDelay);
        Assert.True(h.Store.Enabled);
        Assert.Equal((int)SevenAm.TotalMinutes, h.Store.TimeOfDayMinutes);
    }

    [Fact]
    public void StartLoadsPersistedSchedule()
    {
        var h = new Harness();
        h.Store.Enabled = true;
        h.Store.TimeOfDayMinutes = 8 * 60;
        var service = h.Create();

        service.Start();

        Assert.Equal(WindowStarterState.Waiting, service.Status.State);
        Assert.Equal(TimeSpan.FromHours(8), service.Status.TimeOfDay);
        Assert.Equal(Now.AddHours(2), service.Status.NextRunAt);
        Assert.Equal(TimeSpan.FromHours(2), h.Scheduler.LastDelay);
    }

    [Fact]
    public void StartStaysDisabledWhenOff()
    {
        var h = new Harness();
        var service = h.Create();

        service.Start();

        Assert.Equal(WindowStarterState.Disabled, service.Status.State);
        Assert.Equal(0, h.Scheduler.ScheduleCount);
    }

    [Fact]
    public async Task DueSendsOnePromptAndRearmsTomorrow()
    {
        var h = new Harness();
        h.Snapshot = Snapshot(primaryUsed: 0);
        var service = h.Create();
        service.Configure(enabled: true, SevenAm);

        h.Now = Now.AddHours(1);
        h.Scheduler.Fire();

        await WaitForOutcome(service, WindowStarterOutcome.Sent);
        Assert.Equal(1, h.Sender.InvokeCount);
        Assert.Equal(WindowStarterService.DefaultMessage, h.Sender.LastMessage);
        Assert.Equal(string.Empty, h.Sender.LastModel);
        Assert.Equal(1, h.ForceFetchCount);
        Assert.Equal(WindowStarterState.Waiting, service.Status.State);
        Assert.Equal(h.Now.AddHours(24), service.Status.NextRunAt);
        Assert.Equal(TimeSpan.FromHours(24), h.Scheduler.LastDelay);
    }

    [Fact]
    public async Task ConfigureWithModelPersistsAndSendsWithIt()
    {
        var h = new Harness();
        h.Snapshot = Snapshot(primaryUsed: 0);
        var service = h.Create();

        service.Configure(enabled: true, SevenAm, "  test-model  ");

        Assert.Equal("test-model", h.Store.Model);
        Assert.Equal("test-model", service.Status.Model);

        h.Now = Now.AddHours(1);
        h.Scheduler.Fire();

        await WaitForOutcome(service, WindowStarterOutcome.Sent);
        Assert.Equal("test-model", h.Sender.LastModel);
    }

    [Fact]
    public async Task EarlyTimerTickDoesNotDoubleSend()
    {
        var h = new Harness();
        h.Snapshot = Snapshot();
        var service = h.Create();
        service.Configure(enabled: true, SevenAm);
        int initialSchedules = h.Scheduler.ScheduleCount;

        // Windows timers may fire a tick before the due time.
        h.Now = Now.AddHours(1).AddMilliseconds(-1);
        h.Scheduler.Fire();

        Assert.Equal(0, h.Sender.InvokeCount);
        Assert.Equal(WindowStarterState.Waiting, service.Status.State);
        Assert.Equal(initialSchedules + 1, h.Scheduler.ScheduleCount);
        Assert.True(h.Scheduler.LastDelay <= TimeSpan.FromMilliseconds(1));

        h.Now = Now.AddHours(1);
        h.Scheduler.Fire();
        await WaitForOutcome(service, WindowStarterOutcome.Sent);
        Assert.Equal(1, h.Sender.InvokeCount);
    }

    [Fact]
    public async Task ActiveWindowIsNotTouched()
    {
        var h = new Harness();
        h.Snapshot = Snapshot(primaryUsed: 12);
        var service = h.Create();
        service.Configure(enabled: true, SevenAm);

        h.Now = Now.AddHours(1);
        h.Scheduler.Fire();

        await WaitForOutcome(service, WindowStarterOutcome.SkippedWindowActive);
        Assert.Equal(0, h.Sender.InvokeCount);
        Assert.Equal(WindowStarterState.Waiting, service.Status.State);
    }

    [Fact]
    public async Task ExhaustedWeeklyLimitSkipsTheSend()
    {
        var h = new Harness();
        h.Snapshot = Snapshot(primaryUsed: 0, weeklyUsed: 100);
        var service = h.Create();
        service.Configure(enabled: true, SevenAm);

        h.Now = Now.AddHours(1);
        h.Scheduler.Fire();

        await WaitForOutcome(service, WindowStarterOutcome.SkippedWeeklyLimit);
        Assert.Equal(0, h.Sender.InvokeCount);
    }

    [Fact]
    public async Task MissingUsageDataSkipsTheSend()
    {
        var h = new Harness();
        h.Snapshot = null;
        var service = h.Create();
        service.Configure(enabled: true, SevenAm);

        h.Now = Now.AddHours(1);
        h.Scheduler.Fire();

        await WaitForOutcome(service, WindowStarterOutcome.NoUsageData);
        Assert.Equal(0, h.Sender.InvokeCount);
    }

    [Fact]
    public async Task MissingCliIsTerminal()
    {
        var h = new Harness();
        h.Snapshot = Snapshot();
        h.Sender.Result = CodexPromptSendResult.ExecutableNotFound;
        h.Sender.Detail = "codex executable not found";
        var service = h.Create();
        service.Configure(enabled: true, SevenAm);

        h.Now = Now.AddHours(1);
        h.Scheduler.Fire();

        await WaitForOutcome(service, WindowStarterOutcome.CodexCliMissing);
        Assert.Equal(1, h.Sender.InvokeCount);
        Assert.Equal(WindowStarterState.Waiting, service.Status.State);
        Assert.Equal(TimeSpan.FromHours(24), h.Scheduler.LastDelay);
    }

    [Fact]
    public async Task FailedSendRetriesAfterOneMinuteThenSucceeds()
    {
        var h = new Harness();
        h.Snapshot = Snapshot();
        h.Sender.Sequence.Enqueue(CodexPromptSendResult.Failed);
        h.Sender.Sequence.Enqueue(CodexPromptSendResult.Sent);
        var service = h.Create();
        service.Configure(enabled: true, SevenAm);

        h.Now = Now.AddHours(1);
        h.Scheduler.Fire();
        await WaitUntil(() => h.Sender.InvokeCount == 1);
        await WaitUntil(() => h.Scheduler.ScheduleCount == 2);

        Assert.Equal(TimeSpan.FromMinutes(1), h.Scheduler.LastDelay);
        Assert.Equal(WindowStarterState.Waiting, service.Status.State);
        Assert.Equal(WindowStarterOutcome.None, service.Status.Outcome);

        h.Scheduler.Fire();
        await WaitForOutcome(service, WindowStarterOutcome.Sent);
        Assert.Equal(2, h.Sender.InvokeCount);
    }

    [Fact]
    public async Task RetrySeesTheStartedWindowAndStopsWithoutResending()
    {
        var h = new Harness();
        h.Snapshot = Snapshot();
        h.Sender.Result = CodexPromptSendResult.TimedOut;
        var service = h.Create();
        service.Configure(enabled: true, SevenAm);

        h.Now = Now.AddHours(1);
        h.Scheduler.Fire();
        await WaitUntil(() => h.Scheduler.ScheduleCount == 2);

        // The timed-out prompt actually landed: usage now shows a running window.
        h.Snapshot = Snapshot(primaryUsed: 3);
        h.Scheduler.Fire();

        await WaitForOutcome(service, WindowStarterOutcome.Sent);
        Assert.Equal(1, h.Sender.InvokeCount);
    }

    [Fact]
    public async Task ThrowingSenderIsRetried()
    {
        var h = new Harness();
        h.Snapshot = Snapshot();
        h.Sender.ThrowOnce = true;
        var service = h.Create();
        service.Configure(enabled: true, SevenAm);

        h.Now = Now.AddHours(1);
        h.Scheduler.Fire();
        await WaitUntil(() => h.Scheduler.ScheduleCount == 2);

        Assert.Equal(TimeSpan.FromMinutes(1), h.Scheduler.LastDelay);
        Assert.Equal(WindowStarterState.Waiting, service.Status.State);

        h.Scheduler.Fire();
        await WaitForOutcome(service, WindowStarterOutcome.Sent);
        Assert.Equal(2, h.Sender.InvokeCount);
    }

    [Fact]
    public void DisablingCancelsThePendingTrigger()
    {
        var h = new Harness();
        var service = h.Create();
        service.Configure(enabled: true, SevenAm);

        service.Configure(enabled: false, SevenAm);

        Assert.Equal(WindowStarterState.Disabled, service.Status.State);
        Assert.Null(service.Status.NextRunAt);
        Assert.False(h.Store.Enabled);
        Assert.True(h.Scheduler.CancelCount > 0);

        h.Scheduler.Fire();
        Assert.Equal(0, h.Sender.InvokeCount);
    }

    [Fact]
    public void TimeAlreadyPassedSchedulesTomorrow()
    {
        var next = WindowStarterService.ComputeNextRun(Now.AddHours(2), SevenAm);

        Assert.Equal(Now.AddHours(25), next);
    }

    private static async Task WaitForOutcome(WindowStarterService service, WindowStarterOutcome expected)
        => await WaitUntil(() => service.Status.Outcome == expected);

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(condition(), "condition not reached within timeout");
    }
}
