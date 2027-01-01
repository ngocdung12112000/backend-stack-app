using System.Text.RegularExpressions;
using BuildingBlocks.Messaging.Mongo;
using Catalog.Application.Abstractions;
using Catalog.Application.Events;
using Catalog.Domain;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Catalog.Infrastructure.Persistence;

internal static class MongoErrors
{
    /// <summary>Runs a write and turns a unique-index violation into the matching business error.</summary>
    public static async Task WriteAsync(Func<Task> write)
    {
        try
        {
            await write();
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            var message = ex.WriteError.Message;
            if (message.Contains(CatalogDb.SkuIndex, StringComparison.Ordinal))
                throw CatalogException.Conflict(CatalogErrors.SkuTaken, "A SKU of this product is already used by another product.");
            throw CatalogException.Conflict(CatalogErrors.SlugTaken, "The slug is already in use.");
        }
    }

    public static CatalogException VersionMismatch() => new(CatalogErrors.VersionMismatch,
        "The record was changed by someone else. Reload it and try again.", FailureKind.PreconditionFailed);
}

internal sealed class ProductRepository(CatalogDb db, MongoOutbox outbox) : IProductRepository
{
    private const int BrandRefreshBatch = 200;

    private IMongoCollection<Product> Col => db.Products;

    public async Task<Product?> GetByIdAsync(Guid id, CancellationToken ct) =>
        await Col.Find(p => p.Id == id).FirstOrDefaultAsync(ct);

