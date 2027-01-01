using System.Diagnostics.Metrics;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Cart.Application;

public static class CartMetrics
{
    public const string MeterName = "StackShop.Cart";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Operations = Meter.CreateCounter<long>("stackshop_cart_operations");

    /// <summary>op = add|update|remove|clear|merge. Never labelled with ids.</summary>
    public static void Operation(string op) => Operations.Add(1, new KeyValuePair<string, object?>("op", op));
}

public static class DependencyInjection
{
    public static IServiceCollection AddCartApplication(this IServiceCollection services)
    {
        var assembly = typeof(DependencyInjection).Assembly;
        services.AddMediatR(c => c.RegisterServicesFromAssembly(assembly).AddOpenBehavior(typeof(ValidationBehavior<,>)));
        services.AddValidatorsFromAssembly(assembly);
        return services;
    }
}

internal sealed class ValidationBehavior<TRequest, TResponse>(IEnumerable<IValidator<TRequest>> validators)
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
    {
        foreach (var validator in validators) await validator.ValidateAndThrowAsync(request, ct);
        return await next();
    }
}
