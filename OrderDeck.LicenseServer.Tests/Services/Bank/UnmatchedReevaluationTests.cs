using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// <c>Unmatched → Awaiting</c> (banka havalesi spec'i 2026-10-10 §3 "Geçişler"; S3a planı Görev 12, Karar 15): IBAN hafızası
/// değişince eşleşmeyen havale öneri ya da aday alırsa soruya döner. Ayrı yoldandır
/// (<see cref="BankPaymentDecisionService.ReevaluateUnmatchedAsync"/>; tetik taramanın 3. aşaması ve çift öğreten "Evet", S3b planı
/// Karar 24),
/// karar katmanı kilidi gevşemez. Revizyon artar, nedenler kuraldan yeniden, kanıt <c>;reeval</c>, olay <c>Reevaluated</c>
/// (<c>Evaluated</c>'ın <c>DetailsJson</c> biçimiyle); yeniden değerlendirme otomatik onay üretmez (<c>WouldAutoApprove</c> yanlış,
/// ödeme yok). "Hayır" denmiş ya da onayı geri alınmış satıra, açıklaması silinmiş, dışlanan, pencere dışı ve <c>enabled</c> olmayan
/// lisanstaki satıra dokunulmaz. Öneri ve aday çıkmazsa yalnız kanıt (ve jeton) yazılır: satır seçimden düşer. Tohum Görev 10'un
/// deseni (lisans <c>BankQuestionsEnabled</c>, <c>Since</c> hareketlerden önce, bağlantı <c>Verified</c>, geçerli üretilmiş banka
/// anahtarı). InMemory: işlem, uygulama kilidi ve tekil indeks yok; araya giren kapatmayla yarış
/// <see cref="BankEvaluationRelationalTests"/>'te.
/// </summary>
public sealed class UnmatchedReevaluationTests
{
    /// <summary>İki eşleşmeyen havale, aynı IBAN: değerlendirmede kullanıcı adı ve IBAN bağı yok (<c>Unmatched</c>). Bağ sonradan
    /// gelir (<c>BankConfirm</c>, satırlardan yeni) ve kural tutar (havaleye eşit tek beklenti, satış senkronu On ve hazır, otomatik
    /// onay bayrağı açık). Biri açık API'den (yüzey Panel: S3b'nin "Evet"i), öbürü taramanın 3. aşamasından soruya döner:
    /// <c>Awaiting</c>, revizyon 1→2, öneri IBAN'dan, kanıt <c>;reeval</c>, nedenler kuraldan (tuttuğu için yok), <c>DecidedVia</c>
    /// yüzey, karar anı boş. Olay <c>Reevaluated</c>, sistem, yüzey; <c>WouldAutoApprove</c> yanlış (açık değer: kural tutsa da),
    /// <c>OrderSetReliable</c> ve beklenti kuralın kişisinden, <c>DetailsJson</c> <c>Evaluated</c>'ınkiyle aynı biçim. Ödeme yazılmaz.
    /// Taramanın sorduğu satır yayıncıya tek bildirimle gider ("1 havale onay bekliyor"; S3c planı Karar 4); API'den sorulan satır
    /// sayılmaz (bildirimin kaynağı yalnız sink ve taramadır). İkinci çağrı ve ikinci tarama dokunmaz, bildirim de üretmez.</summary>
    [Fact]
    public async Task Unmatched_satir_bag_gelince_Awaiting_revizyon_artar_reeval_olay_otomatik_olmaz()
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = new Kit(mode: SalesSyncMode.On, autoApprove: true);
        var customer = kit.AddCustomer("ornek_musteri34");
        var hash = NewHash();
        var stream = kit.AddStream(now.AddHours(-3));
        // Üç sipariş 100'den, istekte kargo kapalı: istenen ve kalan 300.
        var record = kit.AddLease(customer, stream,
            [kit.AddOrder(customer, stream), kit.AddOrder(customer, stream), kit.AddOrder(customer, stream)], now.AddHours(-2));
        var direct = kit.AddTx("EFT GELEN", amount: 300m, hash: hash);
        var swept = kit.AddTx("EFT GELEN", occurredAt: now.AddHours(-2), amount: 300m, hash: hash);
        foreach (var tx in new[] { direct, swept })
            (await kit.EvaluateAsync(tx)).Should().Be(BankEvaluationOutcome.Unmatched, "ön koşul: kullanıcı adı ve IBAN bağı yok");
        kit.AddBond(customer, hash, IbanMemorySource.BankConfirm, After((await kit.RowsAsync()).Max(m => m.UpdatedAt)));

        (await kit.ReevaluateUnmatchedAsync(direct.Id, BankDecisionSurface.Panel)).Should().BeTrue("bağ öneri üretti: soruya döner");
        await kit.SweepAsync();

