using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;

namespace OrderDeck.LicenseServer.Tools;

/// <summary>
/// Eski otomatik varyantlar için elle çalıştırılır. Ön kontrol ve başarılı onarım 0,
/// çakışma veya kayıt hatası 1, kullanım ve yapılandırma hatası 2 döner.
/// </summary>
public static class RepairAutoBarcodes
{
    public sealed record Result(int Candidates, int Updated, bool Conflict = false);

    public static async Task<int> RunAsync(string[] args)
    {
        if (!TryParseArgs(args, out var licenseId, out var apply))
        {
            Console.Error.WriteLine("Kullanım: repair-auto-barcodes [--license <guid> [--apply]]");
            return 2;
        }

        var config = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
        var connection = config.GetConnectionString("LicenseDb");
        if (string.IsNullOrWhiteSpace(connection))
        {
            Console.Error.WriteLine("ConnectionStrings:LicenseDb bulunamadı.");
            return 2;
        }

        var options = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connection).Options;
        await using var db = new LicenseDbContext(options);
        try
        {
            if (licenseId is Guid id && !await db.Licenses.AnyAsync(l => l.Id == id))
            {
                Console.Error.WriteLine("Lisans bulunamadı.");
                return 2;
            }

            var result = await RunCoreAsync(db, licenseId, apply, CancellationToken.None);
            Console.WriteLine($"Aday: {result.Candidates}, güncellenen: {result.Updated}");
            if (!result.Conflict) return 0;

            Console.Error.WriteLine("Eşzamanlı değişiklik nedeniyle işlem geri alındı. Ön kontrolü yeniden çalıştırın.");
            return 1;
        }
        catch (Exception ex) when (ex is DbUpdateException or SqlException)
        {
            // SQL hata metni çakışan anahtarın değerini içerebilir.
            Console.Error.WriteLine("Veritabanı işlemi tamamlanamadı. Ön kontrolü yeniden çalıştırın.");
            return 1;
        }
    }

    public static bool TryParseArgs(string[] args, out Guid? licenseId, out bool apply)
    {
        licenseId = null;
        apply = false;
        if (args.Length == 0 || args[0] != "repair-auto-barcodes") return false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--license" when licenseId is null:
                    if (++i >= args.Length || !Guid.TryParse(args[i], out var id) || id == Guid.Empty)
                        return false;
                    licenseId = id;
                    break;
                case "--apply" when !apply:
                    apply = true;
                    break;
                default:
                    return false;
            }
        }
        return !apply || licenseId.HasValue;
    }

    public static async Task<Result> RunCoreAsync(
        LicenseDbContext db, Guid? licenseId, bool apply, CancellationToken ct)
    {
        if (licenseId == Guid.Empty || (apply && licenseId is null))
            throw new ArgumentException("Onarım için tek bir lisans belirtin.", nameof(licenseId));

        var candidates = Candidates(db, licenseId);
        if (!apply) return new Result(await candidates.CountAsync(ct), 0);

        var ids = await candidates.OrderBy(v => v.Id).Select(v => v.Id).ToArrayAsync(ct);
        if (ids.Length == 0) return new Result(0, 0);

        // Çağıranın başka bir yazısını onarımla birlikte kaydetme. İşlemde okunan
        // değerleri daha önce izlenmiş bir varyant veya sayaç da gölgelememeli.
        if (db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Onarım için bekleyen değişiklik olmamalı.");
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var rows = await Candidates(db, licenseId, forUpdate: true)
                .AsTracking().OrderBy(v => v.Id).ToListAsync(ct);
            if (!ids.SequenceEqual(rows.Select(v => v.Id))) return await ConflictAsync();

            var numbers = await new BarcodeAllocator(db).AllocateAsync(licenseId!.Value, rows.Count, ct);
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < rows.Count; i++)
            {
                rows[i].Barcode = numbers[i];
                rows[i].UpdatedAt = now;
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new Result(ids.Length, rows.Count);
        }
        catch (DbUpdateException ex) when (CatalogWriteConflict.Counter(ex) || CatalogWriteConflict.Barcode(ex))
        {
            return await ConflictAsync();
        }
        finally
        {
            // Geri alınan numaralar aynı bağlamdaki sonraki denemeye taşınmasın.
            db.ChangeTracker.Clear();
        }

        async Task<Result> ConflictAsync()
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return new Result(ids.Length, 0, Conflict: true);
        }
    }

    private static IQueryable<ProductVariant> Candidates(
        LicenseDbContext db, Guid? licenseId, bool forUpdate = false)
    {
        IQueryable<ProductVariant> variants = db.ProductVariants;
        IQueryable<Product> products = db.Products;
        if (forUpdate && db.Database.IsSqlServer())
        {
            // Varyantta RowVersion yok. Yeniden okumadan kayda kadar barkod ve
            // eksenler değişmesin. Sayacın yarışını kendi RowVersion'ı denetler.
            variants = db.ProductVariants.FromSqlRaw("SELECT * FROM [ProductVariants] WITH (UPDLOCK, ROWLOCK)");
            products = db.Products.FromSqlRaw("SELECT * FROM [Products] WITH (UPDLOCK, ROWLOCK)");
        }

        if (licenseId is Guid id) variants = variants.Where(v => v.LicenseId == id);
        // SQL Server eşitlikte sondaki boşlukları yok sayar. Yalnız eski boş dizeyi al.
        if (db.Database.IsSqlServer()) variants = variants.Where(v => EF.Functions.DataLength(v.Barcode) == 0);
        return from v in variants
               join p in products on v.ProductId equals p.Id
               where v.LicenseId == p.LicenseId && v.Barcode == ""
                   && p.Axis1Name == null && p.Axis2Name == null
                   && v.Axis1Value == null && v.Axis2Value == null
               select v;
    }
}
