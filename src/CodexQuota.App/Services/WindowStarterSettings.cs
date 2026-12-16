using System;
using System.Linq;

namespace CodexQuota.Services;

/// <summary>Persistence for the daily "start a 5h window" schedule.</summary>
public interface IWindowStarterStore
{
    bool Enabled { get; set; }

    /// <summary>Local time of day as minutes since midnight (0..1439).</summary>
    int TimeOfDayMinutes { get; set; }

    /// <summary>Optional CLI model override for the window-start prompt. Empty means the Codex CLI default.</summary>
    string Model { get; set; }
}

/// <summary>Registry-backed <see cref="IWindowStarterStore"/> under HKCU\Software\CodexQuota.</summary>
public sealed class WindowStarterSettings : IWindowStarterStore
{
    public const int DefaultTimeOfDayMinutes = 7 * 60;

    private const string KeyPath = @"Software\CodexQuota";
    private const string EnabledValueName = "WindowStartEnabled";
    private const string TimeOfDayValueName = "WindowStartMinutes";
    private const string ModelValueName = "WindowStartModel";

    public bool Enabled
    {
        get
        {
            try
            {
                return ReadInt(EnabledValueName, 0) != 0;
            }
            catch (Exception ex)
            {
                Diagnostics.Log.Warning(ex, "Window starter store read failed (Enabled)");
                return false;
            }
        }
        set => WriteInt(EnabledValueName, value ? 1 : 0);
    }

    public int TimeOfDayMinutes
    {
        get
        {
            int minutes = ReadInt(TimeOfDayValueName, DefaultTimeOfDayMinutes);
            return NormalizeMinutes(minutes);
        }
        set => WriteInt(TimeOfDayValueName, NormalizeMinutes(value));
    }

    public string Model
    {
        get
        {
            try
            {
                return NormalizeModel(ReadString(ModelValueName, string.Empty));
            }
            catch (Exception ex)
            {
                Diagnostics.Log.Warning(ex, "Window starter store read failed (Model)");
                return string.Empty;
            }
        }
        set => WriteString(ModelValueName, NormalizeModel(value));
    }

    /// <summary>A corrupt value must never produce a time outside the day; coerce it to the default.</summary>
    internal static int NormalizeMinutes(int minutes)
        => minutes is >= 0 and < 24 * 60 ? minutes : DefaultTimeOfDayMinutes;

    /// <summary>
    /// Coerces a model override to trimmed CLI-default form (empty). Anything that cannot be a
    /// single CLI argument (whitespace, a leading dash, absurd length) falls back to the default model.
    /// </summary>
    internal static string NormalizeModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return string.Empty;

        string trimmed = model.Trim();
        if (trimmed.Length > 128 || trimmed[0] == '-' || trimmed.Any(char.IsWhiteSpace))
            return string.Empty;

        return trimmed;
    }

    private static int ReadInt(string name, int defaultValue)
        => RegistrySettings.ReadInt(KeyPath, name, defaultValue);

    private static string ReadString(string name, string defaultValue)
        => RegistrySettings.ReadString(KeyPath, name, defaultValue);

    private static void WriteInt(string name, int value)
        => RegistrySettings.WriteInt(KeyPath, name, value, ex =>
            Diagnostics.Log.Warning(ex, $"Window starter store write failed ({name})"));

    private static void WriteString(string name, string value)
        => RegistrySettings.WriteString(KeyPath, name, value, ex =>
            Diagnostics.Log.Warning(ex, $"Window starter store write failed ({name})"));
}
