using System.Text.RegularExpressions;
using MediatR;
using Search.Application.Search;

namespace Search.Application.Popular;

/// <summary>How often queries are searched (F04 section 4). Never fails a request: an unavailable store loses counts, not searches.</summary>
public interface IPopularSearches
{
    Task RecordAsync(string term, CancellationToken ct);
    Task<IReadOnlyList<string>> TopAsync(int count, CancellationToken ct);
}

public static partial class PopularTerm
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"[\s.()+-]")]
    private static partial Regex NumberSeparators();

    [GeneratedRegex(@"\d{6,}")]
    private static partial Regex LongNumber();

    /// <summary>
    /// The form a query is counted under, or null when it must not be. Popular queries are shown to every shopper, so anything
    /// that looks like an e-mail address or a phone number is left out.
    /// </summary>
    public static string? Normalize(string? text)
    {
        var term = Spaces().Replace(text?.Trim() ?? "", " ").ToLowerInvariant();
        if (term.Length is < 2 or > 100 || term.Contains('@') || LongNumber().IsMatch(NumberSeparators().Replace(term, ""))) return null;
        return term;
    }

    /// <summary>Only a fresh search counts: paging, sorting and filtering the same words must not push them up.</summary>
    public static string? Of(ProductSearchQuery q) =>
        q is { Page: 1, Sort: SearchSort.Relevance, Category: null, MinPrice: null, MaxPrice: null, MinRating: null, InStock: null }
        && q.Brands is not { Count: > 0 } && q.Attributes is not { Count: > 0 }
            ? Normalize(q.Q)
            : null;
}

public sealed record PopularSearchesResult(IReadOnlyList<string> Queries);

public sealed record PopularSearchesQuery : IRequest<PopularSearchesResult>;

public sealed class PopularSearchesHandler(IPopularSearches popular) : IRequestHandler<PopularSearchesQuery, PopularSearchesResult>
{
    public const int Count = 10;

    public async Task<PopularSearchesResult> Handle(PopularSearchesQuery request, CancellationToken ct) =>
        new(await popular.TopAsync(Count, ct));
}
