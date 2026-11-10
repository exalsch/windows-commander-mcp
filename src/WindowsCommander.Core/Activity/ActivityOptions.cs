namespace WindowsCommander.Core.Activity;

/// <summary>
/// Settings of the activity tracker, read from environment variables:
/// <list type="bullet">
/// <item>WINDOWS_COMMANDER_ACTIVITY=0 turns the tracker off (no hooks run).</item>
/// <item>WINDOWS_COMMANDER_ACTIVITY_DEBOUNCE_MS: how long the user must stay
/// before a switch counts (default 1500, 0..60000).</item>
/// <item>WINDOWS_COMMANDER_ACTIVITY_CAPACITY: ring buffer size (default 200,
/// 10..5000).</item>
/// <item>WINDOWS_COMMANDER_ACTIVITY_BLOCKLIST and
/// WINDOWS_COMMANDER_ACTIVITY_BLOCKLIST_DEFAULTS: see <see cref="PrivacyBlockList"/>.</item>
/// </list>
/// </summary>
public sealed record ActivityOptions(bool Enabled, TimeSpan Debounce, int Capacity, PrivacyBlockList BlockList, IReadOnlyList<string> Problems)
{
    public const int DefaultDebounceMs = 1500;
    public const int DefaultCapacity = 200;

    public static ActivityOptions Default { get; } = new(true, TimeSpan.FromMilliseconds(DefaultDebounceMs), DefaultCapacity, PrivacyBlockList.Defaults, Array.Empty<string>());

    public static ActivityOptions FromEnvironment(Func<string, string?> getVariable)
    {
        var problems = new List<string>();
        var enabled = getVariable("WINDOWS_COMMANDER_ACTIVITY")?.Trim().ToLowerInvariant() is not ("0" or "false" or "no" or "off");
        var debounce = ReadInt(getVariable, "WINDOWS_COMMANDER_ACTIVITY_DEBOUNCE_MS", DefaultDebounceMs, 0, 60000, problems);
        var capacity = ReadInt(getVariable, "WINDOWS_COMMANDER_ACTIVITY_CAPACITY", DefaultCapacity, 10, 5000, problems);
        var blockList = PrivacyBlockList.FromSettings(
            getVariable("WINDOWS_COMMANDER_ACTIVITY_BLOCKLIST"),
            getVariable("WINDOWS_COMMANDER_ACTIVITY_BLOCKLIST_DEFAULTS"),
            out var blockProblems);
        problems.AddRange(blockProblems);

        return new ActivityOptions(enabled, TimeSpan.FromMilliseconds(debounce), capacity, blockList, problems);
    }

    private static int ReadInt(Func<string, string?> getVariable, string name, int fallback, int min, int max, List<string> problems)
    {
        var raw = getVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        if (!int.TryParse(raw.Trim(), out var value))
        {
            problems.Add($"Ignored {name}='{raw}': not a whole number, using {fallback}.");
            return fallback;
        }

        return Math.Clamp(value, min, max);
    }
}
