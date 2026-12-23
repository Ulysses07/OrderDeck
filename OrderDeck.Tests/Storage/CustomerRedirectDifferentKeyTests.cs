using System;
using System.Linq;
using Dapper;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// Farklı anahtarlı yönlendirme (yazım düzeltmesi spec 2026-12-22 §9 son paragraf, §11; plan Görev 19). Sunucunun yazım
/// düzeltmesi T'yi ("ornekhesap") R'nin ("ornek_hesap") kopyası yapar; kopya kendi kullanıcı adını ve kimlik anahtarını korur,
/// anahtarı asılınkinden farklıdır. Yerelde T, R'nin kimlik sahibi değildir (<c>ReadHolders</c> aynı anahtarı arar): R akıştan
/// inince T'ye dokunulmaz, T yalnız kendi yönlendirmesiyle (<see cref="CustomerSyncRepository.ApplyFeedRedirect"/> →
/// <c>RekeyCore</c>) R'ye taşınır. Sunucu önce R'yi sonra T'yi yazar (T'nin ChangeSeq'i büyük): akışta R yönlendirmeden önce
/// gelir. Masaüstü sürümü gerekmez: bugünkü (0.9.15) yol. Damgalar unix ms, görülme anları unix s.
/// </summary>
public sealed class CustomerRedirectDifferentKeyTests : IDisposable
{
    private const string Platform = "instagram";
    private const string WrongName = "ornekhesap";
    private const string RealName = "ornek_hesap";

    private const long Now = 1_791_000_000;          // unix s (FirstSeen/LastSeen)
    private const long T1 = 1_759_312_800_000;       // birim damgaları (unix ms)
    private const long T2 = T1 + 3_600_000;
    private const long T3 = T1 + 7_200_000;
    private const long Pushed = long.MaxValue;       // "her yerel satır gönderildi" filigranı

    private readonly InMemorySqlite _db = new();
    private readonly CustomerRepository _customers;
    private readonly CustomerSyncRepository _sync;

    public CustomerRedirectDifferentKeyTests()
    {
        new MigrationRunner(_db).Run();
        _customers = new CustomerRepository(_db);
        _sync = new CustomerSyncRepository(_db, new CustomerBusySet());
    }

    public void Dispose() => _db.Dispose();

    /// <summary>
    /// Formdan açılmış yerel T'nin etiketi, kargo dosyası, çekiliş katılımı ve ödeme işi var. Akış önce R'yi indirir: anahtarları
    /// farklı olduğu için T R'nin kimlik sahibi sayılmaz, R eklenir ve T'ye dokunulmaz. Sonra T'nin yönlendirmesi (T → R) gelir:
    /// T'nin bütün başvuruları R'ye geçer, T yerelde silinir, kalıcı yönlendirme yazılır; T'nin Id'si yerelde R'ye çözülür.
    /// </summary>
    [Fact]
    public void Farkli_anahtarli_yonlendirme_etiket_dosya_ve_cekilisi_R_ye_tasir_T_yi_siler()
    {
        CustomerIdentity.KeyOf(WrongName).Should().NotBe(CustomerIdentity.KeyOf(RealName), "ön koşul: anahtarlar farklı");
        var wrong = Local(WrongName);
        SeedRefs(wrong);
        var real = NewId();

        _sync.ApplyServerCustomer(Server(real, RealName), Pushed, Now).Should().Be(FeedApplyResult.Inserted,
            "T R'nin kimlik sahibi değil: R kimlik sahibi taşınmadan eklenir");
        Exists(wrong).Should().BeTrue("R'nin inişi farklı anahtarlı T'ye dokunmaz");
        Refs(wrong).Should().Be(4, "ön koşul: T'nin etiketi, dosyası, çekiliş katılımı ve ödeme işi yerinde");

        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        Exists(wrong).Should().BeFalse("T yerelde silinir");
        RedirectOf(wrong).Should().Be(real, "kalıcı yönlendirme yazılır");
        Refs(real).Should().Be(4, "etiket, kargo dosyası, çekiliş katılımı ve ödeme işi R'ye geçer");
        Refs(wrong).Should().Be(0);
        _customers.GetById(wrong)!.Id.Should().Be(real, "T'nin Id'siyle gelen okuma ve yazım R'ye düşer (U12)");
        Text(real, "Username").Should().Be(RealName, "R'nin adı kalır");
    }

