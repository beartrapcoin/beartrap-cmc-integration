using BearTrap.CmcIntegration.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace BearTrap.CmcIntegration.Data;

public sealed class CmcDbContext(DbContextOptions<CmcDbContext> options) : DbContext(options)
{
    public DbSet<ScannerTelegramDeliveryEntity> ScannerTelegramDeliveries => Set<ScannerTelegramDeliveryEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ScannerTelegramDeliveryEntity>(entity =>
        {
            entity.ToTable("ScannerTelegramDeliveries");
            entity.HasKey(row => new { row.AlertSource, row.AlertIdentity, row.DestinationChatId });
        });
    }
}
