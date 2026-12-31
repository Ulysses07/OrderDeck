using System.Globalization;
using Dapper;

namespace OrderDeck.Core.Storage.Repositories;

/// <summary>
/// Bir sync imlecinin veritabanındaki hali: hangi aile (Name), hangi lisans
/// (LicenseKey) ve kaldığı yer. <see cref="Seq"/> tekil artan sayaç aileleri
/// için, <see cref="UpdatedAt"/>+<see cref="LastId"/> (zaman, id) çifti
/// aileleri için — bir imleç yalnız kendi biçimini doldurur.
/// </summary>
public sealed record SyncCursor(
    string Name,
    string LicenseKey,
    long? Seq,
    DateTimeOffset? UpdatedAt,
    Guid? LastId);

/// <summary>
/// R6-04: sync imleçleri, tarif ettikleri veriyle AYNI SQLite dosyasında
/// yaşar (gerekçe: göç 038 başlığı). settings.json'daki eski imleç alanları
/// yalnız ilk dokunuşta tohum olarak okunur ve sonra temizlenir; kalıcı
/// kaynak burasıdır.
/// </summary>
public sealed class SyncCursorRepository
{
    private readonly IDbConnectionFactory _factory;

    public SyncCursorRepository(IDbConnectionFactory factory) => _factory = factory;

    public SyncCursor? Get(string name, string licenseKey)
    {
        using var conn = _factory.Open();
        var row = conn.QuerySingleOrDefault<Row>(
            "SELECT Name, LicenseKey, Seq, UpdatedAt, LastId FROM SyncCursor " +
            "WHERE Name = @name AND LicenseKey = @licenseKey",
            new { name, licenseKey });
        if (row is null) return null;

        return new SyncCursor(
            row.Name,
            row.LicenseKey,
            row.Seq,
            row.UpdatedAt is null
                ? null
                : DateTimeOffset.Parse(row.UpdatedAt, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind),
            row.LastId is null ? null : Guid.Parse(row.LastId));
    }

    public void Upsert(string name, string licenseKey,
        long? seq = null, DateTimeOffset? updatedAt = null, Guid? lastId = null)
    {
        using var conn = _factory.Open();
        Upsert(conn, null, name, licenseKey, seq, updatedAt, lastId);
    }

    /// <summary>Aynı lisansın iki sayaç imlecini tek bağlantıda TEK İŞLEMDE yazar: ya ikisi birden kalıcı olur ya hiçbiri (her biri
    /// <see cref="Upsert(string, string, long?, DateTimeOffset?, Guid?)"/> gibi; <c>UpdatedAt</c> ve <c>LastId</c> boşalır). Müşteri
    /// akışının fatura bloğu için geri sarması akış imlecini 0'a ve işaretini böyle yazar (plan 2026-12-23 Görev 9, F5D K4): "imleç 0,
    /// işaret yok" yarım durumu oluşmaz. Hata çağırana çıkar; o zaman ikisi de yazılmamıştır.</summary>
    public void UpsertSeqPair(string licenseKey, (string Name, long Seq) first, (string Name, long Seq) second)
    {
        using var write = DbWrite.Begin(_factory);
        Upsert(write.Connection, write.Transaction, first.Name, licenseKey, seq: first.Seq);
        Upsert(write.Connection, write.Transaction, second.Name, licenseKey, seq: second.Seq);
        write.Commit();
    }

    /// <summary><see cref="Upsert(string, string, long?, DateTimeOffset?, Guid?)"/>, çağıranın işleminde (imleç başka
    /// bir yazımla aynı işlemde değişmeli: mod On açılışı, §8.4-3).</summary>
    internal static void Upsert(System.Data.IDbConnection conn, System.Data.IDbTransaction? tx, string name,
        string licenseKey, long? seq = null, DateTimeOffset? updatedAt = null, Guid? lastId = null)
        => conn.Execute(
            """
            INSERT INTO SyncCursor (Name, LicenseKey, Seq, UpdatedAt, LastId)
            VALUES (@name, @licenseKey, @seq, @updatedAt, @lastId)
            ON CONFLICT (Name, LicenseKey) DO UPDATE SET
                Seq = excluded.Seq,
                UpdatedAt = excluded.UpdatedAt,
                LastId = excluded.LastId
            """,
            new
            {
                name,
                licenseKey,
                seq,
                updatedAt = updatedAt?.ToString("O"),
                lastId = lastId?.ToString("D"),
            },
            tx);

    /// <summary>Bu ailenin verilen lisanstan BAŞKA bir lisansa ait imleci var mı. Satış akışı lisans değişimini
    /// süreçler arasında bununla tanır: başka lisansın akış imleci, yereldeki uzak satırların o lisanstan indiğini
    /// söyler (spec 2026-10-13 §5.4).</summary>
    public bool ExistsForOtherLicense(string name, string licenseKey)
    {
        using var conn = _factory.Open();
        return conn.ExecuteScalar<long>(
            "SELECT EXISTS (SELECT 1 FROM SyncCursor WHERE Name = @name AND LicenseKey <> @licenseKey)",
            new { name, licenseKey }) == 1;
    }

    /// <summary>Bu ailenin verilen lisanstan başka lisanslara ait imleçlerini siler, sayısını döner. O lisansa
    /// dönülürse akış baştan alınır (uzak satırları temizlik sildi).</summary>
    public int DeleteForOtherLicenses(string name, string licenseKey)
    {
        using var conn = _factory.Open();
        return conn.Execute("DELETE FROM SyncCursor WHERE Name = @name AND LicenseKey <> @licenseKey",
            new { name, licenseKey });
    }

    private sealed record Row(string Name, string LicenseKey, long? Seq,
        string? UpdatedAt, string? LastId);
}
