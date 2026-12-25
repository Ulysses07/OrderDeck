using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.ShopperPayments;
using OrderDeck.LicenseServer.Services.Shoppers;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Shoppers;

/// <summary>
/// KVKK silmesinin 3b kanıtı ve yazım düzeltmesi (spec 2026-12-22 §9 #8, §13; S5 kural 6). Düzeltmeden sonra T, R'nin
/// kopyasıdır; banka eşleşmesinin kanıtındaki <c>username={anahtar}</c> işareti T'nin eski yazımını taşıyabilir ve bugünkü arama
/// onu R'nin anahtarıyla bulmaz. R silinirken R'ye (kopya zinciriyle) çözülen düzeltme kaydı T'nin anahtarını ek işaret olarak
/// verir. Lisansta aynı anahtarı silme kümesi dışında başka bir kayıt taşıyorsa ek işaret yalnız düzeltmeden ÖNCE yazılmış
/// (<see cref="PaymentMatch.CreatedAt"/>) ve o günden beri değişmemiş (<see cref="PaymentMatch.UpdatedAt"/>) eşleşmelere bakar:
/// yeniden değerlendirilen eski satır o kişinin işaretini almış olabilir; ek işaret o durumda yalnız kimseye bağlı olmayan satıra
/// bakar (kişiye bağlı satırı var olan arama bulur ya da satır kümenin dışındaki müşterinindir). Anahtar başkasında yoksa ne an
/// ne bağlılık süzgeci vardır (bütün dal düzeltmesi W8A madde 4): işaretin sahibi yalnız silinen kişi olabilir; düzeltmeden sonra
/// yazılmış satır ve başka ödeyene elle bağlanmış eski yazımlı satır da boşalır. Kanıt
/// düzeltme kaydından okunur, takma ad satırından değil: "Kaldır" onu etkilemez. Geçici kopya sınırı değişmez. Kurallar burada
/// InMemory'de sınanır; ek işaretin sorguları (düzeltme kaydı, T'nin süzgeçsiz adı, lisansın sahip taraması, an ve bağlılık
/// süzgeçleri) gerçek SQL Server'da da koşar (<c>ShopperPurgeServiceConcurrencyTests</c>, <c>Yazim_duzeltmesi_isareti_*</c>).
/// </summary>
public sealed class ShopperPurgeUsernameAliasTests
{
    private const string Platform = "instagram";

    /// <summary>T'nin (yanlış) yazımı. R'ninkiyle <see cref="BankTextNormalizer.UsernameKey"/>'i BİLEREK farklı: anahtar alt
    /// çizgiyi ve noktayı atar; "ornek_hesap" ile "ornekhesap" aynı anahtara düşer ve o çiftte bugünkü arama zaten kapsar, ek
    /// işaret sınanamaz.</summary>
    private const string WrongName = "ornekhesap";

    /// <summary>R'nin (gerçek) yazımı.</summary>
    private const string RealName = "ornekhesap1";

    private static readonly string WrongKey = BankTextNormalizer.UsernameKey(WrongName);

    /// <summary>Eşleştiricinin önerisiz biçimi (<c>PaymentMatcher</c>): IBAN kişileri var, kullanıcı adının kişisi içlerinde
    /// değil.</summary>
    private static string ConflictMarker(string key) => $"conflict:username={key},iban-memory";

    private static readonly DateTimeOffset FixAt = DateTimeOffset.UtcNow.AddDays(-5);
    private static readonly DateTimeOffset BeforeFix = FixAt.AddDays(-3);
    private static readonly DateTimeOffset AfterFix = FixAt.AddDays(1);

