using System;
using Dapper;
using FluentAssertions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// Yayıncının girdiği SMS reddinin yerel gönderim kuyruğu: sunucu kabul edene kadar yaşar, kabulde silinir
/// (durumun kalıcı kaynağı sunucu; yerelde telefon birikmez). Kalem girildiği lisansa bağlıdır: aynı
/// veritabanında başka lisansa geçilse de ret sahibi markaya gider, başkasına değil.
/// </summary>
public sealed class SmsRevocationQueueRepositoryTests : IDisposable
{
    // Lisans anahtarı kimlik bilgisi sayılır: üretilir, literal yazılmaz.
    private static readonly string KeyA = $"LDK-{Guid.NewGuid():N}";
    private static readonly string KeyB = $"LDK-{Guid.NewGuid():N}";

    private readonly InMemorySqlite _db;
    private readonly SmsRevocationQueueRepository _queue;

    public SmsRevocationQueueRepositoryTests()
    {
        _db = new InMemorySqlite();
        new MigrationRunner(_db).Run();
        _queue = new SmsRevocationQueueRepository(_db);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Enqueue_kalemi_istek_kimligi_lisans_numara_ve_an_ile_saklar()
    {
        var phone = TestPhone.NewE164();

        var item = _queue.Enqueue(KeyA, phone, recordedAt: 1_800_000_000);

        item.RequestId.Should().NotBeEmpty();
        var found = _queue.FindByPhone(KeyA, phone);
        found.Should().Be(item);
        found!.LicenseKey.Should().Be(KeyA);
        found.Phone.Should().Be(phone);
        found.RecordedAt.Should().Be(1_800_000_000);
        found.Attempts.Should().Be(0);
        found.NextAttemptAt.Should().BeNull();
    }

    [Fact]
    public void Enqueue_ayni_numaraya_bekleyen_varken_yeni_istek_acmaz()
    {
        var phone = TestPhone.NewE164();
        var first = _queue.Enqueue(KeyA, phone, recordedAt: 1_800_000_000);

        var second = _queue.Enqueue(KeyA, phone, recordedAt: 1_800_000_500);

        second.Should().Be(first, "çift tıklama ya da kartın yeniden açılması ikinci bir beyan değildir");
        _queue.GetDue(KeyA, now: 1_900_000_000, limit: 10).Should().ContainSingle();
    }

    [Fact]
    public void Ayni_numara_baska_lisansta_ayri_kalemdir_ve_birbirini_gormez()
    {
        var phone = TestPhone.NewE164();
        var a = _queue.Enqueue(KeyA, phone, recordedAt: 1_800_000_000);

        var b = _queue.Enqueue(KeyB, phone, recordedAt: 1_800_000_100);

        b.RequestId.Should().NotBe(a.RequestId, "ret marka başınadır: iki lisansın beyanı ayrı");
        _queue.FindByPhone(KeyA, phone).Should().Be(a);
        _queue.FindByPhone(KeyB, phone).Should().Be(b);
        _queue.GetDue(KeyA, now: 1_900_000_000, limit: 10).Should().ContainSingle().Which.Should().Be(a);
        _queue.GetDue(KeyB, now: 1_900_000_000, limit: 10).Should().ContainSingle().Which.Should().Be(b);
    }

    [Fact]
    public void GetDue_ertelenen_kalemi_zamani_gelene_kadar_vermez_ve_eskiyi_once_verir()
    {
        var older = _queue.Enqueue(KeyA, TestPhone.NewE164(), recordedAt: 1_800_000_000);
        var newer = _queue.Enqueue(KeyA, TestPhone.NewE164(), recordedAt: 1_800_000_100);
        var deferred = _queue.Enqueue(KeyA, TestPhone.NewE164(), recordedAt: 1_799_999_000);
        _queue.Defer(deferred.RequestId, nextAttemptAt: 1_800_000_300, error: "network");

        _queue.GetDue(KeyA, now: 1_800_000_200, limit: 10).Select(i => i.RequestId)
            .Should().Equal(older.RequestId, newer.RequestId);
        _queue.GetDue(KeyA, now: 1_800_000_300, limit: 10).Select(i => i.RequestId)
            .Should().Equal(deferred.RequestId, older.RequestId, newer.RequestId);
        _queue.GetDue(KeyA, now: 1_800_000_300, limit: 1).Should().ContainSingle();
    }

    [Fact]
    public void Defer_deneme_sayisini_artirir_ve_hatayi_yazar()
    {
        var item = _queue.Enqueue(KeyA, TestPhone.NewE164(), recordedAt: 1_800_000_000);

        _queue.Defer(item.RequestId, nextAttemptAt: 1_800_000_030, error: "network");
        _queue.Defer(item.RequestId, nextAttemptAt: 1_800_000_090, error: "http-500");

        var found = _queue.FindByPhone(KeyA, item.Phone)!;
        found.Attempts.Should().Be(2);
        found.NextAttemptAt.Should().Be(1_800_000_090);
        found.LastError.Should().Be("http-500");
        found.LicenseKey.Should().Be(KeyA, "erteleme kalemin sahibini değiştirmez");
        found.RequestId.Should().Be(item.RequestId, "yeniden deneme aynı istek kimliğiyle gider — sunucu tekrarı tanır");
    }

    [Fact]
    public void Complete_kalemi_ve_numarayi_yerelden_siler()
    {
        var item = _queue.Enqueue(KeyA, TestPhone.NewE164(), recordedAt: 1_800_000_000);

        _queue.Complete(item.RequestId);

        _queue.FindByPhone(KeyA, item.Phone).Should().BeNull();
        _queue.GetDue(KeyA, now: 1_900_000_000, limit: 10).Should().BeEmpty();
        using var conn = _db.Open();
        conn.ExecuteScalar<long>("SELECT COUNT(*) FROM Settings WHERE Value LIKE '%' || @phone || '%'",
            new { phone = item.Phone }).Should().Be(0);
    }

    [Fact]
    public void Kuyruk_baska_ayar_satirlarini_okumaz_ve_silmez()
    {
        using (var conn = _db.Open())
            conn.Execute("INSERT INTO Settings (Key, Value) VALUES ('push-attempt:x', '{}'), ('sms-revocationx', '{}')");
        var item = _queue.Enqueue(KeyA, TestPhone.NewE164(), recordedAt: 1_800_000_000);

        _queue.GetDue(KeyA, now: 1_900_000_000, limit: 10).Should().ContainSingle().Which.Should().Be(item);
        _queue.Complete(item.RequestId);

        using var check = _db.Open();
        check.ExecuteScalar<long>("SELECT COUNT(*) FROM Settings WHERE Key IN ('push-attempt:x', 'sms-revocationx')")
            .Should().Be(2);
    }
}