    /// <summary>
    /// Review Focus 2, masaüstü tarafı (spec §8): yerelde R kendi grubunda (adı ve grubu T1 damgalı); formdan açılmış T'nin adı ve
    /// grup birimi (formun <c>formId</c>'si ya da "Ayır"ın damgalı boşu) R'ninkinden yeni (T2). Düzeltme R'nin seçilen birimlerini
    /// ve grubunu taze damgalar (T3 &gt; T2) ve R akıştan bu damgalarla iner. T'nin yönlendirmesi T'nin birimlerini R'ye damga
    /// kuralıyla katar: T'nin damgası R'ninkini geçemez, R'nin adı ve grubu aynı kalır ve R kendi Id'siyle bu hâliyle yeniden
    /// gönderilir. Kontrol: aynı yerel hâlde R taze damgasız (T1) inseydi T'nin adı ve grup birimi R'ye geçerdi.
    /// </summary>
    [Theory]
    [InlineData("formId")]
    [InlineData("null")]
    public void Yerel_T_nin_yeni_damgali_adi_ve_grubu_R_nin_taze_damgasini_gecemez(string wrongGroup)
    {
        var realGroup = NewId();
        var formGroup = wrongGroup == "formId" ? NewId() : null;
        var (realFullName, formFullName) = ($"ad-{NewId()}", $"ad-{NewId()}");
        var real = Local(RealName);
        Stamped(real, realFullName, T1, realGroup, T1);
        var wrong = Local(WrongName);
        Stamped(wrong, formFullName, T2, formGroup, T2);
        var fresh = new CustomerSyncState
        {
            Username = RealName, FullName = realFullName, FullNameChangedAt = T3, GroupId = realGroup, GroupIdChangedAt = T3,
        };
        _sync.ApplyServerCustomer(new ServerCustomer(real, Platform, RealName, CreatedByShopper: false, fresh), Pushed, Now)
            .Should().Be(FeedApplyResult.Updated, "ön koşul: R düzeltmenin taze damgasıyla iner");

        _sync.ApplyFeedRedirect(wrong, real, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);

        (Text(real, "FullName"), Stamp(real, "FullNameChangedAt")).Should().Be((realFullName, T3),
            "T'nin daha eski damgalı adı R'nin taze damgasını geçemez");
        (Text(real, "GroupId"), Stamp(real, "GroupIdChangedAt")).Should().Be((realGroup, T3),
            "T'nin grup birimi R'yi kendi grubundan çıkaramaz");
        var pushed = _sync.GetForPush(0, 100).Single(r => r.Id == real);
        (pushed.Fields.FullName, pushed.Fields.GroupId, pushed.Fields.GroupIdChangedAt).Should().Be(
            (realFullName, realGroup, T3), "R kendi Id'siyle bu hâliyle yeniden gönderilir: sunucuda da grubunda kalır");

        // Kontrol: taze damga olmasaydı.
        var controlReal = Local(RealName + "2");
        Stamped(controlReal, realFullName, T1, realGroup, T1);
        var controlWrong = Local(WrongName + "2");
        Stamped(controlWrong, formFullName, T2, formGroup, T2);
        var stale = new CustomerSyncState
        {
            Username = RealName + "2", FullName = realFullName, FullNameChangedAt = T1, GroupId = realGroup,
            GroupIdChangedAt = T1,
        };
        _sync.ApplyServerCustomer(new ServerCustomer(controlReal, Platform, RealName + "2", CreatedByShopper: false, stale),
            Pushed, Now).Should().Be(FeedApplyResult.Unchanged);
        _sync.ApplyFeedRedirect(controlWrong, controlReal, Pushed, Now).Should().Be(FeedApplyResult.Rekeyed);
        (Text(controlReal, "FullName"), Text(controlReal, "GroupId")).Should().Be((formFullName, formGroup),
            "kontrol: taze damgasız R'ye T'nin daha yeni damgalı adı ve grup birimi geçer");
    }

