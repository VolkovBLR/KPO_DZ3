using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();
builder.Services.AddSingleton(new SubmissionRepository(builder.Configuration["StoragePath"] ?? "./data/submissions.json"));
builder.Services.AddHttpClient<FileStoreClient>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["FileStoreUrl"] ?? "http://localhost:8081/");
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddHttpClient<AnalyzerClient>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["AnalyzerUrl"] ?? "http://localhost:8082/");
    client.Timeout = TimeSpan.FromSeconds(20);
});

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapOpenApi();

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "gateway" }))
    .WithName("GatewayHealth");

app.MapGet("/docs", () => Results.Content("""
    <!doctype html>
    <html lang="en"><meta charset="utf-8"><title>VyshBuild API</title>
    <body style="font:16px system-ui;max-width:760px;margin:3rem auto;padding:0 1rem">
    <h1>VyshBuild API</h1>
    <p>OpenAPI specification: <a href="/openapi/v1.json">/openapi/v1.json</a></p>
    <h2>Key operations</h2>
    <ul>
      <li><code>POST /api/submissions</code> — multipart form: studentId, assignmentId, sourceFile</li>
      <li><code>GET /api/submissions/{submissionId}</code> — submission metadata and current status</li>
      <li><code>GET /api/assignments/{assignmentId}/reports</code> — analysis reports and success flags</li>
    </ul>
    <p>Reports dashboard: <a href="/">open the reports view</a></p>
    </body></html>
    """, "text/html"))
    .WithName("ApiDocs");

app.MapPost("/api/submissions", async (
    HttpRequest request,
    SubmissionRepository submissions,
    FileStoreClient fileStore,
    AnalyzerClient analyzer,
    CancellationToken cancellationToken) =>
{
    if (!request.HasFormContentType)
    {
        return Results.BadRequest(new ProblemDetails
        {
            Title = "Multipart form required",
            Detail = "Submit studentId, assignmentId, and sourceFile as multipart/form-data."
        });
    }

    var form = await request.ReadFormAsync(cancellationToken);
    var studentId = form["studentId"].ToString().Trim();
    var assignmentId = form["assignmentId"].ToString().Trim();
    var sourceFile = form.Files.GetFile("sourceFile") ?? form.Files.GetFile("file");

    if (string.IsNullOrWhiteSpace(studentId) || string.IsNullOrWhiteSpace(assignmentId) || sourceFile is null)
    {
        return Results.BadRequest(new ProblemDetails
        {
            Title = "Required submission fields are missing",
            Detail = "Provide non-empty studentId and assignmentId fields and a sourceFile upload."
        });
    }

    if (sourceFile.Length > ArtifactLimits.MaxFileSize)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status413PayloadTooLarge,
            title: "Source file is too large",
            detail: $"The maximum accepted source file size is {ArtifactLimits.MaxFileSize} bytes.");
    }

    var submission = new SubmissionRecord(
        Guid.NewGuid().ToString("N"),
        studentId,
        assignmentId,
        Path.GetFileName(sourceFile.FileName),
        DateTimeOffset.UtcNow,
        "StoragePending",
        null,
        "Submission received.");
    await submissions.SaveAsync(submission, cancellationToken);

    StoredArtifact artifact;
    try
    {
        artifact = await fileStore.UploadAsync(sourceFile, cancellationToken);
    }
    catch (ServiceCallException error)
    {
        submission = submission with { Status = "StorageFailed", Detail = error.Detail };
        await submissions.SaveAsync(submission, cancellationToken);
        return DependencyProblem(error, submission.SubmissionId);
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        var error = ServiceCallException.Unavailable("file_store_timeout", "File Storing Service timed out",
            "The File Storing Service did not respond before the request timeout.");
        submission = submission with { Status = "StorageFailed", Detail = error.Detail };
        await submissions.SaveAsync(submission, cancellationToken);
        return DependencyProblem(error, submission.SubmissionId);
    }

    submission = submission with { FileId = artifact.FileId, Status = "Stored", Detail = "Artifact stored; analysis is starting." };
    await submissions.SaveAsync(submission, cancellationToken);

    AnalysisReport report;
    try
    {
        report = await analyzer.AnalyzeAsync(new AnalyzeRequest(
            submission.SubmissionId,
            submission.StudentId,
            submission.AssignmentId,
            artifact.FileId,
            submission.FileName), cancellationToken);
    }
    catch (ServiceCallException error)
    {
        submission = submission with
        {
            Status = error.StatusCode >= 500 ? "AnalysisUnavailable" : "AnalysisFailed",
            Detail = error.Detail
        };
        await submissions.SaveAsync(submission, cancellationToken);
        return DependencyProblem(error, submission.SubmissionId);
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        var error = ServiceCallException.Unavailable("file_analysis_timeout", "File Analysis Service timed out",
            "The File Analysis Service did not respond before the request timeout.");
        submission = submission with { Status = "AnalysisUnavailable", Detail = error.Detail };
        await submissions.SaveAsync(submission, cancellationToken);
        return DependencyProblem(error, submission.SubmissionId);
    }

    submission = submission with
    {
        Status = report.Status,
        Detail = report.Success ? "Structural checks passed." : string.Join(" ", report.Diagnostics)
    };
    await submissions.SaveAsync(submission, cancellationToken);

    return Results.Created(
        $"/api/submissions/{submission.SubmissionId}",
        new SubmissionResponse(submission, report.Success, report));
})
.WithName("CreateSubmission")
.WithSummary("Persist submission metadata, store its source file, and synchronously request analysis.")
.DisableAntiforgery();

