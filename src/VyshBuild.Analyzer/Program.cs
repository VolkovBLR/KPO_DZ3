using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();
builder.Services.AddSingleton(new ReportRepository(builder.Configuration["StoragePath"] ?? "./data/reports.json"));
builder.Services.AddSingleton<CSharpStructuralHeuristic>();
builder.Services.AddHttpClient("file-store", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["FileStoreUrl"] ?? "http://localhost:8081/");
    client.Timeout = TimeSpan.FromSeconds(15);
});

var app = builder.Build();
app.MapOpenApi();

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "analyzer" }))
    .WithName("AnalyzerHealth");

app.MapPost("/api/analyses", async (
    AnalyzeRequest request,
    IHttpClientFactory clients,
    ReportRepository reports,
    CSharpStructuralHeuristic heuristic,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.SubmissionId)
        || string.IsNullOrWhiteSpace(request.AssignmentId)
        || string.IsNullOrWhiteSpace(request.StudentId)
        || string.IsNullOrWhiteSpace(request.FileId))
    {
        return Results.BadRequest(new ProblemDetails
        {
            Title = "Missing analysis metadata",
            Detail = "SubmissionId, assignmentId, studentId, and fileId are required."
        });
    }

    var existing = await reports.GetAsync(request.SubmissionId, cancellationToken);
    if (existing is not null)
    {
        return Results.Ok(existing);
    }

    byte[] source;
    try
    {
        using var response = await clients.CreateClient("file-store").GetAsync(
            $"api/files/{Uri.EscapeDataString(request.FileId)}",
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Stored artifact not found",
                detail: "The File Storing Service does not contain the requested artifact.",
                extensions: new Dictionary<string, object?> { ["code"] = "artifact_not_found" });
        }

        if (!response.IsSuccessStatusCode)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "File Storing Service is unavailable",
                detail: $"The File Storing Service returned HTTP {(int)response.StatusCode}.",
                extensions: new Dictionary<string, object?> { ["code"] = "file_store_unavailable" });
        }

        source = await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }
    catch (HttpRequestException)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "File Storing Service is unavailable",
            detail: "The Analyzer could not retrieve the artifact from the File Storing Service.",
            extensions: new Dictionary<string, object?> { ["code"] = "file_store_unavailable" });
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "File Storing Service timed out",
            detail: "The File Storing Service did not respond before the request timeout.",
            extensions: new Dictionary<string, object?> { ["code"] = "file_store_timeout" });
    }

    var outcome = heuristic.Analyze(request.FileName, source);
    var report = new AnalysisReport(
        request.SubmissionId,
        request.StudentId,
        request.AssignmentId,
        request.FileId,
        request.FileName,
        outcome.Success ? "Succeeded" : "Rejected",
        outcome.Success,
        outcome.Diagnostics,
        DateTimeOffset.UtcNow);

    await reports.SaveAsync(report, cancellationToken);
    return Results.Ok(report);
})
.WithName("AnalyzeArtifact")
.WithSummary("Retrieve a stored C# source file and generate a structural build report.");

app.MapGet("/api/reports/{submissionId}", async (string submissionId, ReportRepository reports, CancellationToken cancellationToken) =>
{
    var report = await reports.GetAsync(submissionId, cancellationToken);
    return report is null
        ? Results.NotFound(new ProblemDetails { Title = "Report not found", Detail = "No analysis report exists for that submission." })
        : Results.Ok(report);
})
.WithName("GetReport");

app.MapGet("/api/reports", async (string assignmentId, ReportRepository reports, CancellationToken cancellationToken) =>
    Results.Ok(await reports.GetForAssignmentAsync(assignmentId, cancellationToken)))
.WithName("ListReports")
.WithSummary("List analysis reports for an assignment.");

app.Run();

sealed record AnalyzeRequest(string SubmissionId, string StudentId, string AssignmentId, string FileId, string FileName);
sealed record AnalysisReport(
    string SubmissionId,
    string StudentId,
    string AssignmentId,
    string FileId,
    string FileName,
    string Status,
    bool Success,
    IReadOnlyList<string> Diagnostics,
    DateTimeOffset AnalyzedAt);
public sealed record AnalysisOutcome(bool Success, IReadOnlyList<string> Diagnostics);

