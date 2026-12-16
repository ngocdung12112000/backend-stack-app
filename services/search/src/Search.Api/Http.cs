using FluentValidation;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Search.Application.Search;

namespace Search.Api;

public static class SearchErrors
{
    public const string ValidationFailed = "SEARCH_VALIDATION_FAILED";
    public const string Unavailable = "SEARCH_UNAVAILABLE";
    public const string BadRequest = "SEARCH_BAD_REQUEST";
    public const string InternalError = "SEARCH_INTERNAL_ERROR";
}

/// <summary>RFC 7807 ProblemDetails with the service-prefixed <c>code</c> (docs/05 section 3).</summary>
public sealed class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext ctx, Exception exception, CancellationToken ct)
    {
        int status;
        string code, detail;
        IReadOnlyDictionary<string, string[]>? errors = null;
        switch (exception)
        {
            case ValidationException v:
                status = StatusCodes.Status400BadRequest;
                code = SearchErrors.ValidationFailed;
                detail = "One or more validation errors occurred.";
                errors = v.Errors.GroupBy(e => e.PropertyName)
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).Distinct().ToArray());
                break;
            case BadHttpRequestException bad:
                logger.LogDebug(bad, "Bad request");
                (status, code, detail) = (StatusCodes.Status400BadRequest, SearchErrors.BadRequest, "Malformed request.");
                break;
            case SearchUnavailableException unavailable:
                logger.LogWarning(unavailable, "Search is unavailable");
                (status, code, detail) = (StatusCodes.Status503ServiceUnavailable, SearchErrors.Unavailable, "Search is temporarily unavailable.");
                break;
            default:
                logger.LogError(exception, "Unhandled exception");
                (status, code, detail) = (StatusCodes.Status500InternalServerError, SearchErrors.InternalError, "An unexpected error occurred.");
                break;
        }

        var problem = new ProblemDetails
        {
            Type = $"https://docs.stackshop.local/errors/{code.ToLowerInvariant().Replace('_', '-')}",
            Title = string.Join(' ', code.Split('_').Skip(1)).ToLowerInvariant() is { Length: > 0 } t ? char.ToUpperInvariant(t[0]) + t[1..] : code,
            Status = status,
            Detail = detail,
            Instance = ctx.Request.Path,
        };
        problem.Extensions["code"] = code;
        problem.Extensions["traceId"] = System.Diagnostics.Activity.Current?.Id ?? ctx.TraceIdentifier;
        if (errors is not null) problem.Extensions["errors"] = errors;
        await Results.Problem(problem).ExecuteAsync(ctx);
        return true;
    }
}
