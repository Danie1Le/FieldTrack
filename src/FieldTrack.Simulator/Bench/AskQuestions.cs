using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FieldTrack.Simulator.Bench;

/// <summary>One question of <c>bench ask</c>.</summary>
/// <param name="Id">Unique within the file; results and follow-ups refer to it.</param>
/// <param name="Category">What the question exercises (counts, lists, extremes, time ranges, Geofences, follow-ups...); accuracy is reported per category.</param>
/// <param name="Question">What the user asks, in plain words.</param>
/// <param name="Expected">How the answer is graded.</param>
/// <param name="Sql">The read-only query whose first column is the ground truth: one row for a number or an exact value, one row per name for names. "Now" is the parameter <c>@as_of</c>, never the clock.</param>
/// <param name="FollowUpTo">The id of an earlier question whose turn (question and the agent's answer) comes before this one, as in a chat; null for a fresh conversation.</param>
internal sealed record AskQuestion(string Id, string Category, string Question, AskExpectation Expected, string Sql, string? FollowUpTo);

/// <summary>
/// The versioned question file of <c>bench ask</c> (spec #182): committed with its ground-truth SQL so anyone can rerun the bench, and
/// identified in every result by <see cref="Version"/> and <see cref="Sha256"/>, so only runs of the same questions are compared.
/// </summary>
/// <param name="Version">Raised whenever a question, its SQL or its grading changes.</param>
/// <param name="Sha256">Hash of the file's text with LF line endings, so every checkout of one commit gives the same hash.</param>
/// <param name="Questions">In the order they are asked.</param>
internal sealed partial record AskQuestionFile(int Version, string Sha256, IReadOnlyList<AskQuestion> Questions)
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    /// <summary>Reads and validates the question file at <paramref name="path"/>.</summary>
    /// <exception cref="SimulatorException">The file is missing or not a valid question file.</exception>
    public static AskQuestionFile Load(string path) =>
        File.Exists(path) ? Parse(File.ReadAllBytes(path)) : throw new SimulatorException($"Question file not found: {path}");

    /// <summary>Validates <paramref name="utf8"/> as a question file.</summary>
    /// <exception cref="SimulatorException">It is not valid JSON of the expected shape, or a question is incomplete or follows up a question not asked before it.</exception>
    public static AskQuestionFile Parse(byte[] utf8)
    {
        FileDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<FileDto>(utf8, _json);
        }
        catch (JsonException exception)
        {
            throw new SimulatorException($"The question file is not valid JSON of the expected shape: {exception.Message}", exception);
        }

        if (dto is not { Version: > 0, Questions.Count: > 0 })
        {
            throw new SimulatorException("The question file needs a version above 0 and at least one question.");
        }

        var questions = new List<AskQuestion>();
        foreach (var q in dto.Questions)
        {
            if (q is not { Id.Length: > 0, Category.Length: > 0, Question.Length: > 0, Sql.Length: > 0, Answer.Kind: { } kind } || q.Answer.Tolerance is < 0 or double.NaN)
            {
                throw new SimulatorException($"Question '{q?.Id}' needs an id, category, question, sql and answer kind (number, exact or names), and no negative tolerance.");
            }

            // A safety net for a reviewed file: comments are dropped first, so now/**/() still reads as now().
            if (ClockFunction().IsMatch(SqlComment().Replace(q.Sql, match => match.Value.StartsWith('\'') ? match.Value : " ")))
            {
                throw new SimulatorException($"Question '{q.Id}' reads the clock in its SQL; use @as_of, the run's start time, so every truth is taken at one instant and a recorded run can be graded again.");
            }

            if (questions.Any(earlier => earlier.Id == q.Id))
            {
                throw new SimulatorException($"Question id '{q.Id}' is used twice.");
            }

            if (q.FollowUpTo is not null && questions.All(earlier => earlier.Id != q.FollowUpTo))
            {
                throw new SimulatorException($"Question '{q.Id}' follows up '{q.FollowUpTo}', which is not a question before it.");
            }

            questions.Add(new AskQuestion(q.Id, q.Category, q.Question, new AskExpectation(kind, q.Answer.Tolerance ?? 0, q.Answer.Unit), q.Sql, q.FollowUpTo));
        }

        // Hashed with LF line endings: git checks the file out with CRLF on Windows (core.autocrlf), LF on Linux.
        var text = Encoding.UTF8.GetString(utf8).ReplaceLineEndings("\n");
        return new AskQuestionFile(dto.Version, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))), questions);
    }

    // PostgreSQL's ways to read the current time: the functions, the special literals (padded or not), and age() with one argument,
    // which measures from the current date.
    [GeneratedRegex(
        @"\b(?:now|clock_timestamp|statement_timestamp|transaction_timestamp|timeofday)\s*\(|\b(?:current_timestamp|current_date|current_time|localtimestamp|localtime)\b"
        + @"|'\s*(?:now|today|yesterday|tomorrow)\s*'|\bage\s*\((?:[^(),]|\([^()]*\))*\)",
        RegexOptions.IgnoreCase)]
    private static partial Regex ClockFunction();

    // A string literal is matched first and kept, so "--" or "/*" inside one does not start a comment.
    [GeneratedRegex(@"'(?:[^']|'')*'|--[^\n]*|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex SqlComment();

    private sealed record FileDto(int Version, List<QuestionDto?>? Questions);

    private sealed record QuestionDto(string? Id, string? Category, string? Question, AnswerDto? Answer, string? Sql, string? FollowUpTo);

    private sealed record AnswerDto(AskAnswerKind? Kind, double? Tolerance, string? Unit);
}
