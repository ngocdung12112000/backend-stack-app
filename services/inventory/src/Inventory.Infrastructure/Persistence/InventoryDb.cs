using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Common;
using Inventory.Application;
using Inventory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MySqlConnector;

namespace Inventory.Infrastructure.Persistence;

public sealed class OutboxMessage
{
    public Guid Id { get; set; }
    public string AggregateType { get; set; } = string.Empty;
    public string AggregateId { get; set; } = string.Empty;
    public string Topic { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string Payload { get; set; } = "{}";
    public string Headers { get; set; } = "{}";
    public DateTime OccurredAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    /// <summary>Set by the relay after a failed publish; the aggregate is skipped until then.</summary>
    public DateTime? NextAttemptAt { get; set; }
}

public sealed class InboxMessage
{
    public Guid MessageId { get; set; }
    public string Consumer { get; set; } = string.Empty;
    public DateTime ProcessedAt { get; set; }
}

/// <summary>EF Core context for the <c>inventory</c> MySQL schema (docs/03-data-architecture.md section 2.2 and 2.7).</summary>
public sealed class InventoryDb(DbContextOptions<InventoryDb> options) : DbContext(options), IUnitOfWork
{
    public DbSet<Warehouse> Warehouses => Set<Warehouse>();
    public DbSet<StockItem> StockItems => Set<StockItem>();
    public DbSet<StockMovement> Movements => Set<StockMovement>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();
    public DbSet<InboxMessage> Inbox => Set<InboxMessage>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        builder.Properties<DateTime>().HaveConversion<UtcConverter>().HaveColumnType("datetime(6)");
        builder.Properties<DateTime?>().HaveConversion<NullableUtcConverter>().HaveColumnType("datetime(6)");
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Warehouse>(e =>
        {
            e.ToTable("warehouses");
            e.HasKey(w => w.Code);
            e.Property(w => w.Code).HasMaxLength(20);
            e.Property(w => w.Name).HasMaxLength(100);
            e.HasData(new { Code = Warehouse.Main, Name = "Main warehouse" });
        });

        b.Entity<StockItem>(e =>
        {
            e.ToTable("stock_items");
            e.HasKey(i => i.Id);
            e.Property(i => i.Sku).HasMaxLength(64).IsRequired();
            e.Property(i => i.ProductName).HasMaxLength(300);
            e.Property(i => i.WarehouseCode).HasMaxLength(20);
            // Two writers of the same row: the second UPDATE matches no row and is retried.
            e.Property(i => i.RowVersion).IsConcurrencyToken();
            e.Ignore(i => i.Available);
            e.Ignore(i => i.IsLow);
            e.HasIndex(i => new { i.Sku, i.WarehouseCode }).IsUnique();
            e.HasOne<Warehouse>().WithMany().HasForeignKey(i => i.WarehouseCode).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<StockMovement>(e =>
        {
            e.ToTable("stock_movements");
            e.HasKey(m => m.Id);
            e.Property(m => m.Sku).HasMaxLength(64);
            e.Property(m => m.WarehouseCode).HasMaxLength(20);
            e.Property(m => m.Reason).HasConversion<string>().HasMaxLength(20);
            e.Property(m => m.Note).HasMaxLength(500);
            e.Property(m => m.ActorName).HasMaxLength(256);
            e.HasIndex(m => new { m.Sku, m.OccurredAt });
            e.HasIndex(m => m.OccurredAt);
        });

        b.Entity<OutboxMessage>(e =>
        {
            e.ToTable("outbox_messages");
            e.HasKey(m => m.Id);
            e.Property(m => m.AggregateType).HasMaxLength(100);
            e.Property(m => m.AggregateId).HasMaxLength(64);
            e.Property(m => m.Topic).HasMaxLength(150);
            e.Property(m => m.EventType).HasMaxLength(150);
            e.Property(m => m.Payload).HasColumnType("json");
            e.Property(m => m.Headers).HasColumnType("json");
            e.Property(m => m.LastError).HasColumnType("text");
            // Both serve the relay (BuildingBlocks.Messaging): oldest pending rows, and aggregates waiting for a retry.
            e.HasIndex(m => new { m.ProcessedAt, m.OccurredAt });
            e.HasIndex(m => new { m.ProcessedAt, m.NextAttemptAt });
        });

        b.Entity<InboxMessage>(e =>
        {
            e.ToTable("inbox_messages");
            e.HasKey(m => new { m.MessageId, m.Consumer });
            e.Property(m => m.Consumer).HasMaxLength(100);
        });

        ApplySnakeCaseColumnNames(b);
    }

    private static void ApplySnakeCaseColumnNames(ModelBuilder b)
    {
        foreach (var property in b.Model.GetEntityTypes().SelectMany(t => t.GetProperties()))
            property.SetColumnName(ToSnakeCase(property.Name));
    }

    private static string ToSnakeCase(string name)
    {
        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0) sb.Append('_');
            sb.Append(char.ToLowerInvariant(name[i]));
        }

        return sb.ToString();
    }

    async Task IUnitOfWork.SaveChangesAsync(CancellationToken ct)
    {
        try
        {
            await SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new ConcurrentUpdateException(ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is MySqlException { ErrorCode: MySqlErrorCode.DuplicateKeyEntry })
        {
            throw new ConcurrentUpdateException(ex); // the same SKU was created at the same moment
        }
    }

    void IUnitOfWork.Reset() => ChangeTracker.Clear();
}

internal sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

internal sealed class NullableUtcConverter()
    : ValueConverter<DateTime?, DateTime?>(v => v, v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
