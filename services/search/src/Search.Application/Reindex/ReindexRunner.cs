using Search.Application.Products;
using Search.Domain;

namespace Search.Application.Reindex;

/// <summary>One page of published products from catalog. <c>Next</c> is null on the last page; <c>Total</c> is only set on the first.</summary>
public sealed record SnapshotPage(IReadOnlyList<ProductSnapshot> Items, Guid? Next, long? Total);

public interface IProductSource
{
    Task<SnapshotPage> GetPageAsync(Guid? after, CancellationToken ct);
}

public sealed record VersionedDocument(ProductDocument Document, long Version);

/// <summary>The index side of a rebuild (docs/03 section 5.2).</summary>
public interface IIndexRebuild
{
    /// <summary>Creates an empty index next to the live one and returns its name. From now on product events are written to both.</summary>
    Task<string> BeginAsync(CancellationToken ct);

    /// <summary>Copies products in. A product the index already holds at the same or a newer version is left alone.</summary>
    Task LoadAsync(string index, IReadOnlyList<VersionedDocument> products, CancellationToken ct);

    /// <summary>Atomically points the product alias at <paramref name="index"/> and deletes the index it pointed at before.</summary>
    Task PromoteAsync(string index, CancellationToken ct);

    /// <summary>Deletes the unfinished index. The live one is untouched.</summary>
    Task AbortAsync(string index, CancellationToken ct);
}

/// <summary>
/// Rebuilds the product index with no downtime (F04 AC-6, ADR-004). The new index starts receiving product events before the first
/// page is read, and every write carries the product version, so a page that was read before a change cannot undo that change.
/// </summary>
public sealed class ReindexRunner(IProductSource source, IIndexRebuild rebuild, IStockSource stock)
{
    /// <param name="progress">
    /// Called with (copied, total) after every page and once more right before the swap. Throwing from it aborts the rebuild.
    /// </param>
    public async Task RunAsync(Func<long, long, CancellationToken, Task> progress, CancellationToken ct)
    {
        var index = await rebuild.BeginAsync(ct);
        try
        {
            long copied = 0, total = 0;
            Guid? after = null;
            do
            {
                var page = await source.GetPageAsync(after, ct);
                total = page.Total ?? total;
                if (page.Items.Count > 0)
                {
                    var documents = await stock.WithStockAsync(page.Items.Select(ProductDocument.From).ToList(), ct);
                    await rebuild.LoadAsync(
                        index, documents.Zip(page.Items, (d, s) => new VersionedDocument(d, s.Version)).ToList(), ct);
                    copied += page.Items.Count;
                    await progress(copied, Math.Max(total, copied), ct);
                }

                after = page.Next;
            }
            while (after is not null);

            // Far more likely a wrong catalog address or an empty database than a shop that really sells nothing.
            if (copied == 0) throw new InvalidOperationException("Catalog returned no published products, so the current index was kept.");

            await progress(copied, Math.Max(total, copied), ct);
            await rebuild.PromoteAsync(index, ct);
        }
        catch
        {
            try
            {
                await rebuild.AbortAsync(index, CancellationToken.None);
            }
            catch
            {
                // The original failure is the one worth reporting. The next rebuild removes what is left.
            }

            throw;
        }
    }
}