    public async Task<Product?> GetPublishedBySlugAsync(string slug, CancellationToken ct) =>
        await Col.Find(p => p.Slug == slug && p.Status == ProductStatus.Published).FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<Product>> GetPublishedByIdsAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var found = await Col.Find(p => ids.Contains(p.Id) && p.Status == ProductStatus.Published).ToListAsync(ct);
        var byId = found.ToDictionary(p => p.Id);
        return ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
    }

    public async Task<IReadOnlyList<Product>> ListPublishedAfterAsync(Guid? after, int limit, CancellationToken ct)
    {
        var f = Builders<Product>.Filter;
        var filter = f.Eq(p => p.Status, ProductStatus.Published);
        if (after is { } id) filter &= f.Gt(p => p.Id, id);
        return await Col.Find(filter).SortBy(p => p.Id).Limit(limit).ToListAsync(ct);
    }

    public Task<long> CountPublishedAsync(CancellationToken ct) =>
        Col.CountDocumentsAsync(p => p.Status == ProductStatus.Published, cancellationToken: ct);

    public async Task<(IReadOnlyList<Product> Items, long Total)> QueryAsync(ProductQuery q, CancellationToken ct)
    {
        var f = Builders<Product>.Filter;
        var filters = new List<FilterDefinition<Product>>();
        if (q.Status is { } status) filters.Add(f.Eq(p => p.Status, status));
        if (q.CategoryIds is not null) filters.Add(f.AnyIn(p => p.CategoryIds, q.CategoryIds));
        if (q.BrandSlug is not null) filters.Add(f.Eq("brand.slug", q.BrandSlug));
        if (!string.IsNullOrWhiteSpace(q.Text))
        {
            var rx = new BsonRegularExpression(Regex.Escape(q.Text), "i");
            filters.Add(f.Or(f.Regex(p => p.Name, rx), f.Regex(p => p.Slug, rx), f.Regex("variants.sku", rx)));
        }

        var filter = filters.Count == 0 ? FilterDefinition<Product>.Empty : f.And(filters);
        var s = Builders<Product>.Sort;
        var sort = q.Sort switch
        {
            ProductSort.PriceAsc => s.Ascending(p => p.MinPrice).Descending(p => p.Id),
            ProductSort.PriceDesc => s.Descending(p => p.MinPrice).Descending(p => p.Id),
            ProductSort.Name => s.Ascending(p => p.Name).Ascending(p => p.Id),
            _ => q.Status == ProductStatus.Published ? s.Descending(p => p.PublishedAt).Descending(p => p.Id) : s.Descending(p => p.UpdatedAt).Descending(p => p.Id),
        };

        // Cards and list rows never show the long fields.
        var projection = Builders<Product>.Projection.Exclude(p => p.Description).Exclude(p => p.Attributes);
        var total = await Col.CountDocumentsAsync(filter, cancellationToken: ct);
        var find = Col.Find(filter, q.Sort == ProductSort.Name ? new FindOptions { Collation = new Collation("en", strength: CollationStrength.Secondary) } : null)
            .Sort(sort).Skip((q.Page - 1) * q.PageSize).Limit(q.PageSize).Project<Product>(projection);
        return (await find.ToListAsync(ct), total);
    }

    public async Task<bool> SlugExistsAsync(string slug, Guid? exceptId, CancellationToken ct) =>
        await Col.Find(p => p.Slug == slug && (exceptId == null || p.Id != exceptId)).Limit(1).AnyAsync(ct);

    public async Task<IReadOnlySet<string>> SlugsStartingWithAsync(string prefix, CancellationToken ct)
    {
        var slugs = await Col.Find(Builders<Product>.Filter.Regex(p => p.Slug, new BsonRegularExpression("^" + Regex.Escape(prefix))))
            .Project(p => p.Slug).ToListAsync(ct);
        return slugs.ToHashSet();
    }

    public async Task<Guid?> FindProductIdBySkuAsync(string sku, CancellationToken ct)
    {
        var ids = await Col.Find(Builders<Product>.Filter.Eq("variants.sku", sku)).Limit(1).Project(p => p.Id).ToListAsync(ct);
        return ids.Count == 0 ? null : ids[0];
    }

    public async Task<IReadOnlyList<Product>> GetBySkusAsync(IReadOnlyList<string> skus, CancellationToken ct) =>
        skus.Count == 0 ? [] : await Col.Find(Builders<Product>.Filter.In("variants.sku", skus)).ToListAsync(ct);

    public async Task<bool> AnyInCategoryAsync(Guid categoryId, CancellationToken ct) =>
        await Col.Find(Builders<Product>.Filter.AnyEq(p => p.CategoryIds, categoryId)).Limit(1).AnyAsync(ct);

    public async Task<bool> AnyWithBrandAsync(Guid brandId, CancellationToken ct) =>
        await Col.Find(Builders<Product>.Filter.Eq(p => p.Brand!.Id, brandId)).Limit(1).AnyAsync(ct);

    public Task InsertAsync(Product product, IReadOnlyList<ProductEvent> events, CancellationToken ct) =>
        MongoErrors.WriteAsync(() => InTransactionAsync(async (session, token) =>
        {
            await Col.InsertOneAsync(session, product, cancellationToken: token);
            await AddEventsAsync(session, events, token);
        }, ct));

    public Task ReplaceAsync(Product product, long expectedVersion, IReadOnlyList<ProductEvent> events, CancellationToken ct) =>
        MongoErrors.WriteAsync(() => InTransactionAsync(async (session, token) =>
        {
            var result = await Col.ReplaceOneAsync(
                session, p => p.Id == product.Id && p.Version == expectedVersion, product, cancellationToken: token);
            if (result.MatchedCount == 0) throw MongoErrors.VersionMismatch(); // BR-08: someone saved between our read and write
            await AddEventsAsync(session, events, token);
        }, ct));

    public async Task<IReadOnlyList<string>> UpdateBrandRefAsync(
        BrandRef brand, DateTime now, Func<Product, IReadOnlyList<ProductEvent>> eventsFor, CancellationToken ct)
    {
        var f = Builders<Product>.Filter;
        var outdated = f.Eq(p => p.Brand!.Id, brand.Id) & f.Or(f.Ne("brand.name", brand.Name), f.Ne("brand.slug", brand.Slug));
        // In batches: one transaction over every product of a big brand would hit MongoDB's transaction time limit and
        // restart on any concurrent edit. A refreshed product no longer matches, so saving the brand again finishes a rename
        // that failed half way.
        var slugs = new List<string>();
        var batch = new List<string>();
        do
        {
            await InTransactionAsync(async (session, token) =>
            {
                batch.Clear(); // the driver runs this again after a write conflict
                var events = new List<ProductEvent>();
                foreach (var product in await Col.Find(session, outdated).Limit(BrandRefreshBatch).ToListAsync(token))
                {
                    product.RefreshBrand(brand, now);
                    await Col.UpdateOneAsync(session, p => p.Id == product.Id,
                        Builders<Product>.Update.Set(p => p.Brand, product.Brand).Set(p => p.Version, product.Version).Set(p => p.UpdatedAt, product.UpdatedAt),
                        cancellationToken: token);
                    batch.Add(product.Slug);
                    events.AddRange(eventsFor(product));
                }

                await AddEventsAsync(session, events, token);
            }, ct);
            slugs.AddRange(batch);
        }
        while (batch.Count == BrandRefreshBatch);

        return slugs;
    }

    private async Task InTransactionAsync(Func<IClientSessionHandle, CancellationToken, Task> work, CancellationToken ct)
    {
        using var session = await db.Database.Client.StartSessionAsync(cancellationToken: ct);
        await session.WithTransactionAsync(async (handle, token) =>
        {
            await work(handle, token);
            return true;
        }, cancellationToken: ct);
    }

    private Task AddEventsAsync(IClientSessionHandle session, IReadOnlyList<ProductEvent> events, CancellationToken ct) =>
        outbox.AddAsync(session,
            events.Select(e => new NewOutboxMessage("product", e.ProductId.ToString(), e.Topic, e.EventType, e.Payload)).ToList(), ct);
}

