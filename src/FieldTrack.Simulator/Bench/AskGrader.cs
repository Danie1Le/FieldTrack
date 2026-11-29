using System.Globalization;
using System.Text.RegularExpressions;

namespace FieldTrack.Simulator.Bench;

/// <summary>How a <c>bench ask</c> question's answer is compared with its ground truth (spec #182).</summary>
internal enum AskAnswerKind
{
    /// <summary>One number, correct within <see cref="AskExpectation.Tolerance"/>.</summary>
    Number,

    /// <summary>One value, such as a Geofence name or a severity, compared without regard to case.</summary>
    Exact,

    /// <summary>A set of names, such as Assets, compared without regard to order or case; the empty set is "none".</summary>
    Names,
}

/// <summary>What kind of answer a question expects.</summary>
/// <param name="Kind">How the answer is compared.</param>
/// <param name="Tolerance">For <see cref="AskAnswerKind.Number"/>: the largest difference from the truth still counted correct.</param>
internal sealed record AskExpectation(AskAnswerKind Kind, double Tolerance = 0);

/// <summary>The grader's verdict on one answer.</summary>
/// <param name="Correct">Whether the answer matches the ground truth.</param>
/// <param name="FinalLine">Whether the answer ended with the machine-readable final line; without it the answer is wrong.</param>
/// <param name="Given">The value on the final line, or null when there was none.</param>
internal sealed record AskVerdict(bool Correct, bool FinalLine, string? Given);

/// <summary>
/// Grades an Ask answer against the ground truth its question's SQL returned. The agent is told the exact final line to end with,
/// <c>ANSWER: &lt;value&gt;</c>, and only that line is graded: an answer without it is wrong, and counted as a miss (spec #182). Prose is
/// never graded, since it repeats the question's own names and numbers ("Generator 1", "the last 24 hours") and would credit them.
/// </summary>
internal static partial class AskGrader
{
    /// <summary>What the machine-readable final line starts with.</summary>
    public const string FinalLinePrefix = "ANSWER:";

    /// <summary>What the final line says for an empty set of names.</summary>
    public const string NoNames = "none";

    /// <summary>What the bench adds to a question so the agent ends with the final line the grader reads.</summary>
    public static string Instruction(AskAnswerKind kind) => kind switch
    {
        AskAnswerKind.Number => $"End your reply with a last line of exactly the form {FinalLinePrefix} <number>, with the number alone: no name, unit or other words.",
        AskAnswerKind.Exact => $"End your reply with a last line of exactly the form {FinalLinePrefix} <value>, with the value alone.",
        _ => $"End your reply with a last line of exactly the form {FinalLinePrefix} <name>; <name>; ... listing every name, separated by semicolons, or {FinalLinePrefix} {NoNames} if there are none.",
    };

    /// <summary>Grades <paramref name="answer"/>:<paramref name="truth"/> is the first column of the SQL's rows, as invariant text.</summary>
    public static AskVerdict Grade(AskExpectation expected, IReadOnlyList<string> truth, string answer)
    {
        // Small models dress the line up in markdown (**ANSWER:** 3); the line itself is still the answer.
        var last = answer.Split('\n').Select(line => line.Replace("*", string.Empty, StringComparison.Ordinal).Replace("`", string.Empty, StringComparison.Ordinal).Trim())
            .LastOrDefault(line => line.Length > 0) ?? string.Empty;
        if (last.StartsWith(FinalLinePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var given = last[FinalLinePrefix.Length..].Trim();
            return new AskVerdict(FinalLineMatches(expected, truth, given), FinalLine: true, given);
        }

        return new AskVerdict(Correct: false, FinalLine: false, Given: null);
    }

    private static bool FinalLineMatches(AskExpectation expected, IReadOnlyList<string> truth, string given) => expected.Kind switch
    {
        // A label before the number ("Haul truck 1: 4") is dropped; more than one number left is ambiguous, so wrong.
        AskAnswerKind.Number => Numbers(given[(given.LastIndexOf(':') + 1)..]).ToList() is [var number] && Near(expected, truth, number),
        AskAnswerKind.Exact => string.Equals(Bare(given), Bare(truth.Single()), StringComparison.OrdinalIgnoreCase),
        _ => (Bare(given).Equals(NoNames, StringComparison.OrdinalIgnoreCase) ? [] : NameSeparator().Split(given).Select(Bare).Where(name => name.Length > 0))
            .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(truth.Select(Bare)),
    };

    private static bool Near(AskExpectation expected, IReadOnlyList<string> truth, double number) =>
        Math.Abs(number - double.Parse(truth.Single(), CultureInfo.InvariantCulture)) <= expected.Tolerance;

    private static IEnumerable<double> Numbers(string text) =>
        NumberPattern().Matches(text).Select(match => double.Parse(match.Value.Replace(",", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture));

    // Quotes and a closing full stop are punctuation around the value, not part of it; a run of spaces is one space.
    private static string Bare(string value) => Spaces().Replace(value, " ").Trim().TrimEnd('.').Trim('"', '\'', ' ');

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // "a; b", "a, b", "a and b" and "a, b, and c" all list names.
    // shortcut: a name containing the word "and" would be split (none in the demo fleet); match known names first if one appears.
    [GeneratedRegex(@"[;,]|\band\b", RegexOptions.IgnoreCase)]
    private static partial Regex NameSeparator();

    [GeneratedRegex(@"-?\d{1,3}(?:,\d{3})+(?:\.\d+)?|-?\d+(?:\.\d+)?")]
    private static partial Regex NumberPattern();
}