sealed class ReportRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ReportRepository(string path)
    {
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
    }

    public async Task<AnalysisReport?> GetAsync(string submissionId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return (await ReadAllAsync(cancellationToken))
                .FirstOrDefault(report => report.SubmissionId == submissionId);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AnalysisReport>> GetForAssignmentAsync(string assignmentId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return (await ReadAllAsync(cancellationToken))
                .Where(report => report.AssignmentId.Equals(assignmentId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(report => report.AnalyzedAt)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(AnalysisReport report, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var all = (await ReadAllAsync(cancellationToken))
                .Where(existing => existing.SubmissionId != report.SubmissionId)
                .Append(report)
                .ToArray();
            var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await JsonSerializer.SerializeAsync(stream, all, JsonOptions, cancellationToken);
                }

                File.Move(temporaryPath, _path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<AnalysisReport[]> ReadAllAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return [];
        }

        await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return await JsonSerializer.DeserializeAsync<AnalysisReport[]>(stream, JsonOptions, cancellationToken) ?? [];
    }
}

public sealed class CSharpStructuralHeuristic
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Regex CSharpToken = new(
        @"\b(class|record|struct|interface|enum|namespace|using|public|private|protected|internal|static|void|var|int|string|bool|Console)\b",
        RegexOptions.CultureInvariant);

    public AnalysisOutcome Analyze(string fileName, byte[] bytes)
    {
        if (!Path.GetExtension(fileName).Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return Reject("Only .cs source files are supported by this structural check.");
        }

        if (bytes.Length == 0)
        {
            return Reject("The source file is empty.");
        }

        string source;
        try
        {
            source = StrictUtf8.GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            return Reject("The source file is not valid UTF-8 text.");
        }

        if (string.IsNullOrWhiteSpace(source))
        {
            return Reject("The source file contains only whitespace.");
        }

        if (!CSharpToken.IsMatch(source))
        {
            return Reject("No recognizable C# declarations or language keywords were found.");
        }

        var delimiterError = FindDelimiterError(source);
        return delimiterError is null
            ? new AnalysisOutcome(true, ["C# source passed the non-empty, UTF-8, and balanced-delimiter checks. This is a structural heuristic, not a compiler."])
            : Reject(delimiterError);
    }

    private static AnalysisOutcome Reject(string diagnostic) => new(false, [diagnostic]);

    private static string? FindDelimiterError(string source)
    {
        var stack = new Stack<(char Delimiter, int Line)>();
        var mode = LexicalMode.Normal;
        var line = 1;
        var rawQuoteCount = 0;
        var isVerbatimString = false;

        for (var index = 0; index < source.Length; index++)
        {
            var current = source[index];
            if (current == '\n')
            {
                line++;
            }

            if (mode == LexicalMode.LineComment)
            {
                if (current == '\n') mode = LexicalMode.Normal;
                continue;
            }

            if (mode == LexicalMode.BlockComment)
            {
                if (current == '*' && index + 1 < source.Length && source[index + 1] == '/')
                {
                    mode = LexicalMode.Normal;
                    index++;
                }
                continue;
            }

            if (mode == LexicalMode.RegularString || mode == LexicalMode.Character)
            {
                var closingQuote = mode == LexicalMode.Character ? '\'' : '"';
                if (current == '\\')
                {
                    index++;
                }
                else if (current == closingQuote)
                {
                    mode = LexicalMode.Normal;
                }
                continue;
            }

            if (mode == LexicalMode.VerbatimString)
            {
                if (current == '"' && index + 1 < source.Length && source[index + 1] == '"')
                {
                    index++;
                }
                else if (current == '"')
                {
                    mode = LexicalMode.Normal;
                }
                continue;
            }

            if (mode == LexicalMode.RawString)
            {
                if (current == '"' && CountQuotes(source, index) >= rawQuoteCount)
                {
                    index += rawQuoteCount - 1;
                    mode = LexicalMode.Normal;
                }
                continue;
            }

            if (current == '/' && index + 1 < source.Length)
            {
                if (source[index + 1] == '/')
                {
                    mode = LexicalMode.LineComment;
                    index++;
                    continue;
                }
                if (source[index + 1] == '*')
                {
                    mode = LexicalMode.BlockComment;
                    index++;
                    continue;
                }
            }

            if (current == '"')
            {
                rawQuoteCount = CountQuotes(source, index);
                if (rawQuoteCount >= 3)
                {
                    mode = LexicalMode.RawString;
                    index += rawQuoteCount - 1;
                }
                else
                {
                    isVerbatimString = index > 0 && source[index - 1] == '@'
                        || index > 1 && source[index - 1] == '$' && source[index - 2] == '@';
                    mode = isVerbatimString ? LexicalMode.VerbatimString : LexicalMode.RegularString;
                }
                continue;
            }

            if (current == '\'')
            {
                mode = LexicalMode.Character;
                continue;
            }

            if (current is '(' or '[' or '{')
            {
                stack.Push((current, line));
                continue;
            }

            if (current is ')' or ']' or '}')
            {
                if (stack.Count == 0)
                {
                    return $"Unexpected closing delimiter '{current}' on line {line}.";
                }

                var opening = stack.Pop();
                if (!Matches(opening.Delimiter, current))
                {
                    return $"Delimiter '{current}' on line {line} does not match '{opening.Delimiter}' on line {opening.Line}.";
                }
            }
        }

        if (mode is LexicalMode.BlockComment or LexicalMode.RegularString or LexicalMode.VerbatimString or LexicalMode.RawString or LexicalMode.Character)
        {
            return "The source contains an unterminated comment, string, or character literal.";
        }

        return stack.Count == 0
            ? null
            : $"Delimiter '{stack.Peek().Delimiter}' opened on line {stack.Peek().Line} is not closed.";
    }

    private static int CountQuotes(string source, int index)
    {
        var count = 0;
        while (index + count < source.Length && source[index + count] == '"')
        {
            count++;
        }
        return count;
    }

    private static bool Matches(char opening, char closing) =>
        opening == '(' && closing == ')'
        || opening == '[' && closing == ']'
        || opening == '{' && closing == '}';

    private enum LexicalMode
    {
        Normal,
        LineComment,
        BlockComment,
        RegularString,
        VerbatimString,
        RawString,
        Character
    }
}
