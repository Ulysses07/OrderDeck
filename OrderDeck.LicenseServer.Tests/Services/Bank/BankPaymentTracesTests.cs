using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Dekontun müşterisi ve çift ödeme izleri (<see cref="BankPaymentTraces"/>; spec 2026-10-10 §5.1 koşul 6, §4.4; S3a planı
/// Görev 5, Karar 13) ve satış senkronu hazırlığı (<see cref="SalesModeGate.AutoApproveReadyAsync"/>; §5-5). İzler kişinin
/// bütün asıl kayıtlarında aranır: dekont kişinin öbür satırına yazılmış olabilir. Müşterisi bilinmeyen dekont (saklı Id
/// boş ya da geçici kopyadan kanıtsız geçen zincir) (a) ve (b)'de herkese izdir, (c)'de sayılmaz. Pencere
/// <see cref="PaymentMatchReconciler.CandidateWindow"/>'dur, sınır dahil. InMemory; aynı sorgular gerçek SQL Server'da
/// <see cref="BankPaymentTracesRelationalTests"/>'te.
/// </summary>
public sealed class BankPaymentTracesTests
{
    private const decimal Amount = 380m;

    /// <summary>Testte satış senkronunun alt sürümü; etkinleştirmeler bunu ya da bir altını bildirir.</summary>
    private const string MinVersion = "0.9.11";

    private static readonly TimeSpan Window = PaymentMatchReconciler.CandidateWindow;

    private static LicenseDbContext NewDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase($"bank-traces-{Guid.NewGuid():N}").Options);

    private static BankPaymentTraces Traces(LicenseDbContext db) => new(db);

    /// <summary>
    /// Bekleyen dekont (a): kişinin TT satırında, müşterisi bilinmeyen ve pencerenin iki sınırındaki dekont izdir; başka
    /// kişinin dekontu, başka lisansın müşterisiz dekontu (lisans yalıtımı: bu lisansta olsa herkese iz olurdu) ve pencerenin
    /// bir dakika dışı iz değildir. Adaylar <see cref="ReceiptCandidate"/> olarak, ödeme anı sırasıyla döner. Öneri yoksa
    /// (kişi null) yalnız müşterisi bilinmeyen dekont izdir.
    /// </summary>
    [Fact]
    public async Task Bekleyen_dekont_kisinin_obur_satirinda_ya_da_musterisiz_izdir_baska_kisininki_degil()
    {
        using var db = NewDb();
        var s = SeedPeople(db);
        AddPayment(db, s.LicenseId, s.Other, PaymentStatus.Pending, Amount, s.OccurredAt);
        AddPayment(db, s.LicenseId, s.Ig, PaymentStatus.Pending, Amount, s.OccurredAt + Window + TimeSpan.FromMinutes(1));
        AddPayment(db, s.LicenseId, s.Ig, PaymentStatus.Pending, Amount, s.OccurredAt - Window - TimeSpan.FromMinutes(1));
        var otherLicense = Guid.NewGuid();
        AddPayment(db, otherLicense, null, PaymentStatus.Pending, Amount, s.OccurredAt);

        var none = await Traces(db).ForTransferAsync(s.LicenseId, s.Person, Amount, s.OccurredAt, CancellationToken.None);

        (none.PendingReceipt, none.UnlinkedApprovedPayment).Should().Be((false, false),
            "başka kişinin dekontu, başka lisansın dekontu ve pencerenin bir dakika dışı iz değil");
        none.Receipts.Should().BeEmpty();

        var onTt = AddPayment(db, s.LicenseId, s.Tt, PaymentStatus.Pending, Amount, s.OccurredAt.AddHours(1));
        var unknown = AddPayment(db, s.LicenseId, null, PaymentStatus.Pending, Amount, s.OccurredAt.AddHours(-1));
        var lastIn = AddPayment(db, s.LicenseId, s.Ig, PaymentStatus.Pending, Amount, s.OccurredAt + Window);
        var firstIn = AddPayment(db, s.LicenseId, s.Ig, PaymentStatus.Pending, Amount, s.OccurredAt - Window);

        var traces = await Traces(db).ForTransferAsync(s.LicenseId, s.Person, Amount, s.OccurredAt, CancellationToken.None);

        (traces.PendingReceipt, traces.UnlinkedApprovedPayment).Should().Be((true, false));
        traces.Receipts.Should().Equal(
            Candidate(firstIn, s.Ig), Candidate(unknown, null), Candidate(onTt, s.Tt), Candidate(lastIn, s.Ig));

        var unproposed = await Traces(db).ForTransferAsync(s.LicenseId, null, Amount, s.OccurredAt, CancellationToken.None);

        (unproposed.PendingReceipt, unproposed.UnlinkedApprovedPayment).Should().Be((true, false));
        unproposed.Receipts.Should().Equal(Candidate(unknown, null));
    }

    /// <summary>
    /// Bağsız onaylı ödeme (b): hareketine alanla (<see cref="Payment.BankTransactionId"/>) ya da eşleşme satırıyla
    /// (<see cref="PaymentMatch.PaymentId"/>) bağlanmış, reddedilmiş ya da tutarı farklı ödeme ve başka lisansın müşterisiz
    /// bağsız onaylı ödemesi (lisans yalıtımı) iz değil. Kişinin IG satırındaki bağsız onaylı ödeme izdir ve aday olarak döner.
    /// </summary>
    [Fact]
    public async Task Harekete_bagli_reddedilmis_ya_da_tutari_farkli_odeme_iz_degil()
    {
        using var db = NewDb();
        var s = SeedPeople(db);
        AddPayment(db, s.LicenseId, s.Tt, PaymentStatus.Approved, Amount, s.OccurredAt.AddHours(1),
            bankTransactionId: Guid.NewGuid());
        var matched = AddPayment(db, s.LicenseId, s.Tt, PaymentStatus.Approved, Amount, s.OccurredAt.AddHours(2));
        LinkToTransaction(db, s.LicenseId, matched.Id, s.OccurredAt);
        AddPayment(db, s.LicenseId, s.Tt, PaymentStatus.Rejected, Amount, s.OccurredAt.AddHours(3));
        AddPayment(db, s.LicenseId, s.Tt, PaymentStatus.Approved, Amount + 1m, s.OccurredAt.AddHours(4));
        AddPayment(db, s.LicenseId, s.Tt, PaymentStatus.Pending, Amount - 1m, s.OccurredAt.AddHours(5));
        AddPayment(db, Guid.NewGuid(), null, PaymentStatus.Approved, Amount, s.OccurredAt.AddHours(6));

        var none = await Traces(db).ForTransferAsync(s.LicenseId, s.Person, Amount, s.OccurredAt, CancellationToken.None);

        (none.PendingReceipt, none.UnlinkedApprovedPayment).Should().Be((false, false));
        none.Receipts.Should().BeEmpty();

        var unlinked = AddPayment(db, s.LicenseId, s.Ig, PaymentStatus.Approved, Amount, s.OccurredAt.AddHours(-1));

        var traces = await Traces(db).ForTransferAsync(s.LicenseId, s.Person, Amount, s.OccurredAt, CancellationToken.None);

        (traces.PendingReceipt, traces.UnlinkedApprovedPayment).Should().Be((false, true));
        traces.Receipts.Should().Equal(Candidate(unlinked, s.Ig));
    }

    /// <summary>
    /// (koruma) Banka havalesi onayı S3b planı Karar 22 ve 11 b: silinen müşterinin "Evet"le onaylanmış banka satırı (Source = Bank,
    /// <see cref="PaymentApprovalSource.BankHuman"/>; KVKK silmesinin 2. adımı müşterisini boşalttı, ShopperId kaldı) müşterisi
    /// bilinmeyen ödemedir, ama hareketi taşır (<see cref="Payment.BankTransactionId"/>): (b) izi değildir, "Evet" sayfasının
    /// adayı da değildir, hareketi 180. günde silindikten sonra da (alan FK'sız kalır; okuyucuya süzgeç eklenmedi). Dekont
    /// onayının Aynı/Ayrı araması (<see cref="BankPaymentTraces.BankApprovedLikeAsync"/>) onu yalnız kişisi çözülemeyen dekonta
    /// döner; kişisi çözülen dekontta müşterisi bilinmeyen banka ödemesi aday değildir.
    /// </summary>
    [Fact]
    public async Task Silinmis_musterinin_banka_onayi_b_izi_ve_Evet_adayi_degil_Ayni_Ayri_adayi()
    {
        using var db = NewDb();
        var s = SeedPeople(db);
        var shopper = AddShopper(db, TestPhone.NewE164(), verified: true);
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000),
            ObifinAccountId = 1, BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = Amount,
            Currency = "TL", OccurredAt = s.OccurredAt, FetchedAt = s.OccurredAt,
        };
        db.BankTransactions.Add(tx);
        db.SaveChanges();
        var bank = AddPayment(db, s.LicenseId, null, PaymentStatus.Approved, Amount, s.OccurredAt, shopper,
            bankTransactionId: tx.Id);
        bank.Source = PaymentSource.Bank;
        bank.ApprovalSource = PaymentApprovalSource.BankHuman;
        bank.ReferansNo = $"bank:{tx.Id:N}:1";
        db.PaymentMatches.Add(new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.ConfirmedByHuman,
            Decision = PaymentMatchDecision.Approved, PaymentId = bank.Id, DecidedAt = s.OccurredAt, CreatedAt = s.OccurredAt,
            UpdatedAt = s.OccurredAt,
        });
        db.SaveChanges();

        await AssertNotTraceAsync("hareket dururken");

        db.BankTransactions.Remove(tx);
        db.PaymentMatches.RemoveRange(db.PaymentMatches.Where(m => m.BankTransactionId == tx.Id));
        db.SaveChanges();
        db.ChangeTracker.Clear();
        (await db.Payments.AsNoTracking().SingleAsync(p => p.Id == bank.Id)).BankTransactionId.Should().Be(tx.Id,
            "ödemenin hareket bağı FK'sızdır: hareket silinse de kalır");

        await AssertNotTraceAsync("hareket silindikten sonra");

        var receiptPaidAt = s.OccurredAt.AddHours(2);
        var excluded = Guid.NewGuid();
        (await Traces(db).BankApprovedLikeAsync(s.LicenseId, s.Person, Amount, receiptPaidAt, excluded, CancellationToken.None))
            .Should().BeEmpty("dekontun kişisi çözüldü: müşterisi bilinmeyen banka ödemesi aday değil");
        (await Traces(db).BankApprovedLikeAsync(s.LicenseId, null, Amount, receiptPaidAt, excluded, CancellationToken.None))
            .Should().Equal(new BankApprovedCandidate(bank.Id, Amount, s.OccurredAt, PaymentApprovalSource.BankHuman));

        async Task AssertNotTraceAsync(string because)
        {
            foreach (var person in new PersonRef?[] { s.Person, null })
            {
                var traces = await Traces(db).ForTransferAsync(s.LicenseId, person, Amount, s.OccurredAt, CancellationToken.None);
                (traces.PendingReceipt, traces.UnlinkedApprovedPayment).Should().Be((false, false),
                    "banka satırı hareketi taşır, (b) izi değil ({0})", because);
                traces.Receipts.Should().BeEmpty("\"Evet\" sayfasının adayı değil ({0})", because);
            }
        }
    }

    /// <summary>
    /// Saklı Id kanıt kuralıyla çözülür (Karar 13; <c>ShopperCustomerResolver.ResolveLinkAsync</c>): birleştirilmiş geçici
    /// kopyadan (Kp → P) geçen zincir yalnız dekontun shopper'ının doğrulanmış telefonu P'yi kanıtlıyorsa P'dir; başka telefon,
    /// doğrulanmamış telefon ya da shopper'sız dekont bilinmeyendir (null). Geçici olmayan kopya (K → P) kanıtsız P'ye çözülür,
    /// boş saklı Id bilinmeyendir. Bilinmeyen dekont başka kişinin havalesine de izdir; kanıtlı dekont yalnız P'nin.
    /// </summary>
    [Fact]
    public async Task Gecici_kopyadan_kanitsiz_gecen_dekontun_musterisi_bilinmeyendir()
    {
        using var db = NewDb();
        var s = SeedPeople(db);
        var phone = TestPhone.NewE164();
        var p = AddCustomer(db, s.LicenseId, "youtube", group: null, phone: phone);
        var kp = AddCustomer(db, s.LicenseId, "youtube", group: null, mergedInto: p, provisional: true);
        var k = AddCustomer(db, s.LicenseId, "tiktok", group: null, mergedInto: p);
        var stranger = AddShopper(db, TestPhone.NewE164(), verified: true);
        var unverified = AddShopper(db, phone, verified: false);
        var prover = AddShopper(db, phone, verified: true);
        db.SaveChanges();
        var otherPhone = AddPayment(db, s.LicenseId, kp, PaymentStatus.Pending, Amount, s.OccurredAt.AddHours(1), stranger);
        var notVerified = AddPayment(db, s.LicenseId, kp, PaymentStatus.Pending, Amount, s.OccurredAt.AddHours(2), unverified);
        var noShopper = AddPayment(db, s.LicenseId, kp, PaymentStatus.Pending, Amount, s.OccurredAt.AddHours(3));
        var proven = AddPayment(db, s.LicenseId, kp, PaymentStatus.Pending, Amount, s.OccurredAt.AddHours(4), prover);
        var viaCopy = AddPayment(db, s.LicenseId, k, PaymentStatus.Pending, Amount, s.OccurredAt.AddHours(5));
        var empty = AddPayment(db, s.LicenseId, null, PaymentStatus.Pending, Amount, s.OccurredAt.AddHours(6));

        var customers = await Traces(db).CustomersOfAsync(
            s.LicenseId, [otherPhone, notVerified, noShopper, proven, viaCopy, empty], CancellationToken.None);

        customers.Should().BeEquivalentTo(new Dictionary<Guid, Guid?>
        {
            [otherPhone.Id] = null, [notVerified.Id] = null, [noShopper.Id] = null,
            [proven.Id] = p, [viaCopy.Id] = p, [empty.Id] = null,
        });

        var ofP = new PersonRef(PaymentPersonKey.ForCanonical(p, null), new HashSet<Guid> { p });
        (await Traces(db).ForTransferAsync(s.LicenseId, ofP, Amount, s.OccurredAt, CancellationToken.None)).Receipts
            .Should().Equal(Candidate(otherPhone, null), Candidate(notVerified, null), Candidate(noShopper, null),
                Candidate(proven, p), Candidate(viaCopy, p), Candidate(empty, null));
        (await Traces(db).ForTransferAsync(s.LicenseId, s.Person, Amount, s.OccurredAt, CancellationToken.None)).Receipts
            .Should().Equal(Candidate(otherPhone, null), Candidate(notVerified, null), Candidate(noShopper, null),
                Candidate(empty, null));
    }

    /// <summary>
    /// Yayın başından beri tahsissiz onaylı ödeme (c): onay anı yayının başlangıcında ya da sonrasında, müşterisi kişinin bir
    /// kaydı (saklı Id kayıtta ya da geçici olmayan kopyasında kalmış olabilir) ve geri alınmamış tahsisi yok. Önce onaylanan,
    /// müşterisi bilinmeyen (boş ya da geçici kopyadan kanıtsız), geri alınmamış tahsisi olan, başka kişinin, onaylı olmayan
    /// (onay anı dolu olsa da: onayı geri alınmış ödeme; tasarım §11.2'de banka ödemesi <c>Rejected</c>'a, "Evet"le onaylanmış
    /// dekont <c>Pending</c>'e döner, onay anının boşaldığı yazılı değil) ve başka lisansın (kişinin kaydının Id'sini taşısa
    /// da; lisans yalıtımı) ödemesi sayılmaz; tahsisi geri alınmış ödeme sayılır. Sonuç onay anı sırasıyla.
    /// </summary>
    [Fact]
    public async Task Yayin_basindan_beri_tahsissiz_onayli_odeme_kisinin_kaydinda_sayilir()
    {
        using var db = NewDb();
        var s = SeedPeople(db);
        var since = DateTimeOffset.UtcNow.AddHours(-6);
        var copy = AddCustomer(db, s.LicenseId, "instagram", group: null, mergedInto: s.Ig);
        var provisional = AddCustomer(db, s.LicenseId, "tiktok", group: null, mergedInto: s.Tt, provisional: true);
        var stranger = AddShopper(db, TestPhone.NewE164(), verified: true);
        db.SaveChanges();
        var counted = Approved(db, s.LicenseId, s.Tt, since.AddHours(1));
        var atStart = Approved(db, s.LicenseId, s.Ig, since);
        var viaCopy = Approved(db, s.LicenseId, copy, since.AddHours(2));
        var reversed = Approved(db, s.LicenseId, s.Tt, since.AddHours(3));
        Allocate(db, s.LicenseId, reversed, reversedAt: since.AddHours(4));
        Approved(db, s.LicenseId, s.Tt, since.AddMinutes(-1));
        Approved(db, s.LicenseId, null, since.AddHours(1));
        Approved(db, s.LicenseId, provisional, since.AddHours(1), stranger);
        Allocate(db, s.LicenseId, Approved(db, s.LicenseId, s.Ig, since.AddHours(1)), reversedAt: null);
        Approved(db, s.LicenseId, s.Other, since.AddHours(1));
        AddPayment(db, s.LicenseId, s.Tt, PaymentStatus.Pending, Amount, since.AddHours(1));
        AddPayment(db, s.LicenseId, s.Tt, PaymentStatus.Rejected, Amount, since.AddHours(1));
        AddPayment(db, s.LicenseId, s.Tt, PaymentStatus.Rejected, Amount, since.AddHours(1),
            approvedAt: since.AddHours(1));
        AddPayment(db, s.LicenseId, s.Ig, PaymentStatus.Pending, Amount, since.AddHours(1),
            approvedAt: since.AddHours(1));
        Approved(db, Guid.NewGuid(), s.Tt, since.AddHours(1));

        var ids = await Traces(db).UnallocatedApprovedAsync(s.LicenseId, s.Person, since, CancellationToken.None);

        ids.Should().Equal(atStart.Id, counted.Id, viaCopy.Id, reversed.Id);
    }

    /// <summary>
    /// Satış senkronu hazırlığı (§5-5): mod On ve <see cref="SalesModeGate"/>'in 1. ve 2. maddesi. Mod Off, alt sürümün
    /// altında son 14 günde görülmüş etkinleştirme, <c>featureLevel</c> 2 kopya, tanımsız alt sınır ve olmayan lisans hazır
    /// değil. 3-6. maddeler hazırlığa girmez: kargo ayarı yok ve eski sürüm izi yeniyken de hazır.
    /// </summary>
    [Fact]
    public async Task Satis_senkronu_hazirligi_mod_On_ve_ilk_iki_madde()
    {
        using var db = NewDb();
        var now = DateTimeOffset.UtcNow;
        var options = new SalesSyncOptions { MinClientVersion = MinVersion };
        var off = AddSalesLicense(db, SalesSyncMode.Off, now, MinVersion, featureLevel: 3);
        var oldClient = AddSalesLicense(db, SalesSyncMode.On, now, "0.9.10", featureLevel: 3);
        var lowLevel = AddSalesLicense(db, SalesSyncMode.On, now, MinVersion, featureLevel: 2);
        var ready = AddSalesLicense(db, SalesSyncMode.On, now, MinVersion, featureLevel: 3);
        db.SalesLegacyTraces.Add(new SalesLegacyTrace { LicenseId = ready, LastLegacySalesPushAt = now.AddDays(-1) });
        await db.SaveChangesAsync();

        (await SalesModeGate.AutoApproveReadyAsync(db, off, options, now, CancellationToken.None))
            .Should().BeFalse("mod Off");
        (await SalesModeGate.AutoApproveReadyAsync(db, oldClient, options, now, CancellationToken.None))
            .Should().BeFalse("1. madde: son 14 günde görülmüş etkinleştirme alt sürümün altında");
        (await SalesModeGate.AutoApproveReadyAsync(db, lowLevel, options, now, CancellationToken.None))
            .Should().BeFalse("2. madde: featureLevel 2 kopya");
        (await SalesModeGate.AutoApproveReadyAsync(db, ready, options, now, CancellationToken.None))
            .Should().BeTrue("mod On ve ilk iki madde tutuyor; 3-6. maddeler hazırlığa girmez");
        (await SalesModeGate.AutoApproveReadyAsync(db, ready, new SalesSyncOptions(), now, CancellationToken.None))
            .Should().BeFalse("alt sınır tanımsızsa 1. madde tutmaz");
        (await SalesModeGate.AutoApproveReadyAsync(db, Guid.NewGuid(), options, now, CancellationToken.None))
            .Should().BeFalse("lisans yok");
    }

    // ── Tohum ─────────────────────────────────────────────────────────────────

    /// <summary>İki satırlı kişi (IG ve TT aynı üretilmiş <c>GroupId</c>'de), başka bir kişinin satırı ve havalenin
    /// anı.</summary>
    private sealed record Seed(Guid LicenseId, Guid Ig, Guid Tt, Guid Other, PersonRef Person, DateTimeOffset OccurredAt);

    private static Seed SeedPeople(LicenseDbContext db)
    {
        var licenseId = Guid.NewGuid();
        var group = $"G-{Guid.NewGuid():N}";
        var ig = AddCustomer(db, licenseId, "instagram", group);
        var tt = AddCustomer(db, licenseId, "tiktok", group);
        var other = AddCustomer(db, licenseId, "instagram", group: null);
        db.SaveChanges();
        var person = new PersonRef(PaymentPersonKey.ForCanonical(ig, group), new HashSet<Guid> { ig, tt });
        return new Seed(licenseId, ig, tt, other, person, DateTimeOffset.UtcNow.AddHours(-1));
    }

    /// <summary>Müşteri satırı (kaydetmez); kullanıcı adı üretilir. <paramref name="mergedInto"/> doluysa kopya,
    /// <paramref name="provisional"/> ise shopper'ın açtığı geçici kopya.</summary>
    private static Guid AddCustomer(LicenseDbContext db, Guid licenseId, string platform, string? group,
        Guid? mergedInto = null, bool provisional = false, string? phone = null)
    {
        var customer = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Platform = platform, Username = $"u_{Guid.NewGuid():N}",
            GroupId = group, MergedIntoId = mergedInto, CreatedByShopper = provisional, Phone = phone,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.WpfCustomerProjections.Add(customer);
        return customer.Id;
    }

    /// <summary>Shopper (kaydetmez); telefon üretilir ya da verilir, doğrulanmışsa doğrulama anı dolu.</summary>
    private static Guid AddShopper(LicenseDbContext db, string phone, bool verified)
    {
        var id = Guid.NewGuid();
        db.Shoppers.Add(new Shopper
        {
            Id = id, Phone = phone, PhoneVerifiedAt = verified ? DateTimeOffset.UtcNow.AddDays(-1) : null,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });
        return id;
    }

    /// <summary>Ödeme (kaydeder). Onay anı verilirse durumdan bağımsız yazılır (onayı geri alınmış ödeme), verilmezse yalnız
    /// onaylı ödemede şimdi.</summary>
    private static Payment AddPayment(LicenseDbContext db, Guid licenseId, Guid? customer, PaymentStatus status,
        decimal amount, DateTimeOffset paidAt, Guid? shopperId = null, Guid? bankTransactionId = null,
        DateTimeOffset? approvedAt = null)
    {
        var now = DateTimeOffset.UtcNow;
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, WpfCustomerId = customer, ShopperId = shopperId, Amount = amount,
            PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}", Status = status,
            ApprovedAt = approvedAt ?? (status == PaymentStatus.Approved ? now : null),
            BankTransactionId = bankTransactionId, CreatedAt = now, UpdatedAt = now,
        };
        db.Payments.Add(payment);
        db.SaveChanges();
        return payment;
    }

    /// <summary>Onaylı ödeme; tutar havalenin tutarından farklı (yalnız (c) için).</summary>
    private static Payment Approved(LicenseDbContext db, Guid licenseId, Guid? customer, DateTimeOffset approvedAt,
        Guid? shopperId = null)
        => AddPayment(db, licenseId, customer, PaymentStatus.Approved, 500m, approvedAt, shopperId, approvedAt: approvedAt);

    /// <summary>Ödemenin bir beklentiye tahsisi (üretimde <c>PaymentAllocationWriter</c> yazar; burada tohumlanır).</summary>
    private static void Allocate(LicenseDbContext db, Guid licenseId, Payment payment, DateTimeOffset? reversedAt)
    {
        db.PaymentExpectationAllocations.Add(new PaymentExpectationAllocation
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, PaymentId = payment.Id, ExpectationId = Guid.NewGuid(),
            Kind = PaymentAllocationKind.Payment, Amount = payment.Amount, CreatedAt = payment.ApprovedAt!.Value,
            ReversedAt = reversedAt,
        });
        db.SaveChanges();
    }

    /// <summary>Ödemeyi bir hareketin eşleşme satırına bağlar (dekont bağı).</summary>
    private static void LinkToTransaction(LicenseDbContext db, Guid licenseId, Guid paymentId, DateTimeOffset occurredAt)
    {
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000),
            ObifinAccountId = 1, BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = Amount,
            Currency = "TL", OccurredAt = occurredAt, FetchedAt = occurredAt,
        };
        db.BankTransactions.Add(tx);
        db.PaymentMatches.Add(new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.ConfirmedByHuman,
            PaymentId = paymentId, DecidedAt = occurredAt, CreatedAt = occurredAt, UpdatedAt = occurredAt,
        });
        db.SaveChanges();
    }

    /// <summary>Satış senkronu lisansı (kaydetmez): son 14 günde görülmüş bir etkinleştirme (<paramref name="appVersion"/>)
    /// ve bir kopya (protokol 2, geri doldurma ve ödeme geçmişi tamam, parmak izi çakışması yok).</summary>
    private static Guid AddSalesLicense(LicenseDbContext db, SalesSyncMode mode, DateTimeOffset now, string appVersion,
        byte featureLevel)
    {
        var id = Guid.NewGuid();
        db.Licenses.Add(new License
        {
            Id = id, CustomerId = Guid.NewGuid(), LicenseKey = $"bt-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = now.AddDays(-60), ExpiresAt = now.AddDays(30), SalesSyncMode = mode,
        });
        db.Activations.Add(new Activation
        {
            Id = Guid.NewGuid(), LicenseId = id, HardwareFingerprint = $"hw-{Guid.NewGuid():N}",
            ActivatedAt = now.AddDays(-60), LastSeenAt = now.AddDays(-2), AppVersion = appVersion,
        });
        db.WpfReplicas.Add(new WpfReplica
        {
            LicenseId = id, ReplicaId = Guid.NewGuid(), Protocol = 2, FeatureLevel = featureLevel,
            FirstSeenAt = now.AddDays(-40), LastSeenAt = now.AddHours(-1),
            BackfillCompletedAt = now.AddDays(-30), PaymentHistoryCompletedAt = now.AddDays(-30),
        });
        return id;
    }

    private static ReceiptCandidate Candidate(Payment p, Guid? customer) => new(p.Id, p.Status, p.Amount, p.PaidAt, customer);
}
