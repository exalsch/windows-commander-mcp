using System.Text.RegularExpressions;

namespace WindowsCommander.Core.Activity;

/// <summary>
/// Windows whose content the screen-presence tools must not read: password
/// managers and private browsing windows by default. A blocked window is
/// recorded as "blocked" plus its process name only (no title, URL, focused
/// element or image).
///
/// Configured from WINDOWS_COMMANDER_ACTIVITY_BLOCKLIST: entries separated by
/// ';', each "process:&lt;name&gt;" (exact process name, '.exe' optional),
/// "title:&lt;regex&gt;" (case-insensitive) or a bare process name. Set
/// WINDOWS_COMMANDER_ACTIVITY_BLOCKLIST_DEFAULTS=0 to drop the defaults.
/// </summary>
public sealed class PrivacyBlockList
{
    public static readonly IReadOnlyList<string> DefaultProcesses = new[]
    {
        "KeePass", "KeePassXC", "1Password", "Bitwarden", "LastPass", "Dashlane",
        "Enpass", "RoboForm", "NordPass", "Keeper", "ProtonPass", "pwsafe", "CredentialUIBroker"
    };

    // Private / incognito windows of Edge, Chrome and Firefox, in English and
    // German, plus password managers that run inside another host process.
    public static readonly IReadOnlyList<string> DefaultTitlePatterns = new[]
    {
        @"\bInPrivate\b",
        @"\bIncognito\b",
        @"\bInkognito\b",
        @"Private Browsing",
        @"Privater Modus",
        @"\bKeePass(XC)?\b",
        @"\b1Password\b",
        @"\bBitwarden\b"
    };

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(50);

    private readonly HashSet<string> processes;
    private readonly IReadOnlyList<Regex> titles;

    public PrivacyBlockList(IEnumerable<string> processes, IEnumerable<string> titlePatterns)
    {
        this.processes = new HashSet<string>(processes.Select(NormalizeProcess).Where(name => name.Length > 0), StringComparer.OrdinalIgnoreCase);
        titles = titlePatterns
            .Select(pattern => new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout))
            .ToArray();
    }

    public static PrivacyBlockList Defaults { get; } = new(DefaultProcesses, DefaultTitlePatterns);

    public IReadOnlyCollection<string> Processes => processes;

    public IReadOnlyList<string> TitlePatterns => titles.Select(regex => regex.ToString()).ToArray();

    /// <summary>
    /// Builds the list from the two environment values. Malformed entries
    /// (an invalid regex) are skipped and reported in <paramref name="problems"/>
    /// so the server can log them instead of failing to start.
    /// </summary>
    public static PrivacyBlockList FromSettings(string? blocklist, string? useDefaults, out IReadOnlyList<string> problems)
    {
        var errors = new List<string>();
        var keepDefaults = !IsOff(useDefaults);
        var processNames = keepDefaults ? DefaultProcesses.ToList() : new List<string>();
        var titlePatterns = keepDefaults ? DefaultTitlePatterns.ToList() : new List<string>();

        foreach (var raw in (blocklist ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.StartsWith("title:", StringComparison.OrdinalIgnoreCase))
            {
                var pattern = raw["title:".Length..].Trim();
                try
                {
                    _ = new Regex(pattern, RegexOptions.None, RegexTimeout);
                    if (pattern.Length > 0)
                    {
                        titlePatterns.Add(pattern);
                    }
                }
                catch (ArgumentException exception)
                {
                    errors.Add($"Ignored block-list title pattern '{pattern}': {exception.Message}");
                }
            }
            else if (raw.StartsWith("process:", StringComparison.OrdinalIgnoreCase))
            {
                processNames.Add(raw["process:".Length..]);
            }
            else
            {
                processNames.Add(raw);
            }
        }

        problems = errors;
        return new PrivacyBlockList(processNames, titlePatterns);
    }

    public bool IsBlocked(string? processName, string? title)
    {
        if (!string.IsNullOrEmpty(processName) && processes.Contains(NormalizeProcess(processName)))
        {
            return true;
        }

        if (string.IsNullOrEmpty(title))
        {
            return false;
        }

        foreach (var regex in titles)
        {
            try
            {
                if (regex.IsMatch(title))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // A pathological title: err on the side of privacy.
                return true;
            }
        }

        return false;
    }

    private static string NormalizeProcess(string name)
    {
        var trimmed = name.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed[..^4] : trimmed;
    }

    private static bool IsOff(string? value)
    {
        return value is not null && value.Trim().ToLowerInvariant() is "0" or "false" or "no" or "off";
    }
}