        foreach (var (tx, surface) in new[] { (direct, BankDecisionSurface.Panel), (swept, BankDecisionSurface.Sweep) })
        {
            (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(new
            {
                Decision = PaymentMatchDecision.Awaiting,
                DecisionRevision = 2,
                Status = PaymentMatchStatus.Proposed,
                ProposedWpfCustomerId = (Guid?)customer,
                Layer = PaymentMatchLayer.IbanMemory,
                Evidence = "iban-memory" + PaymentMatcher.ReevaluationEvidenceSuffix,
                SupportedByIbanMemory = true,
                MatcherVersion = (int?)PaymentMatcher.PersonLevelVersion,
                AskReasons = (string?)null,
                DecidedVia = (BankDecisionSurface?)surface,
                DecidedAt = (DateTimeOffset?)null,
                PaymentId = (Guid?)null,
                ActualWpfCustomerId = (Guid?)null,
            }, surface.ToString());
            var events = (await kit.EventsAsync()).Where(e => e.TxId == tx.Id).ToList();
            events.Select(e => e.Action).Should().BeEquivalentTo(
                new[] { BankDecisionActions.Evaluated, BankDecisionActions.Reevaluated }, surface.ToString());
            var reevaluated = events.Single(e => e.Action == BankDecisionActions.Reevaluated);
            reevaluated.Should().BeEquivalentTo(new
            {
                LicenseId = kit.LicenseId,
                ActorKind = BankDecisionActorKind.System,
                Surface = surface,
                RuleVersion = BankAutoApproveRule.Version,
                WouldAutoApprove = (bool?)false,
                OrderSetReliable = (bool?)true,
                WpfCustomerId = (Guid?)customer,
                ExpectationId = (Guid?)record,
                AskReasons = (string?)null,
                PaymentId = (Guid?)null,
                OperatorId = (Guid?)null,
                RequestId = (Guid?)null,
                ReasonCode = (string?)null,
            }, surface.ToString());
            var details = ReadDetails(reevaluated);
            details.Names.Should().Equal("decision", "proposed", "expectations", "requested", "receiptPaymentId", "gapId");
            details.Decision.Should().Be("awaiting", "yeniden değerlendirme hep soruya döner (S3c planı Karar 9 c)");
            details.Expectations.Should().Equal((record, 1, 300m));
            (details.Requested, details.ReceiptPaymentId, details.GapId).Should().Be(((decimal?)null, (Guid?)null, (Guid?)null));
        }
        (await kit.Db.Payments.AsNoTracking().CountAsync()).Should().Be(0, "yeniden değerlendirme otomatik onay üretmez");
        var transferPush = kit.Push.Sent.Should().ContainSingle("taramanın 3. aşaması swept'i sordu; API'den sorulan direct sayılmaz")
            .Subject;
        (transferPush.CustomerId, transferPush.Title, transferPush.Body, transferPush.Data!["type"]).Should().Be(
            (await kit.TenantAsync(), "Banka havalesi", "1 havale onay bekliyor", "bank-transfer"));

        var rows = await kit.RowsAsync();
        (await kit.ReevaluateUnmatchedAsync(direct.Id, BankDecisionSurface.Panel)).Should().BeFalse("satır artık Unmatched değil");
        await kit.SweepAsync();

        (await kit.RowsAsync()).Should().BeEquivalentTo(rows, o => o.Excluding(m => m.BankTransaction),
            "ikinci çağrı ve ikinci tarama dokunmaz");
        (await kit.EventsAsync()).Should().HaveCount(4, "iki Evaluated, iki Reevaluated");
        kit.Push.Sent.Should().ContainSingle("ikinci tarama yeni soru doğurmaz, bildirim üretmez");
    }

