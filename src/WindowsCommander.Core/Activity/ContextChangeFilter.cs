using System.Text.RegularExpressions;

namespace WindowsCommander.Core.Activity;

/// <summary>
/// The optional filter of wait_for_context_change: a process name (a
/// case-insensitive substring, '.exe' optional, like find_window) and/or a
/// title regex (case-insensitive). A blocked entry has no title, so a title
/// filter never matches it.
/// </summary>
public static class ContextChangeFilter
{
    public static Func<ActivityEntry, bool> Create(string? processName, string? titlePattern)
    {
        var process = string.IsNullOrWhiteSpace(processName) ? null : StripExe(processName.Trim());
        Regex? title = null;
        if (!string.IsNullOrWhiteSpace(titlePattern))
        {
            try
            {
                title = new Regex(titlePattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            }
            catch (ArgumentException exception)
            {
                throw new ArgumentException($"title_regex is not a valid regular expression: {exception.Message}");
            }
        }

        return entry =>
        {
            if (process is not null && !entry.ProcessName.Contains(process, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (title is null)
            {
                return true;
            }

            if (entry.Title is null)
            {
                return false;
            }

            try
            {
                return title.IsMatch(entry.Title);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        };
    }

    private static string StripExe(string name)
    {
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }
}
