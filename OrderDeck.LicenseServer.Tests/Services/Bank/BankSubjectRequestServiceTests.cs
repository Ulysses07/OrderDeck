using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>KVKK K-7: IBAN ile banka verisi talebi. IBAN düz saklanmaz; son tarih alış + 30 gün; dışa aktarımda müşteri
/// kimliği yok; silme kişinin bağlarını, hareket metinlerini ve elle eşleme denetimindeki kimliğini siler, talebi kapatır.
/// Talebin kapanışı tekildir (<c>ClosedAt</c> jetonu): aynı anda iki silme ya da kapatma ikinci kez kayıt yazmaz.</summary>
public sealed class BankSubjectRequestServiceTests
{
    private static readonly BankHasher Hasher = new(Options.Create(new BankOptions { HashKey = $"k-{Guid.NewGuid():N}{Guid.NewGuid():N}" }));

    private static LicenseDbContext NewDb()
        => new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase($"bank-subject-{Guid.NewGuid():N}").Options);

    /// <summary>Kancalı bağlam + aynı InMemory veritabanına kancasız ikinci bağlam üreten fabrika: eşzamanlı yazanı (ikinci
    /// yönetici, çift tık) sıraya dayalı olarak taklit eder.</summary>
    private static (LicenseDbContext Db, Func<LicenseDbContext> Other) SharedDb(IInterceptor interceptor)
    {
        var name = $"bank-subject-{Guid.NewGuid():N}";
        var root = new InMemoryDatabaseRoot();
        var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(name, root)
            .AddInterceptors(interceptor).Options);
        return (db, () => new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(name, root)
            .Options));
    }

    /// <summary>Talep satırını değiştiren İLK kayıttan hemen önce bir kez <see cref="Before"/>'u koşturur (eşzamanlı yazan).</summary>
    private sealed class BeforeRequestSave : SaveChangesInterceptor
    {
        public Func<Task>? Before { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Before is { } before
                && eventData.Context!.ChangeTracker.Entries<BankSubjectRequest>().Any(e => e.State == EntityState.Modified))
            {
                Before = null;
                await before();
            }
            return result;
        }
    }

    /// <summary>Talep satırını değiştiren HER kayıtta eşzamanlı bir yazıyı taklit eder: yeniden deneme de çakışır.</summary>
    private sealed class RequestSaveConflict : SaveChangesInterceptor
    {
        public int Thrown { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<BankSubjectRequest>().Any(e => e.State == EntityState.Modified))
            {
                Thrown++;
                throw new DbUpdateConcurrencyException("eşzamanlı yazı (test)");
            }
            return ValueTask.FromResult(result);
        }
    }

    private static Guid SeedLicense(LicenseDbContext db)
    {
        var customerId = Guid.NewGuid();
        db.Customers.Add(new Customer { Id = customerId, Email = $"s-{Guid.NewGuid():N}@x", Name = "S",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = DateTimeOffset.UtcNow });
        var lic = Guid.NewGuid();
        db.Licenses.Add(new License { Id = lic, LicenseKey = $"LDK-{Guid.NewGuid():N}", CustomerId = customerId,
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30) });
        db.SaveChanges();
        return lic;
    }

    private static BankTransaction Tx(Guid lic, string iban, string description = "HAVALE ornek") => new()
    {
        Id = Guid.NewGuid(), LicenseId = lic, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 6,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 125.5m, Currency = "TL",
        OccurredAt = DateTimeOffset.UtcNow.AddDays(-3), FetchedAt = DateTimeOffset.UtcNow.AddDays(-3),
        Description = description, CounterpartyName = "Ad Soyad", RawJson = """{"Aciklama":"HAVALE ornek"}""",
        CounterpartyIbanHash = Hasher.HashIban(iban), CounterpartyIbanMasked = BankHasher.MaskIban(iban),
        CounterpartyIbanHashValid = true,
    };

    private static PaymentMatch Match(BankTransaction tx, Guid? actual = null, Guid? proposed = null, string? evidence = null,
        PaymentMatchStatus status = PaymentMatchStatus.ManualOnly) => new()
    {
        Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id, ActualWpfCustomerId = actual,
        ProposedWpfCustomerId = proposed, Evidence = evidence, Status = status,
        DecidedAt = actual is null ? null : DateTimeOffset.UtcNow.AddDays(-2),
        CreatedAt = DateTimeOffset.UtcNow.AddDays(-3), UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2),
    };

    private static CustomerIbanMemory Memory(Guid lic, Guid customer, string iban) => new()
    {
        Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = customer, IbanHash = Hasher.HashIban(iban)!,
        IbanMasked = BankHasher.MaskIban(iban), LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>Banka Eşleştirme sayfasının elle eşleme denetim satırı (Görev 16 biçimi).</summary>
    private static AuditLogEntry ManualMatchAudit(Guid txId, Guid wpfCustomerId) => new()
    {
        Id = Guid.NewGuid(), EventType = AuditEvents.BankMatchManual, TargetType = AuditTargets.BankTransaction,
        TargetId = txId.ToString(), Details = $"{{\"wpfCustomerId\":\"{wpfCustomerId}\"}}", OccurredAt = DateTimeOffset.UtcNow,
        AdminId = Guid.NewGuid(), AdminUsername = "admin",
    };

    /// <summary>Onaylı ödeme: dekont (<see cref="PaymentSource.Receipt"/>) ya da havale onayının banka satırı
    /// (<see cref="PaymentSource.Bank"/>; adı yok).</summary>
    private static Payment PaymentOf(Guid lic, PaymentSource source, Guid? customer = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = lic, Source = source, Status = PaymentStatus.Approved, Amount = 125.5m,
        PaidAt = DateTimeOffset.UtcNow.AddDays(-3), PayerName = "", ReferansNo = $"r-{Guid.NewGuid():N}", WpfCustomerId = customer,
        ApprovalSource = source == PaymentSource.Bank ? PaymentApprovalSource.BankHuman : PaymentApprovalSource.ReceiptHuman,
        ApprovedAt = DateTimeOffset.UtcNow.AddDays(-2), CreatedAt = DateTimeOffset.UtcNow.AddDays(-3),
        UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2),
    };

    /// <summary>Karar olayı (kimlik dışı alanlar sabit).</summary>
    private static BankDecisionEvent Event(Guid lic, Guid? txId, string action, Guid? customer, string? details = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = lic, CreatedAt = DateTimeOffset.UtcNow.AddDays(-2), TxId = txId, Action = action,
        WpfCustomerId = customer, DetailsJson = details, ActorKind = BankDecisionActorKind.Owner,
        Surface = BankDecisionSurface.Panel,
    };

    private static BankSubjectRequestService Service(LicenseDbContext db) => new(db);

    /// <summary>Doğrulaması kayıtlı silme talebi.</summary>
    private static async Task<BankSubjectRequest> VerifiedErasureAsync(LicenseDbContext db, Guid lic, string iban)
    {
        var r = await Service(db).CreateAsync(Hasher, lic, iban, BankSubjectRequestKind.Erasure, new DateOnly(2026, 10, 19), "admin",
            CancellationToken.None);
        await Service(db).VerifyAsync(r.Id, BankSubjectVerification.WetSignatureAndBankDocument, "admin", CancellationToken.None);
        return r;
    }

    [Fact]
    public async Task Maskeli_IBAN_ile_talep_acilmaz()
    {
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();

        var act = () => Service(db).CreateAsync(Hasher, lic, iban[..10] + "******" + iban[16..], BankSubjectRequestKind.Access,
            new DateOnly(2026, 10, 19), "admin", CancellationToken.None);

        await act.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankSubjectRequestService.InvalidIbanMessage);
    }

    [Fact]
    public async Task Talep_IBANi_duz_saklamaz_son_tarih_alistan_30_gun_sonra()
    {
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();

        var r = await Service(db).CreateAsync(Hasher, lic, iban, BankSubjectRequestKind.Erasure, new DateOnly(2026, 10, 19), "admin",
            CancellationToken.None);

        r.IbanHash.Should().Be(Hasher.HashIban(iban));
        r.IbanMasked.Should().Be(BankHasher.MaskIban(iban));
        r.ReceivedAt.Should().Be(new DateTimeOffset(2026, 10, 18, 21, 0, 0, TimeSpan.Zero), "TR gün başı");
        r.DueAt.Should().Be(r.ReceivedAt.AddDays(30));
        var json = System.Text.Json.JsonSerializer.Serialize(db.Entry(r).CurrentValues.ToObject());
        json.Should().NotContain(iban[4..20], "IBAN düz hiçbir alanda yok");
    }

    [Fact]
    public async Task Alis_tarihi_ileride_olan_talep_acilmaz()
    {
        // Son tarih alıştan sayılır: ileri bir alış tarihi gecikmeyi gizlerdi.
        using var db = NewDb(); var lic = SeedLicense(db);
        var tomorrowTr = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, ObifinConnectionService.TrZone)
            .DateTime).AddDays(1);

        var act = () => Service(db).CreateAsync(Hasher, lic, BankHasherTests.TestIban(), BankSubjectRequestKind.Access, tomorrowTr,
            "admin", CancellationToken.None);

        await act.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankSubjectRequestService.FutureReceivedMessage);
        (await db.BankSubjectRequests.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Arama_ayni_lisanstaki_ayni_IBANi_bulur_baska_lisansinkini_bulmaz()
    {
        using var db = NewDb(); var lic = SeedLicense(db); var other = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var mine = Tx(lic, iban);
        db.BankTransactions.AddRange(mine, Tx(other, iban), Tx(lic, BankHasherTests.TestIban()));
        await db.SaveChangesAsync();
        var r = await Service(db).CreateAsync(Hasher, lic, iban, BankSubjectRequestKind.Access, new DateOnly(2026, 10, 19), "admin",
            CancellationToken.None);

        var lookup = await Service(db).FindAsync(r.Id, CancellationToken.None);

        lookup!.Transactions.Should().ContainSingle().Which.Id.Should().Be(mine.Id);
    }

    [Fact]
    public async Task Disa_aktarim_tam_IBAN_ve_musteri_kimligi_icermez_formul_hucresi_kacislanir()
    {
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var customer = Guid.NewGuid();
        var tx = Tx(lic, iban, description: "=HYPERLINK(\"x\")");
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(new PaymentMatch { Id = Guid.NewGuid(), LicenseId = lic, BankTransactionId = tx.Id,
            ActualWpfCustomerId = customer, Status = PaymentMatchStatus.ManualOnly, CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var r = await Service(db).CreateAsync(Hasher, lic, iban, BankSubjectRequestKind.Access, new DateOnly(2026, 10, 19), "admin",
            CancellationToken.None);
        await Service(db).VerifyAsync(r.Id, BankSubjectVerification.WetSignatureAndBankDocument, "admin", CancellationToken.None);

        var csv = Encoding.UTF8.GetString(await Service(db).ExportAsync(r.Id, CancellationToken.None));

        csv.Should().Contain(BankHasher.MaskIban(iban)).And.Contain("125.50").And.Contain("bir müşteriyle eşleşti");
        csv.Should().NotContain(iban[4..20]).And.NotContain(customer.ToString());
        csv.Should().Contain("\"'=HYPERLINK(\"\"x\"\")\"", "formül enjeksiyonu kesme işaretiyle etkisiz");
    }

    [Fact]
    public async Task Dogrulama_kaydedilmeden_disa_aktarma_ve_silme_yapilmaz_kayit_kisisel_veri_icermez()
    {
        // KVKK Ö-11/K-7: başkasının havale bilgisini açıklamamanın ve yanlış kişinin talebiyle silmemenin ispatı veri
        // sorumlusunda: yöntem kaydı zorunlu, serbest metin yok.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        db.BankTransactions.Add(Tx(lic, iban));
        await db.SaveChangesAsync();
        var r = await Service(db).CreateAsync(Hasher, lic, iban, BankSubjectRequestKind.Erasure, new DateOnly(2026, 10, 19), "admin",
            CancellationToken.None);
        // Dışa aktarım yalnız erişim talebinde: doğrulama denetimi orada sınanır.
        var access = await Service(db).CreateAsync(Hasher, lic, iban, BankSubjectRequestKind.Access, new DateOnly(2026, 10, 19),
            "admin", CancellationToken.None);

        var export = () => Service(db).ExportAsync(access.Id, CancellationToken.None);
        var erase = () => Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);
        var noMethod = () => Service(db).VerifyAsync(r.Id, BankSubjectVerification.None, "admin", CancellationToken.None);

        await export.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankSubjectRequestService.NotVerifiedMessage);
        await erase.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankSubjectRequestService.NotVerifiedMessage);
        await noMethod.Should().ThrowAsync<ObifinValidationException>();
        (await db.BankTransactions.AsNoTracking().SingleAsync()).Description.Should().NotBeNull("silme yapılmadı");

        await Service(db).VerifyAsync(r.Id, BankSubjectVerification.ElectronicSignatureAndBankDocument, "admin", CancellationToken.None);

        var verified = await db.BankSubjectRequests.AsNoTracking().SingleAsync(x => x.Id == r.Id);
        (verified.Verification, verified.VerifiedBy).Should().Be((BankSubjectVerification.ElectronicSignatureAndBankDocument, "admin"));
        verified.VerifiedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Silme_metni_ve_IBAN_bagini_siler_talebi_kapatir_ozeti_bosaltir_imha_kaydi_yazar()
    {
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var customer = Guid.NewGuid();
        var tx = Tx(lic, iban);
        db.BankTransactions.Add(tx);
        var match = new PaymentMatch { Id = Guid.NewGuid(), LicenseId = lic, BankTransactionId = tx.Id, ActualWpfCustomerId = customer,
            ProposedWpfCustomerId = customer, Status = PaymentMatchStatus.ConfirmedByHuman, Evidence = "iban-memory",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.PaymentMatches.Add(match);
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = customer,
            IbanHash = Hasher.HashIban(iban)!, IbanMasked = BankHasher.MaskIban(iban), LearnedFrom = IbanMemorySource.HumanApproval,
            CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var r = await Service(db).CreateAsync(Hasher, lic, iban, BankSubjectRequestKind.Erasure, new DateOnly(2026, 10, 19), "admin",
            CancellationToken.None);
        await Service(db).VerifyAsync(r.Id, BankSubjectVerification.WetSignatureAndBankDocument, "admin", CancellationToken.None);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        (result.Transactions, result.IbanMemories, result.Matches).Should().Be((1, 1, 1));
        var t = await db.BankTransactions.AsNoTracking().SingleAsync();
        t.Description.Should().BeNull(); t.CounterpartyName.Should().BeNull(); t.RawJson.Should().BeNull();
        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        m.ActualWpfCustomerId.Should().BeNull(); m.ProposedWpfCustomerId.Should().BeNull(); m.Evidence.Should().BeNull();
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0);
        var closed = await db.BankSubjectRequests.AsNoTracking().SingleAsync();
        closed.ClosedAt.Should().NotBeNull(); closed.IbanHash.Should().BeNull(); closed.ClosedBy.Should().Be("admin");
        closed.Resolution.Should().Be(BankSubjectResolution.Erased);
        var records = await db.DataDestructionRecords.AsNoTracking().Where(x => x.RequestId == r.Id).ToListAsync();
        records.Should().OnlyContain(x => x.Trigger == DataDestruction.Triggers.SubjectRequest).And.HaveCount(4,
            "IBAN bağı, hareket metni, eşleşme ve kapanışta boşalan talep özeti");
        // Özet takma adlı kişisel veri; talep kapanınca amacı biter (Silme Yönetmeliği md. 7/1): boşaltması da kayda girer.
        records.Should().ContainSingle(x => x.Target == BankSubjectRequestService.IbanHashTarget).Which.Should().BeEquivalentTo(new
        {
            Action = DataDestruction.Actions.Nulled, RowCount = 1, LicenseId = (Guid?)lic, Actor = "admin",
            Criterion = BankSubjectRequestService.ClosedCriterion(BankSubjectResolution.Erased),
        });

        var again = () => Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);
        await again.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankSubjectRequestService.ClosedMessage);
    }

    [Fact]
    public async Task Havaleye_bagli_dekont_kaydi_aramada_sayilir_disa_aktarimda_ve_silme_sonucunda_anilir()
    {
        // KVKK Ö-3, K-7: müşteri adına ödeyen üçüncü kişinin adı ve açık IBAN'ı harekete bağlı dekontta da durur (Payments.PayerName,
        // dekont dosyası). Araç o kopyayı silmez ve dışa aktarmaz; yönetici bunu görmeli ve başvurana gerekçesiyle bildirmeli
        // (Silme Yönetmeliği md. 12/1-c kısmi ret; gerekçe avukat kararı, plan karar 33). Sayı kişisel veri değil.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var paid = Tx(lic, iban); var unpaid = Tx(lic, iban); var bankApproved = Tx(lic, iban);
        db.BankTransactions.AddRange(paid, unpaid, bankApproved);
        var receipt = Match(paid, actual: Guid.NewGuid());
        // Bağlı ödeme dekonttur (Source = Receipt): silme sonucu yalnız dekontu "bağlı dekont" sayar (S4 planı Karar 12).
        var receiptPayment = PaymentOf(lic, PaymentSource.Receipt);
        // Havale onayının banka satırı (Source = Bank) dekont değil: ödeyen adı ve dosyası yok. Erişim tarafı da onu "bağlı dekont"
        // saymaz, dışa aktarım "dekonttaki ödeyen adı ve dosyası bu dosyada yok" cümlesini onun için kurmaz (kontrolcü kararı 30).
        var bankPayment = PaymentOf(lic, PaymentSource.Bank);
        db.Payments.AddRange(receiptPayment, bankPayment);
        receipt.PaymentId = receiptPayment.Id;
        var bankMatch = Match(bankApproved, actual: Guid.NewGuid());
        bankMatch.PaymentId = bankPayment.Id;
        db.PaymentMatches.AddRange(receipt, Match(unpaid), bankMatch);
        await db.SaveChangesAsync();
        var access = await Service(db).CreateAsync(Hasher, lic, iban, BankSubjectRequestKind.Access, new DateOnly(2026, 10, 19),
            "admin", CancellationToken.None);
        await Service(db).VerifyAsync(access.Id, BankSubjectVerification.WetSignatureAndBankDocument, "admin", CancellationToken.None);

        (await Service(db).FindAsync(access.Id, CancellationToken.None))!.LinkedReceipts.Should().Be(1, "banka satırı dekont değil");
        var csv = Encoding.UTF8.GetString(await Service(db).ExportAsync(access.Id, CancellationToken.None));
        csv.Should().Contain("# Bu havalelere bağlı dekont kaydı sayısı: 1 (");

        var erasure = await VerifiedErasureAsync(db, lic, iban);
        var result = await Service(db).EraseAsync(erasure.Id, "admin", CancellationToken.None);

        result.LinkedReceipts.Should().Be(1);
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == receipt.Id)).PaymentId.Should().Be(receipt.PaymentId,
            "dekont bağı silinmez");
        (await db.BankSubjectRequests.AsNoTracking().SingleAsync(x => x.Id == erasure.Id)).Outcome
            .Should().Contain("1 bağlı dekont kaydı");
        BankSubjectRequestService.OtherCopiesNotice.Should().Contain("dekont");
    }

    [Fact]
    public async Task Silme_IBAN_bagi_olmayan_kararin_musterisini_birakir_yalniz_kaniti_siler_kayitlar_ikiye_ayrilir()
    {
        // Karar 7: IBAN hafızası yoksa havaleyi gönderen ile ödemesi sayılan müşteri farklı kişi olabilir; karar ve müşteri
        // kalır, kanıt ve hareket metni silinir. Kayıt kişiye bağlı satırı yalnız kanıtı boşalandan ayırır (Görev 15 kuralı).
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var subject = Guid.NewGuid(); var other = Guid.NewGuid();
        var linkedTx = Tx(lic, iban); var otherTx = Tx(lic, iban);
        db.BankTransactions.AddRange(linkedTx, otherTx);
        db.PaymentMatches.AddRange(Match(linkedTx, actual: subject, evidence: "iban-memory"),
            Match(otherTx, actual: other, proposed: other, evidence: "name-amount", status: PaymentMatchStatus.ConfirmedByHuman));
        db.CustomerIbanMemories.Add(Memory(lic, subject, iban));
        await db.SaveChangesAsync();
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var matches = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.BankTransactionId);
        matches[linkedTx.Id].ActualWpfCustomerId.Should().BeNull();
        matches[otherTx.Id].Should().Match<PaymentMatch>(m => m.ActualWpfCustomerId == other && m.ProposedWpfCustomerId == other
            && m.Status == PaymentMatchStatus.ConfirmedByHuman && m.Evidence == null, "IBAN bağı olmayan müşterinin kararı kalır");
        (result.Transactions, result.Matches).Should().Be((2, 2));
        var records = await db.DataDestructionRecords.AsNoTracking().Where(x => x.RequestId == r.Id)
            .ToDictionaryAsync(x => x.Target, x => (x.Action, x.RowCount, x.LicenseId, x.Criterion, x.Actor));
        records.Should().BeEquivalentTo(new Dictionary<string, (string, int, Guid?, string, string)>
        {
            [BankSubjectScrub.IbanMemoryTarget] = (DataDestruction.Actions.Deleted, 1, lic, BankSubjectRequestService.EraseCriterion, "admin"),
            [BankSubjectScrub.TransactionTextTarget] = (DataDestruction.Actions.Nulled, 2, lic, BankSubjectRequestService.EraseCriterion, "admin"),
            [BankSubjectScrub.LinkedMatchTarget] = (DataDestruction.Actions.Nulled, 1, lic, BankSubjectRequestService.EraseCriterion, "admin"),
            [BankSubjectScrub.MatchEvidenceTarget] = (DataDestruction.Actions.Nulled, 1, lic, BankSubjectRequestService.EraseCriterion, "admin"),
            [BankSubjectRequestService.IbanHashTarget] = (DataDestruction.Actions.Nulled, 1, lic,
                BankSubjectRequestService.ClosedCriterion(BankSubjectResolution.Erased), "admin"),
        });
    }

    [Fact]
    public async Task Silme_saklama_kuralinin_bosalttigi_hareketi_ve_kanitsiz_eslesmeyi_saymaz_ona_yazmaz()
    {
        // Görev 15 kuralı: yalnız gerçekten silineni say. Saklama işi açıklamayı çoktan boşaltmışsa (ve kanıtı da) hareket
        // "silindi" diye sayılmaz, eşleşme satırına boşuna yazılmaz (jeton ilerlemez).
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var purged = Tx(lic, iban);
        purged.Description = null; purged.CounterpartyName = null; purged.RawJson = null;
        purged.DescriptionPurgedAt = DateTimeOffset.UtcNow.AddDays(-1);
        var withText = Tx(lic, iban);
        db.BankTransactions.AddRange(purged, withText);
        var silentMatch = Match(purged, status: PaymentMatchStatus.NoProposal);
        db.PaymentMatches.AddRange(silentMatch, Match(withText, evidence: "username=ornek", status: PaymentMatchStatus.NoProposal));
        await db.SaveChangesAsync();
        var untouchedStamp = (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == silentMatch.Id)).UpdatedAt;
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        (result.Transactions, result.IbanMemories, result.Matches, result.ManualMatchAudits).Should().Be((1, 0, 1, 0));
        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == silentMatch.Id)).UpdatedAt.Should().Be(untouchedStamp);
        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == purged.Id)).DescriptionPurgedAt
            .Should().Be(purged.DescriptionPurgedAt, "ilk silmenin anı kalır");
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.RequestId == r.Id).Select(x => new { x.Target, x.RowCount })
                .ToListAsync())
            .Should().BeEquivalentTo(new[]
            {
                new { Target = BankSubjectScrub.TransactionTextTarget, RowCount = 1 },
                new { Target = BankSubjectScrub.MatchEvidenceTarget, RowCount = 1 },
                new { Target = BankSubjectRequestService.IbanHashTarget, RowCount = 1 },
            });
        (await db.BankSubjectRequests.AsNoTracking().SingleAsync()).Outcome.Should().StartWith("Silindi: 1 hareketin");
    }

    [Fact]
    public async Task Silme_elle_esleme_denetiminde_kararin_musterisini_ve_kopyasini_bosaltir_baska_satira_dokunmaz()
    {
        // Görev 16 kuralı 1 (KVKK Ö-14, K-7): silme kararın müşterisini boşaltıyorsa o havalenin elle eşleme denetim satırı da
        // müşteriyi göstermesin, yoksa "bu kişi bu havaleyi ödedi" bağı 24 ay denetimde yaşardı. Elle eşleme o günkü asıl kaydı
        // yazar: kayıt sonradan birleştirildiyse kopyanın kimliği de kişinindir. Kişinin başka havalesinin satırı (talep o
        // IBAN'ın verisidir), başka müşterinin satırı ve IBAN bağı olmayan kararın satırı kalır.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var subject = Guid.NewGuid(); var copy = Guid.NewGuid(); var stranger = Guid.NewGuid(); var unbound = Guid.NewGuid();
        db.WpfCustomerProjections.Add(new WpfCustomerProjection { Id = copy, LicenseId = lic, Platform = "instagram",
            Username = "ornek_m", MergedIntoId = subject, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-5) });
        var decided = Tx(lic, iban); var unboundTx = Tx(lic, iban); var elsewhere = Tx(lic, BankHasherTests.TestIban());
        db.BankTransactions.AddRange(decided, unboundTx, elsewhere);
        db.PaymentMatches.AddRange(Match(decided, actual: subject), Match(unboundTx, actual: unbound), Match(elsewhere, actual: subject));
        db.CustomerIbanMemories.Add(Memory(lic, subject, iban));
        var ofSubject = ManualMatchAudit(decided.Id, subject);
        var ofCopy = ManualMatchAudit(decided.Id, copy);
        var ofStranger = ManualMatchAudit(decided.Id, stranger);
        var ofUnbound = ManualMatchAudit(unboundTx.Id, unbound);
        var ofElsewhere = ManualMatchAudit(elsewhere.Id, subject);
        db.AuditLogs.AddRange(ofSubject, ofCopy, ofStranger, ofUnbound, ofElsewhere);
        await db.SaveChangesAsync();
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var audits = await db.AuditLogs.AsNoTracking().ToDictionaryAsync(a => a.Id);
        audits[ofSubject.Id].Details.Should().BeNull();
        audits[ofSubject.Id].TargetId.Should().Be(decided.Id.ToString(), "hangi havalenin elle eşlendiği kalır");
        audits[ofCopy.Id].Details.Should().BeNull("birleştirilmiş kopyanın kimliği de kişinindir");
        audits[ofStranger.Id].Details.Should().Be(ofStranger.Details, "başka müşterinin satırı kalır");
        audits[ofUnbound.Id].Details.Should().Be(ofUnbound.Details, "IBAN bağı olmayan kararın müşterisi silinmedi");
        audits[ofElsewhere.Id].Details.Should().Be(ofElsewhere.Details, "talep yalnız bu IBAN'ın havalelerini kapsar");
        result.ManualMatchAudits.Should().Be(2);
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.Target == BankSubjectScrub.ManualMatchAuditTarget).ToListAsync())
            .Should().ContainSingle().Which.Should().BeEquivalentTo(new
            {
                LicenseId = (Guid?)lic, Action = DataDestruction.Actions.Nulled, RowCount = 2,
                Trigger = DataDestruction.Triggers.SubjectRequest, Criterion = BankSubjectRequestService.EraseCriterion,
                RequestId = (Guid?)r.Id, Actor = "admin",
            });
        (await db.BankSubjectRequests.AsNoTracking().SingleAsync()).Outcome.Should().Contain("2 elle eşleme denetim satırının");
    }

    // ── S2b planı Karar 7 (sahip kararı 27.11.2026): kişi düzeyi eşleştirici bağı kişinin öbür satırına ve kopyadaki bağı asıl
    //    kayda sayar. Talebin silmesi bu IBAN'dan türeyen öneriyi de boşaltır (kararsız ve kararlı satırda; karar katmanındaki
    //    satırda da, madde 11: soru kalır, önerisiz sorulur); talep özetin bütün bağlarını siler.

    private static PaymentMatcher Matcher(LicenseDbContext db)
        => new(db, Options.Create(new BankOptions()), NullLogger<PaymentMatcher>.Instance);

    /// <summary>Ölçümün iki kutusu (güncel kişi düzeyi ve satır düzeyi eski): kararlı satırın önerisini boşaltan silme ikisini de
    /// değiştirmemeli.</summary>
    private static async Task<(PaymentMatchSummary Current, PaymentMatchSummary Legacy)> MetricsAsync(LicenseDbContext db, Guid lic)
    {
        var metrics = new PaymentMatchMetrics(db, Matcher(db));
        return (await metrics.ComputeAsync(lic, 30, PaymentMatcher.PersonLevelVersion, CancellationToken.None),
            await metrics.ComputeAsync(lic, 30, null, CancellationToken.None));
    }

    private static WpfCustomerProjection Projection(LicenseDbContext db, Guid lic, string platform, string username,
        string? groupId = null, Guid? mergedInto = null)
    {
        var row = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = lic, Platform = platform, Username = username, GroupId = groupId,
            MergedIntoId = mergedInto, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-5),
        };
        db.WpfCustomerProjections.Add(row);
        return row;
    }

    /// <summary>Eşleştiricinin hareket için yazdığı satır; silme ayrı istekte koşsun diye izleyici boşaltılır.</summary>
    private static async Task<PaymentMatch> MatchedAsync(LicenseDbContext db, BankTransaction tx)
    {
        var row = await Matcher(db).MatchAsync(tx, CancellationToken.None);
        db.ChangeTracker.Clear();
        return row;
    }

    [Fact]
    public async Task Silme_kisinin_obur_satirina_dogan_IBAN_destekli_kullanici_adi_onerisini_de_bosaltir()
    {
        // (i) Bağ kişinin TT satırında, açıklamadaki kullanıcı adı aynı kişinin IG satırının: v2 önerisi IG, IBAN destekli. Müşteri
        // kümesi bağların Id'leridir (TT); satır onu göstermediği için yalnız kanıtı boşalır, öneri "IBAN destekli" kalırdı. Talep
        // özetin bütün hareketlerinin açıklamasını siler: satır yeniden hesaplanamaz, öneri yok kalır.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var group = $"G-{Guid.NewGuid():N}";
        var ig = Projection(db, lic, "instagram", "ornek_musteri34", group);
        var tt = Projection(db, lic, "tiktok", "baska_hesap77", group);
        db.CustomerIbanMemories.Add(Memory(lic, tt.Id, iban));
        var tx = Tx(lic, iban, description: "HAVALE ornek_musteri34");
        db.BankTransactions.Add(tx);
        await db.SaveChangesAsync();
        var before = await MatchedAsync(db, tx);
        (before.Status, before.ProposedWpfCustomerId, before.Layer, before.SupportedByIbanMemory, before.Evidence).Should().Be(
            (PaymentMatchStatus.Proposed, (Guid?)ig.Id, PaymentMatchLayer.UsernameInDescription, true,
                "username=ornekmusteri34;iban-memory"), "ön koşul: öneri bağın kişisinin öbür satırına");
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.Status, m.ProposedWpfCustomerId, m.Layer, m.Confidence, m.SupportedByIbanMemory, m.Evidence).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, 0m, false, (string?)null),
            "bağdan türeyen öneri bağla birlikte gider, kanıtta 'iban-memory' kalmaz");
        m.MatcherVersion.Should().Be(PaymentMatcher.PersonLevelVersion, "silme yeniden hesap değildir, sürüm kalır");
        (await db.BankTransactions.AsNoTracking().SingleAsync()).DescriptionPurgedAt.Should().NotBeNull(
            "açıklama silindi: kullanıcı adı önerisi IBAN'sız yeniden hesaplanamaz");
        result.Matches.Should().Be(1);
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.RequestId == r.Id).ToDictionaryAsync(x => x.Target, x => x.RowCount))
            .Should().BeEquivalentTo(new Dictionary<string, int>
            {
                [BankSubjectScrub.IbanMemoryTarget] = 1, [BankSubjectScrub.TransactionTextTarget] = 1,
                [BankSubjectScrub.LinkedMatchTarget] = 1, [BankSubjectRequestService.IbanHashTarget] = 1,
            }, "önerisi boşalan satır kimlik ve kanıt kaydında, bir kez sayılır");
    }

    [Fact]
    public async Task Silme_kopyadaki_bagin_asil_kayda_dogurdugu_IBAN_onerisini_de_bosaltir()
    {
        // (ii) Bağ birleştirilmiş kopyada (K → D) kalmış: okuyucu onu asıl kayda sayar, v2 önerisi D (IBAN hafızası). Müşteri
        // kümesi bağın Id'si (K) olduğu için satır yalnız kanıtı boşalan satır sayılır, öneri D'de kalırdı.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var d = Projection(db, lic, "tiktok", "ornek_musteri34");
        var k = Projection(db, lic, "tiktok", "eski_hesap55", mergedInto: d.Id);
        db.CustomerIbanMemories.Add(Memory(lic, k.Id, iban));
        var tx = Tx(lic, iban, description: "EFT GELEN aciklamasiz");
        db.BankTransactions.Add(tx);
        await db.SaveChangesAsync();
        var before = await MatchedAsync(db, tx);
        (before.ProposedWpfCustomerId, before.Layer, before.SupportedByIbanMemory).Should().Be(
            ((Guid?)d.Id, PaymentMatchLayer.IbanMemory, true), "ön koşul: kopyadaki bağ asıl kayda sayıldı");
        var r = await VerifiedErasureAsync(db, lic, iban);

        await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.Status, m.ProposedWpfCustomerId, m.Layer, m.Confidence, m.SupportedByIbanMemory, m.Evidence).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, 0m, false, (string?)null));
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.RequestId == r.Id).Select(x => x.Target).ToListAsync())
            .Should().Contain(BankSubjectScrub.LinkedMatchTarget).And.NotContain(BankSubjectScrub.MatchEvidenceTarget);
    }

    [Fact]
    public async Task Silme_IBAN_izi_olmayan_kullanici_adi_onerisinin_yalniz_kanitini_bosaltir()
    {
        // (koruma) Öneri bağdan türemiyorsa (katman kullanıcı adı, IBAN desteği yok, kanıtta "iban-memory" yok) bugünkü kural
        // kalır: gönderen ile önerilen müşteri farklı kişi olabilir (karar 7), yalnız kanıt boşalır.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var proposed = Guid.NewGuid();
        var tx = Tx(lic, iban);
        db.BankTransactions.Add(tx);
        var row = Match(tx, proposed: proposed, evidence: "username=ornekmusteri34", status: PaymentMatchStatus.Proposed);
        row.Layer = PaymentMatchLayer.UsernameInDescription;
        row.Confidence = PaymentMatcher.UsernameConfidence;
        row.MatcherVersion = PaymentMatcher.PersonLevelVersion;
        db.PaymentMatches.Add(row);
        db.CustomerIbanMemories.Add(Memory(lic, Guid.NewGuid(), iban));
        await db.SaveChangesAsync();
        var r = await VerifiedErasureAsync(db, lic, iban);

        await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.Status, m.ProposedWpfCustomerId, m.Layer, m.Confidence, m.Evidence).Should().Be((PaymentMatchStatus.Proposed,
            (Guid?)proposed, PaymentMatchLayer.UsernameInDescription, PaymentMatcher.UsernameConfidence, (string?)null));
    }

    [Fact]
    public async Task Silme_IBAN_izini_kanitin_okundugu_halinden_okur_bagi_once_silinmis_oneriyi_de_bosaltir()
    {
        // Satır düzeyi eşleştiricinin (S2b öncesi: sürüm boş, IBAN desteği hep false) "kullanıcı adı + IBAN" satırı: öneri X, 0,98,
        // kanıt "username=…;iban-memory". X'in bağı sonradan saklamayla silinmiş, satır yeniden hesaplanmamış. IBAN izi yalnız
        // kanıttadır ve kimlik kuralı (özette bağ yok: yalnız kanıt) kanıtı önce boşaltır. İz okunduğu hâlinden okunmasaydı öneri
        // "IBAN destekli" güveniyle kalırdı; shopper silmesi aynı satırı aynı kuralla boşaltır.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var tx = Tx(lic, iban, description: "HAVALE ornek_musteri34");
        db.BankTransactions.Add(tx);
        var row = Match(tx, proposed: Guid.NewGuid(), evidence: "username=ornekmusteri34;iban-memory",
            status: PaymentMatchStatus.Proposed);
        row.Layer = PaymentMatchLayer.UsernameInDescription;
        row.Confidence = PaymentMatcher.BothConfidence;
        db.PaymentMatches.Add(row);
        await db.SaveChangesAsync();
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.Status, m.ProposedWpfCustomerId, m.Layer, m.Confidence, m.SupportedByIbanMemory, m.Evidence, m.MatcherVersion).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, 0m, false, (string?)null, (int?)null),
            "bağdan türeyen öneri gider, sürüm kalır");
        result.Matches.Should().Be(1);
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.RequestId == r.Id).Select(x => x.Target).ToListAsync())
            .Should().Contain(BankSubjectScrub.LinkedMatchTarget).And.NotContain(BankSubjectScrub.MatchEvidenceTarget,
                "önerisi boşalan satır kimlik ve kanıt kaydında, bir kez");
    }

    [Theory]
    // S2b öncesi IBAN hafızası satırı (sürüm boş, IBAN desteği false): iz yalnız katmanda.
    [InlineData(PaymentMatchLayer.IbanMemory, false)]
    // v2 IBAN destekli kullanıcı adı önerisi: iz yalnız IBAN desteğinde.
    [InlineData(PaymentMatchLayer.UsernameInDescription, true)]
    public async Task Silme_IBAN_izini_katmandan_ve_destekten_de_okur(PaymentMatchLayer layer, bool supported)
    {
        // (koruma) Kanıtı saklama 30. günde açıklamayla birlikte boşaltmış satırın izi yalnız katmanda ya da IBAN desteğindedir.
        // Önerinin bağı sonradan silinmiş, özetin bağı artık başka müşterinin: öneri o bağın müşterisine gitmiyor, boşalır.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var tx = Tx(lic, iban);
        (tx.Description, tx.CounterpartyName, tx.RawJson) = (null, null, null);
        tx.DescriptionPurgedAt = DateTimeOffset.UtcNow.AddDays(-1);
        db.BankTransactions.Add(tx);
        var version = supported ? PaymentMatcher.PersonLevelVersion : (int?)null;
        var row = Match(tx, proposed: Guid.NewGuid(), status: PaymentMatchStatus.Proposed);
        row.Layer = layer;
        row.Confidence = supported ? PaymentMatcher.BothConfidence : PaymentMatcher.IbanConfidence;
        row.SupportedByIbanMemory = supported;
        row.MatcherVersion = version;
        db.PaymentMatches.Add(row);
        db.CustomerIbanMemories.Add(Memory(lic, Guid.NewGuid(), iban));
        await db.SaveChangesAsync();
        var r = await VerifiedErasureAsync(db, lic, iban);

        await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.Status, m.ProposedWpfCustomerId, m.Layer, m.Confidence, m.SupportedByIbanMemory, m.MatcherVersion).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, 0m, false, version));
        (await db.DataDestructionRecords.AsNoTracking().SingleAsync(x => x.RequestId == r.Id
            && x.Target == BankSubjectScrub.LinkedMatchTarget)).RowCount.Should().Be(1);
    }

    [Fact]
    public async Task Silme_kararinin_musterisi_bosalan_satirin_IBAN_destekli_onerisini_de_bosaltir_karar_olcumde_kalir()
    {
        // Kimlik kuralı kararın müşterisi bağın müşterisiyse onu boşaltır; durum, katman, güven, karar anı ve dekont bağı ölçüm
        // için kalır. Önerisi bağın kişisinin öbür satırına giden IBAN destekli öneriydi (S2b'den önce satır düzeyinde "çelişki,
        // öneri yok" olurdu): kararın müşterisi gidince havaleyi kişiye bağlayan tek iz o kalırdı, o da boşalır. Öneriden farklı
        // müşteriye elle verilmiş karar çelişki olarak kalır (kimlik kuralının kararlı kolunun eşi).
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var bonded = Guid.NewGuid(); var sibling = Guid.NewGuid();
        var linkedTx = Tx(lic, iban); var manualTx = Tx(lic, iban);
        db.BankTransactions.AddRange(linkedTx, manualTx);
        var linked = Match(linkedTx, actual: bonded, proposed: sibling, evidence: "username=ornekmusteri34;iban-memory",
            status: PaymentMatchStatus.ConfirmedByHuman);
        linked.Layer = PaymentMatchLayer.UsernameInDescription;
        linked.Confidence = PaymentMatcher.BothConfidence;
        linked.PaymentId = Guid.NewGuid();
        var manual = Match(manualTx, actual: bonded, proposed: sibling, evidence: "iban-memory", status: PaymentMatchStatus.ManualOnly);
        manual.Layer = PaymentMatchLayer.IbanMemory;
        manual.Confidence = PaymentMatcher.IbanConfidence;
        foreach (var row in new[] { linked, manual })
        {
            row.SupportedByIbanMemory = true;
            row.MatcherVersion = PaymentMatcher.PersonLevelVersion;
        }
        db.PaymentMatches.AddRange(linked, manual);
        db.CustomerIbanMemories.Add(Memory(lic, bonded, iban));
        await db.SaveChangesAsync();
        var before = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var after = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        foreach (var (id, status) in new[] { (linked.Id, PaymentMatchStatus.ConfirmedByHuman), (manual.Id, PaymentMatchStatus.Contradicted) })
        {
            var (m, b) = (after[id], before[id]);
            (m.ActualWpfCustomerId, m.ProposedWpfCustomerId, m.SupportedByIbanMemory, m.Evidence).Should().Be(
                ((Guid?)null, (Guid?)null, false, (string?)null), "kararın müşterisi de ondan türeyen öneri de gider");
            (m.Status, m.Layer, m.Confidence, m.DecidedAt, m.PaymentId, m.MatcherVersion).Should().Be(
                (status, b.Layer, b.Confidence, b.DecidedAt, b.PaymentId, b.MatcherVersion), "ölçüm durumdan ve katmandan okunur");
        }
        result.Matches.Should().Be(2);
        (await db.DataDestructionRecords.AsNoTracking().SingleAsync(x => x.RequestId == r.Id
            && x.Target == BankSubjectScrub.LinkedMatchTarget)).RowCount.Should().Be(2, "satır bir kez sayılır");
    }

    [Fact]
    public async Task Silme_kararli_IBAN_izli_satirin_onerisi_bagin_musterisiyse_IBAN_destegini_de_bosaltir()
    {
        // Kararlı satırın önerisi bağın müşterisi: kimlik kuralı öneriyi boşaltır, IBAN desteğine dokunmaz (kararlı kol). Öneri
        // kuralının tetiği okunan hâldir (S4 planı Karar 6): okunan hâlde IBAN izi ve öneri var, kural IBAN desteğini de boşaltır
        // (IBAN desteği öneri alanıdır: eşleştirici öneri yokken hep false yazar). Durum, katman, güven ve karar anı ölçüm için kalır.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var bonded = Guid.NewGuid();
        var tx = Tx(lic, iban);
        db.BankTransactions.Add(tx);
        var row = Match(tx, actual: bonded, proposed: bonded, evidence: "iban-memory", status: PaymentMatchStatus.ConfirmedByHuman);
        (row.Layer, row.Confidence, row.SupportedByIbanMemory, row.MatcherVersion) =
            (PaymentMatchLayer.IbanMemory, PaymentMatcher.IbanConfidence, true, PaymentMatcher.PersonLevelVersion);
        db.PaymentMatches.Add(row);
        db.CustomerIbanMemories.Add(Memory(lic, bonded, iban));
        await db.SaveChangesAsync();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync();
        var r = await VerifiedErasureAsync(db, lic, iban);

        await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.ActualWpfCustomerId, m.ProposedWpfCustomerId, m.SupportedByIbanMemory, m.Evidence).Should().Be(
            ((Guid?)null, (Guid?)null, false, (string?)null), "öneri bağın müşterisiyle gider, IBAN desteği de");
        (m.Status, m.Layer, m.Confidence, m.DecidedAt).Should().Be((before.Status, before.Layer, before.Confidence, before.DecidedAt),
            "ölçüm durumdan ve katmandan okunur");
        (await db.DataDestructionRecords.AsNoTracking().SingleAsync(x => x.RequestId == r.Id
            && x.Target == BankSubjectScrub.LinkedMatchTarget)).RowCount.Should().Be(1, "satır bir kez sayılır");
    }

    [Fact]
    public async Task Silme_kisinin_obur_satirindaki_kararli_satirin_kararini_ve_IBAN_destekli_onerisini_bosaltir_durum_ve_olcum_kalir()
    {
        // (i) durumunda kişinin dekontu havaleyi IG satırına bağlamış (öneriyi doğrulayan karar). Bağ TT'de. S4 planı Karar 10'dan
        // önce kararın müşterisi silinmezdi (talep yalnız bağın ham kaydını arıyordu), yalnız öneri, IBAN desteği ve kanıt giderdi.
        // Artık kararlar bağın kişisiyle aranır (kişinin öbür satırı, aynı GroupId): kimlik kuralı kararın müşterisini ve doğruladığı
        // bağın IBAN işaretini de boşaltır, öneri, IBAN desteği ve kanıt gider; durum, katman, güven, karar anı ve dekont bağı kalır,
        // ölçümün iki kutusu silmeden önceki gibidir. İşaret dolu tohumlanır: boş olsaydı onu boşaltmayan bir kural da aynı satırı
        // bırakırdı.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var group = $"G-{Guid.NewGuid():N}";
        var ig = Projection(db, lic, "instagram", "ornek_musteri34", group);
        var tt = Projection(db, lic, "tiktok", "baska_hesap77", group);
        db.CustomerIbanMemories.Add(Memory(lic, tt.Id, iban));
        var tx = Tx(lic, iban, description: "HAVALE ornek_musteri34");
        db.BankTransactions.Add(tx);
        await db.SaveChangesAsync();
        var row = await Matcher(db).MatchAsync(tx, CancellationToken.None);
        (row.ProposedWpfCustomerId, row.SupportedByIbanMemory, row.Evidence).Should().Be(
            ((Guid?)ig.Id, true, "username=ornekmusteri34;iban-memory"), "ön koşul: öneri bağın kişisinin öbür satırına");
        (row.ActualWpfCustomerId, row.Status, row.DecidedAt, row.PaymentId, row.IbanConfirmedAt) =
            (ig.Id, PaymentMatchStatus.ConfirmedByHuman, DateTimeOffset.UtcNow.AddHours(-1), Guid.NewGuid(), tx.OccurredAt);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync();
        var metricsBefore = await MetricsAsync(db, lic);
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.ProposedWpfCustomerId, m.SupportedByIbanMemory, m.Evidence).Should().Be(((Guid?)null, false, (string?)null),
            "silinen bağdan türeyen öneri gider");
        (m.ActualWpfCustomerId, m.IbanConfirmedAt).Should().Be(((Guid?)null, (DateTimeOffset?)null),
            "karar bağın kişisinin öbür satırında: kimlik kuralı kararın müşterisini ve IBAN doğrulama işaretini boşaltır");
        m.Should().BeEquivalentTo(before, o => o.Excluding(x => x.ProposedWpfCustomerId).Excluding(x => x.SupportedByIbanMemory)
            .Excluding(x => x.Evidence).Excluding(x => x.ActualWpfCustomerId).Excluding(x => x.IbanConfirmedAt)
            .Excluding(x => x.UpdatedAt),
            "durum, katman, güven, karar anı ve dekont bağı kalır");
        var metricsAfter = await MetricsAsync(db, lic);
        // Ölçüm durumdan ve katmandan okunur; platform kırılımı gerçek müşteriden okunduğu için kararın müşterisiyle gider (kimlik
        // kuralının kararlı kolu, bağın ham kaydındaki kararda da böyle).
        metricsAfter.Current.Should().BeEquivalentTo(metricsBefore.Current, o => o.Excluding(s => s.Platforms),
            "ölçüm durumdan ve katmandan okunur");
        metricsAfter.Legacy.Should().BeEquivalentTo(metricsBefore.Legacy, o => o.Excluding(s => s.Platforms));
        result.Matches.Should().Be(1);
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.RequestId == r.Id).ToDictionaryAsync(x => x.Target, x => x.RowCount))
            .Should().BeEquivalentTo(new Dictionary<string, int>
            {
                [BankSubjectScrub.IbanMemoryTarget] = 1, [BankSubjectScrub.TransactionTextTarget] = 1,
                [BankSubjectScrub.LinkedMatchTarget] = 1, [BankSubjectRequestService.IbanHashTarget] = 1,
            }, "satır kimlik ve kanıt kaydında, bir kez sayılır");
    }

    [Fact]
    public async Task Silme_baska_kayda_kararli_satirin_IBAN_destekli_onerisini_de_bosaltir_durum_ve_olcum_kalir()
    {
        // Kararlı kol bağı olmayan başka bir kayda verilmiş kararda da aynıdır: v2 satırında dekont öneriyle çelişmiş, S2b öncesi
        // (sürüm boş) satırda öneriden farklı müşteriye elle eşleme var (öneri o zamanki bağın müşterisine). İkisinde de öneri
        // gider; çelişki çelişki kalır, elle eşleme + öneri çelişkiye çevrilir (ölçüm ikisini aynı sayar). İki kutu aynı kalır.
        // Dekontlu kararın IBAN doğrulama işareti (kararın müşterisinin o zamanki bağı) dolu tohumlanır, kalır.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var bonded = Guid.NewGuid(); var other = Guid.NewGuid();
        var contradictedTx = Tx(lic, iban); var manualTx = Tx(lic, iban);
        db.BankTransactions.AddRange(contradictedTx, manualTx);
        var contradicted = Match(contradictedTx, actual: other, proposed: Guid.NewGuid(),
            evidence: "username=ornekmusteri34;iban-memory", status: PaymentMatchStatus.Contradicted);
        contradicted.Layer = PaymentMatchLayer.UsernameInDescription;
        contradicted.Confidence = PaymentMatcher.BothConfidence;
        contradicted.SupportedByIbanMemory = true;
        contradicted.MatcherVersion = PaymentMatcher.PersonLevelVersion;
        contradicted.PaymentId = Guid.NewGuid();
        contradicted.IbanConfirmedAt = contradictedTx.OccurredAt;
        var manual = Match(manualTx, actual: other, proposed: Guid.NewGuid(), evidence: "iban-memory",
            status: PaymentMatchStatus.ManualOnly);
        manual.Layer = PaymentMatchLayer.IbanMemory;
        manual.Confidence = PaymentMatcher.IbanConfidence;
        db.PaymentMatches.AddRange(contradicted, manual);
        db.CustomerIbanMemories.Add(Memory(lic, bonded, iban));
        await db.SaveChangesAsync();
        var before = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        var metricsBefore = await MetricsAsync(db, lic);
        var r = await VerifiedErasureAsync(db, lic, iban);

        await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var after = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        foreach (var id in new[] { contradicted.Id, manual.Id })
        {
            (after[id].ProposedWpfCustomerId, after[id].SupportedByIbanMemory, after[id].Evidence, after[id].Status).Should().Be(
                ((Guid?)null, false, (string?)null, PaymentMatchStatus.Contradicted), "öneri gider, öneriden farklı karar çelişkidir");
            after[id].Should().BeEquivalentTo(before[id], o => o.Excluding(x => x.ProposedWpfCustomerId)
                .Excluding(x => x.SupportedByIbanMemory).Excluding(x => x.Evidence).Excluding(x => x.Status)
                .Excluding(x => x.UpdatedAt),
                "gerçek müşteri, katman, güven, karar anı, dekont bağı, IBAN doğrulama işareti ve sürüm kalır");
        }
        after[contradicted.Id].IbanConfirmedAt.Should().Be(contradictedTx.OccurredAt);
        var metricsAfter = await MetricsAsync(db, lic);
        metricsAfter.Current.Should().BeEquivalentTo(metricsBefore.Current);
        metricsAfter.Legacy.Should().BeEquivalentTo(metricsBefore.Legacy, "elle eşleme + öneri de çelişki sayılıyordu");
    }

    /// <summary>Kişinin IG ve TT satırı aynı grupta, bağ TT'de; havalenin açıklamasında IG'nin kullanıcı adı: eşleştiricinin satırı
    /// IG'ye IBAN destekli öneri. Satır karar katmanına alınır (değerlendirmenin ve insan kararının yazdığı alanlar; karar anını
    /// ikisi de yazmaz, S3a planı Karar 5); izleyici boşaltılır, silme ayrı istekte koşar.</summary>
    private static async Task<PaymentMatch> DecidedSiblingRowAsync(LicenseDbContext db, Guid lic, string iban,
        PaymentMatchDecision decision, int revision, BankDecisionSurface via, BankDismissReason? dismissReason = null)
    {
        var group = $"G-{Guid.NewGuid():N}";
        var ig = Projection(db, lic, "instagram", "ornek_musteri34", group);
        var tt = Projection(db, lic, "tiktok", "baska_hesap77", group);
        db.CustomerIbanMemories.Add(Memory(lic, tt.Id, iban));
        var tx = Tx(lic, iban, description: "HAVALE ornek_musteri34");
        db.BankTransactions.Add(tx);
        await db.SaveChangesAsync();
        var row = await Matcher(db).MatchAsync(tx, CancellationToken.None);
        (row.Status, row.ProposedWpfCustomerId, row.SupportedByIbanMemory, row.Evidence).Should().Be(
            (PaymentMatchStatus.Proposed, (Guid?)ig.Id, true, "username=ornekmusteri34;iban-memory"),
            "ön koşul: öneri bağın kişisinin öbür satırına, IBAN destekli");
        (row.Decision, row.DecisionRevision, row.AskReasons, row.DecidedVia, row.DismissReason) = (decision, revision,
            BankAskReasons.Format([BankAskReason.IbanNotConfirmed]), via, dismissReason);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return await db.PaymentMatches.AsNoTracking().SingleAsync();
    }

    [Fact]
    public async Task Silme_karar_katmanindaki_satirin_IBAN_destekli_onerisini_bosaltir_soru_kalir()
    {
        // Madde 11 (sahip kararı 30.11.2026; S3a planı Karar 11): yayıncının önündeki soruda da silinen bağın türettiği öneri gider,
        // soru kalır ve önerisiz sorulur, yayıncı müşteriyi kendisi seçer. Öneri bağın kişisinin öbür satırına: kimlik kuralı satırı
        // bulmaz, yalnız kanıtını boşaltır; öneriyi IBAN'dan türeyen öneri kuralı boşaltır (karar anı boş: kararsız kol). Nedenler
        // §5.1'in önerisiz alt kümesine iner (IbanNotConfirmed öneriyle gider), revizyon bir artar: bayat ekrandan bu öneriye
        // verilecek "Evet" 409 alır. Karar kalır, olay yazılmaz, sürüm kalır (silme yeniden hesap değildir).
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var before = await DecidedSiblingRowAsync(db, lic, iban, PaymentMatchDecision.Awaiting, revision: 1,
            BankDecisionSurface.Sink);
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.Decision, m.ProposedWpfCustomerId, m.Status, m.Layer, m.Confidence, m.SupportedByIbanMemory, m.Evidence).Should().Be(
            (PaymentMatchDecision.Awaiting, (Guid?)null, PaymentMatchStatus.NoProposal, PaymentMatchLayer.None, 0m, false,
                (string?)null), "soru kalır, silinen bağdan türeyen öneri gider");
        (m.AskReasons, m.DecisionRevision, m.MatcherVersion).Should().Be(
            ((string?)null, 2, (int?)PaymentMatcher.PersonLevelVersion),
            "öneriden doğan neden öneriyle gider, revizyon bir artar, sürüm kalır");
        (m.DecidedAt, m.DecidedVia).Should().Be((before.DecidedAt, before.DecidedVia), "karar anı ve yeri kalır");
        (await db.BankDecisionEvents.AsNoTracking().AnyAsync()).Should().BeFalse("karar değişmedi: olay yazılmaz");
        result.Matches.Should().Be(1);
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.RequestId == r.Id).ToDictionaryAsync(x => x.Target, x => x.RowCount))
            .Should().BeEquivalentTo(new Dictionary<string, int>
            {
                [BankSubjectScrub.IbanMemoryTarget] = 1, [BankSubjectScrub.TransactionTextTarget] = 1,
                [BankSubjectScrub.LinkedMatchTarget] = 1, [BankSubjectRequestService.IbanHashTarget] = 1,
            }, "önerisi boşalan satır kimlik ve kanıt kaydında, bir kez sayılır");
    }

    [Fact]
    public async Task Silme_kapatilmis_satirdaki_IBAN_turevli_oneriyi_bosaltir_karar_gerekce_ve_revizyon_kalir()
    {
        // Plan dışı (kontrolcü isteği; S3a Görev 17'nin açtığı hâl, KVKK güvencesi). "Müşteri ödemesi değil" sorudan kapatır ama
        // öneriye ve nedenlere dokunmaz, "Geri aç" da öneriyi bırakır: kapatılmış satır silinen bağın türettiği öneriyi taşıyabilir.
        // Kural karar katmanının bu satırına da uygulanır (karar anı boş: kararsız kol). Nedenlerin inmesi ve revizyon artışı yalnız
        // soruda (Awaiting): kapatılmış satırın kararı, gerekçesi, nedenleri ve revizyonu kalır, olay yazılmaz.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var before = await DecidedSiblingRowAsync(db, lic, iban, PaymentMatchDecision.Dismissed, revision: 2,
            BankDecisionSurface.Panel, BankDismissReason.OwnTransfer);
        before.AskReasons.Should().NotBeNull("ön koşul: sorudan kalan nedenler dolu");
        var r = await VerifiedErasureAsync(db, lic, iban);

        await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.ProposedWpfCustomerId, m.Status, m.Layer, m.Confidence, m.SupportedByIbanMemory, m.Evidence).Should().Be(
            ((Guid?)null, PaymentMatchStatus.NoProposal, PaymentMatchLayer.None, 0m, false, (string?)null),
            "silinen bağdan türeyen öneri kapatılmış satırda da gider");
        (m.Decision, m.DismissReason, m.DismissNote, m.AskReasons, m.DecisionRevision, m.DecidedVia).Should().Be(
            (PaymentMatchDecision.Dismissed, (BankDismissReason?)BankDismissReason.OwnTransfer, (string?)null, before.AskReasons, 2,
                before.DecidedVia), "kapatılmış satırın kararı, gerekçesi, nedenleri ve revizyonu kalır");
        (await db.BankDecisionEvents.AsNoTracking().AnyAsync()).Should().BeFalse("karar değişmedi: olay yazılmaz");
        (await db.DataDestructionRecords.AsNoTracking().SingleAsync(x => x.RequestId == r.Id
            && x.Target == BankSubjectScrub.LinkedMatchTarget)).RowCount.Should().Be(1);
    }

    // ── Kimlik kuralının karar satırı ve madde 11'in istisnası (S4 planı Karar 6; S3a planı Karar 11; PR #577 "Devredilenler").
    //    Kimlik kuralı (MatchForCustomer) önerisi bağın müşterisi olan soruda öneriyi boşaltınca madde 11'in eşi uygulanır: soru
    //    kalır, nedenler önerisiz alt kümeye (ReceiptOtherCustomer, TooOld) iner, revizyon bir artar. Önerisiz sorunun IBAN izi
    //    yalnız kanıttadır: öneri kuralının tetiği okunan izdir, kanıtı önce kimlik ya da kanıt kuralı boşaltmış olsa da soru aynı
    //    kuralla önerisiz alt kümeye iner. İki kural aynı satıra dokunsa da kayıtta bir kez (revizyonun özgün değeri). IBAN talebi
    //    müşteriyi silmez: bayat "Evet"in tek sınaması revizyondur (S3b planı Karar 6).

    /// <summary>Soru satırı: değerlendirmenin yazdığı karar alanları (karar, ilk revizyon, nedenler, yüzey; karar anı boş).</summary>
    private static void Ask(PaymentMatch row, params BankAskReason[] reasons)
        => (row.Decision, row.DecisionRevision, row.AskReasons, row.DecidedVia) =
            (PaymentMatchDecision.Awaiting, 1, BankAskReasons.Format(reasons), BankDecisionSurface.Sink);

    [Fact]
    public async Task Kimlik_kurali_Awaiting_satirda_soruyu_onerisiz_birakir_nedenler_iner_revizyon_artar()
    {
        // Öneri bağın müşterisi: kimlik kuralı öneriyi boşaltır. Soru kalır, öneriden doğan nedenler (UsernameOnly ve IBAN'dan
        // doğan IbanNotConfirmed) öneriyle gider, dekont ve yaş kalır, revizyon bir artar. Satırın IBAN izi BİLEREK yok (kullanıcı
        // adı katmanı, IBAN desteği yok, kanıtta "iban-memory" yok): öneri kuralı satıra girmez, soruyu yalnız kimlik kuralının
        // kolu indirir (o kol silinse test kırmızı; iki kuralın aynı satıra dokunduğu "kayıtta bir kez" hâli
        // BankSubjectRequestRelationalTests'te). Aynı IBAN'ın ikinci talebi satıra yazmaz, revizyon değişmez.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var bonded = Guid.NewGuid();
        var tx = Tx(lic, iban);
        db.BankTransactions.Add(tx);
        var row = Match(tx, proposed: bonded, evidence: $"username=m{Guid.NewGuid():N}", status: PaymentMatchStatus.Proposed);
        (row.Layer, row.Confidence, row.SupportedByIbanMemory, row.MatcherVersion) =
            (PaymentMatchLayer.UsernameInDescription, PaymentMatcher.UsernameConfidence, false, PaymentMatcher.PersonLevelVersion);
        Ask(row, BankAskReason.UsernameOnly, BankAskReason.IbanNotConfirmed, BankAskReason.ReceiptOtherCustomer,
            BankAskReason.TooOld);
        db.PaymentMatches.Add(row);
        db.CustomerIbanMemories.Add(Memory(lic, bonded, iban));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.Decision, m.ProposedWpfCustomerId, m.Status, m.SupportedByIbanMemory, m.Evidence).Should().Be(
            (PaymentMatchDecision.Awaiting, (Guid?)null, PaymentMatchStatus.NoProposal, false, (string?)null),
            "soru kalır, önerisiz sorulur");
        (m.AskReasons, m.DecisionRevision).Should().Be(
            (BankAskReasons.Format([BankAskReason.ReceiptOtherCustomer, BankAskReason.TooOld]), 2),
            "IBAN'dan doğan neden öneriyle gider, dekont ve yaş kalır; revizyon kayıtta bir kez artar");
        (await db.BankDecisionEvents.AsNoTracking().AnyAsync()).Should().BeFalse("karar değişmedi: olay yazılmaz");
        result.Matches.Should().Be(1);
        (await db.DataDestructionRecords.AsNoTracking().SingleAsync(x => x.RequestId == r.Id
            && x.Target == BankSubjectScrub.LinkedMatchTarget)).RowCount.Should().Be(1, "satır bir kez sayılır");

        db.ChangeTracker.Clear();
        var again = await VerifiedErasureAsync(db, lic, iban);
        await Service(db).EraseAsync(again.Id, "admin", CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync()).Should().BeEquivalentTo(m,
            "aynı silme yeniden uygulanınca satıra yazılmaz: revizyon ve nedenler değişmez");
    }

    [Fact]
    public async Task Kararsiz_kararli_ve_ManualOnly_satirda_kimlik_kurali_degismez()
    {
        // (koruma) Kimlik kuralının soru dışındaki kolları değişmez. Satırların IBAN izi yok (kullanıcı adı katmanı, IBAN desteği
        // yok, kanıtta "iban-memory" yok): yalnız kimlik kuralı yazar. Kararsız satır "öneri yok"a iner; kararlı satırda gerçek
        // müşteri ve IBAN doğrulama işareti gider, durum ve katman kalır; öneriden farklı müşteriye elle eşleme çelişki olur;
        // kapatılmış satırın kararı, nedenleri ve revizyonu kalır. Yalnız soru (Awaiting) önerisiz alt kümeye iner.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var bonded = Guid.NewGuid(); var other = Guid.NewGuid();
        var undecidedTx = Tx(lic, iban); var decidedTx = Tx(lic, iban); var manualTx = Tx(lic, iban); var dismissedTx = Tx(lic, iban);
        db.BankTransactions.AddRange(undecidedTx, decidedTx, manualTx, dismissedTx);
        const string evidence = "username=ornekmusteri34";
        var undecided = Match(undecidedTx, proposed: bonded, evidence: evidence, status: PaymentMatchStatus.Proposed);
        var decided = Match(decidedTx, actual: bonded, proposed: bonded, evidence: evidence,
            status: PaymentMatchStatus.ConfirmedByHuman);
        decided.IbanConfirmedAt = decidedTx.OccurredAt;
        decided.PaymentId = Guid.NewGuid();
        (decided.Decision, decided.DecisionRevision, decided.AskReasons) =
            (PaymentMatchDecision.Approved, 2, BankAskReasons.Format([BankAskReason.IbanNotConfirmed]));
        var manual = Match(manualTx, actual: other, proposed: bonded, evidence: evidence, status: PaymentMatchStatus.ManualOnly);
        var dismissed = Match(dismissedTx, proposed: bonded, evidence: evidence, status: PaymentMatchStatus.Proposed);
        (dismissed.Decision, dismissed.DecisionRevision, dismissed.AskReasons, dismissed.DismissReason) = (PaymentMatchDecision.Dismissed,
            2, BankAskReasons.Format([BankAskReason.IbanNotConfirmed, BankAskReason.TooOld]), BankDismissReason.OwnTransfer);
        foreach (var row in new[] { undecided, decided, manual, dismissed })
        {
            row.Layer = PaymentMatchLayer.UsernameInDescription;
            row.Confidence = PaymentMatcher.UsernameConfidence;
        }
        db.PaymentMatches.AddRange(undecided, decided, manual, dismissed);
        db.CustomerIbanMemories.Add(Memory(lic, bonded, iban));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        var r = await VerifiedErasureAsync(db, lic, iban);

        await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var after = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        (after[undecided.Id].Status, after[undecided.Id].ProposedWpfCustomerId, after[undecided.Id].Layer,
                after[undecided.Id].Confidence, after[undecided.Id].Evidence, after[undecided.Id].DecisionRevision)
            .Should().Be((PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchLayer.None, 0m, (string?)null, 0),
                "kararsız öneri kişiyle gider");
        (after[decided.Id].ActualWpfCustomerId, after[decided.Id].ProposedWpfCustomerId, after[decided.Id].IbanConfirmedAt,
                after[decided.Id].Evidence).Should().Be(((Guid?)null, (Guid?)null, (DateTimeOffset?)null, (string?)null),
            "kararın müşterisi ve doğruladığı bağın işareti gider");
        after[decided.Id].Should().BeEquivalentTo(before[decided.Id], o => o.Excluding(x => x.ActualWpfCustomerId)
            .Excluding(x => x.ProposedWpfCustomerId).Excluding(x => x.IbanConfirmedAt).Excluding(x => x.Evidence)
            .Excluding(x => x.UpdatedAt), "durum, katman, karar, nedenler, revizyon ve dekont bağı kalır");
        (after[manual.Id].Status, after[manual.Id].ActualWpfCustomerId, after[manual.Id].ProposedWpfCustomerId).Should().Be(
            (PaymentMatchStatus.Contradicted, (Guid?)other, (Guid?)null), "öneriden farklı elle eşleme çelişki kalır");
        (after[dismissed.Id].Status, after[dismissed.Id].ProposedWpfCustomerId, after[dismissed.Id].Decision,
                after[dismissed.Id].AskReasons, after[dismissed.Id].DecisionRevision)
            .Should().Be((PaymentMatchStatus.NoProposal, (Guid?)null, PaymentMatchDecision.Dismissed, before[dismissed.Id].AskReasons,
                2), "kapatılmış satırın kararı, nedenleri ve revizyonu kalır");
    }

    [Fact]
    public async Task IBAN_talebinde_onerisiz_kanitli_soru_IBAN_nedenleri_iner_revizyon_bir_kez_artar()
    {
        // Madde 11'in istisnası (PR #577 "Devredilenler"): önerisiz soruda IBAN izi yalnız kanıttadır. Ortak IBAN'ın adaylı sorusu
        // ("iban-memory-shared:2" → IbanShared) ve kullanıcı adı ile bağın ayrı kişilerde olduğu soru ("conflict:…,iban-memory" →
        // IbanOtherCustomer). Kanıt kuralı kanıtı önce boşaltır; öneri kuralı izi okunan hâlden görür ve soruyu önerisiz alt kümeye
        // indirir: kanıttan doğan neden gider, dekont ve yaş kalır, revizyon bir kez artar (iki kural da dokunur). Satır yalnız kanıt
        // kaydında, bir kez. Aynı IBAN'ın ikinci talebi satıra yazmaz.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var sharedTx = Tx(lic, iban); var conflictTx = Tx(lic, iban, description: "HAVALE ornek_musteri34");
        db.BankTransactions.AddRange(sharedTx, conflictTx);
        var shared = Match(sharedTx, evidence: "iban-memory-shared:2", status: PaymentMatchStatus.NoProposal);
        Ask(shared, BankAskReason.IbanShared, BankAskReason.TooOld);
        var conflict = Match(conflictTx, evidence: "conflict:username=ornekmusteri34,iban-memory", status: PaymentMatchStatus.NoProposal);
        Ask(conflict, BankAskReason.IbanOtherCustomer, BankAskReason.ReceiptOtherCustomer);
        foreach (var row in new[] { shared, conflict }) row.MatcherVersion = PaymentMatcher.PersonLevelVersion;
        db.PaymentMatches.AddRange(shared, conflict);
        db.CustomerIbanMemories.Add(Memory(lic, Guid.NewGuid(), iban));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var after = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        foreach (var (id, kept) in new[] { (shared.Id, BankAskReason.TooOld), (conflict.Id, BankAskReason.ReceiptOtherCustomer) })
        {
            (after[id].Decision, after[id].ProposedWpfCustomerId, after[id].Evidence).Should().Be(
                (PaymentMatchDecision.Awaiting, (Guid?)null, (string?)null), "soru kalır, kanıt gider");
            (after[id].AskReasons, after[id].DecisionRevision).Should().Be((BankAskReasons.Format([kept]), 2),
                "kanıttan doğan IBAN nedeni gider, dekont ya da yaş kalır; revizyon bir kez artar");
        }
        (await db.BankDecisionEvents.AsNoTracking().AnyAsync()).Should().BeFalse("karar değişmedi: olay yazılmaz");
        result.Matches.Should().Be(2);
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.RequestId == r.Id).ToDictionaryAsync(x => x.Target, x => x.RowCount))
            .Should().BeEquivalentTo(new Dictionary<string, int>
            {
                [BankSubjectScrub.IbanMemoryTarget] = 1, [BankSubjectScrub.TransactionTextTarget] = 2,
                [BankSubjectScrub.MatchEvidenceTarget] = 2, [BankSubjectRequestService.IbanHashTarget] = 1,
            }, "satırlar yalnız kanıt kaydında, birer kez");

        db.ChangeTracker.Clear();
        var again = await VerifiedErasureAsync(db, lic, iban);
        await Service(db).EraseAsync(again.Id, "admin", CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id)).Should().BeEquivalentTo(after,
            "aynı talep yeniden uygulanınca revizyon ve nedenler değişmez");
    }

    [Fact]
    public async Task IBAN_talebinden_sonra_eski_revizyonla_Evet_stale_bag_ve_IBAN_durumu_yok()
    {
        // Uçtan uca, üretimdeki grafikle (BankServiceGraph): bağın müşterisini "IBAN hafızası" ile öneren soru IBAN talebinde
        // önerisiz kalır, revizyon bir artar. IBAN talebi müşteriyi silmez (silinmiş müşteri reddi bu "Evet"i durdurmaz): bayat
        // ekrandan eski revizyonla verilen "Evet" 409 stale alır; bağ yeniden öğrenilmez, IBAN durumu ve banka ödemesi yazılmaz.
        using var kit = new DecisionKit();
        var now = DateTimeOffset.UtcNow;
        var iban = BankHasherTests.TestIban();
        var hash = kit.Hasher.HashIban(iban)!;
        var customer = kit.AddCustomer();
        kit.AddBond(customer, hash, now.AddDays(-10));
        var tx = kit.AddTx(now.AddMinutes(-30), hash);
        (await kit.EvaluateAsync(tx)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: Since'ten yeni havale soru");
        var before = await kit.RowAsync(tx.Id);
        (before.ProposedWpfCustomerId, before.Layer).Should().Be(((Guid?)customer, PaymentMatchLayer.IbanMemory),
            "ön koşul: soru bağın müşterisini IBAN hafızasıyla önerir");
        var r = await Service(kit.Db).CreateAsync(kit.Hasher, kit.LicenseId, iban, BankSubjectRequestKind.Erasure,
            new DateOnly(2026, 10, 19), "admin", CancellationToken.None);
        await Service(kit.Db).VerifyAsync(r.Id, BankSubjectVerification.WetSignatureAndBankDocument, "admin", CancellationToken.None);
        await Service(kit.Db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var reply = await kit.ConfirmAsync(tx.Id, customer, before.DecisionRevision);

        reply.Kind.Should().Be(BankDecisionReplyKind.Stale, "bayat ekranın Evet'i silinen bağın kişisine banka ödemesi yazmaz");
        (await kit.Db.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == kit.LicenseId)).Should().Be(0,
            "bağ yeniden öğrenilmez");
        (await kit.Db.BankIbanStates.AsNoTracking().CountAsync(s => s.LicenseId == kit.LicenseId)).Should().Be(0,
            "IBAN durumu yazılmaz");
        (await kit.Db.Payments.AsNoTracking().AnyAsync(p => p.LicenseId == kit.LicenseId && p.Source == PaymentSource.Bank))
            .Should().BeFalse("banka ödemesi yazılmaz");
    }

    /// <summary>Üretimdeki karar grafiği (<see cref="BankServiceGraph"/>) ile soru kuran kit; lisans <c>enabled</c> tohumlanır
    /// (bayrak, <c>Since</c> üç gün önce, doğrulanmış bağlantı, geçerli üretilmiş banka anahtarı). Her işlem kendi bağlamında
    /// (<c>AdminUnmatchIbanProposalTests</c>'in kit'inin kopyası). Kimlikler, özetler ve kullanıcı adları üretilir.</summary>
    private sealed class DecisionKit : IDisposable
    {
        private static readonly BankActor OwnerAtPanel = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);

        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"bank-subject-graph-{Guid.NewGuid():N}";

        public DecisionKit()
        {
            Hasher = new BankHasher(Options.Create(Bank));
            Db = NewDb();
            var now = DateTimeOffset.UtcNow;
            Db.Licenses.Add(new License
            {
                Id = LicenseId, CustomerId = OwnerId, LicenseKey = $"bsg-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true, BankQuestionsSince = now.AddDays(-3),
            });
            Db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
            Db.SaveChanges();
        }

        public Guid LicenseId { get; } = Guid.NewGuid();
        public Guid OwnerId { get; } = Guid.NewGuid();

        /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
        public BankOptions Bank { get; } = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

        public BankHasher Hasher { get; }
        public LicenseDbContext Db { get; }

        public void Dispose() => Db.Dispose();

        private LicenseDbContext NewDb() =>
            new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(_name, _root).Options);

        public async Task<BankEvaluationOutcome> EvaluateAsync(BankTransaction tx)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank).Decisions.EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);
        }

        public async Task<BankDecisionReply> ConfirmAsync(Guid txId, Guid customer, int revision)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank).Decisions.ConfirmAsync(LicenseId, txId,
                new BankConfirmInput(customer, revision, Guid.NewGuid(), null, null, []), OwnerAtPanel, OwnerId,
                DataDestruction.AdminActor, CancellationToken.None);
        }

        public async Task<BankRevertReply> RevertAsync(Guid txId, int revision)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank).Decisions.RevertAsync(LicenseId, txId, BankRevertReason.NotCustomerPayment,
                revision, Guid.NewGuid(), OwnerAtPanel, DataDestruction.AdminActor, CancellationToken.None);
        }

        /// <summary>Onaylananlar listesi (sahip, panel).</summary>
        public async Task<IReadOnlyList<BankTransferItem>> ApprovedAsync()
        {
            await using var db = NewDb();
            return (await BankServiceGraph.Build(db, Bank).Reader.ListAsync(LicenseId, BankTransferReader.ApprovedState, null, 50,
                OwnerAtPanel, CancellationToken.None)).Items;
        }

        public Task<PaymentMatch> RowAsync(Guid txId) =>
            Db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId);

        public Guid AddCustomer()
        {
            var id = Guid.NewGuid();
            Db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = LicenseId, Platform = "youtube", Username = $"u_{Guid.NewGuid():N}",
                UpdatedAt = DateTimeOffset.UtcNow.AddDays(-40),
            });
            Db.SaveChanges();
            return id;
        }

        public BankTransaction AddTx(DateTimeOffset occurredAt, string hash, decimal amount = 100m)
        {
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
                BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
                OccurredAt = occurredAt, Description = "EFT GELEN", TransactionCode = "FT", FetchedAt = occurredAt,
                CounterpartyIbanHash = hash, CounterpartyIbanHashValid = true, CounterpartyIbanMasked = "TR.. **** 1234",
            };
            Db.BankTransactions.Add(tx);
            Db.SaveChanges();
            return tx;
        }

        public void AddBond(Guid customer, string hash, DateTimeOffset at)
        {
            Db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR..",
                LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = at, LastConfirmedAt = at,
            });
            Db.SaveChanges();
        }
    }

    [Fact]
    public async Task Silme_baska_ozetin_hareketinin_IBAN_onerisine_dokunmaz()
    {
        // (koruma) Kural yalnız talebin özetinden gelen hareketlerin satırlarına: başka IBAN'ın bağı ve ondan doğan öneri kalır,
        // satıra yazılmaz.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban(); var otherIban = BankHasherTests.TestIban();
        var stranger = Guid.NewGuid();
        var otherTx = Tx(lic, otherIban);
        db.BankTransactions.AddRange(Tx(lic, iban), otherTx);
        var row = Match(otherTx, proposed: stranger, evidence: "iban-memory", status: PaymentMatchStatus.Proposed);
        row.Layer = PaymentMatchLayer.IbanMemory;
        row.Confidence = PaymentMatcher.IbanConfidence;
        row.SupportedByIbanMemory = true;
        db.PaymentMatches.Add(row);
        db.CustomerIbanMemories.AddRange(Memory(lic, Guid.NewGuid(), iban), Memory(lic, stranger, otherIban));
        await db.SaveChangesAsync();
        var before = await db.PaymentMatches.AsNoTracking().SingleAsync();
        var r = await VerifiedErasureAsync(db, lic, iban);

        await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync()).Should().BeEquivalentTo(before);
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).WpfCustomerId.Should().Be(stranger);
        (await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == otherTx.Id)).Description.Should().NotBeNull();
    }

    [Fact]
    public async Task Ayni_anda_iki_silme_ikincisi_talebi_kapanmis_bulur_kaydi_ezmez()
    {
        // Çift tık / iki yönetici: ikinci silme talebi açık okuduysa kapanışı (sonuç, kapatan, sayılar) ezip ikinci imha kaydı
        // kümesini yazardı. ClosedAt jetondur: ikinci kayıt düşer, yeniden deneme talebi kapanmış bulur.
        var interceptor = new BeforeRequestSave();
        var (db, other) = SharedDb(interceptor);
        using var _ = db;
        var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        db.BankTransactions.Add(Tx(lic, iban));
        await db.SaveChangesAsync();
        var r = await VerifiedErasureAsync(db, lic, iban);
        db.ChangeTracker.Clear();
        interceptor.Before = async () =>
        {
            await using var first = other();
            await Service(first).EraseAsync(r.Id, "ilk", CancellationToken.None);
        };

        var second = () => Service(db).EraseAsync(r.Id, "ikinci", CancellationToken.None);

        await second.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankSubjectRequestService.ClosedMessage);
        await using var verify = other();
        var closed = await verify.BankSubjectRequests.AsNoTracking().SingleAsync();
        (closed.ClosedBy, closed.Resolution).Should().Be(("ilk", BankSubjectResolution.Erased));
        closed.Outcome.Should().StartWith("Silindi: 1 hareketin");
    }

    [Fact]
    public async Task Ayni_anda_kapatma_ikincisi_talebi_kapanmis_bulur()
    {
        var interceptor = new BeforeRequestSave();
        var (db, other) = SharedDb(interceptor);
        using var _ = db;
        var lic = SeedLicense(db);
        var r = await Service(db).CreateAsync(Hasher, lic, BankHasherTests.TestIban(), BankSubjectRequestKind.Access,
            new DateOnly(2026, 10, 19), "admin", CancellationToken.None);
        db.ChangeTracker.Clear();
        interceptor.Before = async () =>
        {
            await using var first = other();
            await Service(first).CloseAsync(r.Id, BankSubjectResolution.Withdrawn, "ilk", CancellationToken.None);
        };

        var second = () => Service(db).CloseAsync(r.Id, BankSubjectResolution.RejectedNotVerified, "ikinci", CancellationToken.None);

        await second.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankSubjectRequestService.ClosedMessage);
        await using var verify = other();
        (await verify.BankSubjectRequests.AsNoTracking().SingleAsync()).Should().Match<BankSubjectRequest>(x =>
            x.ClosedBy == "ilk" && x.Resolution == BankSubjectResolution.Withdrawn);
    }

    [Fact]
    public async Task Silme_yeniden_denemede_de_cakisirsa_yoneticiye_gosterilebilir_hata_doner()
    {
        // Repo kalıbı (BankConnectionTerminator, ObifinConnectionService): ikinci çakışma 500 değil, sayfanın gösterdiği mesaj.
        var conflict = new RequestSaveConflict();
        var (db, other) = SharedDb(conflict);
        using var _ = db;
        var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        db.BankTransactions.Add(Tx(lic, iban));
        await db.SaveChangesAsync();
        BankSubjectRequest r;
        await using (var setup = other()) r = await VerifiedErasureAsync(setup, lic, iban);

        var erase = () => Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        await erase.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankSubjectRequestService.EraseConflictMessage);
        conflict.Thrown.Should().Be(2, "bir kez yeniden denendi");
        db.ChangeTracker.Entries().Should().BeEmpty("izleyici boşaldı");
    }

    [Fact]
    public async Task Lisansin_acik_talepleri_kapatilir_ozet_bosalir_kapali_talebe_dokunulmaz()
    {
        // Bağlantı kaldırma, hizmet sonu yerel silmesi ve yayıncı silmesi bu yardımcıyı çağırır: veri yokken açık talep ve
        // özeti kalmasın.
        using var db = NewDb(); var lic = SeedLicense(db); var other = SeedLicense(db);
        var open = await Service(db).CreateAsync(Hasher, lic, BankHasherTests.TestIban(), BankSubjectRequestKind.Access,
            new DateOnly(2026, 10, 19), "admin", CancellationToken.None);
        var answered = await Service(db).CreateAsync(Hasher, lic, BankHasherTests.TestIban(), BankSubjectRequestKind.Access,
            new DateOnly(2026, 10, 19), "admin", CancellationToken.None);
        await Service(db).VerifyAsync(answered.Id, BankSubjectVerification.WetSignatureAndBankDocument, "admin", CancellationToken.None);
        await Service(db).CloseAsync(answered.Id, BankSubjectResolution.Answered, "admin", CancellationToken.None);
        var otherOpen = await Service(db).CreateAsync(Hasher, other, BankHasherTests.TestIban(), BankSubjectRequestKind.Access,
            new DateOnly(2026, 10, 19), "admin", CancellationToken.None);

        var closed = await BankSubjectRequestService.CloseOpenForLicensesAsync(db, [lic], "Lisansın banka verisi silindi.",
            DataDestruction.Triggers.ServiceEnd, DataDestruction.SystemActor, DateTimeOffset.UtcNow, CancellationToken.None);
        await db.SaveChangesAsync();

        closed.Should().Be(1);
        var o = await db.BankSubjectRequests.AsNoTracking().SingleAsync(x => x.Id == open.Id);
        (o.ClosedAt is not null, o.IbanHash, o.Outcome).Should().Be((true, (string?)null, "Lisansın banka verisi silindi."));
        o.Resolution.Should().Be(BankSubjectResolution.DataDeleted);
        (await db.BankSubjectRequests.AsNoTracking().SingleAsync(x => x.Id == answered.Id)).Should().Match<BankSubjectRequest>(x =>
            x.Resolution == BankSubjectResolution.Answered && x.Outcome == BankSubjectRequestService.OutcomeText(BankSubjectResolution.Answered));
        (await db.BankSubjectRequests.AsNoTracking().SingleAsync(x => x.Id == otherOpen.Id)).ClosedAt.Should().BeNull();
        // Özetin boşalması talep başına bir imha kaydı; tetikleyici çağıranın (kaldırma, hizmet sonu, yayıncı silmesi).
        var records = await db.DataDestructionRecords.AsNoTracking().Where(x => x.Target == BankSubjectRequestService.IbanHashTarget)
            .ToListAsync();
        records.Should().ContainSingle(x => x.RequestId == open.Id).Which.Should().BeEquivalentTo(new
        {
            LicenseId = (Guid?)lic, Action = DataDestruction.Actions.Nulled, RowCount = 1, Trigger = DataDestruction.Triggers.ServiceEnd,
            Actor = DataDestruction.SystemActor, Criterion = BankSubjectRequestService.ClosedCriterion(BankSubjectResolution.DataDeleted),
        });
        records.Should().ContainSingle(x => x.RequestId == answered.Id, "kapanmış talebin kaydı kendi kapanışından, ikincisi yok")
            .Which.Trigger.Should().Be(DataDestruction.Triggers.SubjectRequest);
        records.Should().NotContain(x => x.RequestId == otherOpen.Id);
    }

    [Fact]
    public async Task Kapatma_yalniz_kurala_uygun_kategoriyle_yapilir_sonuc_metni_kategoriden_gelir()
    {
        // KVKK m. 13/3, Silme Yönetmeliği md. 12/1-c: gerekçeli ret ayrı bir sonuç. Talep kaydına yanlış sonuç düşmesin:
        // doğrulanmamış erişim talebi "yanıtlandı", doğrulanmış talep "doğrulanamadı" kapanamaz; silme yalnız EraseAsync'te.
        using var db = NewDb(); var lic = SeedLicense(db);
        async Task<BankSubjectRequest> Open(BankSubjectRequestKind kind, bool verified)
        {
            var r = await Service(db).CreateAsync(Hasher, lic, BankHasherTests.TestIban(), kind, new DateOnly(2026, 10, 19), "admin",
                CancellationToken.None);
            if (verified)
                await Service(db).VerifyAsync(r.Id, BankSubjectVerification.WetSignatureAndBankDocument, "admin", CancellationToken.None);
            return r;
        }
        var unverifiedAccess = await Open(BankSubjectRequestKind.Access, verified: false);
        var verifiedAccess = await Open(BankSubjectRequestKind.Access, verified: true);
        var verifiedErasure = await Open(BankSubjectRequestKind.Erasure, verified: true);
        Func<Task> Close(BankSubjectRequest r, BankSubjectResolution resolution)
            => () => Service(db).CloseAsync(r.Id, resolution, "admin", CancellationToken.None);

        await Close(unverifiedAccess, BankSubjectResolution.Answered).Should().ThrowAsync<ObifinValidationException>()
            .WithMessage(BankSubjectRequestService.ResolutionNotAllowedMessage);
        await Close(verifiedErasure, BankSubjectResolution.Answered).Should().ThrowAsync<ObifinValidationException>();
        await Close(verifiedAccess, BankSubjectResolution.RejectedNotVerified).Should().ThrowAsync<ObifinValidationException>();
        await Close(verifiedErasure, BankSubjectResolution.Erased).Should().ThrowAsync<ObifinValidationException>();
        await Close(verifiedErasure, BankSubjectResolution.DataDeleted).Should().ThrowAsync<ObifinValidationException>();
        await Close(verifiedErasure, BankSubjectResolution.None).Should().ThrowAsync<ObifinValidationException>();

        await Close(unverifiedAccess, BankSubjectResolution.RejectedNotVerified)();
        await Close(verifiedAccess, BankSubjectResolution.Answered)();
        await Close(verifiedErasure, BankSubjectResolution.RejectedLegalGround)();

        var rows = await db.BankSubjectRequests.AsNoTracking().ToDictionaryAsync(r => r.Id);
        rows[unverifiedAccess.Id].Should().Match<BankSubjectRequest>(r => r.Resolution == BankSubjectResolution.RejectedNotVerified
            && r.Outcome == BankSubjectRequestService.OutcomeText(BankSubjectResolution.RejectedNotVerified)
            && r.ClosedAt != null && r.IbanHash == null);
        rows[verifiedAccess.Id].Resolution.Should().Be(BankSubjectResolution.Answered);
        rows[verifiedErasure.Id].Resolution.Should().Be(BankSubjectResolution.RejectedLegalGround);
        // Silme Yönetmeliği md. 7/1: kapanışta boşalan özet imha kaydına girer, talep başına bir satır; ölçüt sonucu taşır (geri
        // yüklenen açık talep aynı sonuçla yeniden kapatılır). Reddedilen kapatma denemeleri kayıt yazmadı.
        (await db.DataDestructionRecords.AsNoTracking().Select(x => new { x.RequestId, x.Target, x.Action, x.RowCount, x.Trigger,
                x.Criterion, x.Actor, x.LicenseId }).ToListAsync())
            .Should().BeEquivalentTo(new[]
            {
                (unverifiedAccess.Id, BankSubjectResolution.RejectedNotVerified),
                (verifiedAccess.Id, BankSubjectResolution.Answered),
                (verifiedErasure.Id, BankSubjectResolution.RejectedLegalGround),
            }.Select(e => new
            {
                RequestId = (Guid?)e.Item1, Target = BankSubjectRequestService.IbanHashTarget, Action = DataDestruction.Actions.Nulled,
                RowCount = 1, Trigger = DataDestruction.Triggers.SubjectRequest,
                Criterion = BankSubjectRequestService.ClosedCriterion(e.Item2), Actor = "admin", LicenseId = (Guid?)lic,
            }));
    }

    /// <summary>Kontrolcü kararı 26 (S4 planı Karar 9'un KVKK eşi), uçtan uca: geçici kopya (K) asıl kayda (W) birleşince bağ ve
    /// onu doğrulayan kararsız satır K'da kalır; talep satırları bağın ham kişisiyle (K) arar ve ikisini de boşaltır. Satır W'ye
    /// taşınsaydı talep onu bulmaz, W'yi gösteren kimlik ve doğrulama işareti kalırdı.</summary>
    [Fact]
    public async Task Gecici_kopya_birlesince_talep_kopyada_kalan_bagi_ve_dogrulama_satirini_bosaltir()
    {
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var w = Projection(db, lic, "tiktok", $"u-{Guid.NewGuid():N}");
        var k = Projection(db, lic, "tiktok", w.Username.ToUpperInvariant(), mergedInto: w.Id);
        k.CreatedByShopper = true;
        var tx = Tx(lic, iban);
        var row = Match(tx, actual: k.Id, status: PaymentMatchStatus.ConfirmedByHuman);
        row.IbanConfirmedAt = DateTimeOffset.UtcNow.AddDays(-2);
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(row);
        db.CustomerIbanMemories.Add(Memory(lic, k.Id, iban));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await new CustomerIdentityMerger(db).RepointReferencesAsync(lic, k.Id, w.Id, CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var r = await VerifiedErasureAsync(db, lic, iban);

        await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        (await db.CustomerIbanMemories.AsNoTracking().AnyAsync(m => m.LicenseId == lic)).Should().BeFalse("bağ silindi");
        var after = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == row.Id);
        (after.ActualWpfCustomerId, after.IbanConfirmedAt).Should().Be(((Guid?)null, (DateTimeOffset?)null),
            "bağı doğrulayan satır bağla birlikte kopyada kaldı: talep onu bağın kişisiyle bulur");
    }

    // ── S4 planı Görev 8: IBAN talebi IBAN durumunu siler (Karar 1 b), kararları bağın kişisiyle arar (Karar 10: kişinin öbür satırı,
    //    kopyanın asıl kaydı; geçici kopyadan geçen zincir sayılmaz), olayların kişi alanını boşaltır (Karar 7), banka satırının
    //    müşterisine dokunmaz ve sonuç metninde dekontu ve havale onayını ayrı sayar (Karar 12). Öğretmez işareti yok (Karar 11,
    //    sahip sorusu 8 = 1).

    [Fact]
    public async Task Silme_IBAN_durumu_satirini_siler_imha_kaydi_BankIbanStates()
    {
        using var db = NewDb(); var lic = SeedLicense(db); var otherLic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var hash = Hasher.HashIban(iban)!;
        db.BankTransactions.Add(Tx(lic, iban));
        BankIbanState State(Guid license, string ibanHash) => new()
        {
            Id = Guid.NewGuid(), LicenseId = license, IbanHash = ibanHash, Shared = true, Disputed = true,
            LastTransferAt = DateTimeOffset.UtcNow.AddDays(-3), UpdatedAt = DateTimeOffset.UtcNow.AddDays(-3),
        };
        var state = State(lic, hash);
        var otherIban = State(lic, Hasher.HashIban(BankHasherTests.TestIban())!);
        var otherLicense = State(otherLic, hash);
        db.BankIbanStates.AddRange(state, otherIban, otherLicense);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        result.IbanStates.Should().Be(1);
        (await db.BankIbanStates.AsNoTracking().Select(s => s.Id).ToListAsync()).Should().BeEquivalentTo(
            [otherIban.Id, otherLicense.Id], "yalnız bu lisansta bu özetin durum satırı silinir (Shared ve Disputed da gider)");
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.Target == BankSubjectScrub.IbanStateTarget).ToListAsync())
            .Should().ContainSingle().Which.Should().BeEquivalentTo(new
            {
                LicenseId = (Guid?)lic, Action = DataDestruction.Actions.Deleted, RowCount = 1,
                Trigger = DataDestruction.Triggers.SubjectRequest, Criterion = BankSubjectRequestService.EraseCriterion,
                RequestId = (Guid?)r.Id, Actor = "admin",
            });
        BankSubjectScrub.IbanStateTarget.Should().Be("BankIbanStates");
        (await db.BankSubjectRequests.AsNoTracking().SingleAsync(x => x.Id == r.Id)).Outcome.Should().Contain("1 IBAN durumu");
    }

    [Fact]
    public async Task Karar_kisinin_obur_satirinda_ve_kopyanin_asil_kaydinda_bulunur()
    {
        // Karar 10: kişi kümesi = bağın ham Id'si ∪ zincirin asıl kaydı ∪ asıl kaydın grubunun silinmemiş üyeleri. Bağ TT satırında,
        // karar aynı GroupId'li IG satırında; bağ olağan kopya K'de, karar asıl kayıt C'de: ikisinde de kararın müşterisi ve IBAN
        // doğrulama işareti gider. Satırlar yalnız bu özetin hareketlerinde: IG'nin başka IBAN'dan kararı kalır.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var group = $"G-{Guid.NewGuid():N}";
        var ig = Projection(db, lic, "instagram", $"u_{Guid.NewGuid():N}", group);
        var tt = Projection(db, lic, "tiktok", $"u_{Guid.NewGuid():N}", group);
        var c = Projection(db, lic, "tiktok", $"u_{Guid.NewGuid():N}");
        var k = Projection(db, lic, "tiktok", $"u_{Guid.NewGuid():N}", mergedInto: c.Id);
        db.CustomerIbanMemories.AddRange(Memory(lic, tt.Id, iban), Memory(lic, k.Id, iban));
        var igTx = Tx(lic, iban); var cTx = Tx(lic, iban); var elsewhere = Tx(lic, BankHasherTests.TestIban());
        db.BankTransactions.AddRange(igTx, cTx, elsewhere);
        var igRow = Match(igTx, actual: ig.Id, status: PaymentMatchStatus.ConfirmedByHuman);
        var cRow = Match(cTx, actual: c.Id, status: PaymentMatchStatus.ConfirmedByHuman);
        var elsewhereRow = Match(elsewhere, actual: ig.Id, status: PaymentMatchStatus.ConfirmedByHuman);
        foreach (var row in new[] { igRow, cRow, elsewhereRow }) row.IbanConfirmedAt = DateTimeOffset.UtcNow.AddDays(-2);
        db.PaymentMatches.AddRange(igRow, cRow, elsewhereRow);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var after = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        (after[igRow.Id].ActualWpfCustomerId, after[igRow.Id].IbanConfirmedAt).Should().Be(((Guid?)null, (DateTimeOffset?)null),
            "karar kişinin öbür satırında: bağın kişisiyle bulunur");
        (after[cRow.Id].ActualWpfCustomerId, after[cRow.Id].IbanConfirmedAt).Should().Be(((Guid?)null, (DateTimeOffset?)null),
            "karar olağan kopyanın asıl kaydında: bağın kişisiyle bulunur");
        after[elsewhereRow.Id].ActualWpfCustomerId.Should().Be(ig.Id, "talep yalnız bu özetin hareketlerini kapsar");
        result.Matches.Should().Be(2);
    }

    [Fact]
    public async Task Kisi_kumesi_gecici_kopyadan_gecen_zinciri_saymaz()
    {
        // (koruma) Karar 10'un sınırı (IbanBondPersons kuralı): bağ shopper'ın açtığı geçici kopyada (K → C). Zincir geçici kopyadan
        // geçer, asıl kayıt C ve grubu kümeye girmez: kanıtsız kişinin bağı C'nin kararını boşaltmaz. Bağ ve K'yi gösteren satır
        // yine silinir (ham Id).
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var group = $"G-{Guid.NewGuid():N}";
        var c = Projection(db, lic, "tiktok", $"u_{Guid.NewGuid():N}", group);
        var sibling = Projection(db, lic, "instagram", $"u_{Guid.NewGuid():N}", group);
        var k = Projection(db, lic, "tiktok", c.Username.ToUpperInvariant(), mergedInto: c.Id);
        k.CreatedByShopper = true;
        db.CustomerIbanMemories.Add(Memory(lic, k.Id, iban));
        var kTx = Tx(lic, iban); var cTx = Tx(lic, iban); var siblingTx = Tx(lic, iban);
        db.BankTransactions.AddRange(kTx, cTx, siblingTx);
        var kRow = Match(kTx, actual: k.Id, status: PaymentMatchStatus.ConfirmedByHuman);
        var cRow = Match(cTx, actual: c.Id, status: PaymentMatchStatus.ConfirmedByHuman);
        var siblingRow = Match(siblingTx, actual: sibling.Id, status: PaymentMatchStatus.ConfirmedByHuman);
        foreach (var row in new[] { kRow, cRow, siblingRow }) row.IbanConfirmedAt = DateTimeOffset.UtcNow.AddDays(-2);
        db.PaymentMatches.AddRange(kRow, cRow, siblingRow);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var r = await VerifiedErasureAsync(db, lic, iban);

        await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var after = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.Id);
        after[kRow.Id].ActualWpfCustomerId.Should().BeNull("bağın ham kişisinin kararı gider");
        (after[cRow.Id].ActualWpfCustomerId, after[cRow.Id].IbanConfirmedAt).Should().Be(((Guid?)c.Id, cRow.IbanConfirmedAt),
            "zincir geçici kopyadan geçer: asıl kaydın kararı kalır");
        after[siblingRow.Id].ActualWpfCustomerId.Should().Be(sibling.Id, "asıl kaydın grubu da kümeye girmez");
        (await db.CustomerIbanMemories.AsNoTracking().AnyAsync(m => m.LicenseId == lic)).Should().BeFalse("bağ silindi");
    }

    [Fact]
    public async Task Olaylarin_musterisi_ozetin_hareketlerinde_bosalir_baska_hareketin_olayi_kalir()
    {
        // Karar 7: olay silinmez, kişi alanı boşalır. Küme kopyalarla (birleştirici olayları taşımaz: birleşmeden önce yazılmış olay
        // kopyanın kimliğini taşır). Altı karar olayı türünde de. Kişinin başka IBAN'dan hareketinin olayı kalır. Bağ kaldırma olayı
        // (Reverted, kind=unlink) dekontun saklı müşterisini taşır, bağın kişisini değil: kalır (PR #580 kalıntısı).
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var c = Projection(db, lic, "tiktok", $"u_{Guid.NewGuid():N}");
        var copy = Projection(db, lic, "tiktok", $"u_{Guid.NewGuid():N}", mergedInto: c.Id);
        db.CustomerIbanMemories.Add(Memory(lic, c.Id, iban));
        var tx1 = Tx(lic, iban); var tx2 = Tx(lic, iban); var elsewhere = Tx(lic, BankHasherTests.TestIban());
        db.BankTransactions.AddRange(tx1, tx2, elsewhere);
        var receiptCustomer = Guid.NewGuid();
        var nulled = new[]
        {
            Event(lic, tx1.Id, BankDecisionActions.Evaluated, c.Id),
            Event(lic, tx1.Id, BankDecisionActions.Reevaluated, c.Id),
            Event(lic, tx1.Id, BankDecisionActions.Confirmed, copy.Id),
            Event(lic, tx2.Id, BankDecisionActions.Declined, c.Id),
            Event(lic, tx2.Id, BankDecisionActions.Reverted, copy.Id, """{"kind":"revert"}"""),
            Event(lic, tx2.Id, BankDecisionActions.ReceiptClosed, c.Id),
        };
        var otherTxEvent = Event(lic, elsewhere.Id, BankDecisionActions.Evaluated, c.Id);
        var unlink = Event(lic, tx2.Id, BankDecisionActions.Reverted, receiptCustomer, """{"kind":"unlink"}""");
        db.BankDecisionEvents.AddRange(nulled);
        db.BankDecisionEvents.AddRange(otherTxEvent, unlink);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var after = await db.BankDecisionEvents.AsNoTracking().ToDictionaryAsync(e => e.Id);
        after.Should().HaveCount(8, "olay silinmez");
        foreach (var e in nulled)
        {
            after[e.Id].WpfCustomerId.Should().BeNull($"{e.Action} olayının kişi alanı boşalır");
            after[e.Id].Should().BeEquivalentTo(e, o => o.Excluding(x => x.WpfCustomerId).Excluding(x => x.License),
                "eylem, an, hareket ve ölçüm alanları kalır");
        }
        after[otherTxEvent.Id].WpfCustomerId.Should().Be(c.Id, "kişinin başka IBAN'dan hareketinin olayı kalır");
        after[unlink.Id].WpfCustomerId.Should().Be(receiptCustomer, "bağ kaldırma olayı dekontun müşterisini taşır, bağın kişisini değil");
        result.DecisionEvents.Should().Be(6);
        (await db.DataDestructionRecords.AsNoTracking().Where(x => x.Target == BankSubjectScrub.DecisionEventCustomerTarget)
                .ToListAsync())
            .Should().ContainSingle().Which.Should().BeEquivalentTo(new
            {
                LicenseId = (Guid?)lic, Action = DataDestruction.Actions.Nulled, RowCount = 6,
                Trigger = DataDestruction.Triggers.SubjectRequest, Criterion = BankSubjectRequestService.EraseCriterion,
                RequestId = (Guid?)r.Id, Actor = "admin",
            });
    }

    [Fact]
    public async Task IBAN_talebi_hareketlerin_IBAN_ozeti_bayragina_dokunmaz()
    {
        // (koruma) Görev 8b uygulanmadı (sahip sorusu 8 = 1, Karar 11): talep hareketin özetini ve geçerlilik bayrağını değiştirmez.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var customer = Guid.NewGuid();
        var tx = Tx(lic, iban);
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(Match(tx, actual: customer, status: PaymentMatchStatus.ConfirmedByHuman));
        db.CustomerIbanMemories.Add(Memory(lic, customer, iban));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var r = await VerifiedErasureAsync(db, lic, iban);

        await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        var after = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id);
        (after.CounterpartyIbanHash, after.CounterpartyIbanHashValid).Should().Be((tx.CounterpartyIbanHash, true));
    }

    [Fact]
    public async Task Sonuc_metni_dekont_ve_havale_onayini_ayri_sayar_banka_odemesinin_musterisi_kalir()
    {
        // Karar 12: banka satırında ad ve dosya yok, "bağlı dekont kaydı" sayılmaz; havale onayı ayrı sayılır ve müşterisi kalır
        // (dekont kuralının eşi; sahip/avukat sorusu 5). Satırların kararının müşterisi kimlik kuralıyla gider.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var customer = Guid.NewGuid();
        db.CustomerIbanMemories.Add(Memory(lic, customer, iban));
        var receiptTx = Tx(lic, iban); var bankTx = Tx(lic, iban);
        db.BankTransactions.AddRange(receiptTx, bankTx);
        var receipt = PaymentOf(lic, PaymentSource.Receipt, customer);
        var bank = PaymentOf(lic, PaymentSource.Bank, customer);
        bank.BankTransactionId = bankTx.Id;
        db.Payments.AddRange(receipt, bank);
        var receiptRow = Match(receiptTx, actual: customer, status: PaymentMatchStatus.ConfirmedByHuman);
        receiptRow.PaymentId = receipt.Id;
        var bankRow = Match(bankTx, actual: customer, status: PaymentMatchStatus.ConfirmedByHuman);
        (bankRow.PaymentId, bankRow.Decision) = (bank.Id, PaymentMatchDecision.Approved);
        db.PaymentMatches.AddRange(receiptRow, bankRow);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        (result.LinkedReceipts, result.BankApprovals).Should().Be((1, 1));
        var outcome = (await db.BankSubjectRequests.AsNoTracking().SingleAsync(x => x.Id == r.Id)).Outcome;
        outcome.Should().Contain("1 bağlı dekont kaydı").And.Contain("1 havale onayı");
        var payments = await db.Payments.AsNoTracking().ToDictionaryAsync(p => p.Id);
        payments[bank.Id].WpfCustomerId.Should().Be(customer, "havale onayının müşterisi kalır");
        payments[receipt.Id].WpfCustomerId.Should().Be(customer, "dekont bu araçla silinmez");
        (await db.PaymentMatches.AsNoTracking().Where(m => m.LicenseId == lic).Select(m => m.ActualWpfCustomerId).ToListAsync())
            .Should().OnlyContain(a => a == null, "kararların müşterisi kimlik kuralıyla gider");
        BankSubjectRequestService.OtherCopiesNotice.Should().Contain("havale onayı");
    }

    [Fact]
    public async Task Onayli_satirin_musterisi_bosalinca_geri_alma_ve_Onaylananlar_calisir()
    {
        // (koruma, Karar 12) Uçtan uca: "Evet" banka ödemesi yazar; IBAN talebi onaylı satırın kararının müşterisini boşaltır, banka
        // ödemesinin müşterisi kalır. Onaylananlar havaleyi ödemesiyle listeler, geri alma çalışır.
        using var kit = new DecisionKit();
        var now = DateTimeOffset.UtcNow;
        var iban = BankHasherTests.TestIban();
        var hash = kit.Hasher.HashIban(iban)!;
        var customer = kit.AddCustomer();
        kit.AddBond(customer, hash, now.AddDays(-10));
        var tx = kit.AddTx(now.AddMinutes(-30), hash);
        (await kit.EvaluateAsync(tx)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: soru");
        var asked = await kit.RowAsync(tx.Id);
        (await kit.ConfirmAsync(tx.Id, customer, asked.DecisionRevision)).Kind.Should().Be(BankDecisionReplyKind.Ok);
        var payment = await kit.Db.Payments.AsNoTracking().SingleAsync(p => p.LicenseId == kit.LicenseId);
        (payment.Source, payment.WpfCustomerId).Should().Be((PaymentSource.Bank, (Guid?)customer), "ön koşul: banka ödemesi");
        var r = await Service(kit.Db).CreateAsync(kit.Hasher, kit.LicenseId, iban, BankSubjectRequestKind.Erasure,
            new DateOnly(2026, 10, 19), "admin", CancellationToken.None);
        await Service(kit.Db).VerifyAsync(r.Id, BankSubjectVerification.WetSignatureAndBankDocument, "admin", CancellationToken.None);
        await Service(kit.Db).EraseAsync(r.Id, "admin", CancellationToken.None);
        var row = await kit.RowAsync(tx.Id);
        (row.ActualWpfCustomerId, row.PaymentId).Should().Be(((Guid?)null, (Guid?)payment.Id),
            "ön koşul: kararın müşterisi boşaldı, ödeme bağı kaldı");
        (await kit.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id)).WpfCustomerId.Should().Be(customer,
            "banka ödemesinin müşterisi kalır");

        var approved = await kit.ApprovedAsync();
        var revert = await kit.RevertAsync(tx.Id, row.DecisionRevision);

        approved.Should().ContainSingle(i => i.Id == tx.Id).Which.PaymentId.Should().Be(payment.Id, "Onaylananlar havaleyi listeler");
        revert.Kind.Should().Be(BankDecisionReplyKind.Ok, "geri alma çalışır");
        (await kit.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id)).Status.Should().NotBe(PaymentStatus.Approved,
            "banka ödemesi geri alındı");
    }

    [Fact]
    public async Task TL_disi_havale_IBAN_talebine_girer()
    {
        // (koruma) IBAN talebinde para birimi süzgeci yok (Karar 8, sorgu 5): TL dışı havalenin metni, kararının müşterisi ve bağı da
        // silinir.
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        var customer = Guid.NewGuid();
        var usd = Tx(lic, iban);
        usd.Currency = "USD";
        db.BankTransactions.Add(usd);
        var row = Match(usd, actual: customer, status: PaymentMatchStatus.ConfirmedByHuman);
        db.PaymentMatches.Add(row);
        db.CustomerIbanMemories.Add(Memory(lic, customer, iban));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var r = await VerifiedErasureAsync(db, lic, iban);

        var result = await Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        (result.Transactions, result.IbanMemories, result.Matches).Should().Be((1, 1, 1));
        (await db.BankTransactions.AsNoTracking().SingleAsync()).Description.Should().BeNull();
        (await db.PaymentMatches.AsNoTracking().SingleAsync()).ActualWpfCustomerId.Should().BeNull();
    }

    [Fact]
    public async Task Erisim_talebiyle_silme_yapilmaz()
    {
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        db.BankTransactions.Add(Tx(lic, iban));
        await db.SaveChangesAsync();
        var r = await Service(db).CreateAsync(Hasher, lic, iban, BankSubjectRequestKind.Access, new DateOnly(2026, 10, 19), "admin",
            CancellationToken.None);
        await Service(db).VerifyAsync(r.Id, BankSubjectVerification.WetSignatureAndBankDocument, "admin", CancellationToken.None);

        var erase = () => Service(db).EraseAsync(r.Id, "admin", CancellationToken.None);

        await erase.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankSubjectRequestService.WrongKindMessage);
        (await db.BankTransactions.AsNoTracking().SingleAsync()).Description.Should().NotBeNull("silme yapılmadı");
        (await db.BankSubjectRequests.AsNoTracking().SingleAsync()).ClosedAt.Should().BeNull();
    }

    [Fact]
    public async Task Silme_talebinde_disa_aktarim_yapilmaz()
    {
        // KVKK m. 4/2-ç: başvuran yalnız silme istedi. Silmeden önce alınan CSV sistem dışında imha kaydına girmeyen bir kopya
        // bırakırdı; kopya isteyen başvurana ayrı bir erişim talebi açılır. Yönetici veriyi sayfada görür (FindAsync).
        using var db = NewDb(); var lic = SeedLicense(db);
        var iban = BankHasherTests.TestIban();
        db.BankTransactions.Add(Tx(lic, iban));
        await db.SaveChangesAsync();
        var r = await VerifiedErasureAsync(db, lic, iban);

        var export = () => Service(db).ExportAsync(r.Id, CancellationToken.None);

        await export.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankSubjectRequestService.ExportWrongKindMessage);
        (await Service(db).FindAsync(r.Id, CancellationToken.None))!.Transactions.Should().ContainSingle("arama yine çalışır");
    }

    [Theory]
    [InlineData("=1+1")]
    [InlineData("+1")]
    [InlineData("-1")]
    [InlineData("@SUM(A1)")]
    [InlineData("\t=1+1")]
    [InlineData("\r=1+1")]
    public void Formul_sayilabilecek_hucre_kesme_isaretiyle_baslar(string description)
    {
        // OWASP CSV injection: '=', '+', '-', '@', sekme ve satır başı ile başlayan hücre formül sayılabilir.
        var request = new BankSubjectRequest { Id = Guid.NewGuid(), IbanMasked = "TR12…345" };
        var row = new BankSubjectRequestService.TransactionRow(Guid.NewGuid(), DateTimeOffset.UtcNow, 1m, "TL", "qnb", "TR12…345",
            description, null, null, null, null, false);

        var csv = Encoding.UTF8.GetString(BankSubjectRequestService.ToCsv(new BankSubjectRequestService.Lookup(request, [row], 0)));

        csv.Should().Contain("\"'" + description + "\"");
    }
}
