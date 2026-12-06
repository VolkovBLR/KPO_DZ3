using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();
builder.Services.AddSingleton(new ArtifactStore(builder.Configuration["StoragePath"] ?? "./data/files"));

var app = builder.Build();
app.MapOpenApi();

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "file-store" }))
    .WithName("FileStoreHealth");

app.MapPost("/api/files", async (IFormFile file, ArtifactStore store, CancellationToken cancellationToken) =>
{
    if (file.Length > ArtifactStore.MaxFileSize)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status413PayloadTooLarge,
            title: "Artifact is too large",
            detail: $"The maximum accepted artifact size is {ArtifactStore.MaxFileSize} bytes.");
    }

    var metadata = await store.SaveAsync(file, cancellationToken);
    return Results.Created($"/api/files/{metadata.FileId}", metadata);
})
.DisableAntiforgery()
.WithName("UploadArtifact")
.WithSummary("Store an uploaded artifact and return its identifier.");

app.MapGet("/api/files/{fileId}", async (string fileId, ArtifactStore store, CancellationToken cancellationToken) =>
{
    var artifact = await store.OpenAsync(fileId, cancellationToken);
    return artifact is null
        ? Results.NotFound(new ProblemDetails { Title = "Artifact not found", Detail = "No stored artifact has that identifier." })
        : Results.File(artifact.Content, artifact.ContentType, artifact.FileName);
})
.WithName("GetArtifact")
.WithSummary("Retrieve a previously stored artifact.");

app.Run();

sealed class ArtifactStore
{
    public const long MaxFileSize = 25 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _directory;

    public ArtifactStore(string directory)
    {
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
    }

    public async Task<ArtifactMetadata> SaveAsync(IFormFile file, CancellationToken cancellationToken)
    {
        var fileId = Guid.NewGuid().ToString("N");
        var safeFileName = Path.GetFileName(file.FileName);
        var contentType = string.IsNullOrWhiteSpace(file.ContentType)
            ? "application/octet-stream"
            : file.ContentType;
        var contentPath = ContentPath(fileId);
        var temporaryPath = $"{contentPath}.tmp";

        try
        {
            await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var input = file.OpenReadStream())
            {
                await input.CopyToAsync(output, cancellationToken);
            }

            File.Move(temporaryPath, contentPath);
            var metadata = new ArtifactMetadata(fileId, safeFileName, contentType, file.Length);
            await using var metadataStream = new FileStream(MetadataPath(fileId), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(metadataStream, metadata, JsonOptions, cancellationToken);
            return metadata;
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public async Task<StoredArtifact?> OpenAsync(string fileId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(fileId, "N", out _))
        {
            return null;
        }

        var metadataPath = MetadataPath(fileId);
        var contentPath = ContentPath(fileId);
        if (!File.Exists(metadataPath) || !File.Exists(contentPath))
        {
            return null;
        }

        await using var metadataStream = new FileStream(metadataPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var metadata = await JsonSerializer.DeserializeAsync<ArtifactMetadata>(metadataStream, JsonOptions, cancellationToken);
        return metadata is null
            ? null
            : new StoredArtifact(contentPath, metadata.FileName, metadata.ContentType);
    }

    private string ContentPath(string fileId) => Path.Combine(_directory, $"{fileId}.bin");
    private string MetadataPath(string fileId) => Path.Combine(_directory, $"{fileId}.json");
}

sealed record ArtifactMetadata(string FileId, string FileName, string ContentType, long Length);
sealed record StoredArtifact(string Content, string FileName, string ContentType);
