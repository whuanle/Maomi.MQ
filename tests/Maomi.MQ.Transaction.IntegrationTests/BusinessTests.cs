using Maomi.MQ.Transaction.EFCore;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;

namespace Maomi.MQ.Transaction.IntegrationTests;

public sealed partial class TransactionTests
{
    private sealed class Inventory
    {
        public int Id { get; set; }
        public int Quantity { get; set; }
    }

    private sealed class InventoryContext(DbContextOptions options, string table) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            var item = model.Entity<Inventory>();
            item.ToTable(table);
            item.Property(x => x.Id).HasColumnName("id");
            item.Property(x => x.Quantity).HasColumnName("qty");
        }
    }

    [LiveFact]
    public async Task TrackedInventoryAndOutboxCommitBeforeRabbitDelivery()
    {
        await Declare();
        var options = new DbContextOptionsBuilder<InventoryContext>().EnableServiceProviderCaching(false);
#if NET9_0
        options.UseMySql(_connectionString, new MySqlServerVersion(new Version(8, 0)));
#else
        options.UseNpgsql(_connectionString);
#endif
        await using var db = new InventoryContext(options.Options, Stock);
        var service = Get<IEfCoreTransactionService>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var pending = await service.ExecuteAndRegisterAsync(db, async (ctx, ct) =>
        {
            var stock = await ctx.Set<Inventory>().SingleAsync(ct);
            stock.Quantity -= 3;
        }, "", Queue, new Order(101, "stock"));
        Assert.Equal(100, await Sql($"SELECT qty FROM {Stock}"));
        Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM {Outbox}"));
        await transaction.CommitAsync();
        Assert.Equal(97, await Sql($"SELECT qty FROM {Stock}"));
        await pending.PublishAsync();
        var delivery = await _channel.BasicGetAsync(Queue, true);
        Assert.NotNull(delivery);
        Assert.Equal(pending.MessageId.ToString(), delivery.BasicProperties.MessageId);
    }
}
