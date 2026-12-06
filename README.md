# ВышBuild

ВышBuild is a synchronous educational submission and build-check service implemented in C# and ASP.NET Core. It accepts a student's C# source file, stores the original artifact, runs a safe structural check, and exposes a report by assignment. It does **not** execute submitted code.

## Services and ownership

- **API Gateway** (`:8080`) is the only public entry point. It validates submission metadata, persists submission status, then calls File Storing Service and File Analysis Service synchronously. It also joins its submission metadata with the analysis reports for assignment queries.
- **File Storing Service** (`:8081`, internal to Compose) stores uploaded file bytes and their retrieval metadata. It has no build logic and no access to the other services' state.
- **File Analysis/Build Service** (`:8082`, internal to Compose) fetches artifacts from File Storing Service, applies a structural heuristic, and persists analysis reports. It does not execute student code.

The services use separate persistent volumes/files: `gateway-data` holds submission metadata, `filestore-data` holds uploaded artifacts, and `analyzer-data` holds analysis reports. No service reads or writes another service's storage.

## Submission flow

1. A client submits `studentId`, `assignmentId`, and `sourceFile` as multipart form data to `POST /api/submissions`.
2. The Gateway writes a `StoragePending` submission record, then synchronously uploads the artifact to File Storing Service. The Store returns a `fileId`; the Gateway records it.
3. The Gateway calls File Analysis Service with the submission metadata and `fileId`.
4. The Analyzer retrieves the artifact from Store, checks it, saves a report, and returns it. The Gateway records the final status and responds to the client.
5. `GET /api/assignments/{assignmentId}/reports` combines Gateway submission records with Analyzer reports. `GET /api/submissions/{submissionId}` returns an individual submission's current state.

## Heuristic and limits

The analyzer supports UTF-8 `.cs` files up to 25 MiB. It rejects empty or whitespace-only files, invalid UTF-8, files without recognizable C# declarations/language keywords, and structurally unbalanced `()`, `[]`, or `{}` delimiters. Its delimiter scan ignores ordinary comments and common string/character literal forms. A passing result means only that these structural checks passed; this is intentionally **not** a compiler and cannot establish that the code builds or behaves correctly. This small, deterministic heuristic is safe to run on untrusted submissions and requires no compiler or arbitrary code execution.

## Failure handling

- If File Storing Service is unavailable, the Gateway retains a submission record with `StorageFailed` and returns HTTP `503` with a `file_store_unavailable` code and the submission ID.
- If File Analysis Service is unavailable after the artifact was stored, the Gateway retains the file ID, records `AnalysisUnavailable`, and returns HTTP `503` with a `file_analysis_unavailable` code and submission ID. The stored artifact is not discarded.
- If the Analyzer cannot reach Store, it returns an explicit `503` `file_store_unavailable` problem; the Gateway records the analysis failure and forwards the meaningful dependency error.
- A source file that fails a heuristic is not an infrastructure error: it receives a persisted report with `success: false` and status `Rejected`.

Errors are synchronous and bounded by HTTP-client timeouts; the API does not silently report successful analysis when a dependency fails.

## Run with Docker Compose

Requirements: Docker with the Compose plugin.

```sh
docker compose up --build
```

Open the reports dashboard at [http://localhost:8080](http://localhost:8080), API notes at [http://localhost:8080/docs](http://localhost:8080/docs), or the generated OpenAPI document at [http://localhost:8080/openapi/v1.json](http://localhost:8080/openapi/v1.json). The Store and Analyzer are not published to the host; Compose services communicate over the internal network.

Stop with `Ctrl+C`; the named volumes preserve data between runs. To intentionally remove stored submissions and artifacts, use `docker compose down -v`.

## API examples

Submit a source file:

```sh
curl -X POST http://localhost:8080/api/submissions \
  -F studentId=student-42 \
  -F assignmentId=oop-homework-1 \
  -F sourceFile=@./Program.cs
```

List reports:

```sh
curl http://localhost:8080/api/assignments/oop-homework-1/reports
```

Retrieve submission status:

```sh
curl http://localhost:8080/api/submissions/{submissionId}
```

The upload limit is 25 MiB. The submission endpoint accepts the multipart file field `sourceFile` (or `file` for convenience).

## Build locally

Requires the .NET 11 SDK.

```sh
dotnet build VyshBuild.slnx
```

Run the focused structural-check tests with:

```sh
dotnet test VyshBuild.slnx
```

Run each service from the repository root in separate terminals:

```sh
dotnet run --project src/VyshBuild.FileStore -- --urls http://localhost:8081
dotnet run --project src/VyshBuild.Analyzer -- --urls http://localhost:8082
dotnet run --project src/VyshBuild.Gateway -- --urls http://localhost:8080
```

For local runs, each service stores its own state under its working directory's `data` path. Set `FileStoreUrl`, `AnalyzerUrl`, and `StoragePath` environment variables to customize endpoints and persistence locations.