app.MapGet("/api/submissions/{submissionId}", async (
    string submissionId,
    SubmissionRepository submissions,
    CancellationToken cancellationToken) =>
{
    var submission = await submissions.GetAsync(submissionId, cancellationToken);
    return submission is null
        ? Results.NotFound(new ProblemDetails { Title = "Submission not found", Detail = "No submission has that identifier." })
        : Results.Ok(submission);
})
.WithName("GetSubmission");

app.MapGet("/api/assignments/{assignmentId}/reports", async (
    string assignmentId,
    SubmissionRepository submissions,
    AnalyzerClient analyzer,
    CancellationToken cancellationToken) =>
{
    IReadOnlyList<AnalysisReport> reports;
    try
    {
        reports = await analyzer.GetReportsAsync(assignmentId, cancellationToken);
    }
    catch (ServiceCallException error)
    {
        return DependencyProblem(error);
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return DependencyProblem(ServiceCallException.Unavailable(
            "file_analysis_timeout",
            "File Analysis Service timed out",
            "The File Analysis Service did not respond before the request timeout."));
    }

    var bySubmissionId = reports.ToDictionary(report => report.SubmissionId, StringComparer.Ordinal);
    var items = (await submissions.GetForAssignmentAsync(assignmentId, cancellationToken))
        .Select(submission =>
        {
            bySubmissionId.TryGetValue(submission.SubmissionId, out var report);
            return new AssignmentReportItem(
                submission.SubmissionId,
                submission.StudentId,
                submission.AssignmentId,
                submission.FileName,
                submission.SubmittedAt,
                report?.Status ?? submission.Status,
                report?.Success,
                report?.Diagnostics.FirstOrDefault() ?? submission.Detail,
                report);
        })
        .OrderByDescending(item => item.SubmittedAt)
        .ToArray();

    return Results.Ok(new AssignmentReportsResponse(assignmentId, items.Length, items));
})
.WithName("GetAssignmentReports")
.WithSummary("Return submission statuses and build reports for one assignment.");

app.Run();

static IResult DependencyProblem(ServiceCallException error, string? submissionId = null)
{
    var extensions = new Dictionary<string, object?> { ["code"] = error.Code };
    if (submissionId is not null)
    {
        extensions["submissionId"] = submissionId;
    }

    return Results.Problem(
        statusCode: error.StatusCode,
        title: error.Title,
        detail: error.Detail,
        extensions: extensions);
}

sealed record SubmissionRecord(
    string SubmissionId,
    string StudentId,
    string AssignmentId,
    string FileName,
    DateTimeOffset SubmittedAt,
    string Status,
    string? FileId,
    string? Detail);
sealed record AnalyzeRequest(string SubmissionId, string StudentId, string AssignmentId, string FileId, string FileName);
sealed record StoredArtifact(string FileId, string FileName, string ContentType, long Length);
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
sealed record SubmissionResponse(SubmissionRecord Submission, bool Success, AnalysisReport Report);
sealed record AssignmentReportItem(
    string SubmissionId,
    string StudentId,
    string AssignmentId,
    string FileName,
    DateTimeOffset SubmittedAt,
    string Status,
    bool? Success,
    string? Detail,
    AnalysisReport? Report);