    // ── Kurulum ve okuma ─────────────────────────────────────────────────

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>Yerel bir müşteri satırı (asıl kayıt), verilen adla.</summary>
    private string Local(string username)
    {
        var id = NewId();
        _customers.Insert(new Customer(id, Platform, username, DisplayName: null, AvatarUrl: null,
            FirstSeenAt: 100, LastSeenAt: 200, IsBlacklisted: false, BlacklistReason: null, Notes: null,
            TotalLabelsPrinted: 0, TotalAmount: 0m, BlacklistedAt: null, Address: null, Phone: null));
        return id;
    }

    /// <summary>Satırın adı ve grup birimi verilen damgalarla, kilit altında (damga tetikleyicisi çalışmaz).</summary>
    private void Stamped(string id, string fullName, long fullNameAt, string? groupId, long groupIdAt)
    {
        using var scope = SyncApplyScope.Begin(_db);
        scope.Execute(@"UPDATE Customer SET FullName = @fullName, FullNameChangedAt = @fullNameAt,
                                            GroupId = @groupId, GroupIdChangedAt = @groupIdAt
                        WHERE Id = @id", new { id, fullName, fullNameAt, groupId, groupIdAt });
        scope.Commit();
    }

    /// <summary>Müşteriye bağlı her tablodan bir satır (etiket, kargo dosyası, çekiliş katılımı, ödeme işi).</summary>
    private void SeedRefs(string customerId)
    {
        using var c = _db.Open();
        c.Execute("INSERT OR IGNORE INTO StreamSession (Id, StartedAt) VALUES ('s1', 1)");
        c.Execute(@"INSERT OR IGNORE INTO Giveaway (Id, SessionId, Keyword, DurationSeconds, WinnerCount, RandomSeed, StartedAt)
                    VALUES ('g1', 's1', 'k', 60, 1, 'seed', 1)");
        c.Execute(@"INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, MessageText, Price, AddedAt)
                    VALUES (@id, 's1', @customerId, @platform, @username, 'A1', 10, 1)",
            new { id = NewId(), customerId, platform = Platform, username = WrongName });
        c.Execute("INSERT INTO Shipment (Id, CustomerId, CreatedAt) VALUES (@id, @customerId, 1)",
            new { id = NewId(), customerId });
        c.Execute(@"INSERT INTO GiveawayParticipant (Id, GiveawayId, CustomerId, Platform, Username, EnteredAt)
                    VALUES (@id, 'g1', @customerId, @platform, @username, 1)",
            new { id = NewId(), customerId, platform = Platform, username = WrongName });
        c.Execute(@"INSERT INTO PaymentJob (Id, CustomerId, ScopeKey, ProductTotal, State, CreatedAt, UpdatedAt)
                    VALUES (@id, @customerId, 'cumulative', '100', 'created', 1, 1)", new { id = NewId(), customerId });
    }

    private static ServerCustomer Server(string id, string username) =>
        new(id, Platform, username, CreatedByShopper: false, new CustomerSyncState { Username = username });

    /// <summary>Ham varlık denetimi (<c>GetById</c> yönlendirmeyi izler).</summary>
    private bool Exists(string id) => Count("SELECT COUNT(*) FROM Customer WHERE Id = @id", new { id }) == 1;

    private int Refs(string customerId) =>
        Count("SELECT COUNT(*) FROM Label WHERE CustomerId = @customerId", new { customerId })
      + Count("SELECT COUNT(*) FROM Shipment WHERE CustomerId = @customerId", new { customerId })
      + Count("SELECT COUNT(*) FROM GiveawayParticipant WHERE CustomerId = @customerId", new { customerId })
      + Count("SELECT COUNT(*) FROM PaymentJob WHERE CustomerId = @customerId", new { customerId });

    private string? RedirectOf(string fromId)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<string?>("SELECT ToId FROM CustomerRedirect WHERE FromId = @fromId", new { fromId });
    }

    private string? Text(string id, string column)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<string?>($"SELECT {column} FROM Customer WHERE Id = @id", new { id });
    }

    private long? Stamp(string id, string column)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<long?>($"SELECT {column} FROM Customer WHERE Id = @id", new { id });
    }

    private int Count(string sql, object? p = null)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<int>(sql, p);
    }
}
