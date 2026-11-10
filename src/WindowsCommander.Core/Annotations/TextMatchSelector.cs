using System.Text;
using WindowsCommander.Core.Models;

namespace WindowsCommander.Core.Annotations;

// One OCR-recognised word and its virtual-screen bounds.
public sealed record OcrWordBox(string Text, RectBounds Bounds);

// One OCR-recognised line: its text as the engine reports it plus its words.
public sealed record OcrLineBox(string Text, IReadOnlyList<OcrWordBox> Words);

// The chosen match for a text target. Quality is "exact", "partial" (the
// query is part of a longer word) or "fuzzy" (close, e.g. an OCR misread).
// CandidateCount is how many runs scored as well as the winner, so a caller
// can tell an ambiguous match ("OK" appears 3 times) from a unique one.
public sealed record TextMatch(string MatchedText, RectBounds Bounds, double Score, string Quality, int CandidateCount);

/// <summary>
/// Picks the on-screen text that best matches a query from OCR output, at
/// word granularity, so "Save" inside the line "Save As..." frames just the
/// word "Save", not the whole line. Pure: no OCR, no screen access.
/// </summary>
public static class TextMatchSelector
{
    // Below this similarity a fuzzy candidate is not a match at all.
    public const double FuzzyThreshold = 0.75;

    public static TextMatch? Select(IReadOnlyList<OcrLineBox> lines, string query, IReadOnlyList<RectBounds>? exclude = null)
    {
        var queryWords = Tokenize(query);
        if (queryWords.Count == 0)
        {
            return null;
        }

        var queryJoined = string.Join(' ', queryWords);
        var candidates = new List<(string Text, RectBounds Bounds, double Score, string Quality)>();

        foreach (var line in lines)
        {
            var words = line.Words
                .Select(word => (Word: word, Normal: Normalize(word.Text)))
                .Where(entry => entry.Normal.Length > 0)
                .ToArray();

            // Runs of the query's word count, and one word longer/shorter, so
            // a split or merged word still matches.
            for (var runLength = Math.Max(1, queryWords.Count - 1); runLength <= queryWords.Count + 1; runLength++)
            {
                for (var start = 0; start + runLength <= words.Length; start++)
                {
                    var run = words.Skip(start).Take(runLength).ToArray();
                    var runJoined = string.Join(' ', run.Select(entry => entry.Normal));
                    var bounds = Union(run.Select(entry => entry.Word.Bounds));
                    var text = string.Join(' ', run.Select(entry => entry.Word.Text));

                    if (runJoined == queryJoined)
                    {
                        candidates.Add((text, bounds, 1.0, "exact"));
                        continue;
                    }

                    var similarity = Similarity(runJoined, queryJoined);
                    if (similarity >= FuzzyThreshold)
                    {
                        candidates.Add((text, bounds, 0.5 + 0.4 * similarity, "fuzzy"));
                    }
                }
            }

            // A single-word query inside a longer word ("File" in "Filename:").
            if (queryWords.Count == 1)
            {
                foreach (var entry in words)
                {
                    if (entry.Normal != queryJoined && entry.Normal.Contains(queryJoined, StringComparison.Ordinal))
                    {
                        var ratio = (double)queryJoined.Length / entry.Normal.Length;
                        candidates.Add((entry.Word.Text, entry.Word.Bounds, 0.6 + 0.3 * ratio, "partial"));
                    }
                }
            }
        }

        var usable = candidates
            .Where(candidate => exclude is null || !exclude.Any(rect => ContainsCenter(rect, candidate.Bounds)))
            .ToArray();
        if (usable.Length == 0)
        {
            return null;
        }

        var bestScore = usable.Max(candidate => candidate.Score);

        // Among equal scores prefer reading order: top to bottom, left to right.
        var ties = usable
            .Where(candidate => Math.Abs(candidate.Score - bestScore) < 1e-9)
            .OrderBy(candidate => candidate.Bounds.Y)
            .ThenBy(candidate => candidate.Bounds.X)
            .ToArray();
        var winner = ties[0];
        var distinct = ties.Select(candidate => candidate.Bounds).Distinct().Count();

        return new TextMatch(winner.Text, winner.Bounds, Math.Round(winner.Score, 3), winner.Quality, distinct);
    }

    public static IReadOnlyList<string> Tokenize(string text)
    {
        return text
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize)
            .Where(word => word.Length > 0)
            .ToArray();
    }

    // Lower-case, with surrounding punctuation stripped ("Save..." -> "save").
    public static string Normalize(string word)
    {
        var trimmed = word.Trim().Trim('.', ',', ':', ';', '!', '?', '"', '\'', '(', ')', '[', ']', '{', '}', '…', '“', '”', '‘', '’');
        return trimmed.ToLowerInvariant().Normalize(NormalizationForm.FormC);
    }

    // 1 - normalised Levenshtein distance.
    public static double Similarity(string left, string right)
    {
        if (left.Length == 0 && right.Length == 0)
        {
            return 1;
        }

        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return 1.0 - (double)previous[right.Length] / Math.Max(left.Length, right.Length);
    }

    public static RectBounds Union(IEnumerable<RectBounds> rects)
    {
        var list = rects.ToArray();
        var left = list.Min(rect => rect.X);
        var top = list.Min(rect => rect.Y);
        var right = list.Max(rect => rect.Right);
        var bottom = list.Max(rect => rect.Bottom);
        return new RectBounds(left, top, right - left, bottom - top);
    }

    private static bool ContainsCenter(RectBounds container, RectBounds rect)
    {
        var centerX = rect.X + rect.Width / 2.0;
        var centerY = rect.Y + rect.Height / 2.0;
        return centerX >= container.X && centerX <= container.Right && centerY >= container.Y && centerY <= container.Bottom;
    }
}
