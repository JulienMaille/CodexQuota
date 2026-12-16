using System;
using System.Globalization;
using System.Threading.Tasks;
using CodexQuota.Diagnostics;
using CodexQuota.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CodexQuota.Controls;

/// <summary>
/// Daily window starter settings: enable a local time of day and the app sends one short prompt
/// through the Codex CLI to start a fresh five-hour session window. Talks to
/// <see cref="WindowStarterService.Instance"/> directly so the flyout needs no wiring of its own.
/// </summary>
public sealed partial class WindowStartSection : UserControl
{
    // Checked/Unchecked/SelectedTimeChanged fire during seeding; the guard keeps that from saving
    // a schedule before the control reflects the persisted one.
    private bool _initializing;

    public WindowStartSection()
    {
        InitializeComponent();
        ApplyLocalizedStrings();

        WindowStarterService.Instance.StatusChanged += OnStatusChanged;
        Unloaded += (_, _) => WindowStarterService.Instance.StatusChanged -= OnStatusChanged;
        Loaded += (_, _) =>
        {
            WindowStarterService.Instance.StatusChanged -= OnStatusChanged;
            WindowStarterService.Instance.StatusChanged += OnStatusChanged;
            ApplyStatus(WindowStarterService.Instance.Status);
        };

        SeedFromService();
        _ = LoadModelsAsync();
    }

    // Populates the model picker from `codex debug models` off the UI thread (once per process,
    // cached sender-side); failure just leaves the editable box with free-text entry.
    private async Task LoadModelsAsync()
    {
        CodexModelCatalog catalog;
        try
        {
            catalog = await Task.Run(() => CodexCliPromptSender.LoadModelCatalog()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "WindowStartSection model catalog load failed");
            return;
        }

        if (!DispatcherQueue.TryEnqueue(() => ApplyModelCatalog(catalog)))
            Log.Warning("WindowStartSection model catalog update dropped: DispatcherQueue unavailable.");
    }

    private void ApplyModelCatalog(CodexModelCatalog catalog)
    {
        if (catalog.Slugs.Count == 0)
            return;

        _initializing = true;
        try
        {
            string text = ModelBox.Text ?? string.Empty;
            ModelBox.ItemsSource = catalog.Slugs;
            ModelBox.Text = text;
            // Empty box sends the catalog default; show just its slug (localized prefixes crop).
            if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrEmpty(catalog.DefaultSlug))
                ModelBox.PlaceholderText = catalog.DefaultSlug;
        }
        finally
        {
            _initializing = false;
        }
    }

    private void ApplyLocalizedStrings()
    {
        EnableCheck.Content = AppStrings.Get("WindowStart.Enable");
        ToolTipService.SetToolTip(EnableCheck, AppStrings.Get("WindowStart.EnableTooltip"));
        ToolTipService.SetToolTip(StartTimePicker, AppStrings.Get("WindowStart.TimeTooltip"));
        ModelLabel.Text = AppStrings.Get("Labels.Model");
        ModelBox.PlaceholderText = AppStrings.Get("WindowStart.ModelPlaceholder");
        ToolTipService.SetToolTip(ModelBox, AppStrings.Get("WindowStart.ModelTooltip"));
    }

    private void SeedFromService()
    {
        var status = WindowStarterService.Instance.Status;
        _initializing = true;
        try
        {
            EnableCheck.IsChecked = status.State != WindowStarterState.Disabled;
            StartTimePicker.SelectedTime = status.TimeOfDay;
            ModelBox.Text = status.Model ?? string.Empty;
            ApplyStatus(status);
        }
        finally
        {
            _initializing = false;
        }
    }

    private void OnStatusChanged(WindowStarterStatus status)
    {
        // Status publishes arrive off the UI thread. If the queue is gone (shutdown), drop instead
        // of touching UI inline (RPC_E_WRONG_THREAD).
        if (!DispatcherQueue.TryEnqueue(() => ApplyStatus(status)))
            Log.Warning("WindowStartSection status update dropped: DispatcherQueue unavailable.");
    }

    private void ApplyStatus(WindowStarterStatus status)
    {
        _initializing = true;
        try
        {
            EnableCheck.IsChecked = status.State != WindowStarterState.Disabled;
            ModelBox.Text = status.Model ?? string.Empty;

            StatusText.Text = status.State switch
            {
                WindowStarterState.Disabled => AppStrings.Get("WindowStart.StatusDisabled"),
                WindowStarterState.Starting => AppStrings.Get("WindowStart.StatusStarting"),
                _ => status.Outcome == WindowStarterOutcome.None
                    ? AppStrings.Format("WindowStart.StatusWaiting", FormatInstant(status.NextRunAt))
                    : FormatOutcome(status),
            };

            ToolTipService.SetToolTip(StatusText, status.OutcomeDetail);
        }
        finally
        {
            _initializing = false;
        }
    }

    private static string FormatOutcome(WindowStarterStatus status)
    {
        string when = status.OutcomeAt is { } at
            ? at.ToLocalTime().ToString("t", CultureInfo.CurrentUICulture)
            : string.Empty;

        return status.Outcome switch
        {
            WindowStarterOutcome.Sent => AppStrings.Format("WindowStart.StatusSent", when),
            WindowStarterOutcome.SkippedWindowActive => AppStrings.Format("WindowStart.StatusSkippedActive", when),
            WindowStarterOutcome.SkippedWeeklyLimit => AppStrings.Format("WindowStart.StatusSkippedWeekly", when),
            WindowStarterOutcome.NoUsageData => AppStrings.Format("WindowStart.StatusNoUsage", when),
            WindowStarterOutcome.CodexCliMissing => AppStrings.Format("WindowStart.StatusNoCli", when),
            WindowStarterOutcome.TimedOut => AppStrings.Format("WindowStart.StatusTimedOut", when),
            WindowStarterOutcome.SendFailed => AppStrings.Format("WindowStart.StatusFailed", when),
            _ => AppStrings.Get("WindowStart.StatusDisabled"),
        };
    }

    private static string FormatInstant(DateTimeOffset? instant)
        => instant is { } value
            ? value.ToLocalTime().ToString("g", CultureInfo.CurrentUICulture)
            : "?";

    private void EnableCheck_Checked(object sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;
        ApplySchedule();
    }

    private void EnableCheck_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;
        ApplySchedule();
    }

    private void StartTimePicker_SelectedTimeChanged(TimePicker sender, TimePickerSelectedValueChangedEventArgs args)
    {
        if (_initializing)
            return;

        // Persist a time change even while the schedule is off, so enabling later uses it.
        ApplySchedule();
    }

    private void ModelBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_initializing)
            return;

        ApplySchedule();
    }

    private void ModelBox_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_initializing)
            return;

        ApplySchedule();
    }

    private void ApplySchedule()
    {
        TimeSpan time = StartTimePicker.SelectedTime
            ?? TimeSpan.FromMinutes(WindowStarterSettings.DefaultTimeOfDayMinutes);
        WindowStarterService.Instance.Configure(EnableCheck.IsChecked == true, time, ModelBox.Text);
    }
}
