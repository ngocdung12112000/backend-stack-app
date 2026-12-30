using System.Text.RegularExpressions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Options;
using Search.Application.Popular;

namespace Search.Application.Search;

public sealed record SearchProductsQuery(ProductSearchQuery Query) : IRequest<ProductSearchResult>;

public sealed partial class SearchProductsValidator : AbstractValidator<SearchProductsQuery>
{
    [GeneratedRegex("^[a-zA-Z0-9_-]{1,40}$")]
    private static partial Regex KeyPattern();

    public SearchProductsValidator(IOptions<SearchOptions> options)
    {
        var o = options.Value;
        RuleFor(c => c.Query.Q).MaximumLength(100).OverridePropertyName("q");
        RuleFor(c => c.Query.Category).Must(c => c is null || KeyPattern().IsMatch(c)).WithMessage("Category must be a slug.").OverridePropertyName("category");
        RuleFor(c => c.Query.Brands).Must(b => b is null || b.Count <= 20).WithMessage("At most 20 brands.").OverridePropertyName("brand");
        RuleFor(c => c.Query.MinPrice).GreaterThanOrEqualTo(0).When(c => c.Query.MinPrice is not null).OverridePropertyName("minPrice");
        RuleFor(c => c.Query.MaxPrice).GreaterThanOrEqualTo(0).When(c => c.Query.MaxPrice is not null).OverridePropertyName("maxPrice");
        RuleFor(c => c.Query).Must(q => q.MinPrice is null || q.MaxPrice is null || q.MinPrice <= q.MaxPrice)
            .WithMessage("minPrice must not be greater than maxPrice.").OverridePropertyName("minPrice");
        RuleFor(c => c.Query.MinRating).InclusiveBetween(0, 5).When(c => c.Query.MinRating is not null).OverridePropertyName("rating");
        RuleFor(c => c.Query.Attributes).Must(a => a is null || (a.Count <= 10
                && a.All(p => KeyPattern().IsMatch(p.Key) && p.Value.Count <= 20)))
            .WithMessage("Attribute names must be simple words, with at most 20 values each.").OverridePropertyName("attr");
        RuleFor(c => c.Query.Facets).Must(f => f is null || (f.Count <= 10 && f.All(k => KeyPattern().IsMatch(k))))
            .WithMessage("At most 10 facets, each a simple word.").OverridePropertyName("facet");
        RuleFor(c => c.Query.Page).GreaterThanOrEqualTo(1).OverridePropertyName("page");
        RuleFor(c => c.Query.PageSize).InclusiveBetween(1, o.MaxPageSize).OverridePropertyName("pageSize");
        RuleFor(c => c.Query).Must(q => (long)q.Page * q.PageSize <= o.MaxResultWindow)
            .WithMessage("Too deep: refine your search.").OverridePropertyName("page");
    }
}

public sealed class SearchProductsHandler(IProductSearcher searcher, IPopularSearches popular)
    : IRequestHandler<SearchProductsQuery, ProductSearchResult>
{
    public async Task<ProductSearchResult> Handle(SearchProductsQuery request, CancellationToken ct)
    {
        var result = await searcher.SearchAsync(request.Query, ct);
        if (result.Total > 0 && PopularTerm.Of(request.Query) is { } term) await popular.RecordAsync(term, ct);
        return result;
    }
}

public sealed record AutocompleteQuery(string Q) : IRequest<AutocompleteResult>;

public sealed class AutocompleteValidator : AbstractValidator<AutocompleteQuery>
{
    public AutocompleteValidator()
    {
        RuleFor(c => c.Q).Must(q => q is not null && q.Trim().Length >= 2).WithMessage("Type at least 2 characters.").OverridePropertyName("q");
        RuleFor(c => c.Q).MaximumLength(100).OverridePropertyName("q");
    }
}

public sealed class AutocompleteHandler(IProductSearcher searcher) : IRequestHandler<AutocompleteQuery, AutocompleteResult>
{
    public Task<AutocompleteResult> Handle(AutocompleteQuery request, CancellationToken ct) => searcher.AutocompleteAsync(request.Q.Trim(), ct);
}
