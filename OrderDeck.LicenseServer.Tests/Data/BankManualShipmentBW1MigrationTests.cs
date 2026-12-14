using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Data.Migrations;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Data;

public sealed class BankManualShipmentBW1MigrationTests
{
    [Fact]
    public void Goc_yalniz_lisans_siparis_indeksini_ekler_ve_geri_alir()
    {
        var migration = new BankManualShipmentBW1();
        var added = migration.UpOperations.Should().ContainSingle().Which.Should().BeOfType<CreateIndexOperation>().Subject;
        added.Name.Should().Be("IX_PaymentRequestRecordOrders_LicenseId_OrderId");
        added.Table.Should().Be("PaymentRequestRecordOrders");
        added.Columns.Should().Equal("LicenseId", "OrderId");
        added.IsUnique.Should().BeFalse();
        added.Filter.Should().BeNull();

        var removed = migration.DownOperations.Should().ContainSingle().Which.Should().BeOfType<DropIndexOperation>().Subject;
        (removed.Table, removed.Name).Should().Be((added.Table, added.Name));

        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer().Options);
        db.Database.GetMigrations().Should().ContainSingle(id => id.EndsWith("_BankManualShipmentBW1", StringComparison.Ordinal));
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }
}