    /// <summary>"Hayır" denmiş (Görev 17'nin decline'ı: öneri boşalmış, olay <c>Declined</c>) ve onayı gerçekten geri alınmış (S3b Görev
    /// 12: "Evet", sonra geri alma; satır <c>Unmatched</c>, olay <c>Reverted</c>) eşleşmeyen satırlar; bağ satırlardan yeni ve öneri
    /// üretirdi. Reddedilen müşteri yeniden sorulmaz (tasarım §3): açık API yanlış döner, tarama dokunmaz; satırlar ve olaylar aynı.
    /// Taramanın seçiminin bu satırları hiç okumadığı <see cref="BankMatchSweepJobTests"/>'te.</summary>
    [Fact]
    public async Task Hayir_denmis_ya_da_geri_alinmis_satira_dokunulmaz()
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = new Kit();
        var customer = kit.AddCustomer("ornek_musteri34");
        var hash = NewHash();
        var declined = kit.AddTx("EFT GELEN", hash: hash);
        var reverted = kit.AddTx("EFT GELEN", occurredAt: now.AddHours(-2), hash: hash);
        kit.AddUnmatchedRow(declined, revision: 2, evidence: null);
        kit.AddEvent(declined, BankDecisionActions.Declined);
        kit.AddUnmatchedRow(reverted, revision: 1);
        (await kit.ConfirmAsync(reverted.Id, customer, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: Evet");
        (await kit.RevertAsync(reverted.Id, revision: 2)).Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: geri alındı");
        (await kit.RowAsync(reverted.Id)).Decision.Should().Be(PaymentMatchDecision.Unmatched, "ön koşul");
        // Bağ geri almadan (satırların jetonundan) yeni: Evet'in öğrettiği çift geri almayla silindi.
        kit.AddBond(customer, hash, IbanMemorySource.BankConfirm, After((await kit.RowsAsync()).Max(m => m.UpdatedAt)));
        var rows = (await kit.RowsAsync()).ToDictionary(m => m.BankTransactionId);
        var events = await kit.EventsAsync();

        (await kit.ReevaluateUnmatchedAsync(declined.Id)).Should().BeFalse("\"Hayır\" denmiş satır yeniden sorulmaz");
        (await kit.ReevaluateUnmatchedAsync(reverted.Id)).Should().BeFalse("onayı geri alınmış satır yeniden sorulmaz");
        await kit.SweepAsync();

        foreach (var tx in new[] { declined, reverted })
            (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(rows[tx.Id], o => o.Excluding(m => m.BankTransaction),
                tx == declined ? "Hayır denmiş" : "onayı geri alınmış");
        (await kit.EventsAsync()).Should().BeEquivalentTo(events, o => o.Excluding(e => e.License), "olay yazılmaz");
    }

    /// <summary>Karar 15'in seçimi: açıklaması silinmiş (saklama ya da KVKK silmesi), dışlanan kodlu (dışlama listesine
    /// değerlendirmeden sonra girmiş), yeniden değerlendirme penceresinin dışında ve <c>enabled</c> olmayan lisanstaki eşleşmeyen
    /// satırlar; her birinde lisansın bağı satırdan yeni. Açık API yanlış döner, tarama dokunmaz: satırlar aynı, olay yok.
    /// Taramanın seçiminin bu satırları hiç okumadığı <see cref="BankMatchSweepJobTests"/>'te.</summary>
    [Fact]
    public async Task Aciklamasi_silinmis_dislanan_pencere_disi_ve_enabled_olmayan_satira_dokunulmaz()
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = new Kit();
        var customer = kit.AddCustomer("ornek_musteri34");
        var hash = NewHash();
        var purged = kit.AddTx("EFT GELEN", hash: hash, descriptionPurged: true);
        var excluded = kit.AddTx("POS TAHSILAT", occurredAt: now.AddHours(-2), hash: hash, code: "CCP");
        var outside = kit.AddTx("EFT GELEN", occurredAt: kit.ReevaluationSince(now).AddHours(-1), hash: hash);
        var offLicense = kit.AddLicense(enabled: false);
        var offCustomer = kit.AddCustomer("ornek_musteri34", offLicense);
        var off = kit.AddTx("EFT GELEN", hash: hash, licenseId: offLicense);
        foreach (var tx in new[] { purged, excluded, outside, off }) kit.AddUnmatchedRow(tx, revision: 1);
        kit.AddBond(customer, hash, IbanMemorySource.BankConfirm, now.AddMinutes(-30));
        kit.AddBond(offCustomer, hash, IbanMemorySource.BankConfirm, now.AddMinutes(-30), offLicense);
        var rows = (await kit.RowsAsync()).ToDictionary(m => m.BankTransactionId);
        var cases = new[]
        {
            (Tx: purged, Because: "açıklaması silinmiş"), (Tx: excluded, Because: "dışlanan kod"),
            (Tx: outside, Because: "pencere dışı"), (Tx: off, Because: "lisans enabled değil"),
        };

        foreach (var (tx, because) in cases)
            (await kit.ReevaluateUnmatchedAsync(tx.Id)).Should().BeFalse(because);
        await kit.SweepAsync();

        foreach (var (tx, because) in cases)
            (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(rows[tx.Id], o => o.Excluding(m => m.BankTransaction), because);
        (await kit.EventsAsync()).Should().BeEmpty("olay yazılmaz");
    }

    /// <summary>Bağ satırdan yeni, ama öneri ve aday çıkmıyor (bağın müşterisi silinmiş: aday değil). Taramanın 3. aşaması satırı seçer;
    /// satır <c>Unmatched</c> kalır, yalnız kanıt (<c>;reeval</c>) ve jeton yazılır: revizyon, nedenler, yüzey ve öneri alanları
    /// aynı, olay yok. Jeton artık bağdan yeni: ikinci tarama satırı seçmez.</summary>
    [Fact]
    public async Task Oneri_cikmazsa_Unmatched_kalir_yalniz_kanit_yazilir_tarama_ikinci_kez_secmez()
    {
        using var kit = new Kit();
        var purgedCustomer = kit.AddCustomer("silinen_musteri", purged: true);
        var hash = NewHash();
        var tx = kit.AddTx("EFT GELEN", hash: hash);
        (await kit.EvaluateAsync(tx)).Should().Be(BankEvaluationOutcome.Unmatched, "ön koşul: öneri ve aday yok");
        var evaluated = await kit.RowAsync(tx.Id);
        kit.AddBond(purgedCustomer, hash, IbanMemorySource.ManualMatch, After(evaluated.UpdatedAt));

        await kit.SweepAsync();

        var row = await kit.RowAsync(tx.Id);
        row.Should().BeEquivalentTo(evaluated, o => o.Excluding(m => m.BankTransaction).Excluding(m => m.Evidence)
            .Excluding(m => m.UpdatedAt), "karar, revizyon, nedenler, yüzey ve öneri alanları aynı");
        row.Evidence.Should().Be("no-signal" + PaymentMatcher.ReevaluationEvidenceSuffix, "kanıt yeniden hesaptan");
        row.UpdatedAt.Should().BeAfter(evaluated.UpdatedAt, "jeton ilerledi: satır seçimden düşer");
        (await kit.EventsAsync()).Should().ContainSingle("olay yazılmaz").Which.Action.Should().Be(BankDecisionActions.Evaluated);

        await kit.SweepAsync();

        (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(row, o => o.Excluding(m => m.BankTransaction),
            "tarama satırı ikinci kez seçmez");
    }

    /// <summary>"Evet"in yeniden değerlendirme tetiği (S3b planı Karar 24; S3a Karar 15): "Evet" çift öğretince, commit'ten sonra aynı
    /// özetin eşleşmeyen satırı (Karar 15'in seçimi) soruya döner: <c>Awaiting</c>, revizyon +1, öneri yeni bağdan, kanıt
    /// <c>;reeval</c>, yüzey "Evet"inki, olay <c>Reevaluated</c>. "Hayır" denmiş satır, gölgedeki <c>None</c> satır (taramanın 2.
    /// aşamasının işi) ve başka özetin satırı dokunulmadan kalır. Tetiğin yeniden sorduğu satır yayıncıya bildirim üretmez (S3c planı
    /// Karar 4: operatör listede).</summary>
    [Fact]
    public async Task Evet_cift_ogretince_ayni_ozetin_Unmatched_satiri_soruya_doner_Hayir_denmis_donmez()
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = new Kit();
        var customer = kit.AddCustomer("ornek_musteri34");
        var hash = NewHash();
        var confirmed = kit.AddTx("EFT GELEN", occurredAt: now.AddMinutes(-30), hash: hash);
        var reasked = kit.AddTx("EFT GELEN", occurredAt: now.AddHours(-2), hash: hash);
        var declined = kit.AddTx("EFT GELEN", occurredAt: now.AddHours(-3), hash: hash);
        var shadow = kit.AddTx("EFT GELEN", occurredAt: now.AddHours(-4), hash: hash);
        var otherHash = kit.AddTx("EFT GELEN", occurredAt: now.AddHours(-2.5), hash: NewHash());
        foreach (var tx in new[] { confirmed, reasked, declined, otherHash }) kit.AddUnmatchedRow(tx, revision: 1);
        kit.AddEvent(declined, BankDecisionActions.Declined);
        kit.AddShadowRow(shadow);
        var before = (await kit.RowsAsync()).ToDictionary(m => m.BankTransactionId);

        (await kit.ConfirmAsync(confirmed.Id, customer, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok);

        (await kit.Db.CustomerIbanMemories.AsNoTracking().Where(m => m.IbanHash == hash).Select(m => m.WpfCustomerId).ToListAsync())
            .Should().Equal(new[] { customer }, "ön koşul: \"Evet\" çifti öğretti");
        (await kit.RowAsync(reasked.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = 2,
            Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = (Guid?)customer,
            Layer = PaymentMatchLayer.IbanMemory,
            Evidence = "iban-memory" + PaymentMatcher.ReevaluationEvidenceSuffix,
            DecidedVia = (BankDecisionSurface?)BankDecisionSurface.Panel,
            DecidedAt = (DateTimeOffset?)null,
            PaymentId = (Guid?)null,
        }, "aynı özetin eşleşmeyen satırı soruya döner");
        (await kit.EventsAsync()).Where(e => e.TxId == reasked.Id).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new
            {
                Action = BankDecisionActions.Reevaluated,
                ActorKind = BankDecisionActorKind.System,
                Surface = BankDecisionSurface.Panel,
                WouldAutoApprove = (bool?)false,
                WpfCustomerId = (Guid?)customer,
            });
        foreach (var (tx, because) in new[]
                 {
                     (declined, "\"Hayır\" denmiş satır yeniden sorulmaz"), (shadow, "gölgedeki None satır tetiklenmez"),
                     (otherHash, "başka özet"),
                 })
            (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(before[tx.Id], o => o.Excluding(m => m.BankTransaction), because);
        (await kit.EventsAsync()).Where(e => e.TxId == declined.Id || e.TxId == shadow.Id || e.TxId == otherHash.Id)
            .Select(e => e.Action).Should().Equal(new[] { BankDecisionActions.Declined }, "yalnız tohumlanan olay");
        kit.Push.Sent.Should().NotContain(n => n.Data != null && n.Data.ContainsKey("type") && n.Data["type"] == "bank-transfer",
            "\"Evet\" tetiğinin yeniden değerlendirmesi havale bildirimi üretmez");
    }

    /// <summary>Geri açılan satır (S3c planı Karar 4): "Müşteri ödemesi değil" ile kapatılıp geri açılmış (olaylar <c>Dismissed</c> ve
    /// <c>Restored</c>; ret olayı yazılmaz) eşleşmeyen satır, satırdan yeni bağla taramanın 3. aşamasında yeniden sorulur ve yeni
    /// <c>Awaiting</c> sayılır: yayıncıya yeni bildirim gider (ikinci bildirim kabul).</summary>
    [Fact]
    public async Task Geri_acilan_satir_taramada_yeniden_sorulunca_yeni_bildirim()
    {
        using var kit = new Kit();
        var customer = kit.AddCustomer("ornek_musteri34");
        var hash = NewHash();
        var tx = kit.AddTx("EFT GELEN", hash: hash);
        kit.AddUnmatchedRow(tx, revision: 3);
        kit.AddEvent(tx, BankDecisionActions.Dismissed);
        kit.AddEvent(tx, BankDecisionActions.Restored);
        kit.AddBond(customer, hash, IbanMemorySource.BankConfirm, After((await kit.RowsAsync()).Max(m => m.UpdatedAt)));

        await kit.SweepAsync();

        (await kit.RowAsync(tx.Id)).Decision.Should().Be(PaymentMatchDecision.Awaiting, "ön koşul: geri açılan satır yeniden soruldu");
        var sent = kit.Push.Sent.Should().ContainSingle().Subject;
        (sent.CustomerId, sent.Title, sent.Body, sent.Data!["type"]).Should().Be(
            (await kit.TenantAsync(), "Banka havalesi", "1 havale onay bekliyor", "bank-transfer"));
    }

    /// <summary>"Evet" tetiğinin seçimi Karar 15'inkidir, "dışlanmamış" dahil (S3b planı Karar 24; taramanın 3. aşamasıyla aynı
    /// yüklem, <see cref="PaymentMatcher.IsExcluded"/>): kodu dışlama listesinde (listeye satır değerlendirildikten sonra girmiş) ya
    /// da para birimi TL/TRY olmayan eşleşmeyen satır seçilmez. Servis onu taze satırda yeniden sınar ve yazmadan döner; seçim onu
    /// elemeseydi tetik başına sınırda (<see cref="PaymentMatchReconciler.MaxReevaluationsPerTrigger"/>) yer kaplar, arkasındaki
    /// dışlanmamış satır bu tetikte soruya dönmezdi. Sınır kadar dışlanan satır, hepsi aynı özetin dışlanmamış satırından yeni: "Evet"
    /// çift öğretince dışlanmamış satır soruya döner, dışlanan satırlar dokunulmadan kalır, onlara olay yazılmaz.</summary>
    [Theory]
    [InlineData("CCP", "TL")]
    [InlineData("FT", "USD")]
    public async Task Evet_tetigi_dislanan_eslesmeyen_satiri_secmez_sinirda_yer_kaplamaz(string code, string currency)
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = new Kit();
        var customer = kit.AddCustomer("ornek_musteri34");
        var hash = NewHash();
        var confirmed = kit.AddTx("EFT GELEN", occurredAt: now.AddMinutes(-30), hash: hash);
        kit.AddUnmatchedRow(confirmed, revision: 1);
        // En yeniden başlayan seçimde dışlanan satırların hepsi dışlanmamış satırdan önce gelir.
        var excluded = new HashSet<Guid>();
        for (var i = 0; i < PaymentMatchReconciler.MaxReevaluationsPerTrigger; i++)
        {
            var tx = kit.AddTx("POS TAHSILAT", occurredAt: now.AddHours(-1).AddMinutes(-i), hash: hash, code: code,
                currency: currency);
            kit.AddUnmatchedRow(tx, revision: 1);
            excluded.Add(tx.Id);
        }
        var reasked = kit.AddTx("EFT GELEN", occurredAt: now.AddHours(-3), hash: hash);
        kit.AddUnmatchedRow(reasked, revision: 1);
        var before = (await kit.RowsAsync()).ToDictionary(m => m.BankTransactionId);

        (await kit.ConfirmAsync(confirmed.Id, customer, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok);

        (await kit.RowAsync(reasked.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = 2,
            ProposedWpfCustomerId = (Guid?)customer,
        }, "dışlanan satırlar sınırda yer kaplamaz: dışlanmamış satır seçilir, yeni bağ öneri üretir");
        foreach (var row in (await kit.RowsAsync()).Where(m => excluded.Contains(m.BankTransactionId)))
            row.Should().BeEquivalentTo(before[row.BankTransactionId], o => o.Excluding(m => m.BankTransaction),
                "dışlanan satıra dokunulmaz");
        (await kit.EventsAsync()).Where(e => e.TxId is { } id && excluded.Contains(id))
            .Should().BeEmpty("dışlanan satıra olay yazılmaz");
    }

    /// <summary>"Evet"in etiketi yeniden değerlendirme tetiğine taşınmaz (S3b planı Görev 8, Karar 24): etiket kaydı düşerse
    /// (eşzamanlı "Evet"in aynı sohbete koyduğu etiketle tekil indekste 2601, zaman aşımı) etiket uygulayıcısı hatayı yutar ama
    /// eklediği satır izleyicide kalır; tetiğin hedeflerinin kaydı onu alakasız bir karar işleminde yeniden denememeli. Shopper'sız
    /// banka satırının etiketi onaylanan asıl kaydın telefonuyla denenir, kaydı kancayla düşer: "Evet" 200, aynı özetin eşleşmeyen
    /// satırı soruya döner, sonraki hiçbir kayıt etiket satırı taşımaz, etiket yazılmaz (kaybı uyarıdır).</summary>
    [Fact]
    public async Task Evet_tetigi_yazilamayan_etiketi_yeniden_degerlendirmenin_kaydina_tasimaz()
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = new Kit();
        var phone = TestPhone.NewE164();
        var customer = kit.AddCustomer("ornek_musteri34", phone: phone);
        kit.AddLabelRule(WaLabelEvent.PaymentApproved);
        kit.AddConversation(phone);
        var hash = NewHash();
        var confirmed = kit.AddTx("EFT GELEN", occurredAt: now.AddMinutes(-30), hash: hash);
        var reasked = kit.AddTx("EFT GELEN", occurredAt: now.AddHours(-2), hash: hash);
        foreach (var tx in new[] { confirmed, reasked }) kit.AddUnmatchedRow(tx, revision: 1);
        var labelSaves = new FailFirstLabelSave();

        (await kit.ConfirmAsync(confirmed.Id, customer, revision: 1, labelSaves)).Kind.Should().Be(BankDecisionReplyKind.Ok);

        labelSaves.Failed.Should().Be(1, "ön koşul: etiket denendi, kaydı düştü");
        (await kit.RowAsync(reasked.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = 2,
            ProposedWpfCustomerId = (Guid?)customer,
        }, "tetik koştu: aynı özetin eşleşmeyen satırı soruya döner");
        labelSaves.Carried.Should().Be(0, "düşen etiket satırı yeniden değerlendirmenin kaydına taşınmaz");
        (await kit.Db.WaConversationLabels.AsNoTracking().CountAsync()).Should().Be(0, "düşen etiket sonradan yazılmaz");
    }

    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Şimdi, <paramref name="at"/>'tan kesin sonraysa; değilse <paramref name="at"/>'tan bir tik sonra. Bağın satırlardan
    /// yeni olması için (taramanın (a) ölçütü), geleceğe düşmeden.</summary>
    private static DateTimeOffset After(DateTimeOffset at)
    {
        var now = DateTimeOffset.UtcNow;
        return now > at ? now : at.AddTicks(1);
    }

    /// <summary>Olayın <c>DetailsJson</c>'ı: özellik adları (telin biçimi), beklentiler, istenen, dekont ve gap.</summary>
    private static Details ReadDetails(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var root = document.RootElement;
        static Guid? GuidOrNull(JsonElement x) => x.ValueKind == JsonValueKind.Null ? null : x.GetGuid();
        return new Details(
            root.EnumerateObject().Select(p => p.Name).ToList(),
            root.TryGetProperty("decision", out var decision) ? decision.GetString() : null,
            root.GetProperty("expectations").EnumerateArray()
                .Select(x => (x.GetProperty("id").GetGuid(), x.GetProperty("version").GetInt32(), x.GetProperty("remaining").GetDecimal()))
                .ToList(),
            root.GetProperty("requested") is { ValueKind: JsonValueKind.Number } requested ? requested.GetDecimal() : null,
            GuidOrNull(root.GetProperty("receiptPaymentId")),
            GuidOrNull(root.GetProperty("gapId")));
    }

    private sealed record Details(
        IReadOnlyList<string> Names,
        string? Decision,
        IReadOnlyList<(Guid Id, int Version, decimal Remaining)> Expectations,
        decimal? Requested,
        Guid? ReceiptPaymentId,
        Guid? GapId);

    /// <summary>Etiket satırı taşıyan ilk kaydı düşürür (etiket uygulayıcısı yutar; eşzamanlı "Evet"in 2601'inin ya da zaman
    /// aşımının yerine), sonra etiket satırı taşıyan kayıtları sayar ve düşürmeden geçirir.</summary>
    private sealed class FailFirstLabelSave : SaveChangesInterceptor
    {
        /// <summary>Düşürülen etiket kaydı sayısı.</summary>
        public int Failed { get; private set; }

        /// <summary>Düşüşten sonra etiket satırı taşıyan kayıt sayısı.</summary>
        public int Carried { get; private set; }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Inspect(eventData);
            return base.SavingChanges(eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Inspect(eventData);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        private void Inspect(DbContextEventData eventData)
        {
            if (eventData.Context?.ChangeTracker.Entries<WaConversationLabel>().Any(e => e.State == EntityState.Added) != true)
                return;
            if (Failed == 0)
            {
                Failed++;
                throw new DbUpdateException("Test: etiket kaydı düştü.");
            }
            Carried++;
        }
    }

    /// <summary>
    /// Lisans (bayrak, <c>Since</c> 60 gün önce, satış senkronu kipi, otomatik onay bayrağı), Obifin bağlantısı ve geçerli banka
    /// anahtarı; tek InMemory deposu. <see cref="Db"/> tohum ve doğrulama içindir (doğrulama izlemesiz okur); her değerlendirme,
    /// yeniden değerlendirme ve tarama kendi bağlamında, üretimdeki grafikle koşar (<see cref="BankServiceGraph"/>); her grafiğin
    /// bildirimleri (shopper push'u, yayıncıya havale bildirimi) tek kaydediciye (<see cref="Push"/>) gider. Kimlikler, özetler ve
    /// anahtar üretilir.
    /// </summary>
    private sealed class Kit : IDisposable
    {
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"unmatched-reeval-{Guid.NewGuid():N}";

        public Kit(SalesSyncMode mode = SalesSyncMode.Off, bool autoApprove = false)
        {
            Db = NewDb();
            SeedLicense(LicenseId, enabled: true, mode, autoApprove);
        }

        public Guid LicenseId { get; } = Guid.NewGuid();

        /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
        public BankOptions Bank { get; } = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

        /// <summary>Alt sınırı tanımlı satış senkronu ayarı (§5-5'in 1. maddesi; etkinleştirme ve kopya yok).</summary>
        public SalesSyncOptions Sales { get; } = new() { MinClientVersion = "0.9.11" };

        public LicenseDbContext Db { get; }

        /// <summary>Kitin bütün grafiklerinin bildirim kaydedicisi.</summary>
        public RecordingNotificationSender Push { get; } = new();

        public void Dispose() => Db.Dispose();

        /// <summary>Ana lisansın kiracısı (yayıncıya giden bildirimin alıcısı).</summary>
        public Task<Guid> TenantAsync() =>
            Db.Licenses.AsNoTracking().Where(l => l.Id == LicenseId).Select(l => l.CustomerId).SingleAsync();

        /// <summary>Aynı depoya yeni bağlam; <paramref name="interceptor"/> verilirse kayıtlarına takılır.</summary>
        public LicenseDbContext NewDb(IInterceptor? interceptor = null)
        {
            var options = new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(_name, _root);
            if (interceptor is not null) options.AddInterceptors(interceptor);
            return new(options.Options);
        }

        public async Task<BankEvaluationOutcome> EvaluateAsync(BankTransaction tx)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank, Sales, Push).Decisions
                .EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);
        }

        public async Task<bool> ReevaluateUnmatchedAsync(Guid transactionId,
            BankDecisionSurface surface = BankDecisionSurface.Sweep)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank, Sales, Push).Decisions
                .ReevaluateUnmatchedAsync(transactionId, surface, CancellationToken.None);
        }

        /// <summary>"Evet" (S3b) kendi bağlamında, üretimdeki grafikle: sahip, panel; istek seçimi boş, istek kimliği üretilir.
        /// <paramref name="interceptor"/> verilirse bağlamın kayıtlarına takılır (commit sonrası etkiler dahil).</summary>
        public async Task<BankDecisionReply> ConfirmAsync(Guid transactionId, Guid customer, int revision,
            IInterceptor? interceptor = null)
        {
            await using var db = NewDb(interceptor);
            return await BankServiceGraph.Build(db, Bank, Sales, Push).Decisions.ConfirmAsync(LicenseId, transactionId,
                new BankConfirmInput(customer, revision, Guid.NewGuid(), null, null, []),
                new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), Guid.NewGuid(),
                DataDestruction.AdminActor, CancellationToken.None);
        }

        /// <summary>Geri alma (S3b Görev 12) kendi bağlamında, üretimdeki grafikle: sahip, panel, gerekçe yanlış müşteri; istek kimliği
        /// üretilir.</summary>
        public async Task<BankRevertReply> RevertAsync(Guid transactionId, int revision)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank, Sales, Push).Decisions.RevertAsync(LicenseId, transactionId,
                BankRevertReason.WrongCustomer, revision, Guid.NewGuid(),
                new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel), DataDestruction.AdminActor,
                CancellationToken.None);
        }

        /// <summary>Telafi taraması kendi bağlamında.</summary>
        public async Task SweepAsync()
        {
            await using var db = NewDb();
            await BankServiceGraph.Build(db, Bank, Sales, Push).Sweep.RunAsync(CancellationToken.None);
        }

        /// <summary>Bağdaştırıcının yeniden değerlendirme penceresinin başı (<see cref="PaymentMatchReconciler.ReevaluationSince"/>).</summary>
        public DateTimeOffset ReevaluationSince(DateTimeOffset now)
        {
            using var db = NewDb();
            return BankServiceGraph.Build(db, Bank, Sales, Push).Reconciler.ReevaluationSince(now);
        }

        public Task<List<PaymentMatch>> RowsAsync() => Db.PaymentMatches.AsNoTracking().ToListAsync();

        public Task<PaymentMatch> RowAsync(Guid transactionId) =>
            Db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == transactionId);

        public Task<List<BankDecisionEvent>> EventsAsync() => Db.BankDecisionEvents.AsNoTracking().ToListAsync();

        /// <summary>İkinci lisans ve bağlantısı (kaydeder): <paramref name="enabled"/> değilse bayrak kapalı.</summary>
        public Guid AddLicense(bool enabled)
        {
            var id = Guid.NewGuid();
            SeedLicense(id, enabled, SalesSyncMode.Off, autoApprove: false);
            return id;
        }

        public Guid AddCustomer(string username, Guid? licenseId = null, bool purged = false, string? phone = null)
        {
            var id = Guid.NewGuid();
            Db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = licenseId ?? LicenseId, Platform = "youtube", Username = username, Phone = phone,
                UpdatedAt = DateTimeOffset.UtcNow, PurgedAt = purged ? DateTimeOffset.UtcNow : null,
            });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Lisansa bir etiket ve olayın kuralı (kaydeder).</summary>
        public void AddLabelRule(WaLabelEvent eventKey)
        {
            var label = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            Db.WaLabels.Add(new WaLabel
            {
                Id = label, LicenseId = LicenseId, Name = $"etiket-{Guid.NewGuid():N}", Color = WaLabelColors.Palette[0],
                CreatedAt = now,
            });
            Db.WaLabelRules.Add(new WaLabelRule
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, EventKey = eventKey, WaLabelId = label, CreatedAt = now,
            });
            Db.SaveChanges();
        }

        /// <summary>Telefonun WhatsApp sohbeti (kaydeder).</summary>
        public void AddConversation(string phone)
        {
            Db.WaConversations.Add(new WaConversation
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, CustomerPhone = LabelRuleApplier.ToConversationPhone(phone)!,
                PhoneNumberId = "PNID_1", Status = "open", CreatedAt = DateTimeOffset.UtcNow,
            });
            Db.SaveChanges();
        }

        /// <summary>Gelen hareket (kaydeder): çekim anı işlem anı, özet geçerli IBAN'dan. <paramref name="descriptionPurged"/> ise
        /// açıklaması silinmiş (saklama ya da KVKK silmesi).</summary>
        public BankTransaction AddTx(string description, DateTimeOffset? occurredAt = null, decimal amount = 100m,
            string? hash = null, string code = "FT", bool descriptionPurged = false, Guid? licenseId = null,
            string currency = "TL")
        {
            var now = DateTimeOffset.UtcNow;
            var at = occurredAt ?? now.AddHours(-1);
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = licenseId ?? LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000),
                ObifinAccountId = 1, BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount,
                Currency = currency, OccurredAt = at, Description = descriptionPurged ? null : description,
                DescriptionPurgedAt = descriptionPurged ? now : null, TransactionCode = code, FetchedAt = at,
                CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null,
            };
            Db.BankTransactions.Add(tx);
            Db.SaveChanges();
            return tx;
        }

        /// <summary>Karar katmanındaki eşleşmeyen satır (kaydeder): öneri yok, kişi düzeyi sürüm, revizyon verilen, jeton çekim anı
        /// (bağdan eski).</summary>
        public void AddUnmatchedRow(BankTransaction tx, int revision, string? evidence = "no-signal")
        {
            Db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Evidence = evidence, MatcherVersion = PaymentMatcher.PersonLevelVersion,
                Decision = PaymentMatchDecision.Unmatched, DecisionRevision = revision, DecidedVia = BankDecisionSurface.Panel,
                CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
            });
            Db.SaveChanges();
        }

        /// <summary>Gölgedeki (karar katmanına girmemiş, <c>None</c>) satır (kaydeder): öneri yok, kişi düzeyi sürüm, jeton çekim
        /// anı.</summary>
        public void AddShadowRow(BankTransaction tx)
        {
            Db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Evidence = "no-signal", MatcherVersion = PaymentMatcher.PersonLevelVersion,
                CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
            });
            Db.SaveChanges();
        }

        /// <summary>Hareketin yayıncı olayı (kaydeder): Panel, sahip.</summary>
        public void AddEvent(BankTransaction tx, string action)
        {
            Db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = tx.LicenseId, CreatedAt = DateTimeOffset.UtcNow, TxId = tx.Id,
                ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Panel, Action = action,
                RuleVersion = BankAutoApproveRule.Version,
            });
            Db.SaveChanges();
        }

        /// <summary>IBAN bağı (kaydeder), kurulma ve son doğrulama anı <paramref name="createdAt"/>.</summary>
        public void AddBond(Guid customer, string hash, IbanMemorySource source, DateTimeOffset createdAt, Guid? licenseId = null)
        {
            Db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = licenseId ?? LicenseId, WpfCustomerId = customer, IbanHash = hash,
                IbanMasked = "TR..", LearnedFrom = source, CreatedAt = createdAt, LastConfirmedAt = createdAt,
            });
            Db.SaveChanges();
        }

        public Guid AddStream(DateTimeOffset startedAt)
        {
            var id = Guid.NewGuid();
            Db.StreamSessions.Add(new StreamSession { Id = id, LicenseId = LicenseId, StartedAt = startedAt, UpdatedAt = startedAt });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Müşterinin yayındaki basılmış, iptal edilmemiş siparişi (kaydeder).</summary>
        public Guid AddOrder(Guid customer, Guid stream, decimal price = 100m)
        {
            var id = Guid.NewGuid();
            var at = DateTimeOffset.UtcNow.AddHours(-3);
            Db.Orders.Add(new Order
            {
                Id = id, LicenseId = LicenseId, SessionId = stream, CustomerId = customer.ToString("N"), Platform = "youtube",
                Username = $"u_{id:N}", Price = price, AddedAt = at, PrintedAt = at, UpdatedAt = at,
            });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Teslim edilmiş kira (kaydeder): kişi tek kayıt, istekte kargo kapalı, istenen Σ fiyat, istekteki fiyatlar
        /// siparişlerin bugünkü fiyatı (değişmemiş küme).</summary>
        public Guid AddLease(Guid customer, Guid stream, IReadOnlyList<Guid> orders, DateTimeOffset at)
        {
            var id = Guid.NewGuid();
            var scope = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";
            var hex = customer.ToString("N");
            var personKey = PaymentPersonKey.ForCanonical(customer, null);
            var prices = orders.Select(o => Db.Orders.Single(x => x.Id == o).Price).ToList();
            var total = prices.Sum();
            Db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = id, LicenseId = LicenseId, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = hex, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
                State = PaymentRequestState.Delivered, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at, Version = 1,
                ProductTotal = total, TotalBeforeBalance = total, NetAmount = total, AppliedAmount = 0m, FullyFromBalance = false,
                ShippingThresholdAtRequest = null, ShippingFeeAtRequest = null, RecipientPaysAtRequest = false,
                LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration, FinishedAt = at.AddMinutes(1),
                Members = [new PaymentRequestMember { LicenseId = LicenseId, WpfCustomerId = hex, ScopeKey = scope }],
                RecordOrders = orders
                    .Select((o, i) => new PaymentRequestRecordOrder { LicenseId = LicenseId, OrderId = o, PriceAtRequest = prices[i] })
                    .ToList(),
            });
            Db.SaveChanges();
            return id;
        }

        private void SeedLicense(Guid id, bool enabled, SalesSyncMode mode, bool autoApprove)
        {
            var now = DateTimeOffset.UtcNow;
            Db.Licenses.Add(new License
            {
                Id = id, CustomerId = Guid.NewGuid(), LicenseKey = $"ur-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = enabled, BankQuestionsSince = now.AddDays(-60),
                BankAutoApproveEnabled = autoApprove, SalesSyncMode = mode,
            });
            Db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = id, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
            Db.SaveChanges();
        }
    }
}
