using Cart.Application;
using Cart.Domain;
using FluentValidation;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using StackExchange.Redis;

namespace Cart.Api;

public static class Problems
{
    public static IResult Build(HttpContext ctx, int status, string code, string detail,
        IDictionary<string, string[]>? errors = null, int? available = null)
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
        if (available is not null) problem.Extensions["available"] = available;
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
                result = Problems.Build(ctx, 400, "CART_VALIDATION_FAILED", "One or more validation errors occurred.", errors);
                break;
            case CartException c:
                var status = c.Code == CartException.LineNotFound ? 404 : 409;
                result = Problems.Build(ctx, status, c.Code, c.Message, available: c.Available);
                break;
            case CatalogUnavailableException:
                result = Problems.Build(ctx, 503, "CART_CATALOG_UNAVAILABLE", "The item could not be checked. Try again.");
                break;
            case RedisException or RedisTimeoutException:
                logger.LogError(exception, "Redis failed");
                result = Problems.Build(ctx, 503, "CART_STORE_UNAVAILABLE", "The cart is not available. Try again.");
                break;
            case BadHttpRequestException:
                result = Problems.Build(ctx, 400, "CART_BAD_REQUEST", "Malformed request.");
                break;
            default:
                logger.LogError(exception, "Unhandled exception");
                result = Problems.Build(ctx, 500, "CART_INTERNAL_ERROR", "An unexpected error occurred.");
                break;
        }

        await result.ExecuteAsync(ctx);
        return true;
    }

    private static string Camel(string name) => string.IsNullOrEmpty(name) ? name : char.ToLowerInvariant(name[0]) + name[1..];
}
