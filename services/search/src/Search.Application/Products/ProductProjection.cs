using FluentValidation;
using MediatR;
using Search.Domain;

namespace Search.Application.Products;

public static class ProductStatuses
{
    public const string Draft = "draft";
    public const string Published = "published";
    public const string Archived = "archived";
}

/// <summary>Brings the search index in line with a product snapshot: published is searchable, anything else is not (F04 section 2).</summary>
public sealed record ProjectProductCommand(ProductSnapshot Product) : IRequest<IndexWriteResult>;

public sealed class ProjectProductValidator : AbstractValidator<ProjectProductCommand>
{
    public ProjectProductValidator()
    {
        RuleFor(c => c.Product.ProductId).NotEmpty();
        RuleFor(c => c.Product.Version).GreaterThan(0);
        RuleFor(c => c.Product.Status).Must(s => s is ProductStatuses.Draft or ProductStatuses.Published or ProductStatuses.Archived)
            .WithMessage("Unknown product status.");
        RuleFor(c => c.Product.Slug).NotEmpty();
        RuleFor(c => c.Product.Name).NotEmpty();
    }
}

public sealed class ProjectProductHandler(IProductIndex index, IStockSource stock)
    : IRequestHandler<ProjectProductCommand, IndexWriteResult>
{
    public async Task<IndexWriteResult> Handle(ProjectProductCommand c, CancellationToken ct)
    {
        if (c.Product.Status != ProductStatuses.Published)
            return await index.DeleteAsync(c.Product.ProductId, c.Product.Version, ct);

        var documents = await stock.WithStockAsync([ProductDocument.From(c.Product)], ct);
        return await index.UpsertAsync(documents[0], c.Product.Version, ct);
    }
}

public sealed record RemoveProductCommand(Guid ProductId, long Version) : IRequest<IndexWriteResult>;

public sealed class RemoveProductValidator : AbstractValidator<RemoveProductCommand>
{
    public RemoveProductValidator()
    {
        RuleFor(c => c.ProductId).NotEmpty();
        RuleFor(c => c.Version).GreaterThan(0);
    }
}

public sealed class RemoveProductHandler(IProductIndex index) : IRequestHandler<RemoveProductCommand, IndexWriteResult>
{
    public Task<IndexWriteResult> Handle(RemoveProductCommand c, CancellationToken ct) => index.DeleteAsync(c.ProductId, c.Version, ct);
}
