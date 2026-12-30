using BuildingBlocks.Security;
using Microsoft.AspNetCore.Mvc;
using Search.Application.Reindex;

namespace Search.Api;

public sealed record ReindexStartedResponse(Guid JobId);

public static class ReindexEndpoints
{
    private const string Path = "/api/v1/admin/search/reindex";

    public static void MapReindexEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup(Path).WithTags("Admin search").RequireAuthorization(Permissions.Policy("catalog:write"));

        api.MapPost("", async (HttpContext http, IReindexJobs jobs, CancellationToken ct) =>
            {
                var start = await jobs.TryStartAsync(ct);
                return start.Started
                    ? Results.Accepted($"{Path}/{start.JobId}", new ReindexStartedResponse(start.JobId))
                    : Problem(http, StatusCodes.Status409Conflict, "SEARCH_REINDEX_RUNNING", $"Reindex job {start.JobId} is already running.");
            })
            .WithName("StartReindex")
            .WithSummary("Rebuilds the search index from catalog with no downtime. Poll the returned job for progress.")
            .Produces<ReindexStartedResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status409Conflict);

        api.MapGet("/{jobId:guid}", async (Guid jobId, HttpContext http, IReindexJobs jobs, CancellationToken ct) =>
                await jobs.GetAsync(jobId, ct) is { } job
                    ? Results.Ok(job)
                    : Problem(http, StatusCodes.Status404NotFound, "SEARCH_REINDEX_NOT_FOUND", "There is no reindex job with this id."))
            .WithName("GetReindexJob")
            .WithSummary("Progress of a reindex job: running, completed or failed.")
            .Produces<ReindexJob>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static IResult Problem(HttpContext http, int status, string code, string detail)
    {
        var problem = new ProblemDetails
        {
            Type = $"https://docs.stackshop.local/errors/{code.ToLowerInvariant().Replace("_", "-")}",
            Status = status,
            Detail = detail,
            Instance = http.Request.Path,
        };
        problem.Extensions["code"] = code;
        return Results.Problem(problem);
    }
}