    [Fact]
    public async Task Duzeltmeden_onceki_eslesme_T_nin_isaretiyle_bosaltilir()
    {
        // Düzeltmeden önce yazılmış önerisiz satır T'nin anahtarını taşıyor; onu yalnız ek işaret bulur (önerisi yok, R'nin
        // anahtarı farklı). Aynı lisansta T'nin anahtarını önek olarak taşıyan başka bir müşterinin satırına dokunulmaz:
        // işaret de var olan arama gibi tam aranır.
        using var db = NewDb();
        var fix = SeedFix(db, FixAt);
        WrongKey.Should().NotBe(BankTextNormalizer.UsernameKey(RealName), "sınanan durum: T ile R'nin anahtarı farklı");
        var (tx, match) = SeedMatch(db, fix.License, ConflictMarker(WrongKey), BeforeFix, BeforeFix);
        var prefixHolder = Row(db, fix.License, WrongName + "2", BeforeFix);
        var prefixKey = BankTextNormalizer.UsernameKey(prefixHolder.Username);
        prefixKey.Should().StartWith(WrongKey, "sınanan durum: T'nin anahtarı başkasınınkinin öneki");
        var (prefixTx, prefixMatch) = SeedMatch(db, fix.License, $"username={prefixKey}", BeforeFix, BeforeFix,
            proposed: prefixHolder.Id);
        await db.SaveChangesAsync();

        var result = await Build(db).PurgeAsync(fix.Shopper.Id, default);

        result.Should().NotBeNull();
        var stored = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == match.Id);
        stored.Evidence.Should().BeNull("düzeltmeden önceki işaret T'nindir, T'nin kişisi R'ye katıldı");
        var storedTx = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id);
        (storedTx.Description, storedTx.CounterpartyName, storedTx.RawJson).Should()
            .Be(((string?)null, (string?)null, (string?)null), "kanıtın kaynağı açıklamadır ve eski yazımı taşır");
        var storedPrefix = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == prefixMatch.Id);
        storedPrefix.Evidence.Should().Be($"username={prefixKey}", "önek araması başka müşterinin kanıtını silmez");
        storedPrefix.ProposedWpfCustomerId.Should().Be(prefixHolder.Id);
        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == prefixTx.Id)).Description
            .Should().Be($"HAVALE {WrongName}");
        var records = await db.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == fix.License.Id).ToListAsync();
        records.Should().ContainSingle(r => r.Target == BankSubjectScrub.MatchEvidenceTarget).Which.RowCount.Should().Be(1);
        records.Should().ContainSingle(r => r.Target == BankSubjectScrub.TransactionTextTarget).Which.RowCount.Should().Be(1);
    }

    [Fact]
    public async Task Gercek_taraf_sonradan_birlesince_kayit_kopya_zinciriyle_bulunur()
    {
        // Düzeltmenin gerçek tarafı (R0) sonradan silinen asıl kayda (R) birleşti; kayıt R0'yu yazar, T de R'ye düzleşti.
        // Kayıt silinen R'ye kopya zinciriyle çözülür: arama kümesi R'yi ve ona birleştirilmiş kopyaları taşır.
        using var db = NewDb();
        var fix = SeedFix(db, FixAt);
        var earlier = Row(db, fix.License, RealName, BeforeFix, mergedInto: fix.Real.Id);
        db.CustomerUsernameFixRecords.Local.Single(r => r.Id == fix.RecordId).RealCustomerId = earlier.Id;
        db.CustomerUsernameAliases.Local.Single(a => a.Id == fix.AliasId).TargetCustomerId = earlier.Id;
        var (tx, match) = SeedMatch(db, fix.License, ConflictMarker(WrongKey), BeforeFix, BeforeFix);
        await db.SaveChangesAsync();

        await Build(db).PurgeAsync(fix.Shopper.Id, default);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == match.Id)).Evidence.Should().BeNull();
        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id)).Description.Should().BeNull();
    }

    [Fact]
    public async Task Baska_sahip_yokken_duzeltmeden_sonra_yazilan_onerisiz_eslesme_de_bosaltilir()
    {
        // Lisansta T'nin anahtarını silme kümesi dışında taşıyan kayıt yok (bütün dal düzeltmesi W8A madde 4, w8 incelemesi
        // R1-3): önerisiz işaretin sahibi yalnız silinen kişi olabilir, an sınırı yoktur. Düzeltmeden SONRA yazılmış satır da
        // (eşleştiricinin aday önbelleği düzeltmeden önce yüklenmişti ya da satır kaydın anı ile commit arasında yazıldı) T'nin
        // eski yazımını taşır: kanıtı ve hareketinin metni R silinince boşalır. Fazla boşaltma KVKK'da güvenli yöndür.
        using var db = NewDb();
        var fix = SeedFix(db, FixAt);
        var (tx, match) = SeedMatch(db, fix.License, ConflictMarker(WrongKey), AfterFix, AfterFix);
        await db.SaveChangesAsync();

        await Build(db).PurgeAsync(fix.Shopper.Id, default);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == match.Id)).Evidence
            .Should().BeNull("anahtarı yalnız silinen kişinin kayıtları taşıyor: işaret onundur");
        var storedTx = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id);
        (storedTx.Description, storedTx.CounterpartyName, storedTx.RawJson).Should()
            .Be(((string?)null, (string?)null, (string?)null), "kanıtın kaynağı açıklamadır ve eski yazımı taşır");
        (await db.WpfCustomerProjections.AsNoTracking().SingleAsync(c => c.Id == fix.Real.Id)).PurgedAt.Should().NotBeNull(
            "R silindi");
    }

    [Theory]
    [InlineData("oneri", "asil")]
    [InlineData("conflict", "asil")]
    [InlineData("conflict", "kopya")]
    [InlineData("conflict", "silinmis")]
    public async Task Yeniden_hesaplanip_T2_nin_isaretini_alan_eski_satir_kalir(string kind, string holder)
    {
        // Düzeltme → eski yazımla gerçek bir hesap (T2) açılır (S5 kural 1: sohbet adı platformdan gelir) → düzeltmeden önce
        // yazılmış kararsız havale yeniden değerlendirilir ve T2'nin işaretini alır (öneri T2'ye ya da önerisiz çakışma) → R
        // silinir. CreatedAt bir kez yazılır, satır an süzgecinden geçerdi; anahtar lisansta başkasında olduğu için UpdatedAt de
        // düzeltmeden önce olmalı. T2'nin kanıtı ve hareketin metni durur (S5 kural 6). T2 sonradan başka bir kayda birleşmiş ya
        // da silinmiş olsa da anahtarı taşır: sahip taraması kopyaları ve silinmişleri de sayar.
        using var db = NewDb();
        var fix = SeedFix(db, FixAt);
        var t2 = Row(db, fix.License, WrongName, AfterFix,
            mergedInto: holder == "kopya" ? Row(db, fix.License, WrongName + "2", AfterFix).Id : null);
        if (holder == "silinmis") t2.MarkPurged(AfterFix);
        var proposal = kind == "oneri";
        var evidence = (proposal ? $"username={WrongKey}" : ConflictMarker(WrongKey)) + PaymentMatcher.ReevaluationEvidenceSuffix;
        var (tx, match) = SeedMatch(db, fix.License, evidence, BeforeFix, AfterFix, proposed: proposal ? t2.Id : null);
        await db.SaveChangesAsync();

        await Build(db).PurgeAsync(fix.Shopper.Id, default);

        var stored = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == match.Id);
        stored.Evidence.Should().Be(evidence, "T2'nin kanıtıdır");
        stored.ProposedWpfCustomerId.Should().Be(proposal ? t2.Id : null);
        stored.UpdatedAt.Should().Be(AfterFix, "satıra yazılmaz");
        var storedTx = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id);
        (storedTx.Description, storedTx.CounterpartyName).Should().Be(($"HAVALE {WrongName}", "Ad Soyad"));
        var storedT2 = await db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == t2.Id);
        (storedT2.Username, storedT2.PurgedAt).Should().Be(
            (WrongName, holder == "silinmis" ? AfterFix : (DateTimeOffset?)null), "silme T2'ye dokunmaz");
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == fix.License.Id).ToListAsync())
            .Should().NotContain(r => r.Target == BankSubjectScrub.MatchEvidenceTarget
                || r.Target == BankSubjectScrub.TransactionTextTarget);
    }

    [Theory]
    [InlineData("oneri")]
    [InlineData("onayli")]
    [InlineData("elle")]
    public async Task Anahtari_duzeltmeden_once_tasiyan_baska_musterinin_bagli_satiri_kalir(string kind)
    {
        // X ("ornek.hesap") T'den önce de vardı: kullanıcı adı anahtarı T'ninkiyle aynı (anahtar noktayı atar), kimlik anahtarı
        // farklı. Eşleştirici X'in havalelerine X'in kendi anahtarını yazdı: önerili biçim önerilen satırın anahtarını taşır
        // (PaymentMatcher.ComputeAsync). Bir kısmı onaylandı (karar satırı yeniden hesaplanmaz) ya da önerisiz çakışma satırı
        // elle X'e bağlandı. Satırlar düzeltmeden önce yazıldı ve o günden beri değişmedi: an süzgeci de UpdatedAt süzgeci de
        // onları geçirirdi. Anahtar başkasında (X'te) da olduğu için ek işaret yalnız kimseye bağlı olmayan satıra bakar: arama
        // kümesine bağlı satırı var olan arama bulur, kümenin dışındaki müşteriye bağlı satır onundur. X'in kanıtı, önerisi,
        // kararı ve hareketinin metni durur (S5 kural 6).
        using var db = NewDb();
        var fix = SeedFix(db, FixAt);
        var other = Row(db, fix.License, "ornek.hesap", BeforeFix.AddDays(-30));
        BankTextNormalizer.UsernameKey(other.Username).Should().Be(WrongKey, "sınanan durum: X'in kullanıcı adı anahtarı T'ninki");
        other.IdentityKey.Should().NotBe(fix.Wrong.IdentityKey, "X ayrı bir asıl kayıttır");
        var manual = kind == "elle";
        var evidence = manual ? ConflictMarker(WrongKey) : $"username={WrongKey}";
        var (tx, match) = SeedMatch(db, fix.License, evidence, BeforeFix, BeforeFix, proposed: manual ? null : other.Id);
        if (kind != "oneri")
        {
            match.ActualWpfCustomerId = other.Id;
            match.Status = manual ? PaymentMatchStatus.ManualOnly : PaymentMatchStatus.ConfirmedByHuman;
            match.Decision = PaymentMatchDecision.Approved;
            match.DecidedAt = BeforeFix;
        }
        await db.SaveChangesAsync();

        await Build(db).PurgeAsync(fix.Shopper.Id, default);

        var stored = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == match.Id);
        (stored.Evidence, stored.ProposedWpfCustomerId, stored.ActualWpfCustomerId).Should().Be(
            (evidence, manual ? (Guid?)null : other.Id, kind == "oneri" ? (Guid?)null : other.Id), "X'in satırıdır");
        stored.UpdatedAt.Should().Be(BeforeFix, "satıra yazılmaz");
        var storedTx = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id);
        (storedTx.Description, storedTx.CounterpartyName).Should().Be(($"HAVALE {WrongName}", "Ad Soyad"));
        storedTx.RawJson.Should().NotBeNull();
        (await db.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == fix.License.Id).ToListAsync())
            .Should().NotContain(r => r.Target == BankSubjectScrub.MatchEvidenceTarget
                || r.Target == BankSubjectScrub.TransactionTextTarget);
        (await db.WpfCustomerProjections.AsNoTracking().SingleAsync(c => c.Id == fix.Real.Id)).PurgedAt.Should().NotBeNull(
            "R silindi");
    }

    [Fact]
    public async Task Anahtari_baska_olan_musteriye_elle_bagli_eski_yazimli_satir_hemen_bosalir()
    {
        // X'in kullanıcı adı anahtarı T'ninkinden farklı ("ornek_baska"): lisansta silme kümesi dışında T'nin anahtarını taşıyan
        // kayıt yok. Düzeltmeden önce yazılmış önerisiz çakışma satırı T'yi adlandırıyor (açıklama silinen kişinin eski yazımı)
        // ve elle X'e bağlandı. Anahtar başkasında olmadığı için bağlılık süzgeci yok: işaretin sahibi yalnız T olabilir. Kanıt ve
        // hareketin metni hemen boşalır (K-7); X'in kimliği ve kararı kalır, satır kişiye bağlı sayılmaz.
        using var db = NewDb();
        var fix = SeedFix(db, FixAt);
        var other = Row(db, fix.License, "ornek_baska", BeforeFix.AddDays(-30));
        BankTextNormalizer.UsernameKey(other.Username).Should().NotBe(WrongKey, "sınanan durum: X'in anahtarı T'ninkinden farklı");
        var (tx, match) = SeedMatch(db, fix.License, ConflictMarker(WrongKey), BeforeFix, BeforeFix);
        match.ActualWpfCustomerId = other.Id;
        match.Status = PaymentMatchStatus.ManualOnly;
        match.Decision = PaymentMatchDecision.Approved;
        match.DecidedAt = BeforeFix;
        await db.SaveChangesAsync();

        await Build(db).PurgeAsync(fix.Shopper.Id, default);

        var stored = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == match.Id);
        stored.Evidence.Should().BeNull("işaret silinen kişinin eski yazımıdır");
        (stored.ActualWpfCustomerId, stored.Status, stored.Decision).Should().Be(
            ((Guid?)other.Id, PaymentMatchStatus.ManualOnly, PaymentMatchDecision.Approved), "X'in kimliği ve kararı kalır");
        var storedTx = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id);
        (storedTx.Description, storedTx.CounterpartyName, storedTx.RawJson).Should()
            .Be(((string?)null, (string?)null, (string?)null), "kanıtın kaynağı açıklamadır ve eski yazımı taşır");
        var records = await db.DataDestructionRecords.AsNoTracking().Where(r => r.LicenseId == fix.License.Id).ToListAsync();
        records.Should().ContainSingle(r => r.Target == BankSubjectScrub.MatchEvidenceTarget).Which.RowCount.Should().Be(1);
        records.Should().ContainSingle(r => r.Target == BankSubjectScrub.TransactionTextTarget).Which.RowCount.Should().Be(1);
    }

    [Fact]
    public async Task Ayni_anahtarin_iki_kaydinda_en_yeni_an_alinir()
    {
        // Aynı eski yazım iki düzeltmeyle R'ye katıldı (iki platform, aynı kullanıcı adı anahtarı): ilki FixAt'te, ikincisi iki gün
        // sonra. Arada yazılmış önerisiz satırın anahtarı ikinci düzeltmeye kadar ikinci satırdaydı, o da R'nin kişisidir: ek
        // işaretin anı en yeni kayıttır (iki koşul da ana göre tekdüze, birleşim odur). Anahtar lisansta silme kümesi dışında da
        // taşınıyor (X, "ornek.hesap"): an süzgeci yalnız o kolda koşar. İlk kaydın anı alınsaydı satır kalırdı.
        using var db = NewDb();
        var fix = SeedFix(db, FixAt);
        var other = Row(db, fix.License, "ornek.hesap", BeforeFix.AddDays(-30));
        BankTextNormalizer.UsernameKey(other.Username).Should().Be(WrongKey, "sınanan durum: anahtar başkasında da var");
        var laterAt = FixAt.AddDays(2);
        var second = Row(db, fix.License, WrongName, laterAt, mergedInto: fix.Real.Id);
        second.Platform = "tiktok";
        db.CustomerUsernameFixRecords.Add(new CustomerUsernameFixRecord
        {
            Id = Guid.NewGuid(), LicenseId = fix.License.Id, WrongCustomerId = second.Id, RealCustomerId = fix.Real.Id,
            ActorCustomerId = fix.License.CustomerId, At = laterAt,
        });
        var (tx, match) = SeedMatch(db, fix.License, ConflictMarker(WrongKey), AfterFix, AfterFix);
        AfterFix.Should().BeAfter(FixAt).And.BeBefore(laterAt, "sınanan durum: satır iki düzeltmenin arasında");
        await db.SaveChangesAsync();

        await Build(db).PurgeAsync(fix.Shopper.Id, default);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == match.Id)).Evidence.Should().BeNull();
        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id)).Description.Should().BeNull();
    }

    [Fact]
    public async Task Baska_sahip_yokken_duzeltmeden_sonra_guncellenen_eski_satir_bosaltilir()
    {
        // Düzeltmeden önce yazılmış satır düzeltmeden sonra yeniden değerlendirildi (UpdatedAt ilerledi) ama lisansta T'nin
        // anahtarını silme kümesi dışında taşıyan kayıt yok: işaret yine T'nindir, ek koşul devreye girmez.
        using var db = NewDb();
        var fix = SeedFix(db, FixAt);
        var evidence = ConflictMarker(WrongKey) + PaymentMatcher.ReevaluationEvidenceSuffix;
        var (tx, match) = SeedMatch(db, fix.License, evidence, BeforeFix, AfterFix);
        await db.SaveChangesAsync();

        await Build(db).PurgeAsync(fix.Shopper.Id, default);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == match.Id)).Evidence.Should().BeNull();
        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id)).Description.Should().BeNull();
    }

    [Fact]
    public async Task Kaldirdan_sonra_da_kanit_kapsanir()
    {
        // Kaldır yalnız yeni kaynakların bağlanmasını durdurur (S4); 3b kanıtı takma ad satırını değil düzeltme kaydını okur
        // (spec §9 #8, §13): Kaldır'dan sonra da R'nin silinmesi düzeltmeden önceki kanıtı kapsar.
        using var db = NewDb();
        var fix = SeedFix(db, FixAt, aliasRemovedAt: AfterFix);
        var (tx, match) = SeedMatch(db, fix.License, ConflictMarker(WrongKey), BeforeFix, BeforeFix);
        await db.SaveChangesAsync();

        await Build(db).PurgeAsync(fix.Shopper.Id, default);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == match.Id)).Evidence.Should().BeNull();
        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id)).Description.Should().BeNull();
        (await db.CustomerUsernameAliases.AsNoTracking().SingleAsync(a => a.Id == fix.AliasId)).RemovedAt
            .Should().Be(AfterFix, "silme takma adı değiştirmez");
    }

    [Fact]
    public async Task Silmeden_sonra_takma_ad_kayit_ve_liste_durur()
    {
        // Takma ad satırı ve düzeltme kaydının gönderim listesi silmeden sonra da kalır (spec §13): yeni bilgisayarda T'nin
        // formu oynatılınca yeniden yazımı liste sürdürür, ad R'ninkine döner ve R'nin mezar taşına çarpar. Kopya adını ve
        // anahtarını korur.
        using var db = NewDb();
        var fix = SeedFix(db, FixAt);
        await db.SaveChangesAsync();

        var result = await Build(db).PurgeAsync(fix.Shopper.Id, default);

        result.Should().NotBeNull();
        (await db.WpfCustomerProjections.AsNoTracking().SingleAsync(c => c.Id == fix.Real.Id)).PurgedAt.Should().NotBeNull();
        var alias = await db.CustomerUsernameAliases.AsNoTracking().SingleAsync(a => a.Id == fix.AliasId);
        (alias.Username, alias.IdentityKey, alias.SourceCustomerId, alias.TargetCustomerId, alias.RemovedAt).Should().Be(
            (WrongName, WpfCustomerProjection.IdentityKeyOf(WrongName), fix.Wrong.Id, fix.Real.Id, (DateTimeOffset?)null));
        var record = await db.CustomerUsernameFixRecords.AsNoTracking().SingleAsync(r => r.Id == fix.RecordId);
        (record.WrongCustomerId, record.RealCustomerId, record.At).Should().Be((fix.Wrong.Id, fix.Real.Id, FixAt));
        (await db.CustomerUsernameFixSubmissions.AsNoTracking().Where(s => s.FixRecordId == fix.RecordId)
                .Select(s => s.IntakeFormSubmissionId).ToListAsync())
            .Should().Equal(fix.SubmissionId);
        var wrong = await db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == fix.Wrong.Id);
        (wrong.MergedIntoId, wrong.Username, wrong.IdentityKey).Should().Be(
            ((Guid?)fix.Real.Id, WrongName, WpfCustomerProjection.IdentityKeyOf(WrongName)));
    }

    [Fact]
    public async Task Baska_shopperin_gecici_kopyasi_kumeye_girmez()
    {
        // Geçici kopya sınırının "own" kümesi düzeltmeyle genişlemez: bağlantının yazdığı adı zaten içerir ve CreatedByShopper
        // T düzeltilemez. P eski yazımla açılmış geçici kayıt; yayıncının T'si onu kanıtsız devraldı, düzeltme onu R'ye
        // düzleştirdi. P'yi açan hesap silindi: lisansta P'nin anahtarını taşıyan bağlantı yok. Silinen shopper'ın bağı R'nin
        // adıyla; T'nin anahtarı kümeye eklenseydi P sınırdan geçer, onun bağı, kararı ve olayı silinirdi. T'nin kendisi olağan
        // kopyadır, kümededir (karşılaştırma).
        using var db = NewDb();
        var fix = SeedFix(db, FixAt);
        var provisional = Row(db, fix.License, WrongName, BeforeFix, mergedInto: fix.Real.Id, createdByShopper: true);
        var provisionalBond = Bond(db, fix.License, provisional.Id);
        var wrongBond = Bond(db, fix.License, fix.Wrong.Id);
        var (_, decision) = SeedMatch(db, fix.License, "iban-memory", BeforeFix, BeforeFix);
        decision.ActualWpfCustomerId = provisional.Id;
        decision.Status = PaymentMatchStatus.ManualOnly;
        decision.Decision = PaymentMatchDecision.Approved;
        decision.DecidedAt = BeforeFix;
        var provisionalEvent = new BankDecisionEvent
        {
            Id = Guid.NewGuid(), LicenseId = fix.License.Id, CreatedAt = BeforeFix, TxId = decision.BankTransactionId,
            PaymentId = Guid.NewGuid(), ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Panel,
            Action = BankDecisionActions.Confirmed, RuleVersion = 1, WpfCustomerId = provisional.Id,
        };
        db.BankDecisionEvents.Add(provisionalEvent);
        await db.SaveChangesAsync();

        await Build(db).PurgeAsync(fix.Shopper.Id, default);

        var bonds = await db.CustomerIbanMemories.AsNoTracking().Select(b => b.Id).ToListAsync();
        bonds.Should().Contain(provisionalBond, "başka shopper'ın geçici kopyasının bağı");
        bonds.Should().NotContain(wrongBond, "T olağan kopya: kümede");
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == decision.Id)).ActualWpfCustomerId
            .Should().Be(provisional.Id, "başka shopper'ın kararı");
        (await db.BankDecisionEvents.AsNoTracking().SingleAsync(e => e.Id == provisionalEvent.Id)).WpfCustomerId
            .Should().Be(provisional.Id, "başka shopper'ın olayı");
    }

    private static LicenseDbContext NewDb()
        => new(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"purge-alias-{Guid.NewGuid():N}")
            .Options);

    /// <summary>Sipariş metni adımı kapalı: bu testler o adımı sınamaz.</summary>
    private static ShopperPurgeService Build(LicenseDbContext db)
        => new(db, new StubShopperPaymentStorage(),
            Options.Create(new SalesSyncOptions { ScrubOrderTextOnPurge = false }),
            NullLogger<ShopperPurgeService>.Instance);

    private sealed record Fix(Shopper Shopper, License License, WpfCustomerProjection Real, WpfCustomerProjection Wrong,
        Guid RecordId, Guid AliasId, Guid SubmissionId);

    /// <summary>
    /// <paramref name="at"/> anında yapılmış bir yazım düzeltmesi: R asıl kayıt ve silinecek shopper'ın bağı R'de (R'nin adıyla);
    /// T R'nin kopyası (kişisel alanları boş, adı ve anahtarı korunur); düzeltme kaydı, gönderim listesinde bir form ve takma ad
    /// (<paramref name="aliasRemovedAt"/> doluysa Kaldır'ılmış). Kaydedilmez.
    /// </summary>
    private static Fix SeedFix(LicenseDbContext db, DateTimeOffset at, DateTimeOffset? aliasRemovedAt = null)
    {
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), FullName = "Örnek Müşteri", Phone = TestPhone.NewE164(), PasswordHash = $"h-{Guid.NewGuid():N}",
            Address = "-", CreatedAt = at.AddDays(-30), UpdatedAt = at.AddDays(-30),
        };
        db.Shoppers.Add(shopper);
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@example.test", Name = "Yayıncı",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = at.AddDays(-60),
        };
        var license = new License
        {
            Id = Guid.NewGuid(), LicenseKey = $"uf-{Guid.NewGuid():N}", CustomerId = customer.Id, SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = at.AddDays(-60), ExpiresAt = at.AddYears(1),
        };
        db.Customers.Add(customer);
        db.Licenses.Add(license);

        var real = Row(db, license, RealName, at.AddDays(-30));
        real.Phone = shopper.Phone;
        var wrong = Row(db, license, WrongName, at, mergedInto: real.Id);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = Platform, Username = RealName,
            WpfCustomerId = real.Id, JoinedAt = at.AddDays(-30),
        });
        var record = new CustomerUsernameFixRecord
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, WrongCustomerId = wrong.Id, RealCustomerId = real.Id,
            ActorCustomerId = customer.Id, At = at,
        };
        var submissionId = Guid.NewGuid();
        var alias = new CustomerUsernameAlias
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = Platform, Username = WrongName, SourceCustomerId = wrong.Id,
            TargetCustomerId = real.Id, CreatedAt = at, CreatedByCustomerId = customer.Id, RemovedAt = aliasRemovedAt,
        };
        db.CustomerUsernameFixRecords.Add(record);
        db.CustomerUsernameFixSubmissions.Add(new CustomerUsernameFixSubmission
            { FixRecordId = record.Id, IntakeFormSubmissionId = submissionId });
        db.CustomerUsernameAliases.Add(alias);
        return new Fix(shopper, license, real, wrong, record.Id, alias.Id, submissionId);
    }

    private static WpfCustomerProjection Row(LicenseDbContext db, License license, string username, DateTimeOffset updatedAt,
        Guid? mergedInto = null, bool createdByShopper = false)
    {
        var row = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = Platform, Username = username, MergedIntoId = mergedInto,
            CreatedByShopper = createdByShopper, UpdatedAt = updatedAt,
        };
        db.WpfCustomerProjections.Add(row);
        return row;
    }

    /// <summary>Havale ve eşleşme satırı; açıklama eski yazımı taşır (kanıtın kaynağı). Önerisizse durum önerisizdir.</summary>
    private static (BankTransaction Tx, PaymentMatch Match) SeedMatch(LicenseDbContext db, License license, string evidence,
        DateTimeOffset createdAt, DateTimeOffset updatedAt, Guid? proposed = null)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 6,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 250m, Currency = "TL",
            OccurredAt = createdAt, FetchedAt = createdAt, Description = $"HAVALE {WrongName}", CounterpartyName = "Ad Soyad",
            RawJson = $$"""{"Aciklama":"HAVALE {{WrongName}}"}""",
        };
        var match = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, BankTransactionId = tx.Id, ProposedWpfCustomerId = proposed,
            Status = proposed is null ? PaymentMatchStatus.NoProposal : PaymentMatchStatus.Proposed,
            Layer = proposed is null ? PaymentMatchLayer.None : PaymentMatchLayer.UsernameInDescription,
            Confidence = proposed is null ? 0m : PaymentMatcher.UsernameConfidence, Evidence = evidence,
            CreatedAt = createdAt, UpdatedAt = updatedAt,
        };
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(match);
        return (tx, match);
    }

    private static Guid Bond(LicenseDbContext db, License license, Guid customer)
    {
        var bond = new CustomerIbanMemory
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, WpfCustomerId = customer,
            IbanHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}", IbanMasked = "TR12…345",
            LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = BeforeFix,
        };
        db.CustomerIbanMemories.Add(bond);
        return bond.Id;
    }
}
