using System.Reflection;

namespace ReTweak.Core;

/// <summary>What loading settings.json does with a value outside its rule's range.</summary>
public enum OutOfRange
{
    /// <summary>The whole section goes back to its defaults (with a problem logged).</summary>
    ResetSection,
    /// <summary>The value is brought into the range, the rest of the section kept.</summary>
    Clamp,
    /// <summary>An optional value is dropped (empty: yours applies).</summary>
    Drop,
}

/// <summary>
/// One numeric setting's rule, declared once in its section's table (<see cref="FanOptions.Rules"/>,
/// <see cref="AlertOptions.Rules"/>, <see cref="AppSettings.Rules"/>): its path in settings.json, its label and unit as the
/// Settings dialog words them, its range, and what loading does with a value outside it. The section's Validate, the load
/// repair (AppSettings.Checked) and the simulation's checks (each edge, the README) read it. The default isn't here: it's
/// the record's own initialiser, <c>Get(new FanOptions())</c>. Rules between fields (a target below its failsafe) stay code
/// beside their section, on these values.
/// </summary>
/// <param name="Label">The dialog's name for it; "{kind}" stands for an activity's name.</param>
/// <param name="Get">The value, or null for an optional one left empty.</param>
/// <param name="Whole">Stored as a whole number.</param>
/// <param name="Off">A value outside the range that's allowed and means off (the ceiling's 0).</param>
/// <param name="Message">The problem's wording when it isn't "{Label} must be {range}."; "{range}" and "{kind}" are filled in.</param>
/// <param name="Repair">For <see cref="OutOfRange.Clamp"/> and <see cref="OutOfRange.Drop"/>: its name in the load problem.
/// Clamped rules with one repair name are said in one line.</param>
public sealed record SettingRule<T>(string Path, string Label, double Min, double Max, string Unit, Func<T, double?> Get, Func<T, double?, T> Set,
                                    bool Whole = false, OutOfRange OnLoad = OutOfRange.ResetSection, double? Off = null,
                                    string? Message = null, string? Repair = null)
{
    /// <summary>The property's name (the path's last part).</summary>
    public string Name => Path[(Path.LastIndexOf('.') + 1)..];

    /// <summary>"60-90 °C"; one-sided (the other side is a rule between fields): "at least 30 °C", "at most 125 °C".</summary>
    public string Range => double.IsPositiveInfinity(Max) ? $"at least {Min:0.##} {Unit}"
                         : double.IsNegativeInfinity(Min) ? $"at most {Max:0.##} {Unit}" : $"{Min:0.##}-{Max:0.##} {Unit}";

    /// <summary>Within the range, the off value, or empty.</summary>
    public bool InRange(double? value) => value is not double v || (v >= Min && v <= Max) || v == Off;

    /// <summary>What's wrong with this value in <paramref name="section"/>, in the dialog's words, or null.</summary>
    public string? Problem(T section, string? kind = null) =>
        InRange(Get(section)) ? null
            : (Message ?? $"{Label} must be {{range}}{(Off is double off ? $" ({off:0.##} = off)" : "")}.")
              .Replace("{range}", Range).Replace("{kind}", kind);

    /// <summary><paramref name="section"/> with this value brought into the range (an empty one stays empty).</summary>
    public T Clamped(T section) => Get(section) is double v ? Set(section, Math.Clamp(v, Min, Max)) : section;

    /// <summary>The first problem of <paramref name="rules"/> in <paramref name="section"/>, in table order, or null.</summary>
    public static string? FirstProblem(IEnumerable<SettingRule<T>> rules, T section, string? kind = null) =>
        rules.Select(r => r.Problem(section, kind)).FirstOrDefault(p => p is not null);
}

/// <summary>A section of settings.json with its own checks (Fans, Alerts): <see cref="AppSettings.Problem"/> checks each.</summary>
public interface ISettingsSection
{
    /// <summary>Null when valid, else what's wrong, in the Settings dialog's words.</summary>
    string? Validate();
}

/// <summary>A setting's handling apart from its value (<see cref="SettingAttribute"/>).</summary>
[Flags]
public enum SettingPolicy
{
    None = 0,
    /// <summary>Set by answering (the window, or ReTweak.Cli --disclaimer), after the question was shown: --set refuses it.</summary>
    Answered = 1,
    /// <summary>This PC's own (its paths, its log, its answers): an import keeps the value here.</summary>
    ThisPc = 2,
}

/// <summary>Marks a settings property's <see cref="SettingPolicy"/>, once, on the property.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SettingAttribute(SettingPolicy policy) : Attribute
{
    public SettingPolicy Policy { get; } = policy;

    public static bool Has(PropertyInfo? property, SettingPolicy policy) =>
        property?.GetCustomAttribute<SettingAttribute>() is { } a && a.Policy.HasFlag(policy);
}
