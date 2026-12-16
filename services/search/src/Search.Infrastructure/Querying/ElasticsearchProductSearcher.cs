using System.Text.Json.Nodes;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Options;
using Search.Application.Search;
using Search.Infrastructure.Indexing;
using HttpMethod = Elastic.Transport.HttpMethod;

namespace Search.Infrastructure.Querying;

public sealed class ElasticsearchProductSearcher(ElasticsearchClient client, IOptions<SearchOptions> options) : IProductSearcher
{
    private readonly SearchOptions _options = options.Value;

    public async Task<ProductSearchResult> SearchAsync(ProductSearchQuery query, CancellationToken ct)
    {
        var body = await PostAsync(ProductSearchQueryBuilder.Search(query, _options), ct);
        var result = SearchResponseParser.Search(body, _options, query.Page, query.PageSize, null);
        if (result.Total > 0 || string.IsNullOrWhiteSpace(query.Q)) return result;

        // Nothing found: offer a corrected spelling (US-04.5). A failing suggester must not hide the empty result.
        try
        {
            var suggestion = SearchResponseParser.Suggestion(await PostAsync(ProductSearchQueryBuilder.DidYouMean(query.Q.Trim()), ct));
            return result with { Suggestion = suggestion };
        }
        catch (SearchUnavailableException)
        {
            return result;
        }
    }

    public async Task<AutocompleteResult> AutocompleteAsync(string text, CancellationToken ct) =>
        SearchResponseParser.Autocomplete(await PostAsync(ProductSearchQueryBuilder.Autocomplete(text), ct), _options);

    private async Task<string> PostAsync(JsonObject body, CancellationToken ct)
    {
        StringResponse response;
        try
        {
            response = await client.Transport.RequestAsync<StringResponse>(
                HttpMethod.POST, $"/{ProductsIndex.Alias}/_search", PostData.String(body.ToJsonString()), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new SearchUnavailableException("Elasticsearch could not be reached.", e);
        }

        var status = response.ApiCallDetails.HttpStatusCode;
        if (status is >= 200 and < 300 && response.Body is not null) return response.Body;
        throw new SearchUnavailableException(
            $"Elasticsearch answered {status?.ToString() ?? "nothing"} to a search.", response.ApiCallDetails.OriginalException);
    }
}