internal sealed class CategoryRepository(CatalogDb db) : ICategoryRepository
{
    private IMongoCollection<Category> Col => db.Categories;

    public async Task<Category?> GetByIdAsync(Guid id, CancellationToken ct) => await Col.Find(c => c.Id == id).FirstOrDefaultAsync(ct);
    public async Task<Category?> GetBySlugAsync(string slug, CancellationToken ct) => await Col.Find(c => c.Slug == slug).FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<Category>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = ids.ToList();
        return await Col.Find(c => list.Contains(c.Id)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Category>> ListAsync(bool activeOnly, CancellationToken ct) =>
        await (activeOnly ? Col.Find(c => c.IsActive) : Col.Find(FilterDefinition<Category>.Empty)).ToListAsync(ct);

    public async Task<IReadOnlyList<Guid>> GetSelfAndDescendantIdsAsync(string slug, CancellationToken ct)
    {
        var root = await GetBySlugAsync(slug, ct);
        if (root is not { IsActive: true }) return [];
        return await Col.Find(Builders<Category>.Filter.AnyEq(c => c.Path, slug) & Builders<Category>.Filter.Eq(c => c.IsActive, true))
            .Project(c => c.Id).ToListAsync(ct);
    }

    public async Task<bool> SlugExistsAsync(string slug, CancellationToken ct) => await Col.Find(c => c.Slug == slug).Limit(1).AnyAsync(ct);

    public async Task<IReadOnlySet<string>> SlugsStartingWithAsync(string prefix, CancellationToken ct) =>
        (await Col.Find(Builders<Category>.Filter.Regex(c => c.Slug, new BsonRegularExpression("^" + Regex.Escape(prefix)))).Project(c => c.Slug).ToListAsync(ct)).ToHashSet();

    public async Task<bool> HasChildrenAsync(Guid id, CancellationToken ct) => await Col.Find(c => c.ParentId == id).Limit(1).AnyAsync(ct);

    public Task InsertAsync(Category category, CancellationToken ct) => MongoErrors.WriteAsync(() => Col.InsertOneAsync(category, cancellationToken: ct));

    public Task ReplaceAsync(Category category, long expectedVersion, CancellationToken ct) =>
        MongoErrors.WriteAsync(async () =>
        {
            var result = await Col.ReplaceOneAsync(c => c.Id == category.Id && c.Version == expectedVersion, category, cancellationToken: ct);
            if (result.MatchedCount == 0) throw MongoErrors.VersionMismatch();
        });

    public async Task DeleteAsync(Guid id, CancellationToken ct) => await Col.DeleteOneAsync(c => c.Id == id, ct);
}

internal sealed class BrandRepository(CatalogDb db) : IBrandRepository
{
    private IMongoCollection<Brand> Col => db.Brands;

    public async Task<Brand?> GetByIdAsync(Guid id, CancellationToken ct) => await Col.Find(b => b.Id == id).FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<Brand>> ListAsync(bool activeOnly, CancellationToken ct) =>
        await (activeOnly ? Col.Find(b => b.IsActive) : Col.Find(FilterDefinition<Brand>.Empty)).SortBy(b => b.Name).ToListAsync(ct);

    public async Task<IReadOnlySet<string>> SlugsStartingWithAsync(string prefix, CancellationToken ct) =>
        (await Col.Find(Builders<Brand>.Filter.Regex(b => b.Slug, new BsonRegularExpression("^" + Regex.Escape(prefix)))).Project(b => b.Slug).ToListAsync(ct)).ToHashSet();

    public async Task<bool> SlugExistsAsync(string slug, Guid? exceptId, CancellationToken ct) =>
        await Col.Find(b => b.Slug == slug && (exceptId == null || b.Id != exceptId)).Limit(1).AnyAsync(ct);

    public Task InsertAsync(Brand brand, CancellationToken ct) => MongoErrors.WriteAsync(() => Col.InsertOneAsync(brand, cancellationToken: ct));

    public Task ReplaceAsync(Brand brand, long expectedVersion, CancellationToken ct) =>
        MongoErrors.WriteAsync(async () =>
        {
            var result = await Col.ReplaceOneAsync(b => b.Id == brand.Id && b.Version == expectedVersion, brand, cancellationToken: ct);
            if (result.MatchedCount == 0) throw MongoErrors.VersionMismatch();
        });

    public async Task DeleteAsync(Guid id, CancellationToken ct) => await Col.DeleteOneAsync(b => b.Id == id, ct);
}