sealed record AssignmentReportsResponse(string AssignmentId, int Count, IReadOnlyList<AssignmentReportItem> Reports);

static class ArtifactLimits
{
    public const long MaxFileSize = 25 * 1024 * 1024;
}

sealed class SubmissionRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SubmissionRepository(string path)
    {
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
    }

    public async Task<SubmissionRecord?> GetAsync(string submissionId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return (await ReadAllAsync(cancellationToken))
                .FirstOrDefault(submission => submission.SubmissionId == submissionId);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubmissionRecord>> GetForAssignmentAsync(string assignmentId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return (await ReadAllAsync(cancellationToken))
                .Where(submission => submission.AssignmentId.Equals(assignmentId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(SubmissionRecord submission, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var all = (await ReadAllAsync(cancellationToken))
                .Where(existing => existing.SubmissionId != submission.SubmissionId)
                .Append(submission)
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

    private async Task<SubmissionRecord[]> ReadAllAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return [];
        }

        await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return await JsonSerializer.DeserializeAsync<SubmissionRecord[]>(stream, JsonOptions, cancellationToken) ?? [];
    }
}

sealed class FileStoreClient(HttpClient client)
{
    public async Task<StoredArtifact> UploadAsync(IFormFile file, CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        await using var input = file.OpenReadStream();
        using var fileContent = new StreamContent(input);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
            string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType);
        form.Add(fileContent, "file", file.FileName);

        HttpResponseMessage response;
        try
        {
            response = await client.PostAsync("api/files", form, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw ServiceCallException.Unavailable(
                "file_store_unavailable",
                "File Storing Service is unavailable",
                "The submission was recorded, but the File Storing Service could not be reached.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw await ServiceCallException.FromResponseAsync(response, "file_store_error", cancellationToken);
            }

            return await response.Content.ReadFromJsonAsync<StoredArtifact>(cancellationToken: cancellationToken)
                ?? throw new InvalidOperationException("File Storing Service returned an empty upload response.");
        }
    }
}

sealed class AnalyzerClient(HttpClient client)
{
    public async Task<AnalysisReport> AnalyzeAsync(AnalyzeRequest request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsJsonAsync("api/analyses", request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw ServiceCallException.Unavailable(
                "file_analysis_unavailable",
                "File Analysis Service is unavailable",
                "The artifact was stored, but the File Analysis Service could not be reached.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw await ServiceCallException.FromResponseAsync(response, "file_analysis_error", cancellationToken);
            }

            return await response.Content.ReadFromJsonAsync<AnalysisReport>(cancellationToken: cancellationToken)
                ?? throw new InvalidOperationException("File Analysis Service returned an empty report.");
        }
    }

    public async Task<IReadOnlyList<AnalysisReport>> GetReportsAsync(string assignmentId, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await client.GetAsync(
                $"api/reports?assignmentId={Uri.EscapeDataString(assignmentId)}",
                cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw ServiceCallException.Unavailable(
                "file_analysis_unavailable",
                "File Analysis Service is unavailable",
                "Assignment reports could not be retrieved because the File Analysis Service could not be reached.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw await ServiceCallException.FromResponseAsync(response, "file_analysis_error", cancellationToken);
            }

            return await response.Content.ReadFromJsonAsync<AnalysisReport[]>(cancellationToken: cancellationToken) ?? [];
        }
    }
}

sealed class ServiceCallException(int statusCode, string code, string title, string detail) : Exception(detail)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
    public string Title { get; } = title;
    public string Detail { get; } = detail;

    public static ServiceCallException Unavailable(string code, string title, string detail) =>
        new(StatusCodes.Status503ServiceUnavailable, code, title, detail);

    public static async Task<ServiceCallException> FromResponseAsync(
        HttpResponseMessage response,
        string fallbackCode,
        CancellationToken cancellationToken)
    {
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: cancellationToken);
        var code = problem?.Extensions.TryGetValue("code", out var value) == true
            ? JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(value))
            : fallbackCode;
        return new ServiceCallException(
            (int)response.StatusCode,
            string.IsNullOrWhiteSpace(code) ? fallbackCode : code,
            problem?.Title ?? "A downstream service rejected the request",
            problem?.Detail ?? $"Downstream service returned HTTP {(int)response.StatusCode}.");
    }
}
