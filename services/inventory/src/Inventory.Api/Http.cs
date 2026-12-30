using System.Security.Claims;
using FluentValidation;
using Inventory.Application;
using Inventory.Domain;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Inventory.Api;

public static class Problems
{
    public static IResult Build(HttpContext ctx, int status, string code, string detail, IDictionary<string, string[]>? errors = null)
    {
        var problem = new ProblemDetails
        {
            Type = $"https://docs.stackshop.local/errors/{code.ToLowerInvariant().Replace('_', '-')}",
            Status = status,
            Detail = detail,
            Instance = ctx.Request.Path,
        };
        problem.Extensions["code"] = code;
        problem.Extensions["traceId"] = System.Diagnostics.Activity.Current?.Id ?? ctx.TraceIdentifier;
        if (errors is not null) problem.Extensions["errors"] = errors;
        return Results.Problem(problem);
    }
}

public sealed class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext ctx, Exception exception, CancellationToken ct)
    {
        IResult result;
        switch (exception)
        {
            case ValidationException v:
                var errors = v.Errors.GroupBy(e => Camel(e.PropertyName))
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).Distinct().ToArray());
                result = Problems.Build(ctx, 400, "INVENTORY_VALIDATION_FAILED", "One or more validation errors occurred.", errors);
                break;
            case StockException s:
                var status = s.Code switch
                {
                    StockException.SkuNotFound => 404,
                    StockException.BelowReserved => 409,
                    _ => 400,
                };
                result = Problems.Build(ctx, status, s.Code, s.Message);
                break;
            case ConcurrentUpdateException:
                result = Problems.Build(ctx, 409, "INVENTORY_CONCURRENT_UPDATE", "The stock was changed by another request. Retry.");
                break;
            case BadHttpRequestException:
                result = Problems.Build(ctx, 400, "INVENTORY_BAD_REQUEST", "Malformed request.");
                break;
            default:
                logger.LogError(exception, "Unhandled exception");
                result = Problems.Build(ctx, 500, "INVENTORY_INTERNAL_ERROR", "An unexpected error occurred.");
                break;
        }

        await result.ExecuteAsync(ctx);
        return true;
    }

    private static string Camel(string name) => string.IsNullOrEmpty(name) ? name : char.ToLowerInvariant(name[0]) + name[1..];
}

public static class ClaimsExtensions
{
    public static Actor Actor(this ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirst("sub")?.Value, out var id)
            ? new Actor(id, user.FindFirst("email")?.Value ?? id.ToString())
            : throw new InvalidOperationException("Missing sub claim.");
}
