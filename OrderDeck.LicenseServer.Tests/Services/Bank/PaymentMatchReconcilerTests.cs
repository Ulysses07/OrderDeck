using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.ShopperPayments;
using OrderDeck.LicenseServer.Services.Shoppers;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

public sealed class PaymentMatchReconcilerTests
{
    /// <summary>Yalnız testte hash üretmek için; bağdaştırıcı hasher istemez (saklı hash'leri karşılaştırır). Anahtar üretilir.</summary>
    private static readonly BankHasher Hasher = new(Options.Create(new BankOptions { HashKey = $"k-{Guid.NewGuid():N}{Guid.NewGuid():N}" }));

    private static LicenseDbContext NewDb(IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase($"recon-{Guid.NewGuid():N}");
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new LicenseDbContext(options.Options);
    }

    /// <param name="bank">Eşleştiriciye ve bağdaştırıcıya verilen seçenekler; boşsa varsayılan. Varsayılanın anahtarı boştur
    /// (<see cref="BankHasher.IsValidKey"/> yanlış): <see cref="BankQuestionGate"/> o seçeneklerle bayrak açık lisansı
    /// Stopped okur. Karar katmanının Enabled hâlini kuran test geçerli anahtar verir.</param>
    private static PaymentMatchReconciler Recon(LicenseDbContext db, ILogger<PaymentMatchReconciler>? log = null,
        BankOptions? bank = null)
        => new(db, new PaymentMatcher(db, Options.Create(bank ?? new BankOptions()), NullLogger<PaymentMatcher>.Instance),
            Options.Create(bank ?? new BankOptions()), log ?? NullLogger<PaymentMatchReconciler>.Instance);

    private sealed record Seed(Guid LicenseId, Guid ShopperId, Guid WpfCustomerId);

    private static Seed SeedShopper(LicenseDbContext db, string username = "ornek_musteri34", Guid? licenseId = null)
    {
        var lic = licenseId ?? Guid.NewGuid(); var shopperId = Guid.NewGuid();
        var wpf = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = lic, Platform = "youtube", Username = username, FullName = "Ornek Musteri", UpdatedAt = DateTimeOffset.UtcNow };
        db.WpfCustomerProjections.Add(wpf);
        db.Shoppers.Add(new Shopper { Id = shopperId, FullName = "Ornek Musteri", Phone = $"+9050{Random.Shared.Next(10000000, 99999999)}", PasswordHash = $"h-{Guid.NewGuid():N}", Address = "-" });
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink { Id = Guid.NewGuid(), ShopperId = shopperId, LicenseId = lic, Platform = "youtube", Username = username, WpfCustomerId = wpf.Id, JoinedAt = DateTimeOffset.UtcNow });
        db.SaveChanges();
        return new Seed(lic, shopperId, wpf.Id);
    }

    private static WpfCustomerProjection OtherCustomer(LicenseDbContext db, Guid lic, string username)
    {
        var c = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = lic, Platform = "youtube", Username = username, UpdatedAt = DateTimeOffset.UtcNow };
        db.WpfCustomerProjections.Add(c); db.SaveChanges();
        return c;
    }

    private static BankTransaction Tx(LicenseDbContext db, Guid lic, decimal amount, DateTimeOffset when, string desc, string? ibanHash = null,
        string? code = null, string currency = "TL")
    {
        var t = new BankTransaction { Id = Guid.NewGuid(), LicenseId = lic, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1, BankaKodu = "qnb",
            Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = currency, OccurredAt = when, Description = desc, CounterpartyIbanHash = ibanHash, FetchedAt = when,
            TransactionCode = code,
            // Testlerin hareketleri Görev 11'den sonraki çekimi temsil eder: özet geçerli IBAN'dan (KVKK Ö-7).
            CounterpartyIbanHashValid = ibanHash is not null };
        db.BankTransactions.Add(t); db.SaveChanges();
        return t;
    }

    private static Payment Approved(LicenseDbContext db, Guid lic, Guid shopperId, decimal amount, DateTimeOffset paidAt, string payer = "ORNEK MUSTERI")
    {
        var p = new Payment { Id = Guid.NewGuid(), LicenseId = lic, ShopperId = shopperId, PayerName = payer, Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}",
            Status = PaymentStatus.Approved, ApprovedAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Payments.Add(p); db.SaveChanges();
        return p;
    }

    [Fact]
    public async Task Oneri_insan_karariyla_ayni_musteriyse_ConfirmedByHuman_ve_iban_ogrenilir()
    {
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var when = DateTimeOffset.UtcNow.AddHours(-3);
        var tx = Tx(db, s.LicenseId, 500m, when, "HAVALE ornek_musteri34", hash);
        var recon = Recon(db);
        await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 500m, when.AddMinutes(10));

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        var m = await db.PaymentMatches.SingleAsync();
        m.Status.Should().Be(PaymentMatchStatus.ConfirmedByHuman);
        m.PaymentId.Should().Be(payment.Id); m.ActualWpfCustomerId.Should().Be(s.WpfCustomerId); m.DecidedAt.Should().NotBeNull();
        var mem = await db.CustomerIbanMemories.SingleAsync();
        mem.LearnedFrom.Should().Be(IbanMemorySource.HumanApproval); mem.SourceBankTransactionId.Should().Be(tx.Id);
    }

    [Fact]
    public async Task Oneri_farkli_musteriyse_Contradicted()
    {
        using var db = NewDb(); var s = SeedShopper(db, "ornek_musteri34");
        OtherCustomer(db, s.LicenseId, "mehmet_k");
        var when = DateTimeOffset.UtcNow.AddHours(-1);
        var tx = Tx(db, s.LicenseId, 250m, when, "HAVALE mehmet_k");
        var recon = Recon(db); await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 250m, when);

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        (await db.PaymentMatches.SingleAsync()).Status.Should().Be(PaymentMatchStatus.Contradicted);
    }

    [Fact]
    public async Task Oneri_yokken_insan_eslerse_ManualOnly()
    {
        using var db = NewDb(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-1);
        var tx = Tx(db, s.LicenseId, 300m, when, "EFT GELEN aciklamasiz");
        var recon = Recon(db); await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 300m, when);

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        (await db.PaymentMatches.SingleAsync()).Status.Should().Be(PaymentMatchStatus.ManualOnly);
    }

    [Fact]
    public async Task Aday_hareket_yoksa_gap_yazilir_ve_tekrar_cagri_ikinci_gap_yazmaz()
    {
        using var db = NewDb(); var s = SeedShopper(db);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 999m, DateTimeOffset.UtcNow);
        var recon = Recon(db);

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        var gap = await db.PaymentMatchGaps.SingleAsync();
        gap.PaymentId.Should().Be(payment.Id); gap.Reason.Should().Be(PaymentMatchGapReason.NoCandidate); gap.ResolvedAt.Should().BeNull();
    }

    [Fact]
    public async Task Ayni_tutarli_iki_aday_gonderen_adiyla_ayrilir_ayrilamazsa_gap()
    {
        using var db = NewDb(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var a = Tx(db, s.LicenseId, 100m, when, "HAVALE ORNEK MUSTERI odeme");
        var b = Tx(db, s.LicenseId, 100m, when.AddMinutes(5), "HAVALE DENEME ALICI odeme");
        var recon = Recon(db);
        await recon.Matcher.MatchAsync(a, CancellationToken.None); await recon.Matcher.MatchAsync(b, CancellationToken.None);

        await recon.ReconcileApprovalAsync(Approved(db, s.LicenseId, s.ShopperId, 100m, when, payer: "ORNEK MUSTERI"), CancellationToken.None);
        (await db.PaymentMatches.SingleAsync(m => m.BankTransactionId == a.Id)).PaymentId.Should().NotBeNull();
        (await db.PaymentMatches.SingleAsync(m => m.BankTransactionId == b.Id)).PaymentId.Should().BeNull();

        var c = Tx(db, s.LicenseId, 200m, when, "EFT 1"); var d = Tx(db, s.LicenseId, 200m, when, "EFT 2");
        await recon.Matcher.MatchAsync(c, CancellationToken.None); await recon.Matcher.MatchAsync(d, CancellationToken.None);
        await recon.ReconcileApprovalAsync(Approved(db, s.LicenseId, s.ShopperId, 200m, when, payer: "BILINMEYEN"), CancellationToken.None);
        (await db.PaymentMatchGaps.SingleAsync()).Reason.Should().Be(PaymentMatchGapReason.AmbiguousCandidates);
    }

    [Fact]
    public async Task Gecikmeli_gelen_hareket_acik_gap_i_cozer()
    {
        using var db = NewDb(); var s = SeedShopper(db);
        var paidAt = DateTimeOffset.UtcNow.AddHours(-5);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 750m, paidAt);
        var recon = Recon(db);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        (await db.PaymentMatchGaps.SingleAsync()).ResolvedAt.Should().BeNull();

        var late = Tx(db, s.LicenseId, 750m, paidAt.AddHours(4), "HAVALE ornek_musteri34");
        await recon.Matcher.MatchAsync(late, CancellationToken.None);
        await recon.TryResolveGapAsync(late, CancellationToken.None);

        var gap = await db.PaymentMatchGaps.SingleAsync();
        gap.ResolvedAt.Should().NotBeNull(); gap.ResolvedBankTransactionId.Should().Be(late.Id);
        var m = await db.PaymentMatches.SingleAsync(x => x.BankTransactionId == late.Id);
        m.PaymentId.Should().Be(payment.Id); m.Status.Should().Be(PaymentMatchStatus.ConfirmedByHuman);
    }

    [Fact]
    public async Task Elle_esleme_ogretir_kaldirma_hafiza_satirini_siler()
    {
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var tx = Tx(db, s.LicenseId, 400m, DateTimeOffset.UtcNow, "EFT GELEN", hash);
        var recon = Recon(db); await recon.Matcher.MatchAsync(tx, CancellationToken.None);

        await recon.ManualMatchAsync(s.LicenseId, tx.Id, s.WpfCustomerId, CancellationToken.None);
        (await db.PaymentMatches.SingleAsync()).Status.Should().Be(PaymentMatchStatus.ManualOnly);
        (await db.CustomerIbanMemories.SingleAsync()).LearnedFrom.Should().Be(IbanMemorySource.ManualMatch);

        await recon.UnmatchAsync(s.LicenseId, tx.Id, CancellationToken.None);
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0, "geri alma satırı SİLER");
        var m = await db.PaymentMatches.SingleAsync();
        m.Status.Should().Be(PaymentMatchStatus.NoProposal); m.ActualWpfCustomerId.Should().BeNull(); m.DecidedAt.Should().BeNull();
    }

    [Fact]
    public async Task Onayla_baglanan_satir_kaldirilinca_dekont_UnlinkedByAdmin_gap_ine_duser()
    {
        // Onay hareketi dekonta bağladı; admin bağı kaldırır (yanlış hareket). Dekont ölçümden sessizce düşmez: açık gap'e
        // döner. Onayın öğrettiği IBAN silinir; bağdaştırmanın yeniden koşusu (Hangfire tekrarı) hareketi yeniden bağlamaz.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, s.LicenseId, 410m, when, "HAVALE ornek_musteri34", hash);
        var recon = Recon(db); await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 410m, when);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        (await db.PaymentMatches.AsNoTracking().SingleAsync()).PaymentId.Should().Be(payment.Id);

        await recon.UnmatchAsync(s.LicenseId, tx.Id, CancellationToken.None);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        m.PaymentId.Should().BeNull(); m.ActualWpfCustomerId.Should().BeNull(); m.DecidedAt.Should().BeNull();
        m.Status.Should().Be(PaymentMatchStatus.Proposed, "insan kararı kalkınca öneri yeniden hesaplanır");
        var gap = await db.PaymentMatchGaps.AsNoTracking().SingleAsync();
        gap.PaymentId.Should().Be(payment.Id);
        gap.Reason.Should().Be(PaymentMatchGapReason.UnlinkedByAdmin);
        gap.ResolvedAt.Should().BeNull(); gap.ResolvedBankTransactionId.Should().BeNull();
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0, "onayın öğrettiği IBAN geri alınır");
    }

    [Fact]
    public async Task Gap_cozumuyle_baglanan_satir_kaldirilinca_gap_yeniden_acilir()
    {
        // Onayda hareket yoktu (NoCandidate); geç gelen hareket gap'i çözdü. Admin bu bağı kaldırınca çözülmüş gap bağı
        // kalkmış hareketi göstermeye devam etmez: yeniden açılır, onay anındaki nedeni korunur.
        using var db = NewDb(); var s = SeedShopper(db);
        var paidAt = DateTimeOffset.UtcNow.AddHours(-5);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 760m, paidAt);
        var recon = Recon(db);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        var late = Tx(db, s.LicenseId, 760m, paidAt.AddHours(4), "HAVALE ornek_musteri34");
        await recon.MatchAndResolveGapAsync(late, CancellationToken.None);
        (await db.PaymentMatchGaps.AsNoTracking().SingleAsync()).ResolvedBankTransactionId.Should().Be(late.Id);

        await recon.UnmatchAsync(s.LicenseId, late.Id, CancellationToken.None);

        var gap = await db.PaymentMatchGaps.AsNoTracking().SingleAsync();
        gap.PaymentId.Should().Be(payment.Id);
        gap.ResolvedAt.Should().BeNull(); gap.ResolvedBankTransactionId.Should().BeNull();
        gap.Reason.Should().Be(PaymentMatchGapReason.NoCandidate, "onay anındaki neden korunur");
        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        m.PaymentId.Should().BeNull(); m.ActualWpfCustomerId.Should().BeNull(); m.DecidedAt.Should().BeNull();
    }

    [Fact]
    public async Task Baska_musteriye_ait_iban_hafizasi_onayla_ezilmez()
    {
        // Bağ doğrulanmış (gönderen adı açıklamada geçiyor): onay IBAN'ı öğretmeye kalkar, ama o IBAN'ın hafızası başka
        // müşterinin. Hafıza ezilmez, çelişki uyarıyla loglanır. Öneri hafızadaki müşteriyi gösterir: karşılaştırma çelişti.
        using var db = NewDb(); var s = SeedShopper(db);
        var other = OtherCustomer(db, s.LicenseId, "mehmet_k");
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = other.Id, IbanHash = hash, IbanMasked = "TR..", LearnedFrom = IbanMemorySource.ManualMatch, CreatedAt = DateTimeOffset.UtcNow });
        db.SaveChanges();
        var when = DateTimeOffset.UtcNow;
        var tx = Tx(db, s.LicenseId, 50m, when, "EFT GELEN ORNEK MUSTERI", hash);
        var log = new LogRecorder<PaymentMatchReconciler>();
        var recon = Recon(db, log); await recon.Matcher.MatchAsync(tx, CancellationToken.None);

        await recon.ReconcileApprovalAsync(Approved(db, s.LicenseId, s.ShopperId, 50m, when, payer: "ORNEK MUSTERI"), CancellationToken.None);

        var mem = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        mem.WpfCustomerId.Should().Be(other.Id, "başka müşterinin hafızası sessizce ezilmez");
        mem.LearnedFrom.Should().Be(IbanMemorySource.ManualMatch); mem.SourceBankTransactionId.Should().BeNull();
        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        m.ProposedWpfCustomerId.Should().Be(other.Id); m.Status.Should().Be(PaymentMatchStatus.Contradicted);
        log.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle()
            .Which.Message.Should().Contain("IBAN hafızası çelişkisi");
    }

    [Fact]
    public async Task Baska_musteriye_ait_iban_hafizasi_elle_eslemeyle_ezilmez()
    {
        // Elle eşleme doğrulama aramadan öğretir; IBAN'ın hafızası başka müşterinin ise yine ezilmez, çelişki loglanır.
        // Admin'in kararı satıra yazılır.
        using var db = NewDb(); var s = SeedShopper(db);
        var other = OtherCustomer(db, s.LicenseId, "mehmet_k");
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = other.Id, IbanHash = hash, IbanMasked = "TR..", LearnedFrom = IbanMemorySource.HumanApproval, CreatedAt = DateTimeOffset.UtcNow });
        db.SaveChanges();
        var tx = Tx(db, s.LicenseId, 60m, DateTimeOffset.UtcNow, "EFT GELEN", hash);
        var log = new LogRecorder<PaymentMatchReconciler>();
        var recon = Recon(db, log); await recon.Matcher.MatchAsync(tx, CancellationToken.None);

        await recon.ManualMatchAsync(s.LicenseId, tx.Id, s.WpfCustomerId, CancellationToken.None);

        var mem = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        mem.WpfCustomerId.Should().Be(other.Id, "başka müşterinin hafızası sessizce ezilmez");
        mem.LearnedFrom.Should().Be(IbanMemorySource.HumanApproval); mem.SourceBankTransactionId.Should().BeNull();
        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        m.ActualWpfCustomerId.Should().Be(s.WpfCustomerId); m.Status.Should().Be(PaymentMatchStatus.ManualOnly);
        log.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle()
            .Which.Message.Should().Contain("IBAN hafızası çelişkisi");
    }

    [Fact]
    public async Task Dogrulanmamis_tek_aday_baglanir_ama_iban_ogretmez()
    {
        // A'nın dekontu onaylandığında A'nın havalesi henüz yok; aynı tutarlı başka bir havale tek aday. Bağ yalnız tutar
        // ve zamana dayanır: öneri A'yı göstermiyor (başka müşteri ya da öneri yok), gönderen adı açıklamada geçmiyor.
        // Hareketin IBAN'ı A'ya öğretilseydi, bağ yanlışsa, o IBAN'ın sonraki havaleleri A'ya önerilirdi.
        using var db = NewDb(); var s = SeedShopper(db);
        OtherCustomer(db, s.LicenseId, "mehmet_k");
        var when = DateTimeOffset.UtcNow.AddHours(-1);
        var othersTx = Tx(db, s.LicenseId, 250m, when, "HAVALE mehmet_k", Hasher.HashIban(BankHasherTests.TestIban()));
        var anonymousTx = Tx(db, s.LicenseId, 260m, when, "EFT GELEN", Hasher.HashIban(BankHasherTests.TestIban()));
        var recon = Recon(db);
        await recon.Matcher.MatchAsync(othersTx, CancellationToken.None); await recon.Matcher.MatchAsync(anonymousTx, CancellationToken.None);
        var p1 = Approved(db, s.LicenseId, s.ShopperId, 250m, when);
        var p2 = Approved(db, s.LicenseId, s.ShopperId, 260m, when);

        await recon.ReconcileApprovalAsync(p1, CancellationToken.None);
        await recon.ReconcileApprovalAsync(p2, CancellationToken.None);

        var rows = await db.PaymentMatches.AsNoTracking().ToListAsync();
        var contradicted = rows.Single(m => m.BankTransactionId == othersTx.Id);
        contradicted.PaymentId.Should().Be(p1.Id); contradicted.Status.Should().Be(PaymentMatchStatus.Contradicted);
        var manual = rows.Single(m => m.BankTransactionId == anonymousTx.Id);
        manual.PaymentId.Should().Be(p2.Id); manual.Status.Should().Be(PaymentMatchStatus.ManualOnly);
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0, "doğrulanmamış bağ IBAN öğretmez");
    }

    [Fact]
    public async Task Gonderen_adi_aciklamada_gecen_bag_oneri_farkliyken_de_iban_ogretir()
    {
        // Açıklama başka müşterinin kullanıcı adını taşıyor (öneri onu gösterir) ama gönderen adı dekonttakiyle aynı: IBAN
        // dekontun sahibinindir, öğrenilir. Karşılaştırma yine Contradicted.
        using var db = NewDb(); var s = SeedShopper(db);
        OtherCustomer(db, s.LicenseId, "mehmet_k");
        var when = DateTimeOffset.UtcNow.AddHours(-1);
        var tx = Tx(db, s.LicenseId, 270m, when, "FAST ORNEK MUSTERI mehmet_k", Hasher.HashIban(BankHasherTests.TestIban()));
        var recon = Recon(db); await recon.Matcher.MatchAsync(tx, CancellationToken.None);

        await recon.ReconcileApprovalAsync(Approved(db, s.LicenseId, s.ShopperId, 270m, when, payer: "ORNEK MUSTERI"), CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync()).Status.Should().Be(PaymentMatchStatus.Contradicted);
        var mem = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        mem.WpfCustomerId.Should().Be(s.WpfCustomerId); mem.LearnedFrom.Should().Be(IbanMemorySource.HumanApproval);
    }

    [Fact]
    public async Task Gap_cozumunde_dogrulanmamis_bag_iban_ogretmez()
    {
        // Onayda hareket yoktu; sonradan gelen, aynı tutarlı, gönderen adı ve önerisi olmayan tek hareket gap'i çözer ama
        // IBAN'ı dekontun sahibine öğretmez: başka bir müşterinin havalesi olabilir.
        using var db = NewDb(); var s = SeedShopper(db);
        var paidAt = DateTimeOffset.UtcNow.AddHours(-5);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 280m, paidAt);
        var recon = Recon(db);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        var late = Tx(db, s.LicenseId, 280m, paidAt.AddHours(1), "EFT GELEN", Hasher.HashIban(BankHasherTests.TestIban()));

        await recon.MatchAndResolveGapAsync(late, CancellationToken.None);

        (await db.PaymentMatchGaps.AsNoTracking().SingleAsync()).ResolvedBankTransactionId.Should().Be(late.Id);
        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        m.PaymentId.Should().Be(payment.Id); m.Status.Should().Be(PaymentMatchStatus.ManualOnly);
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0, "doğrulanmamış bağ IBAN öğretmez");
    }

    [Fact]
    public async Task Elle_baska_musteriye_verilen_hareket_onayda_aday_sayilmaz()
    {
        // Admin hareketi elle X'e verdi; sonra aynı tutarlı, Y'nin dekontu onaylanır. Hareket Y'ye bağlanıp X kararı
        // sessizce ezilmez (IBAN hafızası da X'i gösterirdi): aday değildir, dekont gap'e düşer.
        using var db = NewDb(); var s = SeedShopper(db);
        var other = OtherCustomer(db, s.LicenseId, "mehmet_k");
        var when = DateTimeOffset.UtcNow.AddHours(-1);
        var tx = Tx(db, s.LicenseId, 350m, when, "EFT GELEN");
        var recon = Recon(db); await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        await recon.ManualMatchAsync(s.LicenseId, tx.Id, other.Id, CancellationToken.None);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 350m, when);

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        m.ActualWpfCustomerId.Should().Be(other.Id, "admin'in kararı korunur");
        m.PaymentId.Should().BeNull();
        m.Status.Should().Be(PaymentMatchStatus.ManualOnly);
        (await db.PaymentMatchGaps.AsNoTracking().SingleAsync()).Reason.Should().Be(PaymentMatchGapReason.NoCandidate);
    }

    [Fact]
    public async Task KVKK_silmesiyle_musterisi_bosalan_karar_baska_musterinin_dekontuna_aday_sayilmaz()
    {
        // KVKK silmesi (BankSubjectScrub.MatchForCustomer) sayfada X'e verilmiş kararın müşterisini boşaltır; kararın anı ve
        // sonucu ölçüm için kalır. Karar kilidi DecidedAt'tir: Y'nin aynı tutarlı dekontu onaylanınca (Y'nin havalesi henüz
        // gelmemiş) tek aday X'in havalesi olurdu; bağlansaydı silinen kişinin havalesi Y'nin ödemesi sayılır (m. 4/2-b
        // doğruluk), ölçümün sonucu ezilir, Y'nin gerçek havalesi de dekontu dolu olduğu için bir daha bağlanamazdı. Sabit
        // fiyatlı satışta aynı tutar yaygın. Gap çözümü de o havaleyle Y'nin açık gap'ini çözmez.
        using var db = NewDb(); var x = SeedShopper(db);
        var y = SeedShopper(db, "mehmet_k", x.LicenseId);
        var when = DateTimeOffset.UtcNow.AddHours(-3);
        var xTx = Tx(db, x.LicenseId, 250m, when, "HAVALE ornek_musteri34");
        var recon = Recon(db); await recon.Matcher.MatchAsync(xTx, CancellationToken.None);
        await recon.ManualMatchAsync(x.LicenseId, xTx.Id, x.WpfCustomerId, CancellationToken.None);
        await new ShopperPurgeService(db, new StubShopperPaymentStorage(), Options.Create(new SalesSyncOptions()),
            NullLogger<ShopperPurgeService>.Instance).PurgeAsync(x.ShopperId, CancellationToken.None);
        var purged = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (purged.ActualWpfCustomerId, purged.Status, purged.PaymentId).Should().Be(
            ((Guid?)null, PaymentMatchStatus.ConfirmedByHuman, (Guid?)null), "ön koşul: silme müşteriyi boşalttı, sonucu bıraktı");
        purged.DecidedAt.Should().NotBeNull();
        var payment = Approved(db, x.LicenseId, y.ShopperId, 250m, when.AddMinutes(20), "DENEME ALICI");

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        await recon.TryResolveGapAsync(xTx, CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        m.PaymentId.Should().BeNull("silinen kişinin havalesi başka müşterinin ödemesi sayılmaz");
        m.ActualWpfCustomerId.Should().BeNull();
        m.Status.Should().Be(PaymentMatchStatus.ConfirmedByHuman, "ölçümün sonucu kalır");
        m.DecidedAt.Should().Be(purged.DecidedAt);
        m.UpdatedAt.Should().Be(purged.UpdatedAt, "satıra yazılmaz");
        var gap = await db.PaymentMatchGaps.AsNoTracking().SingleAsync();
        (gap.PaymentId, gap.Reason, gap.ResolvedAt).Should().Be(
            (payment.Id, PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null), "Y'nin dekontu gap'te bekler");
    }

    [Fact]
    public async Task Elle_ayni_musteriye_verilen_harekete_onay_dekontu_ekler_karari_korur()
    {
        using var db = NewDb(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-1);
        var tx = Tx(db, s.LicenseId, 360m, when, "EFT GELEN");
        var recon = Recon(db); await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        await recon.ManualMatchAsync(s.LicenseId, tx.Id, s.WpfCustomerId, CancellationToken.None);
        var decidedAt = (await db.PaymentMatches.AsNoTracking().SingleAsync()).DecidedAt;
        var payment = Approved(db, s.LicenseId, s.ShopperId, 360m, when);

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        m.PaymentId.Should().Be(payment.Id);
        m.ActualWpfCustomerId.Should().Be(s.WpfCustomerId);
        m.Status.Should().Be(PaymentMatchStatus.ManualOnly, "elle verilen kararın durumu korunur");
        m.DecidedAt.Should().Be(decidedAt, "karar anı admin'inki kalır");
        (await db.PaymentMatchGaps.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Karara_baglanmis_harekete_elle_esleme_reddedilir()
    {
        // Onay hareketi Y'nin dekontuna bağladı: admin onu X'e veremez (satır "Y'nin ödemesi X'in" derdi). Elle verilmiş
        // karar da üstüne yazılmaz. Yeniden karar önce kaldırmadan geçer.
        using var db = NewDb(); var s = SeedShopper(db);
        var other = OtherCustomer(db, s.LicenseId, "mehmet_k");
        var when = DateTimeOffset.UtcNow.AddHours(-1);
        var approved = Tx(db, s.LicenseId, 370m, when, "HAVALE ornek_musteri34");
        var manual = Tx(db, s.LicenseId, 380m, when, "EFT GELEN");
        var recon = Recon(db);
        await recon.Matcher.MatchAsync(approved, CancellationToken.None); await recon.Matcher.MatchAsync(manual, CancellationToken.None);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 370m, when);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        await recon.ManualMatchAsync(s.LicenseId, manual.Id, s.WpfCustomerId, CancellationToken.None);

        var overApproval = () => recon.ManualMatchAsync(s.LicenseId, approved.Id, other.Id, CancellationToken.None);
        var overManual = () => recon.ManualMatchAsync(s.LicenseId, manual.Id, other.Id, CancellationToken.None);

        await overApproval.Should().ThrowAsync<ObifinValidationException>().WithMessage(PaymentMatchReconciler.AlreadyDecidedMessage);
        await overManual.Should().ThrowAsync<ObifinValidationException>().WithMessage(PaymentMatchReconciler.AlreadyDecidedMessage);
        var rows = await db.PaymentMatches.AsNoTracking().ToListAsync();
        var a = rows.Single(m => m.BankTransactionId == approved.Id);
        a.PaymentId.Should().Be(payment.Id); a.ActualWpfCustomerId.Should().Be(s.WpfCustomerId);
        a.Status.Should().Be(PaymentMatchStatus.ConfirmedByHuman);
        var b = rows.Single(m => m.BankTransactionId == manual.Id);
        b.ActualWpfCustomerId.Should().Be(s.WpfCustomerId); b.Status.Should().Be(PaymentMatchStatus.ManualOnly);
    }

    [Fact]
    public async Task Belirsiz_gap_sonradan_gelen_ucuncu_hareketle_cozulmez()
    {
        // Onayda aynı tutarlı iki bağsız aday vardı (AmbiguousCandidates). Sonradan gelen üçüncü hareket gönderen adını
        // taşımıyor: gerçek hareket büyük olasılıkla ilk ikisinden biri, belirsizlik tahminle çözülmez.
        using var db = NewDb(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-3);
        var a = Tx(db, s.LicenseId, 210m, when, "EFT 1"); var b = Tx(db, s.LicenseId, 210m, when.AddMinutes(5), "EFT 2");
        var recon = Recon(db);
        await recon.Matcher.MatchAsync(a, CancellationToken.None); await recon.Matcher.MatchAsync(b, CancellationToken.None);
        await recon.ReconcileApprovalAsync(Approved(db, s.LicenseId, s.ShopperId, 210m, when, payer: "BILINMEYEN"), CancellationToken.None);
        (await db.PaymentMatchGaps.SingleAsync()).Reason.Should().Be(PaymentMatchGapReason.AmbiguousCandidates);
        var c = Tx(db, s.LicenseId, 210m, when.AddHours(2), "EFT 3");

        await recon.MatchAndResolveGapAsync(c, CancellationToken.None);

        (await db.PaymentMatchGaps.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
        (await db.PaymentMatches.AsNoTracking().CountAsync(m => m.PaymentId != null)).Should().Be(0);
    }

    [Fact]
    public async Task Acik_gap_e_ayni_tutarli_iki_gec_hareket_gelirse_gap_acik_kalir()
    {
        // Onayda hareket yoktu (NoCandidate); aynı çekim sayfasında aynı tutarlı iki hareket geldi, ikisi de kayıtlıyken
        // sink onları sırayla işler. Hangisinin dekontun hareketi olduğu bilinmez: ilk işleneni seçmek tahmin olurdu.
        using var db = NewDb(); var s = SeedShopper(db);
        var paidAt = DateTimeOffset.UtcNow.AddHours(-5);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 220m, paidAt);
        var recon = Recon(db);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        var c = Tx(db, s.LicenseId, 220m, paidAt.AddHours(1), "EFT GELEN");
        var d = Tx(db, s.LicenseId, 220m, paidAt.AddHours(2), "EFT GELEN");

        await recon.MatchAndResolveGapAsync(c, CancellationToken.None);
        await recon.MatchAndResolveGapAsync(d, CancellationToken.None);

        (await db.PaymentMatchGaps.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
        (await db.PaymentMatches.AsNoTracking().CountAsync(m => m.PaymentId != null)).Should().Be(0);
    }

    [Fact]
    public async Task Elle_esleme_baska_lisansin_hareketini_ve_musterisini_kabul_etmez()
    {
        // Admin sayfası kimlikleri formdan alır: başka lisansın hareketi ya da müşterisi, silinmiş müşteri reddedilir;
        // mesaj admin'e olduğu gibi gösterilebilir (ObifinValidationException).
        using var db = NewDb(); var s = SeedShopper(db);
        var foreign = SeedShopper(db, "baska_yayinci");
        var tx = Tx(db, s.LicenseId, 400m, DateTimeOffset.UtcNow, "EFT GELEN");
        var purged = OtherCustomer(db, s.LicenseId, "silinen_musteri");
        purged.PurgedAt = DateTimeOffset.UtcNow; db.SaveChanges();
        var recon = Recon(db);

        var wrongLicense = () => recon.ManualMatchAsync(foreign.LicenseId, tx.Id, foreign.WpfCustomerId, CancellationToken.None);
        var wrongCustomer = () => recon.ManualMatchAsync(s.LicenseId, tx.Id, foreign.WpfCustomerId, CancellationToken.None);
        var purgedCustomer = () => recon.ManualMatchAsync(s.LicenseId, tx.Id, purged.Id, CancellationToken.None);
        var unmatchWrongLicense = () => recon.UnmatchAsync(foreign.LicenseId, tx.Id, CancellationToken.None);

        await wrongLicense.Should().ThrowAsync<ObifinValidationException>().WithMessage("Hareket bulunamadı.");
        await wrongCustomer.Should().ThrowAsync<ObifinValidationException>().WithMessage("Müşteri bulunamadı.");
        await purgedCustomer.Should().ThrowAsync<ObifinValidationException>().WithMessage("Müşteri bulunamadı.");
        await unmatchWrongLicense.Should().ThrowAsync<ObifinValidationException>().WithMessage("Hareket bulunamadı.");
        (await db.PaymentMatches.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Eslestir_ve_gap_coz_tek_cagrida_oneriyi_yazar_ve_acik_gap_i_kapatir()
    {
        // Sink ve telafi taramasının ortak yolu: öneri yazılır, sonra aynı tutarlı açık gap çözülür.
        using var db = NewDb(); var s = SeedShopper(db);
        var paidAt = DateTimeOffset.UtcNow.AddHours(-2);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 120m, paidAt);
        var recon = Recon(db);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        var late = Tx(db, s.LicenseId, 120m, paidAt.AddHours(1), "HAVALE ornek_musteri34");

        await recon.MatchAndResolveGapAsync(late, CancellationToken.None);

        var m = await db.PaymentMatches.SingleAsync();
        m.ProposedWpfCustomerId.Should().Be(s.WpfCustomerId);
        m.PaymentId.Should().Be(payment.Id);
        (await db.PaymentMatchGaps.SingleAsync()).ResolvedBankTransactionId.Should().Be(late.Id);
    }

    [Fact]
    public async Task Ayni_tutarli_POS_tahsilati_tek_basina_aday_sayilmaz_dekont_gap_e_duser()
    {
        // POS tahsilatı (varsayılan dışlanan kod CCP) müşteri havalesi değildir; eşleştirici ona öneri üretmez. Bağdaştırıcı
        // da onu aday saymaz: tek aday kalsaydı yalnız tutar ve zamanla dekonta bağlanır, ölçümü kirletirdi.
        using var db = NewDb(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-1);
        var pos = Tx(db, s.LicenseId, 330m, when, "POS TAHSILAT", code: "CCP");
        var recon = Recon(db); await recon.Matcher.MatchAsync(pos, CancellationToken.None);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 330m, when);

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync()).PaymentId.Should().BeNull();
        (await db.PaymentMatchGaps.AsNoTracking().SingleAsync()).Reason.Should().Be(PaymentMatchGapReason.NoCandidate);
    }

    [Fact]
    public async Task Havale_ile_ayni_tutarli_POS_tahsilati_varken_havale_gonderen_adi_gerekmeden_baglanir()
    {
        // POS tahsilatı aday sayılsaydı iki aday kalır, gönderen adı açıklamada geçmediği için daraltılamaz, dekont
        // AmbiguousCandidates gap'ine düşerdi.
        using var db = NewDb(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-1);
        var transfer = Tx(db, s.LicenseId, 340m, when, "EFT GELEN");
        var pos = Tx(db, s.LicenseId, 340m, when.AddMinutes(5), "POS TAHSILAT", code: "CCP");
        var recon = Recon(db);
        await recon.Matcher.MatchAsync(transfer, CancellationToken.None); await recon.Matcher.MatchAsync(pos, CancellationToken.None);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 340m, when, payer: "BILINMEYEN");

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        var rows = await db.PaymentMatches.AsNoTracking().ToListAsync();
        rows.Single(m => m.BankTransactionId == transfer.Id).PaymentId.Should().Be(payment.Id);
        rows.Single(m => m.BankTransactionId == pos.Id).PaymentId.Should().BeNull();
        (await db.PaymentMatchGaps.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Sonradan_gelen_POS_tahsilati_acik_gap_i_cozmez()
    {
        using var db = NewDb(); var s = SeedShopper(db);
        var paidAt = DateTimeOffset.UtcNow.AddHours(-5);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 350m, paidAt);
        var recon = Recon(db);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        var pos = Tx(db, s.LicenseId, 350m, paidAt.AddHours(1), "POS TAHSILAT", code: "CCP");

        await recon.MatchAndResolveGapAsync(pos, CancellationToken.None);

        var gap = await db.PaymentMatchGaps.AsNoTracking().SingleAsync();
        gap.ResolvedAt.Should().BeNull(); gap.ResolvedBankTransactionId.Should().BeNull();
        (await db.PaymentMatches.AsNoTracking().SingleAsync()).PaymentId.Should().BeNull();
    }

    [Fact]
    public async Task POS_tahsilati_elle_eslenebilir()
    {
        // Dışlama yalnız otomatik aday seçimi içindir; admin'in açık kararı POS tahsilatını da bir müşteriye verebilir.
        // Karşı IBAN'ı ise öğretilmez: POS mutabakatında o genellikle üye iş yeri havuz hesabıdır, müşterinin değil.
        using var db = NewDb(); var s = SeedShopper(db);
        var pos = Tx(db, s.LicenseId, 360m, DateTimeOffset.UtcNow, "POS TAHSILAT", Hasher.HashIban(BankHasherTests.TestIban()), code: "CCP");
        var recon = Recon(db); await recon.Matcher.MatchAsync(pos, CancellationToken.None);

        await recon.ManualMatchAsync(s.LicenseId, pos.Id, s.WpfCustomerId, CancellationToken.None);

        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        m.ActualWpfCustomerId.Should().Be(s.WpfCustomerId); m.Status.Should().Be(PaymentMatchStatus.ManualOnly);
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0, "dışlanan hareketin karşı IBAN'ı müşteriye öğretilmez");
    }

    [Fact]
    public async Task Yabanci_para_birimli_tek_aday_dekonta_baglanmaz_elle_esleme_ogretmez()
    {
        // Tasarım §3: TL/TRY dışı hareket müşteri havalesi değildir (POS tahsilatı gibi). Açıklamasında müşterinin kullanıcı adı
        // olsa ve dekontun tek tutar/zaman adayı kalsa da dekonta bağlanmaz; admin'in elle eşlemesi kararı yazar, IBAN öğretmez.
        using var db = NewDb(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-1);
        var usd = Tx(db, s.LicenseId, 330m, when, "HAVALE ornek_musteri34", Hasher.HashIban(BankHasherTests.TestIban()), currency: "USD");
        var recon = Recon(db); await recon.Matcher.MatchAsync(usd, CancellationToken.None);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 330m, when);

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync()).PaymentId.Should().BeNull();
        (await db.PaymentMatchGaps.AsNoTracking().SingleAsync()).Reason.Should().Be(PaymentMatchGapReason.NoCandidate);

        var result = await recon.ManualMatchAsync(s.LicenseId, usd.Id, s.WpfCustomerId, CancellationToken.None);

        result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.Excluded));
        var m = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (m.ActualWpfCustomerId, m.Status, m.IbanConfirmedAt).Should().Be(
            ((Guid?)s.WpfCustomerId, PaymentMatchStatus.ManualOnly, (DateTimeOffset?)null));
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Sonradan_gelen_TL_disi_havale_acik_gap_i_cozmez()
    {
        // Gap çözümü de dışlanan hareketi aday saymaz: aynı tutarlı yabancı para birimli havale dekontun gap'ini kapatmaz.
        using var db = NewDb(); var s = SeedShopper(db);
        var paidAt = DateTimeOffset.UtcNow.AddHours(-5);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 350m, paidAt);
        var recon = Recon(db);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        var eur = Tx(db, s.LicenseId, 350m, paidAt.AddHours(1), "HAVALE ornek_musteri34", currency: "EUR");

        await recon.MatchAndResolveGapAsync(eur, CancellationToken.None);

        var gap = await db.PaymentMatchGaps.AsNoTracking().SingleAsync();
        gap.ResolvedAt.Should().BeNull(); gap.ResolvedBankTransactionId.Should().BeNull();
        (await db.PaymentMatches.AsNoTracking().SingleAsync()).PaymentId.Should().BeNull();
    }

    [Fact]
    public async Task Ayni_musteriye_yeniden_dogrulanan_IBAN_baginin_LastConfirmedAt_tazelenir()
    {
        // KVKK K-6: IBAN bağı o IBAN'dan gelen son doğrulanmış havaleden 12 ay yaşar; süreler havalenin işlem tarihinden işler
        // (politika Bölüm 5). Her doğrulama süreyi doğrulanan havalenin işlem tarihine taşır.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var first = Tx(db, s.LicenseId, 100m, DateTimeOffset.UtcNow.AddDays(-2), "EFT GELEN", hash);
        var second = Tx(db, s.LicenseId, 120m, DateTimeOffset.UtcNow.AddHours(-1), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, first.Id, s.WpfCustomerId, CancellationToken.None);
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt
            .Should().Be(first.OccurredAt, "öğrenen doğrulama da süreyi havalenin işlem tarihinden başlatır, öğrenme anından değil");

        await recon.ManualMatchAsync(s.LicenseId, second.Id, s.WpfCustomerId, CancellationToken.None);

        var memory = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        memory.LastConfirmedAt.Should().Be(second.OccurredAt);
        memory.SourceBankTransactionId.Should().Be(first.Id, "ilk öğreten hareket değişmez");
    }

    [Fact]
    public async Task Daha_eski_havalenin_gec_dogrulanmasi_IBAN_baginin_suresini_geri_almaz_ne_uzatir()
    {
        // Yönetici eski bir havaleyi sonradan elle eşler: bağın süresi o havalenin işlem tarihine geri çekilmez (daha yeni
        // doğrulanmış havale var), eşleme anına da uzamaz (metin "son doğrulanmış havaleden 12 ay" diyor).
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var newer = Tx(db, s.LicenseId, 100m, DateTimeOffset.UtcNow.AddDays(-3), "EFT GELEN", hash);
        var older = Tx(db, s.LicenseId, 120m, DateTimeOffset.UtcNow.AddDays(-40), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, newer.Id, s.WpfCustomerId, CancellationToken.None);

        await recon.ManualMatchAsync(s.LicenseId, older.Id, s.WpfCustomerId, CancellationToken.None);

        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(newer.OccurredAt);
    }

    [Fact]
    public async Task Dekont_onayiyla_dogrulanan_havale_de_IBAN_bagini_tazeler()
    {
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var learned = Tx(db, s.LicenseId, 100m, DateTimeOffset.UtcNow.AddDays(-20), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, learned.Id, s.WpfCustomerId, CancellationToken.None);
        var when = DateTimeOffset.UtcNow.AddHours(-3);
        var tx = Tx(db, s.LicenseId, 450m, when, "EFT GELEN", hash);
        await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 450m, when.AddMinutes(10));

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == tx.Id)).PaymentId.Should().Be(payment.Id);
        var memory = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        memory.LastConfirmedAt.Should().Be(tx.OccurredAt, "IBAN hafızasının önerdiği müşteriye onaylanan dekont bağı doğrular");
        memory.SourceBankTransactionId.Should().Be(learned.Id);
    }

    [Fact]
    public async Task Ileri_tarihli_havale_IBAN_baginin_suresini_simdiden_ileri_tasimaz()
    {
        // Valör tarihi ileri bir hareket: bağın saklama başlangıcı şimdiye kırpılır, yoksa 12 ay işlem tarihi kadar geleceğe
        // uzardı. Öğrenmede de tazelemede de.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var future = Tx(db, s.LicenseId, 100m, DateTimeOffset.UtcNow.AddDays(2), "EFT GELEN", hash);
        var later = Tx(db, s.LicenseId, 120m, DateTimeOffset.UtcNow.AddDays(5), "EFT GELEN", hash);
        var recon = Recon(db);
        var before = DateTimeOffset.UtcNow;

        await recon.ManualMatchAsync(s.LicenseId, future.Id, s.WpfCustomerId, CancellationToken.None);

        var learned = (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt;
        learned.Should().NotBeNull();
        learned!.Value.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTimeOffset.UtcNow, "öğrenme anına kırpılır");
        await Task.Delay(20);

        await recon.ManualMatchAsync(s.LicenseId, later.Id, s.WpfCustomerId, CancellationToken.None);

        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt!.Value
            .Should().BeAfter(learned.Value, "ileri tarihli havale de bağı tazeler")
            .And.BeOnOrBefore(DateTimeOffset.UtcNow, "tazeleme de şimdiye kırpılır");
    }

    [Fact]
    public async Task Bagi_tazeleyen_eslemenin_kaldirilmasi_sureyi_kalan_son_dogrulamaya_geri_ceker()
    {
        // KVKK K-6 ("son doğrulanmış ödemeden 12 ay"): son havalenin eşlemesi kaldırılınca o artık doğrulanmış havale değildir;
        // bağın süresi onda kalmaz, kalan en yeni insan kararlı havaleye döner. Son doğrulama olmayan eşlemenin kaldırılması
        // süreyi değiştirmez.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var first = Tx(db, s.LicenseId, 100m, now.AddDays(-40), "EFT GELEN", hash);
        var middle = Tx(db, s.LicenseId, 110m, now.AddDays(-20), "EFT GELEN", hash);
        var last = Tx(db, s.LicenseId, 120m, now.AddDays(-3), "EFT GELEN", hash);
        var recon = Recon(db);
        foreach (var tx in new[] { first, middle, last })
            await recon.ManualMatchAsync(s.LicenseId, tx.Id, s.WpfCustomerId, CancellationToken.None);
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(last.OccurredAt);

        await recon.UnmatchAsync(s.LicenseId, middle.Id, CancellationToken.None);
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt
            .Should().Be(last.OccurredAt, "kaldırılan son doğrulama değildi");

        await recon.UnmatchAsync(s.LicenseId, last.Id, CancellationToken.None);

        var memory = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        memory.LastConfirmedAt.Should().Be(first.OccurredAt, "kalan tek insan kararı ilk havale; ortadakinin kararı da kalktı");
        memory.SourceBankTransactionId.Should().Be(first.Id);
        (await db.DataDestructionRecords.CountAsync()).Should().Be(0, "geri çekme veri silmez");
    }

    [Fact]
    public async Task Kalan_dogrulanmis_havale_yoksa_bagi_tazeleyen_eslemenin_kaldirilmasi_bagi_siler()
    {
        // Öğreten havale 180 günlük saklama kuralıyla silinmiş; bağın süresini yalnız tazeleyen havale taşıyor. Onun eşlemesi
        // kaldırılınca öğreten havalenin tarihi bilinmez: bağ öğrenme anıyla ya da tahmini bir tarihle tutulursa süre "son
        // doğrulanmış ödemeden 12 ay"ı aşabilir. Bağ silinir.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var source = Tx(db, s.LicenseId, 100m, now.AddDays(-200), "EFT GELEN", hash);
        var refreshing = Tx(db, s.LicenseId, 120m, now.AddDays(-3), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, source.Id, s.WpfCustomerId, CancellationToken.None);
        await recon.ManualMatchAsync(s.LicenseId, refreshing.Id, s.WpfCustomerId, CancellationToken.None);
        db.PaymentMatches.RemoveRange(await db.PaymentMatches.Where(m => m.BankTransactionId == source.Id).ToListAsync());
        db.BankTransactions.Remove(source);
        await db.SaveChangesAsync(); // saklama işinin 180 günlük silmesi

        await recon.UnmatchAsync(s.LicenseId, refreshing.Id, CancellationToken.None);

        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0);
        // Bu silme bir düzeltme değil, saklama gerekçeli imha: başlangıç artık belirlenemiyor. Silme Yönetmeliği md. 7/3 her
        // silmenin kaydını ister; yöneticinin kimliği gelmediyse yapan "admin".
        var record = await db.DataDestructionRecords.AsNoTracking().SingleAsync();
        (record.LicenseId, record.Target, record.Action, record.RowCount, record.Trigger, record.Actor).Should().Be(
            ((Guid?)s.LicenseId, "CustomerIbanMemories", DataDestruction.Actions.Deleted, 1, DataDestruction.Triggers.Retention,
                DataDestruction.AdminActor));
        record.Criterion.Should().Be("LastConfirmedAt+12ay, kaldırma, kalan doğrulama yok");
    }

    [Fact]
    public async Task Gecici_kopya_birlestikten_sonra_bagi_tazeleyen_eslemenin_kaldirilmasi_kopyadaki_bagi_siler()
    {
        // Kontrolcü kararı 26 (KVKK K-6): geçici kopya K'nın bağı birleşmede K'da kalır (S4 planı Karar 9), bağı tazeleyen
        // (doğrulayan) kararsız satır da bağla birlikte K'da kalır. Geri sarma bağı satırın Actual'ıyla arar: satır asıl kayıt W'ye
        // taşınsaydı kaldırma K'nın bağını bulamaz, süresi artık doğrulanmış sayılmayan havalede kalan bağ silinmezdi. Öğreten havale
        // 180 günlük kuralla silinmiş, kalan doğrulama yok: bağ imha kaydıyla silinir.
        using var db = NewDb(); var s = SeedShopper(db);
        var copy = await db.WpfCustomerProjections.SingleAsync(c => c.Id == s.WpfCustomerId);
        copy.CreatedByShopper = true; // shopper'ın açtığı geçici kayıt
        var canonical = OtherCustomer(db, s.LicenseId, "asil_kayit34");
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var source = Tx(db, s.LicenseId, 100m, now.AddDays(-200), "EFT GELEN", hash);
        var refreshing = Tx(db, s.LicenseId, 120m, now.AddDays(-3), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, source.Id, copy.Id, CancellationToken.None);
        await recon.ManualMatchAsync(s.LicenseId, refreshing.Id, copy.Id, CancellationToken.None);
        db.PaymentMatches.RemoveRange(await db.PaymentMatches.Where(m => m.BankTransactionId == source.Id).ToListAsync());
        db.BankTransactions.Remove(source);
        await db.SaveChangesAsync(); // saklama işinin 180 günlük silmesi
        await new CustomerIdentityMerger(db).RepointReferencesAsync(s.LicenseId, copy.Id, canonical.Id, CancellationToken.None);
        copy.MergedIntoId = canonical.Id;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).WpfCustomerId.Should().Be(copy.Id, "bağ geçici kopyada kalır");

        await recon.UnmatchAsync(s.LicenseId, refreshing.Id, CancellationToken.None);

        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0, "bağı son doğrulayan kararın kaldırılması bağı geri sarar");
        var record = await db.DataDestructionRecords.AsNoTracking().SingleAsync();
        (record.LicenseId, record.Target, record.Action, record.RowCount, record.Trigger, record.Actor).Should().Be(
            ((Guid?)s.LicenseId, "CustomerIbanMemories", DataDestruction.Actions.Deleted, 1, DataDestruction.Triggers.Retention,
                DataDestruction.AdminActor));
        record.Criterion.Should().Be("LastConfirmedAt+12ay, kaldırma, kalan doğrulama yok");
    }

    [Fact]
    public async Task Dekonta_bagli_dogrulamanin_kaldirilmasi_da_bag_suresini_geri_ceker()
    {
        // Dekont onayı IBAN hafızasının önerdiği müşteriye bağladı (doğrulanmış): bağın süresi bu havaleye taşındı. Kaldırma
        // dekontu gap'e döndürür ve süreyi kalan doğrulamaya (öğreten elle eşleme) geri çeker.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var learned = Tx(db, s.LicenseId, 100m, DateTimeOffset.UtcNow.AddDays(-20), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, learned.Id, s.WpfCustomerId, CancellationToken.None);
        var when = DateTimeOffset.UtcNow.AddHours(-3);
        var tx = Tx(db, s.LicenseId, 450m, when, "EFT GELEN", hash);
        await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 450m, when.AddMinutes(10));
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        var linked = await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == tx.Id);
        (linked.PaymentId, linked.ActualWpfCustomerId).Should().Be(((Guid?)payment.Id, (Guid?)s.WpfCustomerId));
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(tx.OccurredAt);

        await recon.UnmatchAsync(s.LicenseId, tx.Id, CancellationToken.None);

        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(learned.OccurredAt);
        (await db.PaymentMatchGaps.AsNoTracking().SingleAsync()).Reason.Should().Be(PaymentMatchGapReason.UnlinkedByAdmin);
    }

    [Fact]
    public async Task Dislanan_hareketin_eslemesini_kaldirmak_IBAN_bagina_dokunmaz()
    {
        // POS tahsilatı (dışlanan kod) elle eşlenir ama IBAN öğretmez, bağı tazelemez; kaldırılması da bağın süresine
        // dokunmaz. Bağın son doğrulaması 180 günlük kuralla silinmiş öğreten havale: dışlanan hareket son doğrulama sayılsaydı
        // kalan doğrulama bulunamaz, hâlâ geçerli bağ silinirdi.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var source = Tx(db, s.LicenseId, 100m, DateTimeOffset.UtcNow.AddDays(-200), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, source.Id, s.WpfCustomerId, CancellationToken.None);
        db.PaymentMatches.RemoveRange(await db.PaymentMatches.Where(m => m.BankTransactionId == source.Id).ToListAsync());
        db.BankTransactions.Remove(source);
        await db.SaveChangesAsync(); // saklama işinin 180 günlük silmesi
        var pos = Tx(db, s.LicenseId, 130m, DateTimeOffset.UtcNow.AddDays(-1), "POS TAHSILAT", hash, code: "CCP");
        await recon.ManualMatchAsync(s.LicenseId, pos.Id, s.WpfCustomerId, CancellationToken.None);
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(source.OccurredAt);

        await recon.UnmatchAsync(s.LicenseId, pos.Id, CancellationToken.None);

        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(source.OccurredAt);
        (await db.DataDestructionRecords.CountAsync()).Should().Be(0);
    }

    /// <summary>S2b'den önce para birimine bakılmadan verilmiş, bağı doğrulamış (işaretli) TL dışı karar; bağa dokunmaz.</summary>
    private static void PreS2bConfirmedDecision(LicenseDbContext db, Seed s, BankTransaction tx)
    {
        db.PaymentMatches.Add(new PaymentMatch { Id = Guid.NewGuid(), LicenseId = s.LicenseId, BankTransactionId = tx.Id,
            Status = PaymentMatchStatus.ManualOnly, ActualWpfCustomerId = s.WpfCustomerId, DecidedAt = tx.OccurredAt.AddHours(1),
            IbanConfirmedAt = tx.OccurredAt, Evidence = "no-signal", CreatedAt = tx.OccurredAt, UpdatedAt = tx.OccurredAt.AddHours(1) });
        db.SaveChanges();
    }

    [Fact]
    public async Task TL_disi_hareketin_dogrulamasi_kaldirmada_kalan_sayilmaz()
    {
        // KVKK K-6 "son doğrulanmış ödemeden 12 ay": TL/TRY dışı hareket doğrulama değildir. T2'nin (USD) S2b'den önce işaretlenmiş
        // kararı son doğrulama T3'ün kaldırılmasında kalan sayılmaz; öğreten havale 180 günlük kuralla silinmiş, kalan yok: bağ
        // imha kaydıyla silinir. Sayılsaydı başlangıç T2'ye geri çekilirdi (S2b'den önceki davranış).
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var source = Tx(db, s.LicenseId, 100m, now.AddDays(-200), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, source.Id, s.WpfCustomerId, CancellationToken.None);
        PreS2bConfirmedDecision(db, s, Tx(db, s.LicenseId, 110m, now.AddDays(-20), "EFT GELEN", hash, currency: "USD"));
        var t3 = Tx(db, s.LicenseId, 120m, now.AddDays(-3), "EFT GELEN", hash);
        await recon.ManualMatchAsync(s.LicenseId, t3.Id, s.WpfCustomerId, CancellationToken.None);
        db.PaymentMatches.RemoveRange(await db.PaymentMatches.Where(m => m.BankTransactionId == source.Id).ToListAsync());
        db.BankTransactions.Remove(source);
        await db.SaveChangesAsync(); // saklama işinin 180 günlük silmesi

        await recon.UnmatchAsync(s.LicenseId, t3.Id, CancellationToken.None);

        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0);
        (await db.DataDestructionRecords.AsNoTracking().SingleAsync()).Criterion
            .Should().Be("LastConfirmedAt+12ay, kaldırma, kalan doğrulama yok");
    }

    [Fact]
    public async Task TL_disi_hareketin_isaretli_karari_kaldirilinca_bagin_suresi_geri_cekilmez()
    {
        // Aynı kuralın kaldırmadaki yüzü: S2b'den önce işaretlenmiş TL dışı karar bağın son doğrulamasıysa (bağı o gün tazelemiş),
        // kaldırılması süreyi geri çekmez; dışlanan kodlu hareketin kaldırılması gibi. Süre kaldırılan kararda kalır (merge öncesi
        // sorgu (1)'in "Dogrulayan" payı; 0'dan büyükse sahip karar verir). S2b'den önce öğreten havaleye dönerdi.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var source = Tx(db, s.LicenseId, 100m, now.AddDays(-40), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, source.Id, s.WpfCustomerId, CancellationToken.None);
        var usd = Tx(db, s.LicenseId, 120m, now.AddDays(-3), "EFT GELEN", hash, currency: "USD");
        PreS2bConfirmedDecision(db, s, usd);
        (await db.CustomerIbanMemories.SingleAsync()).LastConfirmedAt = usd.OccurredAt; // o kararın tazelemesi
        await db.SaveChangesAsync();

        await recon.UnmatchAsync(s.LicenseId, usd.Id, CancellationToken.None);

        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(usd.OccurredAt);
        (await db.DataDestructionRecords.CountAsync()).Should().Be(0);
        (await RowAsync(db, usd)).IbanConfirmedAt.Should().BeNull("kaldırma kararın işaretini yine boşaltır");
    }

    /// <summary>Lisansta başka müşterinin kullanıcı adını taşıyan, bu müşterinin IBAN'ından gelen havaleyi dekonta yalnız tutar ve
    /// zamanla bağlar: kullanıcı adı katmanı IBAN hafızasıyla çatışır (öneri yok), gönderen adı açıklamada geçmez. Bağ kurulur
    /// ve müşteriye verilir, ama IBAN bağını doğrulamaz.</summary>
    private static async Task<BankTransaction> UnconfirmedReceiptLinkAsync(LicenseDbContext db, PaymentMatchReconciler recon, Seed s,
        string hash, decimal amount, DateTimeOffset when)
    {
        var tx = Tx(db, s.LicenseId, amount, when, "HAVALE mehmet_k", hash);
        await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        await recon.ReconcileApprovalAsync(Approved(db, s.LicenseId, s.ShopperId, amount, when, payer: "BILINMEYEN"), CancellationToken.None);
        var m = await db.PaymentMatches.AsNoTracking().SingleAsync(x => x.BankTransactionId == tx.Id);
        (m.ActualWpfCustomerId, m.ProposedWpfCustomerId, m.PaymentId is null).Should().Be(((Guid?)s.WpfCustomerId, (Guid?)null, false),
            "dekont bağı kuruldu, öneri çatışmadan yok");
        return tx;
    }

    [Fact]
    public async Task Dogrulamayan_dekont_bagi_kaldirmada_kalan_dogrulama_sayilmaz()
    {
        // KVKK K-6 "son doğrulanmış ödemeden 12 ay": A bağı öğretti, N dekontla yalnız tutar ve zamanla bağlandı (doğrulamadı,
        // tazelemedi), B elle eşlendi ve bağın başlangıcı oldu. B'nin eşlemesi kaldırılınca başlangıç son gerçek doğrulamaya
        // (A) döner. N insan kararlı olduğu için kalan doğrulama sayılsaydı bağ A'dan ~90 gün fazla yaşardı.
        using var db = NewDb(); var s = SeedShopper(db);
        OtherCustomer(db, s.LicenseId, "mehmet_k");
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var a = Tx(db, s.LicenseId, 100m, now.AddDays(-100), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, a.Id, s.WpfCustomerId, CancellationToken.None);
        var n = await UnconfirmedReceiptLinkAsync(db, recon, s, hash, 210m, now.AddDays(-10));
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(a.OccurredAt, "N tazelemedi");
        var b = Tx(db, s.LicenseId, 120m, now.AddDays(-3), "EFT GELEN", hash);
        await recon.ManualMatchAsync(s.LicenseId, b.Id, s.WpfCustomerId, CancellationToken.None);
        async Task<DateTimeOffset?> MarkOf(BankTransaction t)
            => (await db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == t.Id)).IbanConfirmedAt;
        (await MarkOf(a)).Should().Be(a.OccurredAt, "öğreten karar işaretlenir");
        (await MarkOf(n)).Should().BeNull("doğrulamayan karar işaretlenmez");
        (await MarkOf(b)).Should().Be(b.OccurredAt, "tazeleyen karar işaretlenir");

        await recon.UnmatchAsync(s.LicenseId, b.Id, CancellationToken.None);

        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(a.OccurredAt);
        (await MarkOf(b)).Should().BeNull("kaldırma işareti boşaltır");
    }

    [Fact]
    public async Task Dogrulamayan_dekont_baginin_kaldirilmasi_gecerli_bagi_silmez()
    {
        // A bağı öğretti, 180 günlük kuralla silindi; bağın başlangıcı A. Daha yeni N dekontla yalnız tutar ve zamanla bağlandı:
        // bağı doğrulamadı. N'nin eşlemesi kaldırılınca N son doğrulama sanılsaydı kalan doğrulama boş çıkar, hâlâ geçerli bağ
        // silinirdi.
        using var db = NewDb(); var s = SeedShopper(db);
        OtherCustomer(db, s.LicenseId, "mehmet_k");
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var a = Tx(db, s.LicenseId, 100m, DateTimeOffset.UtcNow.AddDays(-200), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, a.Id, s.WpfCustomerId, CancellationToken.None);
        db.PaymentMatches.RemoveRange(await db.PaymentMatches.Where(m => m.BankTransactionId == a.Id).ToListAsync());
        db.BankTransactions.Remove(a);
        await db.SaveChangesAsync(); // saklama işinin 180 günlük silmesi
        var n = await UnconfirmedReceiptLinkAsync(db, recon, s, hash, 210m, DateTimeOffset.UtcNow.AddDays(-3));

        await recon.UnmatchAsync(s.LicenseId, n.Id, CancellationToken.None);

        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(a.OccurredAt);
        (await db.DataDestructionRecords.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task P1_oncesi_ogreten_havale_isaretsiz_de_kalan_dogrulama_sayilir()
    {
        // P1'den önce öğrenilmiş bağ: LastConfirmedAt boş, öğreten kararın doğrulama işareti yok (sütun yoktu). Öğreten havale
        // tanımı gereği doğrulamadır. P1'den sonra B bağı tazeledi; B'nin eşlemesi kaldırılınca bağ silinmez, başlangıç öğreten
        // havaleye (işlem tarihi, öğrenme anına kırpılmış) döner.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var source = Tx(db, s.LicenseId, 100m, now.AddDays(-60), "EFT GELEN", hash);
        db.PaymentMatches.Add(new PaymentMatch { Id = Guid.NewGuid(), LicenseId = s.LicenseId, BankTransactionId = source.Id,
            ActualWpfCustomerId = s.WpfCustomerId, DecidedAt = now.AddDays(-30), Status = PaymentMatchStatus.ManualOnly,
            CreatedAt = now.AddDays(-60), UpdatedAt = now.AddDays(-30) });
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = s.WpfCustomerId,
            IbanHash = hash, IbanMasked = "TR..", LearnedFrom = IbanMemorySource.ManualMatch, SourceBankTransactionId = source.Id,
            CreatedAt = now.AddDays(-30) });
        db.SaveChanges();
        var b = Tx(db, s.LicenseId, 120m, now.AddDays(-3), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, b.Id, s.WpfCustomerId, CancellationToken.None);
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(b.OccurredAt);

        await recon.UnmatchAsync(s.LicenseId, b.Id, CancellationToken.None);

        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(source.OccurredAt);
        (await db.DataDestructionRecords.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Baska_musteriye_kayitli_bagin_suresi_kaldirmayla_degismez()
    {
        // IBAN'ın bağı başka müşterinin: elle eşleme onu ezmez, tazelemez (çelişki). Kaldırma da o bağa dokunmaz; bağ yalnız
        // IBAN'la aransaydı başka müşterinin bağı geri çekilir ya da silinirdi.
        using var db = NewDb(); var s = SeedShopper(db);
        var other = OtherCustomer(db, s.LicenseId, "mehmet_k");
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var confirmedAt = DateTimeOffset.UtcNow.AddDays(-50);
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = other.Id,
            IbanHash = hash, IbanMasked = "TR..", LearnedFrom = IbanMemorySource.ManualMatch, CreatedAt = confirmedAt,
            LastConfirmedAt = confirmedAt });
        db.SaveChanges();
        var tx = Tx(db, s.LicenseId, 140m, DateTimeOffset.UtcNow.AddDays(-3), "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, tx.Id, s.WpfCustomerId, CancellationToken.None);

        await recon.UnmatchAsync(s.LicenseId, tx.Id, CancellationToken.None);

        var memory = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        (memory.WpfCustomerId, memory.LastConfirmedAt).Should().Be((other.Id, (DateTimeOffset?)confirmedAt));
        (await db.DataDestructionRecords.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Kesme_anindan_once_cekilmis_hareketin_ozeti_IBAN_ogretmez()
    {
        // KVKK Ö-7: Görev 11'den önce çekilen hareketin özeti maskeli IBAN'dan üretilmiş olabilir; --reset-iban-memory'den sonra
        // ondan yeniden öğrenilen bağ farklı gönderenleri tek müşteriye bağlardı.
        using var db = NewDb(); var s = SeedShopper(db);
        var tx = Tx(db, s.LicenseId, 100m, DateTimeOffset.UtcNow.AddHours(-1), "EFT GELEN", Hasher.HashIban(BankHasherTests.TestIban()));
        tx.CounterpartyIbanHashValid = false;
        db.SaveChanges();

        await Recon(db).ManualMatchAsync(s.LicenseId, tx.Id, s.WpfCustomerId, CancellationToken.None);

        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0);
        (await db.PaymentMatches.AsNoTracking().SingleAsync()).IbanConfirmedAt.Should().BeNull("doğrulama sayılmaz");
    }

    [Fact]
    public async Task Kesme_anindan_once_cekilmis_hareket_mevcut_bagi_tazelemez()
    {
        // Aynı kapı tazelemeyi de keser: eski hareketin özeti maskeli kaynaklı olabilir, "aynı IBAN'dan yeni doğrulama" sayılmaz.
        // Hata yönü erken silmedir (bağ son geçerli doğrulamadan 12 ay yaşar).
        using var db = NewDb(); var s = SeedShopper(db);
        var iban = BankHasherTests.TestIban();
        var hash = Hasher.HashIban(iban)!;
        var confirmedAt = DateTimeOffset.UtcNow.AddDays(-50);
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = s.WpfCustomerId,
            IbanHash = hash, IbanMasked = BankHasher.MaskIban(iban), LearnedFrom = IbanMemorySource.ManualMatch, CreatedAt = confirmedAt,
            LastConfirmedAt = confirmedAt });
        db.SaveChanges();
        var tx = Tx(db, s.LicenseId, 100m, DateTimeOffset.UtcNow.AddDays(-3), "EFT GELEN", hash);
        tx.CounterpartyIbanHashValid = false;
        db.SaveChanges();

        await Recon(db).ManualMatchAsync(s.LicenseId, tx.Id, s.WpfCustomerId, CancellationToken.None);

        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LastConfirmedAt.Should().Be(confirmedAt);
        (await db.PaymentMatches.AsNoTracking().SingleAsync()).IbanConfirmedAt.Should().BeNull("doğrulama sayılmaz");
    }

    [Fact]
    public async Task Durdurulmus_baglantida_gap_cozulmez_onay_bagdastirilmaz_elle_esleme_reddedilir()
    {
        // KVKK K-6: durdurulmuş bağlantının saklı hareketi 30 günlük beklemede işlenmez: gap çözümü dekontu bağlamaz, yeni onay gap
        // yazmaz, elle eşleme IBAN öğretmez ve LastConfirmedAt'i tazelemez. Bağlantısı hiç olmayan lisans bugünkü gibi (ilk onay).
        using var db = NewDb(); var s = SeedShopper(db);
        var paidAt = DateTimeOffset.UtcNow.AddHours(-5);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 750m, paidAt);
        var recon = Recon(db);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);   // bağlantı yok: NoCandidate gap'i (bugünkü davranış)
        (await db.PaymentMatchGaps.SingleAsync()).PaymentId.Should().Be(payment.Id);
        db.ObifinConnections.Add(new ObifinConnection { Id = Guid.NewGuid(), LicenseId = s.LicenseId, BaseUrl = "https://obifin.invalid",
            UserCode = $"u-{Guid.NewGuid():N}", Status = ObifinConnectionStatus.Disabled, DisabledAt = DateTimeOffset.UtcNow.AddDays(-1),
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        db.SaveChanges();
        var late = Tx(db, s.LicenseId, 750m, paidAt.AddHours(4), "HAVALE ornek_musteri34", Hasher.HashIban(BankHasherTests.TestIban()));
        var second = Approved(db, s.LicenseId, s.ShopperId, 120m, DateTimeOffset.UtcNow.AddHours(-1));

        await recon.TryResolveGapAsync(late, CancellationToken.None);
        await recon.ReconcileApprovalAsync(second, CancellationToken.None);
        var manual = () => recon.ManualMatchAsync(s.LicenseId, late.Id, s.WpfCustomerId, CancellationToken.None);

        await manual.Should().ThrowAsync<ObifinValidationException>().WithMessage(PaymentMatchReconciler.MatchingStoppedMessage);
        (await db.PaymentMatchGaps.SingleAsync()).ResolvedAt.Should().BeNull("gap çözülmedi");
        (await db.PaymentMatchGaps.AnyAsync(g => g.PaymentId == second.Id)).Should().BeFalse("durdurulmuş bağlantıda yeni gap yok");
        (await db.PaymentMatches.AnyAsync(m => m.PaymentId != null || m.ActualWpfCustomerId != null)).Should().BeFalse();
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Durdurulmus_baglantida_kaldirma_acik_kalir_oneri_yeniden_hesaplanmaz()
    {
        // KVKK K-6: kapı yazan yolları kapatır; kaldırma bağ siler, durdurulmuş bağlantıda da çalışır. Ardından yeniden hesap
        // koşmaz: saklı hareketin açıklamasından ve IBAN hafızasından yeni öneri yazmak durdurulmuş bağlantının verisini işlemek
        // olurdu. Satır öneri yok kalır, UnmatchAsync false döner (sayfa "öneri yeniden hesaplanmadı" der).
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var tx = Tx(db, s.LicenseId, 500m, DateTimeOffset.UtcNow.AddHours(-3), "HAVALE ornek_musteri34", hash);
        var recon = Recon(db);
        await recon.ManualMatchAsync(s.LicenseId, tx.Id, s.WpfCustomerId, CancellationToken.None);   // bağlantısız: bugünkü gibi
        db.ObifinConnections.Add(new ObifinConnection { Id = Guid.NewGuid(), LicenseId = s.LicenseId, BaseUrl = "https://obifin.invalid",
            UserCode = $"u-{Guid.NewGuid():N}", Status = ObifinConnectionStatus.Disabled, DisabledAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        db.SaveChanges();
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(1);

        var recomputed = await recon.UnmatchAsync(s.LicenseId, tx.Id, CancellationToken.None);

        recomputed.Should().BeFalse("durdurulmuş bağlantıda yeniden hesap bilerek atlanır");
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0, "kaldırma öğrettiği bağı siler");
        var row = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (row.ActualWpfCustomerId, row.Status, row.ProposedWpfCustomerId)
            .Should().Be(((Guid?)null, PaymentMatchStatus.NoProposal, (Guid?)null), "açıklamadaki kullanıcı adından öneri yazılmaz");
    }

    [Fact]
    public async Task Kaldirmadan_sonra_yeniden_hesap_etkin_baglantida_oneri_yazar()
    {
        // Kapının karşı yüzü: bağlantı eşleştirmeye açıksa kaldırma öneriyi yeniden hesaplar (açıklamadaki kullanıcı adı).
        using var db = NewDb(); var s = SeedShopper(db);
        var tx = Tx(db, s.LicenseId, 500m, DateTimeOffset.UtcNow.AddHours(-3), "HAVALE ornek_musteri34");
        var recon = Recon(db);
        db.ObifinConnections.Add(new ObifinConnection { Id = Guid.NewGuid(), LicenseId = s.LicenseId, BaseUrl = "https://obifin.invalid",
            UserCode = $"u-{Guid.NewGuid():N}", Status = ObifinConnectionStatus.Verified,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        db.SaveChanges();
        await recon.ManualMatchAsync(s.LicenseId, tx.Id, s.WpfCustomerId, CancellationToken.None);

        (await recon.UnmatchAsync(s.LicenseId, tx.Id, CancellationToken.None)).Should().BeTrue();

        var row = await db.PaymentMatches.AsNoTracking().SingleAsync();
        (row.Status, row.ProposedWpfCustomerId).Should().Be((PaymentMatchStatus.Proposed, (Guid?)s.WpfCustomerId));
    }

    // ---- IBAN hafızası değişince aynı IBAN'ın kararsız satırları yeniden değerlendirilir (27.10) ----

    /// <summary>Eşleştiricinin IBAN hafızası yokken hesapladığı kararsız satır. <paramref name="hashValid"/> false: özet KVKK Ö-7
    /// kesme anından (22.10) önce çekilmiş.</summary>
    private static async Task<BankTransaction> UndecidedAsync(LicenseDbContext db, PaymentMatchReconciler recon, Guid lic, string? hash,
        DateTimeOffset when, string desc = "EFT GELEN", bool hashValid = true)
    {
        var tx = Tx(db, lic, 100m, when, desc, hash);
        if (!hashValid) { tx.CounterpartyIbanHashValid = false; db.SaveChanges(); }
        await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        return tx;
    }

    private static Task<PaymentMatch> RowAsync(LicenseDbContext db, BankTransaction tx)
        => db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == tx.Id);

    [Fact]
    public async Task Elle_esleme_IBAN_ogrenince_ayni_IBANdan_gelen_eski_kararsiz_havaleler_bu_musteriye_onerilir()
    {
        // Burak 27.10: "bir ödemeyi eşleştiriyorum ama aynı kişinin diğer ödemeleri eşleşmiyor". Eşleştirici hafızayı yalnız hesap
        // anında okuyordu; bağ öğrenilince aynı IBAN'ın kararsız satırları yeniden değerlendirilir. Kesmeden önce çekilmiş havale de
        // (özeti HashValid=false): geçerli bağın özetine eşitlik aynı tam IBAN demektir. Öneri alır, öğretmez.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var recon = Recon(db);
        var older = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-6));
        var legacy = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-9), hashValid: false);
        (await RowAsync(db, older)).Status.Should().Be(PaymentMatchStatus.NoProposal, "ön koşul: hafıza yokken öneri yok");
        var target = Tx(db, s.LicenseId, 140m, now.AddHours(-2), "EFT GELEN", hash);

        var result = await recon.ManualMatchAsync(s.LicenseId, target.Id, s.WpfCustomerId, CancellationToken.None);

        result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.Learned, Reevaluated: 2, ProposedToCustomer: 2));
        foreach (var tx in new[] { older, legacy })
        {
            var row = await RowAsync(db, tx);
            (row.Status, row.Layer, row.Confidence, row.ProposedWpfCustomerId).Should().Be(
                (PaymentMatchStatus.Proposed, PaymentMatchLayer.IbanMemory, PaymentMatcher.IbanConfidence, (Guid?)s.WpfCustomerId));
            row.Evidence.Should().Be("iban-memory" + PaymentMatcher.ReevaluationEvidenceSuffix, "sonradan üretilen öneri ayrışır");
            (row.ActualWpfCustomerId, row.DecidedAt, row.PaymentId).Should().Be(
                ((Guid?)null, (DateTimeOffset?)null, (Guid?)null), "otomatik karar yok, yalnız öneri");
        }
        var memory = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        (memory.WpfCustomerId, memory.SourceBankTransactionId).Should().Be((s.WpfCustomerId, (Guid?)target.Id),
            "yeniden değerlendirme öğretmez, zincirleme öğrenme yok");
    }

    [Fact]
    public async Task Yeniden_degerlendirmede_aciklamadaki_kullanici_adi_ayni_musteriyse_guven_artar_baskasiysa_oneri_duser()
    {
        // Eşleştiricinin kuralı aynen: kullanıcı adı + hafıza aynı müşteri → 0.98; çelişirse öneri yok (belirsizlik tahminle
        // çözülmez). Var olan bir kullanıcı adı önerisi bilinçli olarak "öneri yok"a inebilir.
        using var db = NewDb(); var s = SeedShopper(db);
        OtherCustomer(db, s.LicenseId, "mehmet_k");
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var recon = Recon(db);
        var same = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-2), "HAVALE ornek_musteri34");
        var conflicting = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-3), "HAVALE mehmet_k");
        var target = Tx(db, s.LicenseId, 140m, now.AddHours(-2), "EFT GELEN", hash);

        var result = await recon.ManualMatchAsync(s.LicenseId, target.Id, s.WpfCustomerId, CancellationToken.None);

        result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.Learned, Reevaluated: 2, ProposedToCustomer: 1));
        var both = await RowAsync(db, same);
        (both.Status, both.Confidence, both.Evidence).Should().Be((PaymentMatchStatus.Proposed, PaymentMatcher.BothConfidence,
            "username=ornekmusteri34;iban-memory" + PaymentMatcher.ReevaluationEvidenceSuffix));
        var conflict = await RowAsync(db, conflicting);
        (conflict.Status, conflict.ProposedWpfCustomerId, conflict.Evidence).Should().Be((PaymentMatchStatus.NoProposal, (Guid?)null,
            "conflict:username=mehmetk,iban-memory" + PaymentMatcher.ReevaluationEvidenceSuffix));
    }

    [Fact]
    public async Task Yeniden_degerlendirme_insan_kararina_dekonta_baska_lisansa_baska_IBANa_aciklamasi_silinmise_ve_pencere_disina_dokunmaz()
    {
        using var db = NewDb(); var s = SeedShopper(db);
        var other = OtherCustomer(db, s.LicenseId, "mehmet_k");
        var foreign = SeedShopper(db, "baska_yayinci");
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var stamp = now.AddDays(-1);
        var recon = Recon(db);
        BankTransaction Decided(PaymentMatchStatus status, Guid? actual, Guid? paymentId, Guid? proposed = null)
        {
            var tx = Tx(db, s.LicenseId, 100m, now.AddDays(-4), "EFT GELEN", hash);
            db.PaymentMatches.Add(new PaymentMatch { Id = Guid.NewGuid(), LicenseId = s.LicenseId, BankTransactionId = tx.Id, Status = status,
                ProposedWpfCustomerId = proposed, ActualWpfCustomerId = actual, DecidedAt = stamp, PaymentId = paymentId,
                Evidence = "no-signal", CreatedAt = stamp, UpdatedAt = stamp });
            db.SaveChanges();
            return tx;
        }
        var untouched = new[]
        {
            Decided(PaymentMatchStatus.ManualOnly, other.Id, null),
            Decided(PaymentMatchStatus.Contradicted, s.WpfCustomerId, null, proposed: other.Id),
            Decided(PaymentMatchStatus.ConfirmedByHuman, s.WpfCustomerId, Guid.NewGuid()),
            // KVKK silmesinin müşterisini boşalttığı karar: kilit DecidedAt'tir.
            Decided(PaymentMatchStatus.ConfirmedByHuman, null, null),
            await UndecidedAsync(db, recon, foreign.LicenseId, hash, now.AddDays(-2)),
            // Aynı lisans, başka IBAN: bağ ona ait değil.
            await UndecidedAsync(db, recon, s.LicenseId, Hasher.HashIban(BankHasherTests.TestIban())!, now.AddDays(-2)),
            await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-(BankMatchSweepJob.LookbackDays + 1))),
        }.ToList();
        var purged = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-2), "HAVALE ornek_musteri34");
        BankSubjectScrub.Transaction(purged, now); db.SaveChanges(); // saklama ya da kişi silmesi açıklamayı boşalttı
        untouched.Add(purged);
        var before = await db.PaymentMatches.AsNoTracking().ToDictionaryAsync(m => m.BankTransactionId);
        var target = Tx(db, s.LicenseId, 140m, now.AddHours(-2), "EFT GELEN", hash);

        var result = await recon.ManualMatchAsync(s.LicenseId, target.Id, s.WpfCustomerId, CancellationToken.None);

        result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.Learned));
        foreach (var tx in untouched)
            (await RowAsync(db, tx)).Should().BeEquivalentTo(before[tx.Id], o => o.Excluding(m => m.BankTransaction), tx.Id.ToString());
    }

    [Fact]
    public async Task TL_disi_hareket_ayni_IBANin_yeniden_degerlendirmesine_girmez()
    {
        // Dışlanan hareket aynı IBAN'ın yeniden değerlendirmesinde atlanır ve sayılmaz: TL dışı hareket de. S2b'den önce bağı
        // öğreten elle eşleme ona IBAN hafızasından öneri yazardı.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var recon = Recon(db);
        var usd = Tx(db, s.LicenseId, 100m, now.AddDays(-5), "EFT GELEN", hash, currency: "USD");
        await recon.Matcher.MatchAsync(usd, CancellationToken.None);
        var before = await RowAsync(db, usd);
        var target = Tx(db, s.LicenseId, 140m, now.AddHours(-2), "EFT GELEN", hash);

        var result = await recon.ManualMatchAsync(s.LicenseId, target.Id, s.WpfCustomerId, CancellationToken.None);

        result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.Learned));
        (await RowAsync(db, usd)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction));
    }

    [Theory]
    [InlineData(ManualMatchIbanOutcome.LegacyHash)]
    [InlineData(ManualMatchIbanOutcome.Excluded)]
    [InlineData(ManualMatchIbanOutcome.NoValidIban)]
    public async Task IBAN_ogrenilmeyen_elle_esleme_yeniden_degerlendirme_tetiklemez_ve_nedenini_soyler(ManualMatchIbanOutcome outcome)
    {
        // Kesmeden önce çekilmiş özet (KVKK Ö-7), dışlanan kod (POS) ve IBAN'sız ya da maskeli havale (özet yok) hiçbir şey öğretmez:
        // aynı IBAN'ın satırlarına dokunulmaz. Sayfa nedeni gösterir. Başka kişiye kayıtlı IBAN'ın kolu S3b'de kişi düzeyine geçti
        // (Golge_ogrenme_kisi_duzeyinde; S3b planı Karar 1).
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var recon = Recon(db);
        var older = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-5));
        var before = await RowAsync(db, older);
        var target = Tx(db, s.LicenseId, 140m, now.AddHours(-2), "EFT GELEN", outcome == ManualMatchIbanOutcome.NoValidIban ? null : hash,
            code: outcome == ManualMatchIbanOutcome.Excluded ? "CCP" : null);
        if (outcome == ManualMatchIbanOutcome.LegacyHash) { target.CounterpartyIbanHashValid = false; db.SaveChanges(); }

        var result = await recon.ManualMatchAsync(s.LicenseId, target.Id, s.WpfCustomerId, CancellationToken.None);

        result.Should().Be(new ManualMatchResult(outcome));
        (await RowAsync(db, target)).ActualWpfCustomerId.Should().Be(s.WpfCustomerId, "karar her durumda yazılır");
        (await RowAsync(db, older)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction));
        (await db.CustomerIbanMemories.CountAsync(m => m.WpfCustomerId == s.WpfCustomerId)).Should().Be(0);
    }

    [Fact]
    public async Task Bagi_tazeleyen_elle_esleme_bagdan_once_hesaplanmis_satirlari_hemen_yeniden_degerlendirir_sonrakilere_dokunmaz()
    {
        // Bağ dekont onayıyla öğrenildiyse ya da bu düzeltmeden önce kurulduysa bağdan önce hesaplanmış satırlar onu görmedi:
        // Burak'ın şikâyet ettiği belirti ("eşledim, diğerleri değişmedi") saatlik tarama koşana dek sürmesin. Tazeleme bağı
        // değiştirmez; bağdan sonra hesaplananlar onu zaten gördü, dokunulmaz.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var recon = Recon(db);
        var before = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-6));
        // Dekont onayının öğrettiği bağ gibi: öğreten havale ayrı, bağ satırlar hesaplandıktan sonra kuruldu.
        var source = Tx(db, s.LicenseId, 120m, now.AddDays(-4), "EFT GELEN", hash);
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = s.WpfCustomerId,
            IbanHash = hash, IbanMasked = "TR..", LearnedFrom = IbanMemorySource.HumanApproval, SourceBankTransactionId = source.Id,
            CreatedAt = DateTimeOffset.UtcNow, LastConfirmedAt = source.OccurredAt });
        db.SaveChanges();
        var after = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-3));
        var afterRow = await RowAsync(db, after);
        afterRow.Evidence.Should().Be("iban-memory", "ön koşul: bağdan sonra hesaplanan satır onu gördü");
        var second = Tx(db, s.LicenseId, 130m, now.AddDays(-1), "EFT GELEN", hash);

        var result = await recon.ManualMatchAsync(s.LicenseId, second.Id, s.WpfCustomerId, CancellationToken.None);

        result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.Refreshed, Reevaluated: 1, ProposedToCustomer: 1));
        var row = await RowAsync(db, before);
        (row.Status, row.ProposedWpfCustomerId, row.Evidence).Should().Be((PaymentMatchStatus.Proposed, (Guid?)s.WpfCustomerId,
            "iban-memory" + PaymentMatcher.ReevaluationEvidenceSuffix));
        (await RowAsync(db, after)).Should().BeEquivalentTo(afterRow, o => o.Excluding(m => m.BankTransaction));
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).SourceBankTransactionId.Should().Be(source.Id, "tazeleme bağı değiştirmez");
    }

    [Fact]
    public async Task Yeniden_degerlendirme_eslesmeyen_aciklamanin_saklama_sinirindan_bir_gun_icerde_kalir()
    {
        // Saklama işi eşleşmeyen havalenin açıklamasını işlem tarihi + 30 günde, satırın jetonunu ilerletmeden siler: sınırdaki satırın
        // yeniden hesabı onunla çakışmasız yarışıp silinmiş metinden türeyen kanıtı (kullanıcı adı anahtarı) geri yazabilirdi.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var recon = Recon(db);
        var edge = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-(BankMatchSweepJob.LookbackDays - 0.5)));
        var inside = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-(BankMatchSweepJob.LookbackDays - 1.5)));
        var edgeBefore = await RowAsync(db, edge);
        var target = Tx(db, s.LicenseId, 140m, now.AddHours(-2), "EFT GELEN", hash);

        var result = await recon.ManualMatchAsync(s.LicenseId, target.Id, s.WpfCustomerId, CancellationToken.None);

        result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.Learned, Reevaluated: 1, ProposedToCustomer: 1));
        (await RowAsync(db, edge)).Should().BeEquivalentTo(edgeBefore, o => o.Excluding(m => m.BankTransaction));
        (await RowAsync(db, inside)).Layer.Should().Be(PaymentMatchLayer.IbanMemory);
    }

    [Fact]
    public async Task Insan_kararli_satirin_yeniden_degerlendirmesi_null_doner_ve_satira_dokunmaz()
    {
        // Seçimden sonra araya insan kararı girdiyse eşleştirici satıra dokunmadan döner; sayaçlar (sayfa bildirimi, tarama günlüğü)
        // onu yeniden değerlendirilmiş saymasın.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var recon = Recon(db);
        var tx = Tx(db, s.LicenseId, 140m, DateTimeOffset.UtcNow.AddDays(-1), "EFT GELEN", hash);
        await recon.ManualMatchAsync(s.LicenseId, tx.Id, s.WpfCustomerId, CancellationToken.None);
        var before = await RowAsync(db, tx);

        (await recon.ReevaluateUndecidedAsync(tx, CancellationToken.None)).Should().BeNull();

        (await RowAsync(db, tx)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction));
    }

    [Fact]
    public async Task Bagi_sure_geri_cekmesiyle_silen_kaldirma_da_o_bagdan_gelen_onerileri_geri_alir()
    {
        // Kaldırmanın bağ silmesinin ikinci yolu (RewindIbanConfirmationAsync): kaldırılan karar başka havalenin öğrettiği bağın son
        // doğrulamasıysa ve kalan doğrulama yoksa (öğreten havale 180 günlük kuralla silinmiş) bağ imha kaydıyla silinir. O bağdan
        // gelen öneriler de geri alınır.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var recon = Recon(db);
        // Öğreten havale saklamayla silinmiş: kaynak kimliği hiçbir harekette yok.
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = s.WpfCustomerId,
            IbanHash = hash, IbanMasked = "TR..", LearnedFrom = IbanMemorySource.ManualMatch, SourceBankTransactionId = Guid.NewGuid(),
            CreatedAt = now.AddDays(-200), LastConfirmedAt = now.AddDays(-190) });
        db.SaveChanges();
        var target = Tx(db, s.LicenseId, 140m, now.AddDays(-2), "EFT GELEN", hash);
        (await recon.ManualMatchAsync(s.LicenseId, target.Id, s.WpfCustomerId, CancellationToken.None)).Iban
            .Should().Be(ManualMatchIbanOutcome.Refreshed, "ön koşul: karar bağın son doğrulaması");
        var proposed = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-1));
        (await RowAsync(db, proposed)).Layer.Should().Be(PaymentMatchLayer.IbanMemory, "ön koşul: bağdan öneri aldı");

        (await recon.UnmatchAsync(s.LicenseId, target.Id, CancellationToken.None)).Should().BeTrue();

        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0, "kalan doğrulama yok: bağ silindi");
        var row = await RowAsync(db, proposed);
        (row.Status, row.ProposedWpfCustomerId, row.Evidence).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, "no-signal" + PaymentMatcher.ReevaluationEvidenceSuffix));
    }

    [Fact]
    public async Task Bagi_silen_kaldirma_o_bagdan_gelen_onerileri_geri_alir()
    {
        // Hatalı bir elle eşleme yanlış önerileri yayar; kaldırma bağı silince o bağdan gelen öneriler de geri alınır. Kullanıcı
        // adı önerisi kalır, yalnız hafıza payı düşer.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var recon = Recon(db);
        var plain = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-5));
        var named = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-4), "HAVALE ornek_musteri34");
        var target = Tx(db, s.LicenseId, 140m, now.AddHours(-2), "EFT GELEN", hash);
        await recon.ManualMatchAsync(s.LicenseId, target.Id, s.WpfCustomerId, CancellationToken.None);
        (await RowAsync(db, plain)).Layer.Should().Be(PaymentMatchLayer.IbanMemory, "ön koşul: bağdan öneri aldı");

        (await recon.UnmatchAsync(s.LicenseId, target.Id, CancellationToken.None)).Should().BeTrue();

        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0);
        var p = await RowAsync(db, plain);
        (p.Status, p.ProposedWpfCustomerId, p.Evidence).Should().Be(
            (PaymentMatchStatus.NoProposal, (Guid?)null, "no-signal" + PaymentMatcher.ReevaluationEvidenceSuffix));
        var n = await RowAsync(db, named);
        (n.Status, n.Confidence, n.Evidence).Should().Be((PaymentMatchStatus.Proposed, PaymentMatcher.UsernameConfidence,
            "username=ornekmusteri34" + PaymentMatcher.ReevaluationEvidenceSuffix));
    }

    [Fact]
    public async Task Durdurulmus_baglantida_kaldirma_ayni_IBANin_satirlarini_yeniden_degerlendirmez()
    {
        // KVKK K-6: durdurulmuş bağlantının saklı verisi işlenmez. Bağ silinir, öbür satırlar olduğu gibi kalır; bağlantı yeniden
        // etkinleşince telafi taraması ("iban-memory" kanıtlı, bağı olmayan satır) onları düzeltir.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var recon = Recon(db);
        var older = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-5));
        var target = Tx(db, s.LicenseId, 140m, now.AddHours(-2), "EFT GELEN", hash);
        await recon.ManualMatchAsync(s.LicenseId, target.Id, s.WpfCustomerId, CancellationToken.None);
        var before = await RowAsync(db, older);
        before.Layer.Should().Be(PaymentMatchLayer.IbanMemory);
        db.ObifinConnections.Add(new ObifinConnection { Id = Guid.NewGuid(), LicenseId = s.LicenseId, BaseUrl = "https://obifin.invalid",
            UserCode = $"u-{Guid.NewGuid():N}", Status = ObifinConnectionStatus.Disabled, DisabledAt = now,
            CreatedAt = now, UpdatedAt = now });
        db.SaveChanges();

        (await recon.UnmatchAsync(s.LicenseId, target.Id, CancellationToken.None)).Should().BeFalse();

        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0, "kaldırma bağı siler");
        (await RowAsync(db, older)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction));
    }

    [Fact]
    public async Task Yeniden_degerlendirme_duserse_karar_ve_ogrenilen_bag_kalir_sonuc_bunu_soyler()
    {
        // Karar kaydedildikten SONRA, denemenin dışında koşar (kaldırmanın yeniden hesabıyla aynı kalıp): düşerse karar geri
        // alınmaz, "çakışma" diye raporlanmaz; günlüğe yalnız kimlik ve istisna türü. Telafi taraması tamamlar.
        var failure = new ReevaluationFailure();
        using var db = NewDb(failure); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var log = new LogRecorder<PaymentMatchReconciler>();
        var recon = Recon(db, log);
        var older = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-5), "EFT GELEN gizli_metin");
        var target = Tx(db, s.LicenseId, 140m, now.AddHours(-2), "EFT GELEN", hash);
        await recon.Matcher.MatchAsync(target, CancellationToken.None);
        failure.Armed = true;

        var result = await recon.ManualMatchAsync(s.LicenseId, target.Id, s.WpfCustomerId, CancellationToken.None);

        failure.Fired.Should().Be(1);
        result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.Learned, ReevaluationFailed: true));
        (await RowAsync(db, target)).ActualWpfCustomerId.Should().Be(s.WpfCustomerId);
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).SourceBankTransactionId.Should().Be(target.Id);
        (await RowAsync(db, older)).Status.Should().Be(PaymentMatchStatus.NoProposal);
        db.ChangeTracker.Entries<PaymentMatch>().Should().NotContain(e => e.State != EntityState.Unchanged, "düşen yazı izde kalmaz");
        var warning = log.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle().Subject.Message;
        warning.Should().Contain(target.Id.ToString()).And.Contain(nameof(DbUpdateException)).And.NotContain("gizli_metin");
    }

    [Fact]
    public async Task Secimden_sonra_aciklamasi_silinen_hareket_yeniden_degerlendirilmez()
    {
        // Seçim izlenmeden yapılır; tarama yüzlerce satırı sırayla işlerken saklama işi ya da KVKK silmesi açıklamayı boşaltabilir.
        // Seçimdeki açıklamayla hesaplanan öneri silinmiş metnin izini (kullanıcı adı anahtarı) kanıta geri taşırdı.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var recon = Recon(db);
        var tx = await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-2), "HAVALE ornek_musteri34");
        var snapshot = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id);
        var before = await RowAsync(db, tx);
        BankSubjectScrub.Transaction(tx, now);
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = s.WpfCustomerId,
            IbanHash = hash, IbanMasked = "TR..", LearnedFrom = IbanMemorySource.ManualMatch, CreatedAt = now });
        db.SaveChanges();

        (await recon.ReevaluateUndecidedAsync(snapshot, CancellationToken.None)).Should().BeNull();

        (await RowAsync(db, tx)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction));
    }

    [Fact]
    public async Task Tetik_basina_en_fazla_100_satir_yeniden_degerlendirilir_kalani_taramaya_kalir()
    {
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var recon = Recon(db);
        for (var i = 0; i <= PaymentMatchReconciler.MaxReevaluationsPerTrigger; i++)
            await UndecidedAsync(db, recon, s.LicenseId, hash, now.AddDays(-5).AddMinutes(i));
        var target = Tx(db, s.LicenseId, 140m, now.AddHours(-2), "EFT GELEN", hash);

        var result = await recon.ManualMatchAsync(s.LicenseId, target.Id, s.WpfCustomerId, CancellationToken.None);

        result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.Learned, PaymentMatchReconciler.MaxReevaluationsPerTrigger,
            PaymentMatchReconciler.MaxReevaluationsPerTrigger, More: true));
        (await db.PaymentMatches.CountAsync(m => m.Layer == PaymentMatchLayer.IbanMemory))
            .Should().Be(PaymentMatchReconciler.MaxReevaluationsPerTrigger);
    }

    // ---- Karar katmanı kilidi (S2b; tasarım §2.4): Decision ≠ None satıra hiçbir arka plan yolu dokunmaz ----
    // Kilit Unmatched'ı da kapsar (S3a): Unmatched → Awaiting ayrı yoldan gelir (BankPaymentDecisionService.ReevaluateUnmatchedAsync).

    /// <summary>Karar katmanındaki satır (S3a yazar): verilen karar, insan kararı yok (Proposed, karar anı ve dekont boş), öneri
    /// <paramref name="proposed"/>, jeton bir gün önce. Kaydeder, izlenmeyen kopyasını döner.</summary>
    private static PaymentMatch DecisionLayerRow(LicenseDbContext db, Guid lic, BankTransaction tx, Guid proposed,
        PaymentMatchDecision decision)
    {
        var t0 = DateTimeOffset.UtcNow.AddDays(-1);
        db.PaymentMatches.Add(new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = lic, BankTransactionId = tx.Id, Decision = decision,
            Status = PaymentMatchStatus.Proposed, ProposedWpfCustomerId = proposed, Layer = PaymentMatchLayer.NameAmount,
            Confidence = PaymentMatcher.NameConfidence, Evidence = "name:2", MatcherVersion = PaymentMatcher.PersonLevelVersion,
            CreatedAt = t0, UpdatedAt = t0,
        });
        db.SaveChanges();
        return db.PaymentMatches.AsNoTracking().Single(m => m.BankTransactionId == tx.Id);
    }

    [Theory]
    [InlineData(PaymentMatchDecision.Awaiting)]
    [InlineData(PaymentMatchDecision.Unmatched)]
    [InlineData(PaymentMatchDecision.Excluded)]
    [InlineData(PaymentMatchDecision.Dismissed)]
    [InlineData(PaymentMatchDecision.ClosedByReceipt)]
    public async Task Karar_katmanindaki_hareket_dekontun_adayi_olmaz(PaymentMatchDecision decision)
    {
        // K3 (tasarım §2.4, §4.4): gecikmeli bağdaştırma karar katmanındaki havaleye bağ kurmaz, öneri dekontun müşterisi olsa da.
        // taken kümesi onu dışlar, dekont gap'e düşer. Dışlanmasaydı bayat seçim denetimi (K2) iki denemeyi de düşürür, dekont ne
        // bağlı ne gap'te kalırdı.
        using var db = NewDb(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, s.LicenseId, 420m, when, "HAVALE ornek_musteri34");
        var before = DecisionLayerRow(db, s.LicenseId, tx, s.WpfCustomerId, decision);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 420m, when.AddMinutes(10));

        await Recon(db).ReconcileApprovalAsync(payment, CancellationToken.None);

        (await RowAsync(db, tx)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction));
        var gap = (await db.PaymentMatchGaps.AsNoTracking().ToListAsync()).Should().ContainSingle("dekont gap'e düşer").Subject;
        (gap.PaymentId, gap.Reason, gap.ResolvedAt).Should().Be((payment.Id, PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null));
    }

    [Theory]
    [InlineData(PaymentMatchDecision.Awaiting)]
    [InlineData(PaymentMatchDecision.Unmatched)]
    [InlineData(PaymentMatchDecision.Excluded)]
    [InlineData(PaymentMatchDecision.Dismissed)]
    [InlineData(PaymentMatchDecision.ClosedByReceipt)]
    public async Task Elle_esleme_karar_katmanindaki_ayni_IBAN_satirini_yeniden_degerlendirmez(PaymentMatchDecision decision)
    {
        // K4a: elle eşleme bağ öğrenince aynı IBAN'ın kararsız satırları yeniden değerlendirilir; karar katmanındaki satır seçilmez.
        // Seçilseydi eşleştirici (K1) ona yine dokunmaz, sayaç (K4b) da saymazdı; ama tetiğin kotasında yer kaplardı. Seçim bu
        // yüzden hareketin hiç okunmamasıyla gösterilir.
        var reads = Reads.Reset();
        using var db = NewDb(reads); var s = SeedShopper(db);
        var other = OtherCustomer(db, s.LicenseId, "mehmet_k");
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var locked = Tx(db, s.LicenseId, 100m, now.AddDays(-3), "EFT GELEN", hash);
        var before = DecisionLayerRow(db, s.LicenseId, locked, other.Id, decision);
        var target = Tx(db, s.LicenseId, 140m, now.AddHours(-2), "EFT GELEN", hash);
        reads.Watch = locked.Id;

        var result = await Recon(db).ManualMatchAsync(s.LicenseId, target.Id, s.WpfCustomerId, CancellationToken.None);

        result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.Learned), "bağ öğrenildi, yeniden değerlendirilen satır yok");
        (await RowAsync(db, locked)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction));
        reads.Count.Should().Be(0, "aynı IBAN'ın seçimi karar katmanındaki hareketi döndürmez");
    }

    [Theory]
    [InlineData(PaymentMatchDecision.Awaiting)]
    [InlineData(PaymentMatchDecision.Unmatched)]
    [InlineData(PaymentMatchDecision.Excluded)]
    [InlineData(PaymentMatchDecision.Dismissed)]
    [InlineData(PaymentMatchDecision.ClosedByReceipt)]
    public async Task Karar_katmanindaki_satir_yeniden_degerlendirilmis_sayilmaz(PaymentMatchDecision decision)
    {
        // K4b: eşleştirici karar katmanındaki satırı dokunmadan döndürür (K1), durumu Proposed kalır. Dönüş sayaçları besler (sayfa
        // bildirimi, tarama günlüğü): sayılsaydı dokunulmayan soru yeniden değerlendirilmiş görünürdü.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var tx = Tx(db, s.LicenseId, 140m, DateTimeOffset.UtcNow.AddDays(-1), "EFT GELEN", hash);
        var before = DecisionLayerRow(db, s.LicenseId, tx, s.WpfCustomerId, decision);

        (await Recon(db).ReevaluateUndecidedAsync(tx, CancellationToken.None)).Should().BeNull();

        (await RowAsync(db, tx)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction));
    }

    // ---- Kişi düzeyi karşılaştırma, bağlantının çözümü, kaldırma (S2b; tasarım §2.4, §2.5; plan Karar 2, 4, 9) ----

    /// <summary>İki satırlı kişi: IG satırı (açıklamadaki kullanıcı adı) ile shopper'ın bağlı olduğu TT satırı aynı üretilmiş
    /// <c>GroupId</c>'yi paylaşır (tasarım §2 "Kişi").</summary>
    private sealed record TwoRowPerson(Seed Tt, Guid IgId);

    private static TwoRowPerson SeedTwoRowPerson(LicenseDbContext db)
    {
        var group = $"G-{Guid.NewGuid():N}";
        var tt = SeedShopper(db, "baska_hesap77");
        var ttRow = db.WpfCustomerProjections.Single(c => c.Id == tt.WpfCustomerId);
        ttRow.Platform = "tiktok"; ttRow.GroupId = group;
        var ig = OtherCustomer(db, tt.LicenseId, "ornek_musteri34");
        ig.Platform = "instagram"; ig.GroupId = group;
        db.SaveChanges();
        return new TwoRowPerson(tt, ig.Id);
    }

    [Fact]
    public async Task Kisi_duzeyi_oneri_ayni_kisinin_obur_satirinin_dekontuyla_dogrulanir_ve_IBAN_ogretir()
    {
        // Kullanıcı adı kişinin IG satırını gösterir, dekont aynı kişinin TT satırına bağlı shopper'dan gelir. Kişi düzeyi öneri
        // (sürüm 2) kişiyle karşılaştırılır (tasarım §2.4, plan Karar 4): satır düzeyinde Contradicted sayılır, v2'nin çelişkisi
        // sahte şişer, gönderen adı açıklamada geçmediği için IBAN da öğrenilmezdi. Bağ dekontun satırına (TT) yazılır.
        using var db = NewDb(); var a = SeedTwoRowPerson(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, a.Tt.LicenseId, 440m, when, "HAVALE ornek_musteri34", hash);
        var recon = Recon(db);
        var proposal = await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        (proposal.ProposedWpfCustomerId, proposal.MatcherVersion).Should().Be(((Guid?)a.IgId, (int?)PaymentMatcher.PersonLevelVersion),
            "ön koşul: öneri kişinin IG satırı, kişi düzeyi eşleştirici");
        var payment = Approved(db, a.Tt.LicenseId, a.Tt.ShopperId, 440m, when.AddMinutes(10), payer: "DENEME ALICI");

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        var m = await RowAsync(db, tx);
        (m.Status, m.ActualWpfCustomerId, m.PaymentId).Should().Be(
            (PaymentMatchStatus.ConfirmedByHuman, (Guid?)a.Tt.WpfCustomerId, (Guid?)payment.Id));
        m.IbanConfirmedAt.Should().NotBeNull("bağı doğrulayan karar işaretlenir");
        var bond = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        (bond.WpfCustomerId, bond.LearnedFrom, bond.SourceBankTransactionId).Should().Be(
            (a.Tt.WpfCustomerId, IbanMemorySource.HumanApproval, (Guid?)tx.Id), "bağ dekontun satırında");
    }

    [Theory]
    [InlineData("bag-yok")]
    [InlineData("ayni-satir")]
    [InlineData("ayni-kisinin-obur-satiri")]
    [InlineData("baska-kisi")]
    public async Task Golge_ogrenme_kisi_duzeyinde(string durum)
    {
        // S3b planı Karar 1: IBAN çifti satır başınadır, çelişki kişi düzeyindedir. Elle eşleme havaleyi kişinin TT satırına verir.
        // Bu satırın çifti varsa tazelenir (süre ileri; kaynak, öğreten havale ve CreatedAt aynı). Yoksa özetin sayılan bağları yalnız
        // bu kişideyse ya da hiç yoksa bu satıra çift yazılır: aynı kişinin öbür satırının (IG) çifti artık çelişki değildir (S2b'de
        // ConflictOtherCustomer'dı), yanına TT'nin çifti doğar, IG'ninki aynı kalır. Başka kişinin sayılan bağı çelişkidir: gölge
        // ikinci kişiye bağ öğretmez; karar yazılır ama işaretlenmez, aynı IBAN'ın satırları yeniden değerlendirilmez (eski
        // IBAN_ogrenilmeyen_elle_esleme... teorisinin ConflictOtherCustomer satırı bu kollara ayrıldı).
        using var db = NewDb(); var a = SeedTwoRowPerson(db);
        var lic = a.Tt.LicenseId;
        var other = OtherCustomer(db, lic, $"u_{Guid.NewGuid():N}");
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        Guid? holder = durum switch
        {
            "bag-yok" => null,
            "ayni-satir" => a.Tt.WpfCustomerId,
            "ayni-kisinin-obur-satiri" => a.IgId,
            "baska-kisi" => other.Id,
            _ => throw new ArgumentOutOfRangeException(nameof(durum)),
        };
        if (holder is { } h)
            db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = h, IbanHash = hash,
                IbanMasked = "TR..", LearnedFrom = IbanMemorySource.HumanApproval, SourceBankTransactionId = Guid.NewGuid(),
                CreatedAt = now.AddDays(-40), LastConfirmedAt = now.AddDays(-30) });
        db.SaveChanges();
        var prior = await db.CustomerIbanMemories.AsNoTracking().SingleOrDefaultAsync();
        var recon = Recon(db);
        var older = await UndecidedAsync(db, recon, lic, hash, now.AddDays(-5));
        var olderBefore = await RowAsync(db, older);
        var tx = Tx(db, lic, 140m, now.AddHours(-2), "EFT GELEN", hash);

        var result = await recon.ManualMatchAsync(lic, tx.Id, a.Tt.WpfCustomerId, CancellationToken.None);

        var decision = await RowAsync(db, tx);
        decision.ActualWpfCustomerId.Should().Be(a.Tt.WpfCustomerId, "karar her durumda yazılır");
        var pairs = await db.CustomerIbanMemories.AsNoTracking().ToListAsync();
        var ttPair = pairs.SingleOrDefault(m => m.WpfCustomerId == a.Tt.WpfCustomerId);
        switch (durum)
        {
            case "bag-yok":
                result.Iban.Should().Be(ManualMatchIbanOutcome.Learned);
                pairs.Should().ContainSingle();
                (ttPair!.LearnedFrom, ttPair.SourceBankTransactionId, ttPair.LastConfirmedAt).Should().Be(
                    (IbanMemorySource.ManualMatch, (Guid?)tx.Id, (DateTimeOffset?)tx.OccurredAt));
                break;
            case "ayni-satir":
                result.Iban.Should().Be(ManualMatchIbanOutcome.Refreshed);
                pairs.Should().ContainSingle();
                ttPair.Should().BeEquivalentTo(prior!, o => o.Excluding(m => m.LastConfirmedAt).Excluding(m => m.License),
                    "kaynak, öğreten havale ve CreatedAt aynı");
                ttPair!.LastConfirmedAt.Should().Be(tx.OccurredAt, "süre ileri");
                break;
            case "ayni-kisinin-obur-satiri":
                result.Iban.Should().Be(ManualMatchIbanOutcome.Learned, "aynı kişinin öbür satırının çifti çelişki değil");
                pairs.Should().HaveCount(2);
                pairs.Single(m => m.WpfCustomerId == a.IgId).Should().BeEquivalentTo(prior!, o => o.Excluding(m => m.License),
                    "IG'nin çifti aynı");
                (ttPair!.LearnedFrom, ttPair.SourceBankTransactionId, ttPair.LastConfirmedAt).Should().Be(
                    (IbanMemorySource.ManualMatch, (Guid?)tx.Id, (DateTimeOffset?)tx.OccurredAt), "bu satıra ikinci çift");
                break;
            case "baska-kisi":
                result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.ConflictOtherCustomer), "yeniden değerlendirme yok");
                pairs.Should().ContainSingle().Which.Should().BeEquivalentTo(prior!, o => o.Excluding(m => m.License),
                    "başka kişinin çifti ezilmez");
                ttPair.Should().BeNull("gölge ikinci kişiye bağ öğretmez");
                (await RowAsync(db, older)).Should().BeEquivalentTo(olderBefore, o => o.Excluding(m => m.BankTransaction));
                break;
        }
        decision.IbanConfirmedAt.Should().Be(durum == "baska-kisi" ? null : (DateTimeOffset?)tx.OccurredAt,
            "yalnız bağı doğrulayan karar işaretlenir");
    }

    [Fact]
    public async Task Satir_duzeyi_oneri_bugunku_gibi_siniflanir()
    {
        // (koruma) Aynı kurulum, satırı satır düzeyi eşleştirici yazmış (sürüm boş: S2b'den önce hesaplanmış). Karşılaştırma satır
        // düzeyinde kalır (plan Karar 4): eski ölçüm bloğu deploy anında anlam değiştirmez. Contradicted, IBAN öğrenilmez.
        using var db = NewDb(); var a = SeedTwoRowPerson(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, a.Tt.LicenseId, 440m, when, "HAVALE ornek_musteri34", hash);
        var recon = Recon(db);
        (await recon.Matcher.MatchAsync(tx, CancellationToken.None)).MatcherVersion = null;
        await db.SaveChangesAsync();
        var payment = Approved(db, a.Tt.LicenseId, a.Tt.ShopperId, 440m, when.AddMinutes(10), payer: "DENEME ALICI");

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        var m = await RowAsync(db, tx);
        (m.Status, m.ProposedWpfCustomerId, m.ActualWpfCustomerId, m.PaymentId).Should().Be(
            (PaymentMatchStatus.Contradicted, (Guid?)a.IgId, (Guid?)a.Tt.WpfCustomerId, (Guid?)payment.Id));
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0, "satır düzeyinde doğrulanmamış bağ öğretmez");
    }

    [Theory]
    [InlineData(2, PaymentMatchStatus.ConfirmedByHuman)]
    [InlineData(null, PaymentMatchStatus.ManualOnly)]
    public async Task Elle_esleme_ayni_kisinin_obur_satirina(int? version, PaymentMatchStatus expected)
    {
        // Admin havaleyi önerinin (IG) kişisinin öbür satırına (TT) verir: kişi düzeyi satırda öneri doğrulanmıştır. Boş sürümlü
        // (satır düzeyi) satır bugünkü gibi ManualOnly kalır (koruma; plan Karar 4).
        using var db = NewDb(); var a = SeedTwoRowPerson(db);
        var tx = Tx(db, a.Tt.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek_musteri34");
        var recon = Recon(db);
        (await recon.Matcher.MatchAsync(tx, CancellationToken.None)).MatcherVersion = version;
        await db.SaveChangesAsync();

        await recon.ManualMatchAsync(a.Tt.LicenseId, tx.Id, a.Tt.WpfCustomerId, CancellationToken.None);

        var m = await RowAsync(db, tx);
        (m.Status, m.ProposedWpfCustomerId, m.ActualWpfCustomerId).Should().Be((expected, (Guid?)a.IgId, (Guid?)a.Tt.WpfCustomerId));
    }

    [Fact]
    public async Task Baglantisi_kopyada_kalmis_kisinin_dekontu_asil_kayda_baglanir()
    {
        // Birleştirmeden sonra bağlantı kopyada (K → C, geçici değil) kalmış. Bağlantı asıl kayda çözülür (tasarım §2.5): kopya
        // Id'siyle doğru öneri (C) satır düzeyinde bile Contradicted sayılır, karar da kopyaya yazılırdı.
        using var db = NewDb(); var c = SeedShopper(db);
        var k = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = c.LicenseId, Platform = "youtube", Username = "ornek_musteri34",
            MergedIntoId = c.WpfCustomerId, UpdatedAt = DateTimeOffset.UtcNow };
        db.WpfCustomerProjections.Add(k);
        db.ShopperBroadcasterLinks.Single(l => l.ShopperId == c.ShopperId).WpfCustomerId = k.Id;
        db.SaveChanges();
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, c.LicenseId, 460m, when, "HAVALE ornek_musteri34");
        var recon = Recon(db); await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        var payment = Approved(db, c.LicenseId, c.ShopperId, 460m, when.AddMinutes(10));

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        var m = await RowAsync(db, tx);
        (m.Status, m.ProposedWpfCustomerId, m.ActualWpfCustomerId, m.PaymentId).Should().Be(
            (PaymentMatchStatus.ConfirmedByHuman, (Guid?)c.WpfCustomerId, (Guid?)c.WpfCustomerId, (Guid?)payment.Id));
    }

    [Fact]
    public async Task Kanitsiz_gecici_kopyadaki_baglantinin_dekontu_bagdastirilmaz()
    {
        // Bağlantı birleştirilmiş geçici kopyada (Kp → P) kalmış; shopper'ın doğrulanmış telefonu P'ninki değil: müşteri bilinmez
        // (tasarım §2.5, plan Karar 9). Onay bağdaştırması "bağ yok" yolundadır: ne dekont bağı ne gap. Kopya Id'siyle bağlansaydı
        // kanıtsız kişinin dekontu P'nin havalesine bağlanır, okuyucu da onu P'ye çözerdi.
        using var db = NewDb(); var p = SeedShopper(db);
        db.WpfCustomerProjections.Single(c => c.Id == p.WpfCustomerId).Phone = TestPhone.NewE164();
        db.Shoppers.Single(s => s.Id == p.ShopperId).PhoneVerifiedAt = DateTimeOffset.UtcNow;
        var kp = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = p.LicenseId, Platform = "youtube", Username = "ornek_musteri34",
            MergedIntoId = p.WpfCustomerId, CreatedByShopper = true, UpdatedAt = DateTimeOffset.UtcNow };
        db.WpfCustomerProjections.Add(kp);
        db.ShopperBroadcasterLinks.Single(l => l.ShopperId == p.ShopperId).WpfCustomerId = kp.Id;
        db.SaveChanges();
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, p.LicenseId, 470m, when, "HAVALE ornek_musteri34");
        var recon = Recon(db); await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        var payment = Approved(db, p.LicenseId, p.ShopperId, 470m, when.AddMinutes(10));

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        var m = await RowAsync(db, tx);
        (m.PaymentId, m.ActualWpfCustomerId, m.Status).Should().Be(((Guid?)null, (Guid?)null, PaymentMatchStatus.Proposed),
            "dekont bağdaştırılmaz, öneri yerinde kalır");
        (await db.PaymentMatchGaps.CountAsync()).Should().Be(0, "müşterisi bilinmeyen dekont gap yazmaz");
    }

    /// <summary>IBAN destekli öneriyi doğrulamış elle karar (kaldırılmaya hazır); sürümü <paramref name="version"/> (boş: S2b'den
    /// önce hesaplanmış satır). Açıklama müşterinin kullanıcı adını taşır, hareketin IBAN'ı yoktur: yeniden hesap kullanıcı adından
    /// önerir, IBAN desteği olmadan.</summary>
    private static BankTransaction DecidedSupportedRow(LicenseDbContext db, Seed s, int? version)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, s.LicenseId, 480m, at, "HAVALE ornek_musteri34");
        db.PaymentMatches.Add(new PaymentMatch { Id = Guid.NewGuid(), LicenseId = s.LicenseId, BankTransactionId = tx.Id,
            Status = PaymentMatchStatus.ConfirmedByHuman, ProposedWpfCustomerId = s.WpfCustomerId, Layer = PaymentMatchLayer.UsernameInDescription,
            Confidence = PaymentMatcher.BothConfidence, Evidence = "username=ornekmusteri34;iban-memory", SupportedByIbanMemory = true,
            MatcherVersion = version, ActualWpfCustomerId = s.WpfCustomerId, DecidedAt = at, CreatedAt = at, UpdatedAt = at });
        db.SaveChanges();
        return tx;
    }

    [Fact]
    public async Task Kaldirma_surumu_korur_yeniden_hesap_2_yazar()
    {
        // Kaldırma öneri alanlarını boşaltır; IBAN desteği de öneri alanıdır. Sürüm satırın son hesabının üreticisidir, kaldırma
        // yeniden hesap değildir, onu bırakır (plan Karar 2). Açık bağlantıda ardından yeniden hesap kişi düzeyi eşleştiriciyle yazar
        // (2); durdurulmuş bağlantıda koşmaz, satır kaldırmanın yazdığı gibi kalır. Sürüm boşaltılsaydı v2 satırı eski bloğa "öneri
        // yok" olarak geçerdi. Kaldırmanın kendi kaydı iki dalda da yakalanır: açık bağlantıda yeniden hesap onun üstüne yazar.
        var writes = new UnmatchWrites();
        using var db = NewDb(writes);
        var open = SeedShopper(db); var stopped = SeedShopper(db);
        foreach (var (lic, status) in new[] { (open.LicenseId, ObifinConnectionStatus.Verified), (stopped.LicenseId, ObifinConnectionStatus.Disabled) })
            db.ObifinConnections.Add(new ObifinConnection { Id = Guid.NewGuid(), LicenseId = lic, BaseUrl = "https://obifin.invalid",
                UserCode = $"u-{Guid.NewGuid():N}", Status = status,
                DisabledAt = status == ObifinConnectionStatus.Disabled ? DateTimeOffset.UtcNow : null,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        db.SaveChanges();
        var openV2 = DecidedSupportedRow(db, open, PaymentMatcher.PersonLevelVersion);
        var openLegacy = DecidedSupportedRow(db, open, null);
        var stoppedV2 = DecidedSupportedRow(db, stopped, PaymentMatcher.PersonLevelVersion);
        var stoppedLegacy = DecidedSupportedRow(db, stopped, null);
        var recon = Recon(db);

        var recomputed = new List<bool>();
        foreach (var tx in new[] { openV2, openLegacy, stoppedV2, stoppedLegacy })
            recomputed.Add(await recon.UnmatchAsync(tx.LicenseId, tx.Id, CancellationToken.None));

        recomputed.Should().Equal(new[] { true, true, false, false }, "durdurulmuş bağlantıda yeniden hesap koşmaz");
        writes.Rows.Should().Equal(new[]
            {
                new UnmatchWrite(openV2.Id, PaymentMatcher.PersonLevelVersion, false), new UnmatchWrite(openLegacy.Id, null, false),
                new UnmatchWrite(stoppedV2.Id, PaymentMatcher.PersonLevelVersion, false), new UnmatchWrite(stoppedLegacy.Id, null, false),
            }, "kaldırmanın kendi kaydı sürümü bırakır, IBAN desteğini boşaltır");
        foreach (var tx in new[] { openV2, openLegacy })
        {
            var row = await RowAsync(db, tx);
            (row.Status, row.MatcherVersion, row.SupportedByIbanMemory).Should().Be(
                (PaymentMatchStatus.Proposed, (int?)PaymentMatcher.PersonLevelVersion, false), "açık bağlantı: yeniden hesap 2 yazar");
        }
        foreach (var (tx, version) in new[] { (stoppedV2, (int?)PaymentMatcher.PersonLevelVersion), (stoppedLegacy, (int?)null) })
        {
            var row = await RowAsync(db, tx);
            (row.Status, row.ProposedWpfCustomerId, row.MatcherVersion, row.SupportedByIbanMemory).Should().Be(
                (PaymentMatchStatus.NoProposal, (Guid?)null, version, false), "durdurulmuş bağlantı: satır kaldırmanın yazdığı gibi");
        }
    }

    [Fact]
    public async Task Yeniden_degerlendirme_sayaci_ayni_kisinin_obur_satirina_verilen_oneriyi_sayar()
    {
        // Elle eşleme IBAN'ı TT satırına öğretir; aynı IBAN'ın eski kararsız havalesi açıklamasındaki kullanıcı adıyla IG satırına
        // önerilir (kullanıcı adı ile IBAN aynı kişide: 0.98). Sayaç (sayfa bildirimi) kişiyi sayar (plan Karar 4): satır düzeyinde
        // bu havale "kullanıcı adı başka müşteriyi gösterdi" diye sayılırdı.
        using var db = NewDb(); var a = SeedTwoRowPerson(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var now = DateTimeOffset.UtcNow;
        var recon = Recon(db);
        var older = await UndecidedAsync(db, recon, a.Tt.LicenseId, hash, now.AddDays(-3), "HAVALE ornek_musteri34");
        var target = Tx(db, a.Tt.LicenseId, 140m, now.AddHours(-2), "EFT GELEN", hash);

        var result = await recon.ManualMatchAsync(a.Tt.LicenseId, target.Id, a.Tt.WpfCustomerId, CancellationToken.None);

        result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.Learned, Reevaluated: 1, ProposedToCustomer: 1));
        var row = await RowAsync(db, older);
        (row.Status, row.ProposedWpfCustomerId, row.Confidence, row.MatcherVersion).Should().Be(
            (PaymentMatchStatus.Proposed, (Guid?)a.IgId, PaymentMatcher.BothConfidence, (int?)PaymentMatcher.PersonLevelVersion));
    }

    // ---- Dekont adaylığı kişi düzeyinde (S3b planı Görev 4; tasarım §4.4): taken, bayat seçim ve iliştirme ----

    [Fact]
    public async Task Ayni_kisinin_obur_satirina_elle_verilmis_harekete_dekont_ilistirilir_gap_yok()
    {
        // Yönetici havaleyi kişinin IG satırına elle verdi; aynı kişinin TT satırına bağlı shopper'ın aynı tutarlı dekontu onaylanır.
        // Karşılaştırma kişi düzeyindedir (tasarım §4.4): IG'ye verilmiş karar başkasının değildir, havale dekontun adayıdır ve dekont
        // satıra yalnız iliştirilir. Kararın durumu, müşterisi (IG), anı ve öğrettiği IBAN çifti yöneticininki kalır, gap açılmaz.
        // Satır düzeyinde (S2b) havale "başka müşteriye karar verilmiş" sayılır, dekont NoCandidate gap'ine düşerdi.
        using var db = NewDb(); var a = SeedTwoRowPerson(db);
        var lic = a.Tt.LicenseId;
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, lic, 445m, when, "EFT GELEN", hash);
        var recon = Recon(db);
        await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        (await recon.ManualMatchAsync(lic, tx.Id, a.IgId, CancellationToken.None)).Iban.Should().Be(ManualMatchIbanOutcome.Learned,
            "ön koşul: elle eşleme IG'nin çiftini öğretti");
        var decided = await RowAsync(db, tx);
        var bond = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        var payment = Approved(db, lic, a.Tt.ShopperId, 445m, when.AddMinutes(10), payer: "DENEME ALICI");

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        var m = await RowAsync(db, tx);
        m.PaymentId.Should().Be(payment.Id, "aynı kişinin kararına dekont iliştirilir");
        m.Should().BeEquivalentTo(decided, o => o.Excluding(x => x.BankTransaction).Excluding(x => x.PaymentId).Excluding(x => x.UpdatedAt),
            "kararın durumu, müşterisi (IG), anı ve IBAN işareti yöneticininki kalır");
        (await db.PaymentMatchGaps.CountAsync()).Should().Be(0, "gap açılmaz");
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).Should().BeEquivalentTo(bond, o => o.Excluding(x => x.License),
            "IBAN'ı elle eşleme öğretti; dekontun satırına (TT) çift yazılmaz");
    }

    [Fact]
    public async Task Baska_kisinin_kararina_dekont_ilistirilmez_gap_yazilir()
    {
        // (koruma) Kişi düzeyi karşılaştırma başka kişiyi kapsamaz: havale başka bir gruptaki müşteriye elle verilmişse TT'nin dekontuna
        // aday değildir, dekont NoCandidate gap'ine düşer, karar olduğu gibi kalır. Başka kişi de gruplu: kural "ikisi de gruplu" değil,
        // aynı GroupId'dir.
        using var db = NewDb(); var a = SeedTwoRowPerson(db);
        var lic = a.Tt.LicenseId;
        var other = OtherCustomer(db, lic, $"u_{Guid.NewGuid():N}");
        other.GroupId = $"G-{Guid.NewGuid():N}"; db.SaveChanges();
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, lic, 446m, when, "EFT GELEN");
        var recon = Recon(db);
        await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        await recon.ManualMatchAsync(lic, tx.Id, other.Id, CancellationToken.None);
        var decided = await RowAsync(db, tx);
        var payment = Approved(db, lic, a.Tt.ShopperId, 446m, when.AddMinutes(10), payer: "DENEME ALICI");

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        (await RowAsync(db, tx)).Should().BeEquivalentTo(decided, o => o.Excluding(x => x.BankTransaction),
            "başka kişinin kararına dekont iliştirilmez");
        var gap = (await db.PaymentMatchGaps.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
        (gap.PaymentId, gap.Reason, gap.ResolvedAt).Should().Be((payment.Id, PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null));
    }

    [Fact]
    public async Task Musterisi_KVKK_ile_bosalmis_karar_alinmis_kalir()
    {
        // (koruma) Karar kilidi DecidedAt'tir: KVKK silmesi kararın müşterisini boşaltır (BankSubjectScrub.MatchForCustomer), anını
        // bırakır. Müşterisi boş karar kimsenin kişisinin üyesi değildir, başkasınındır: karar kişinin IG satırına verilmiş olsa da TT'nin
        // dekontuna aday olmaz (silinen müşterinin havalesi başkasının ödemesi sayılmaz), dekont gap'e düşer. Kişi karşılaştırması boş
        // müşteriyi "üye değil" saymasaydı (SQL'de NULL NOT IN bilinmeyendir) karar alınmamış sayılırdı.
        using var db = NewDb(); var a = SeedTwoRowPerson(db);
        var lic = a.Tt.LicenseId;
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, lic, 447m, when, "EFT GELEN");
        var recon = Recon(db);
        await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        await recon.ManualMatchAsync(lic, tx.Id, a.IgId, CancellationToken.None);
        BankSubjectScrub.MatchForCustomer(db, db.PaymentMatches.Single(x => x.BankTransactionId == tx.Id), a.IgId, DateTimeOffset.UtcNow);
        db.SaveChanges();
        var scrubbed = await RowAsync(db, tx);
        (scrubbed.ActualWpfCustomerId, scrubbed.PaymentId).Should().Be(((Guid?)null, (Guid?)null), "ön koşul: silme müşteriyi boşalttı");
        scrubbed.DecidedAt.Should().NotBeNull("ön koşul: karar anı kalır");
        var payment = Approved(db, lic, a.Tt.ShopperId, 447m, when.AddMinutes(10), payer: "DENEME ALICI");

        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);

        (await RowAsync(db, tx)).Should().BeEquivalentTo(scrubbed, o => o.Excluding(x => x.BankTransaction), "satıra yazılmaz");
        var gap = (await db.PaymentMatchGaps.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
        (gap.PaymentId, gap.Reason, gap.ResolvedAt).Should().Be((payment.Id, PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null));
    }

    [Theory]
    [InlineData("ayni-kisinin-obur-satiri")]
    [InlineData("baska-kisi")]
    public async Task Bayat_secim_kisi_duzeyinde(string durum)
    {
        // Bayat seçim denetimi aday seçimiyle aynı kişi kuralını kullanır (Matcher.SamePersonAsync). Aday seçimi satırı izlemeden okur;
        // yöneticinin elle kararı seçimle satırın izlenerek okunması arasına düşer (aday sorgusu hareketi okurken öteki bağlamın yazısı:
        // PaymentMatchRaceTests'in kalıbı, sınıfın tek okuma kancasıyla). Karar dekontun kişisinin öbür satırına (IG) verildiyse seçim
        // bayat değildir: dekont satıra iliştirilir, kararın müşterisi, anı ve durumu yöneticininki kalır, gap açılmaz. Satır düzeyi
        // denetim onu bayat sayar, yeniden denemenin seçimi de alınmış sayıp dekontu NoCandidate gap'ine düşürürdü. Başka kişiye
        // verildiyse (koruma) seçim bayattır: yeniden denemenin taze seçimi hareketi aday saymaz, dekont gap'e düşer, karar kalır.
        var reads = Reads.Reset();
        var root = new InMemoryDatabaseRoot(); var name = $"recon-{Guid.NewGuid():N}";
        LicenseDbContext Shared(IInterceptor? interceptor = null)
        {
            var options = new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(name, root);
            if (interceptor is not null) options.AddInterceptors(interceptor);
            return new LicenseDbContext(options.Options);
        }
        using var db = Shared(); var a = SeedTwoRowPerson(db);
        var lic = a.Tt.LicenseId;
        var decidedFor = durum switch
        {
            "ayni-kisinin-obur-satiri" => a.IgId,
            "baska-kisi" => OtherCustomer(db, lic, $"u_{Guid.NewGuid():N}").Id,
            _ => throw new ArgumentOutOfRangeException(nameof(durum)),
        };
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, lic, 448m, when, "EFT GELEN");
        await Recon(db).Matcher.MatchAsync(tx, CancellationToken.None);
        var payment = Approved(db, lic, a.Tt.ShopperId, 448m, when.AddMinutes(10), payer: "DENEME ALICI");
        PaymentMatch? decided = null;
        reads.Watch = tx.Id;
        reads.Interleave = () =>
        {
            // Yöneticinin elle kararının yazdığı satır (gerçek müşteri, karar anı, durum; jeton ilerler).
            using var admin = Shared();
            var m = admin.PaymentMatches.Single(x => x.BankTransactionId == tx.Id);
            var now = DateTimeOffset.UtcNow;
            m.ActualWpfCustomerId = decidedFor; m.DecidedAt = now; m.UpdatedAt = now; m.Status = PaymentMatchStatus.ManualOnly;
            admin.SaveChanges();
            decided = admin.PaymentMatches.AsNoTracking().Single(x => x.BankTransactionId == tx.Id);
        };
        using var job = Shared(reads);

        await Recon(job).ReconcileApprovalAsync(payment, CancellationToken.None);

        decided.Should().NotBeNull("ön koşul: karar aday sorgusu hareketi okurken, satır izlenerek okunmadan yazıldı");
        var row = await RowAsync(db, tx);
        var gaps = await db.PaymentMatchGaps.AsNoTracking().ToListAsync();
        if (durum == "ayni-kisinin-obur-satiri")
        {
            row.PaymentId.Should().Be(payment.Id, "aynı kişinin kararına dekont iliştirilir");
            row.Should().BeEquivalentTo(decided!, o => o.Excluding(x => x.BankTransaction).Excluding(x => x.PaymentId)
                .Excluding(x => x.UpdatedAt), "kararın müşterisi, anı ve durumu yöneticininki");
            gaps.Should().BeEmpty("gap açılmaz");
        }
        else
        {
            row.Should().BeEquivalentTo(decided!, o => o.Excluding(x => x.BankTransaction), "başka kişinin kararına dekont iliştirilmez");
            var gap = gaps.Should().ContainSingle().Subject;
            (gap.PaymentId, gap.Reason, gap.ResolvedAt).Should().Be((payment.Id, PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null));
        }
    }

    // ---- Gap yalnız dekont içindir (S2b; tasarım §4.4, plan Karar 12): banka onaylı ödeme gap'e dönmez ----

    /// <summary>Banka onayının ödemesi ("Evet" yazar; prod'da karar katmanı açılana dek yok), tasarım §2.3'ün biçiminde: hareketin
    /// tutarı ve anı, adsız, PDF'siz. Kaydeder.</summary>
    private static Payment BankPayment(LicenseDbContext db, Guid lic, BankTransaction tx)
    {
        var now = DateTimeOffset.UtcNow;
        var p = new Payment { Id = Guid.NewGuid(), LicenseId = lic, Source = PaymentSource.Bank, PayerName = "", Amount = tx.Amount,
            PaidAt = tx.OccurredAt, ReferansNo = $"bank:{tx.Id:N}:1", Status = PaymentStatus.Approved,
            ApprovalSource = PaymentApprovalSource.BankHuman, BankTransactionId = tx.Id, ApprovedAt = now, CreatedAt = now, UpdatedAt = now };
        db.Payments.Add(p); db.SaveChanges();
        return p;
    }

    [Fact]
    public async Task Banka_odemesi_gap_e_donmez_dekont_ve_baglanmamis_Id_doner()
    {
        // Kaldırma ve hesap reddinin ortak kuralı: banka onaylı ödeme gap'e dönmez. Dekont ve ödeme satırı bulunamayan Id (bağ FK'sız;
        // banka olduğu bilinmedikçe dekont) bugünkü gibi döner. Dönüş gap'e dönen sayıdır: hesap reddinin GapsReopened'ı onu toplar.
        using var db = NewDb(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var bank = BankPayment(db, s.LicenseId, Tx(db, s.LicenseId, 490m, when, "EFT GELEN"));
        var receipt = Approved(db, s.LicenseId, s.ShopperId, 490m, when);
        var unbound = Guid.NewGuid();

        var returned = await Recon(db).ReturnPaymentsToGapsAsync(s.LicenseId, [bank.Id, receipt.Id, unbound], CancellationToken.None);
        await db.SaveChangesAsync();

        returned.Should().Be(2);
        (await db.PaymentMatchGaps.AsNoTracking().Select(g => g.PaymentId).ToListAsync())
            .Should().BeEquivalentTo(new[] { receipt.Id, unbound }, "banka ödemesine gap açılmaz");
    }

    [Fact]
    public async Task Evetle_onaylanan_dekont_gape_donmez()
    {
        // "Evet"le onaylanan dekont (Source = Receipt, ApprovalSource BankHuman ya da BankAuto; S3b planı Görev 4) bir harekete bağlıdır
        // (BankTransactionId): gap'e dönseydi gap çözümü onu başka harekete bağlar, BankTransactionId eskisini gösterirdi. Düz dekont
        // (koruma) bugünkü gibi döner: S3b öncesi damgasız dekont (ApprovalSource boş) ve ReceiptHuman damgalı dekont.
        using var db = NewDb(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        Payment Receipt(PaymentApprovalSource? source)
        {
            var p = Approved(db, s.LicenseId, s.ShopperId, 495m, when);
            p.ApprovalSource = source;
            if (source is PaymentApprovalSource.BankHuman or PaymentApprovalSource.BankAuto)
                p.BankTransactionId = Tx(db, s.LicenseId, 495m, when, "EFT GELEN").Id;
            db.SaveChanges();
            return p;
        }
        var bankHuman = Receipt(PaymentApprovalSource.BankHuman);
        var bankAuto = Receipt(PaymentApprovalSource.BankAuto);
        var unstamped = Receipt(null);
        var receiptHuman = Receipt(PaymentApprovalSource.ReceiptHuman);

        var returned = await Recon(db).ReturnPaymentsToGapsAsync(s.LicenseId, [bankHuman.Id, bankAuto.Id, unstamped.Id, receiptHuman.Id],
            CancellationToken.None);
        await db.SaveChangesAsync();

        returned.Should().Be(2);
        (await db.PaymentMatchGaps.AsNoTracking().Select(g => g.PaymentId).ToListAsync())
            .Should().BeEquivalentTo(new[] { unstamped.Id, receiptHuman.Id }, "\"Evet\" dekontuna gap açılmaz");
    }

    // ---- Yönetici reddi (S3a; tasarım §4.4, plan Karar 12): karar katmanındaki satır elle eşlenmez, kaldırılmaz ----

    [Theory]
    [InlineData(PaymentMatchDecision.Awaiting)]
    [InlineData(PaymentMatchDecision.Unmatched)]
    [InlineData(PaymentMatchDecision.ClosedByReceipt)]
    [InlineData(PaymentMatchDecision.Excluded)]
    [InlineData(PaymentMatchDecision.Dismissed)]
    [InlineData(PaymentMatchDecision.Approved)]
    public async Task Elle_esleme_ve_kaldirma_karar_katmaninda_reddedilir(PaymentMatchDecision decision)
    {
        // Karar katmanındaki satırı (Decision ≠ None: yayıncının önündeki soru ya da verilmiş karar) Banka Eşleştirme sayfası ne elle
        // eşler ne kaldırır: ikisi de DecisionLayerMessage ile reddedilir ve hiçbir şey yazmaz (satır, IBAN bağı, gap). Red karar anından
        // ve dekont bağından bağımsızdır: karar anı boş soru elle eşlenseydi karar katmanının dışından karara bağlanır, kaldırılsaydı
        // öneri boşalır, soru önerisiz kalırdı. Dekonta bağlı satırda elle eşleme AlreadyDecidedMessage'ı ("önce kaldırın") görmez:
        // kaldırma da reddedilir. Kaldırma kararlı satırda dekontu gap'e döndürür, hareketten öğrenilen IBAN'ı silerdi. Banka onayının
        // (Approved) ödemesinin gap'e dönmediğini Banka_odemesi_gap_e_donmez_dekont_ve_baglanmamis_Id_doner doğrudan sınar.
        using var db = NewDb(); var s = SeedShopper(db);
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, s.LicenseId, 465m, when, "HAVALE ornek_musteri34", hash);
        DecisionLayerRow(db, s.LicenseId, tx, s.WpfCustomerId, decision);
        if (decision is PaymentMatchDecision.ClosedByReceipt or PaymentMatchDecision.Approved)
        {
            // Kararlı satır: dekonta ya da banka onayının ödemesine bağlı, gerçek müşteri, karar anı ve IBAN işareti dolu; IBAN bu
            // hareketten öğrenilmiş.
            var payment = decision == PaymentMatchDecision.ClosedByReceipt
                ? Approved(db, s.LicenseId, s.ShopperId, tx.Amount, when.AddMinutes(10))
                : BankPayment(db, s.LicenseId, tx);
            var row = db.PaymentMatches.Single(m => m.BankTransactionId == tx.Id);
            row.Status = PaymentMatchStatus.ConfirmedByHuman; row.PaymentId = payment.Id; row.ActualWpfCustomerId = s.WpfCustomerId;
            row.DecidedAt = when.AddMinutes(20); row.IbanConfirmedAt = when;
            db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = s.LicenseId, WpfCustomerId = s.WpfCustomerId,
                IbanHash = hash, IbanMasked = "TR..", SourceBankTransactionId = tx.Id, CreatedAt = when, LastConfirmedAt = when,
                LearnedFrom = decision == PaymentMatchDecision.ClosedByReceipt ? IbanMemorySource.HumanApproval : IbanMemorySource.BankConfirm });
            db.SaveChanges();
        }
        var before = await RowAsync(db, tx);
        var bondsBefore = await db.CustomerIbanMemories.AsNoTracking().ToListAsync();
        var recon = Recon(db);

        foreach (var (operation, act) in new (string, Func<Task>)[]
                 {
                     ("elle eşleme", () => recon.ManualMatchAsync(s.LicenseId, tx.Id, s.WpfCustomerId, CancellationToken.None)),
                     ("kaldırma", () => recon.UnmatchAsync(s.LicenseId, tx.Id, CancellationToken.None)),
                 })
        {
            (await act.Should().ThrowAsync<ObifinValidationException>(operation)).Which.Message
                .Should().Be(PaymentMatchReconciler.DecisionLayerMessage, operation);
            (await RowAsync(db, tx)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction),
                $"{operation}: satır değişmez");
            (await db.CustomerIbanMemories.AsNoTracking().ToListAsync()).Should().BeEquivalentTo(bondsBefore,
                o => o.Excluding(m => m.License), $"{operation}: IBAN bağı değişmez");
            (await db.PaymentMatchGaps.AsNoTracking().CountAsync()).Should().Be(0, $"{operation}: gap açılmaz");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Elle_esleme_karar_penceresindeki_None_satirda_bugunku_gibi(bool questionsEnabled)
    {
        // (koruma) Red satırın kararına bakar, bayrağa ve pencereye değil (plan Karar 12): soruları açılmış (Since dolu) lisansta,
        // pencerede, henüz değerlendirilmemiş None satır bayrak açıkken de kapalıyken de bugünkü gibi elle eşlenir (IBAN öğrenilir)
        // ve kaldırılır; kill switch'te o havaleler yalnız buradan yönetilir. Pencerede elle eşleneni değerlendirme sonra kendi
        // dalıyla karar katmanına alır (Karar 4(4)-(5); BankPaymentDecisionServiceTests). Bayrak açık satırı karar katmanının
        // gerçek Enabled hâlidir (Karar 1'in tek hâl kaynağı BankQuestionGate; geçerli anahtar, eşleştirmeye açık bağlantı):
        // Recon'un anahtarsız varsayılanıyla hâl Stopped olurdu, hâle ve pencereye bakan bir gerileme iki satırda da geçer, prod'da
        // (anahtar geçerli) pencerede None satırı reddederdi.
        using var db = NewDb(); var s = SeedShopper(db);
        var now = DateTimeOffset.UtcNow;
        db.Licenses.Add(new License { Id = s.LicenseId, CustomerId = Guid.NewGuid(), LicenseKey = $"lk-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = questionsEnabled,
            BankQuestionsSince = now.AddDays(-3) });
        db.ObifinConnections.Add(new ObifinConnection { Id = Guid.NewGuid(), LicenseId = s.LicenseId, BaseUrl = "https://obifin.invalid",
            UserCode = $"u-{Guid.NewGuid():N}", Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now });
        db.SaveChanges();
        var hash = Hasher.HashIban(BankHasherTests.TestIban())!;
        var tx = Tx(db, s.LicenseId, 470m, now.AddHours(-2), "EFT GELEN", hash);
        var bank = new BankOptions { HashKey = $"k-{Guid.NewGuid():N}{Guid.NewGuid():N}" };
        var status = await BankQuestionGate.ReadAsync(db, s.LicenseId, bank, CancellationToken.None);
        (status.State, tx.OccurredAt >= status.Since).Should().Be(
            (questionsEnabled ? BankQuestionState.Enabled : BankQuestionState.Off, true),
            "ön koşul: hâli yalnız bayrak değiştirir (açıkta Enabled), hareket pencerede");
        var recon = Recon(db, bank: bank);
        (await recon.Matcher.MatchAsync(tx, CancellationToken.None)).Decision.Should().Be(PaymentMatchDecision.None,
            "ön koşul: pencerede, değerlendirilmemiş satır");

        var result = await recon.ManualMatchAsync(s.LicenseId, tx.Id, s.WpfCustomerId, CancellationToken.None);

        result.Should().Be(new ManualMatchResult(ManualMatchIbanOutcome.Learned));
        var row = await RowAsync(db, tx);
        (row.Decision, row.Status, row.ActualWpfCustomerId).Should().Be(
            (PaymentMatchDecision.None, PaymentMatchStatus.ManualOnly, (Guid?)s.WpfCustomerId));
        row.DecidedAt.Should().NotBeNull();
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LearnedFrom.Should().Be(IbanMemorySource.ManualMatch);

        (await recon.UnmatchAsync(s.LicenseId, tx.Id, CancellationToken.None)).Should().BeTrue("bağlantı açık: öneri yeniden hesaplandı");

        row = await RowAsync(db, tx);
        (row.Decision, row.Status, row.ActualWpfCustomerId, row.DecidedAt).Should().Be(
            (PaymentMatchDecision.None, PaymentMatchStatus.NoProposal, (Guid?)null, (DateTimeOffset?)null));
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0, "kaldırma hafıza satırını siler");
    }

    [Fact]
    public async Task Kaldirmanin_yeniden_denemesinde_arada_karar_katmanina_giren_satir_cakisma_degil_karar_katmani_mesajiyla_reddedilir()
    {
        // Kaldırmada karar katmanı denetimi insan kararının karşılaştırmasından önce gelir (DecisionLayerMessage'ın özeti): yeniden
        // denemede arada karar katmanına giren satır ConflictMessage'ı ("sayfayı yenileyip yeniden deneyin") değil DecisionLayerMessage'ı
        // alır; yenilemek işe yaramaz, satır artık panelden yönetilir. Sıra yalnız değerlendirme insan kararının alanlarını değiştirince
        // fark eder; burada Karar 4(4)'ün doğrulanmamış kolu. Gölge yolu dekontu yalnız tutar ve zamanla bağlamış; kaldırmanın ilk
        // denemesi bu bağı okur, kaydından hemen önce değerlendirme (ör. taramanın 1b'si) dekontu gap'e döndürür, karar alanlarını
        // boşaltır, satırı Awaiting yapar (BankPaymentDecisionService.UnlinkAndAskAsync; ayrı bağlamın yazısıyla benzetilir). İlk kayıt
        // düşer, yeniden deneme reddeder ve hiçbir şey yazmaz: değerlendirmenin bıraktığı satır (jetonu dahil), gap ve IBAN bağı kalır.
        var root = new InMemoryDatabaseRoot(); var name = $"recon-{Guid.NewGuid():N}";
        LicenseDbContext Shared(IInterceptor? interceptor = null)
        {
            var options = new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(name, root);
            if (interceptor is not null) options.AddInterceptors(interceptor);
            return new LicenseDbContext(options.Options);
        }
        static async Task<(PaymentMatch Row, List<PaymentMatchGap> Gaps, List<CustomerIbanMemory> Bonds)> StateAsync(
            LicenseDbContext ctx, BankTransaction t)
            => (await RowAsync(ctx, t), await ctx.PaymentMatchGaps.AsNoTracking().ToListAsync(),
                await ctx.CustomerIbanMemories.AsNoTracking().ToListAsync());
        using var db = Shared(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var tx = Tx(db, s.LicenseId, 455m, when, "EFT GELEN", Hasher.HashIban(BankHasherTests.TestIban()));
        var recon = Recon(db);
        await recon.Matcher.MatchAsync(tx, CancellationToken.None);
        await recon.ReconcileApprovalAsync(Approved(db, s.LicenseId, s.ShopperId, tx.Amount, when.AddMinutes(10)), CancellationToken.None);
        var linked = await RowAsync(db, tx);
        (linked.Decision, linked.Status, linked.ActualWpfCustomerId, linked.IbanConfirmedAt).Should().Be(
            (PaymentMatchDecision.None, PaymentMatchStatus.ManualOnly, (Guid?)s.WpfCustomerId, (DateTimeOffset?)null),
            "ön koşul: değerlendirilmemiş satırda doğrulanmamış dekont bağı");
        linked.PaymentId.Should().NotBeNull();
        (PaymentMatch Row, List<PaymentMatchGap> Gaps, List<CustomerIbanMemory> Bonds)? evaluated = null;
        var race = new UnmatchSaveConflict(async () =>
        {
            // Değerlendirmenin tek kaydı: dekont gap'e döner, karar alanları boşalır, hesap yazılır, satır sorulur; jeton ilerler.
            using var evaluation = Shared();
            var evaluator = Recon(evaluation);
            var row = await evaluation.PaymentMatches.SingleAsync(m => m.BankTransactionId == tx.Id);
            await evaluator.ReturnPaymentsToGapsAsync(s.LicenseId, [row.PaymentId!.Value], CancellationToken.None);
            row.PaymentId = null; row.ActualWpfCustomerId = null; row.DecidedAt = null; row.IbanConfirmedAt = null;
            PaymentMatcher.Apply(row, await evaluator.Matcher.ComputeAsync(tx, null, CancellationToken.None));
            row.Decision = PaymentMatchDecision.Awaiting; row.DecisionRevision = 1;
            await evaluation.SaveChangesAsync();
            evaluated = await StateAsync(evaluation, tx);
        });
        using var admin = Shared(race);
        var log = new LogRecorder<PaymentMatchReconciler>();

        var act = () => Recon(admin, log).UnmatchAsync(s.LicenseId, tx.Id, CancellationToken.None);

        (await act.Should().ThrowAsync<ObifinValidationException>()).Which.Message.Should().Be(
            PaymentMatchReconciler.DecisionLayerMessage, "insan kararı ilk denemenin gördüğünden farklı, ama satır karar katmanında");
        race.Fired.Should().Be(1);
        log.Entries.Should().Contain(e => e.Message.Contains("yeniden deneniyor"), "red yeniden denemeden gelir");
        var expected = evaluated!.Value;
        expected.Gaps.Should().ContainSingle("ön koşul: değerlendirme dekontu gap'e döndürdü");
        var final = await StateAsync(db, tx);
        final.Row.Should().BeEquivalentTo(expected.Row, o => o.Excluding(m => m.BankTransaction), "satır değişmez, jetonu da");
        final.Gaps.Should().BeEquivalentTo(expected.Gaps, o => o.Excluding(g => g.License), "gap değişmez, ikincisi yazılmaz");
        final.Bonds.Should().BeEquivalentTo(expected.Bonds, o => o.Excluding(m => m.License), "IBAN bağı değişmez");
    }

    // ---- Plan ve bağ (S3a Görev 9): değerlendirme gap çözümünün seçimini yazmadan okur, doğrulanmış bağı kendi kaydında kurar ----

    [Fact]
    public async Task Gap_plani_yazmaz_TryResolveGapin_bagladigi_dekontu_doner()
    {
        // Değerlendirme (Görev 10-11) önce planlar, bağı kararla aynı SaveChanges'te kurar: plan izleyiciye ve DB'ye dokunmaz (satır,
        // gap, IBAN bağı). Gölge yolu (TryResolveGapAsync) aynı seçimle aynı dekontu bağlar; bağlanmış hareketin planı yoktur.
        using var db = NewDb(); var s = SeedShopper(db);
        var paidAt = DateTimeOffset.UtcNow.AddHours(-5);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 750m, paidAt);
        var recon = Recon(db);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        var gap = await db.PaymentMatchGaps.AsNoTracking().SingleAsync();
        var late = Tx(db, s.LicenseId, 750m, paidAt.AddHours(4), "HAVALE ornek_musteri34", Hasher.HashIban(BankHasherTests.TestIban()));
        db.ChangeTracker.Clear();

        var plan = await recon.PlanGapAsync(late, CancellationToken.None);

        var expected = new GapPlan(gap.Id, payment.Id, payment.PayerName, s.WpfCustomerId);
        plan.Should().Be(expected);
        db.ChangeTracker.Entries().Should().BeEmpty("plan izleyiciye dokunmaz");
        (await db.PaymentMatchGaps.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull("plan gap'i kapatmaz");
        (await db.PaymentMatches.CountAsync()).Should().Be(0, "plan satır yazmaz");
        (await db.CustomerIbanMemories.CountAsync()).Should().Be(0, "plan IBAN öğretmez");

        await recon.TryResolveGapAsync(late, CancellationToken.None);

        var resolved = await db.PaymentMatchGaps.AsNoTracking().SingleAsync();
        (resolved.Id, resolved.ResolvedBankTransactionId).Should().Be((expected.GapId, (Guid?)late.Id));
        var m = await RowAsync(db, late);
        (m.PaymentId, m.ActualWpfCustomerId, m.Status).Should().Be(
            ((Guid?)expected.PaymentId, (Guid?)expected.ReceiptCustomerId, PaymentMatchStatus.ConfirmedByHuman),
            "gölge yolu planın dekontunu bağlar");
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).SourceBankTransactionId.Should().Be(late.Id);
        (await recon.PlanGapAsync(late, CancellationToken.None)).Should().BeNull("bağlanmış hareketin planı yok");
    }

    [Fact]
    public async Task Dogrulama_onerinin_kisisi_ya_da_gonderen_adi()
    {
        // Bağ doğrulanmış mı (tasarım §4.4; sınıf özeti, "Onay IBAN'ı yalnız doğrulanmış bağdan öğretir"): öneri dekontun kişisini
        // gösteriyorsa (kişi düzeyi satırda kişinin öbür satırı da) ya da gönderen adının token'ları açıklamada geçiyorsa. Yalnız tutar ve
        // zamana dayanan bağ doğrulanmış değildir. Satır değerlendirmedeki gibi hesaplanır, kaydedilmez (ComputeAsync + Apply).
        using var db = NewDb(); var a = SeedTwoRowPerson(db);
        var other = OtherCustomer(db, a.Tt.LicenseId, "mehmet_k");
        var when = DateTimeOffset.UtcNow.AddHours(-2);
        var recon = Recon(db);
        async Task<(PaymentMatch Row, BankTransaction Tx)> ComputedAsync(string description)
        {
            var tx = Tx(db, a.Tt.LicenseId, 440m, when, description);
            var row = new PaymentMatch { Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id, CreatedAt = DateTimeOffset.UtcNow };
            PaymentMatcher.Apply(row, await recon.Matcher.ComputeAsync(tx, null, CancellationToken.None));
            return (row, tx);
        }
        var person = await ComputedAsync("HAVALE ornek_musteri34");
        var named = await ComputedAsync("FAST DENEME ALICI odeme");
        var bare = await ComputedAsync("EFT GELEN");
        (person.Row.ProposedWpfCustomerId, person.Row.MatcherVersion).Should().Be(((Guid?)a.IgId, (int?)PaymentMatcher.PersonLevelVersion),
            "ön koşul: öneri kişinin IG satırı, dekont TT'nin");
        (named.Row.ProposedWpfCustomerId, bare.Row.ProposedWpfCustomerId).Should().Be(((Guid?)null, (Guid?)null), "ön koşul: öneri yok");
        Task<bool> ConfirmsAsync((PaymentMatch Row, BankTransaction Tx) c, Guid receiptCustomer, string payer)
            => recon.ConfirmsAsync(c.Row, c.Tx, receiptCustomer, payer, CancellationToken.None);

        (await ConfirmsAsync(person, a.Tt.WpfCustomerId, "DENEME ALICI")).Should().BeTrue("öneri kişinin öbür satırı (v2)");
        (await ConfirmsAsync(named, a.Tt.WpfCustomerId, "DENEME ALICI")).Should().BeTrue("gönderen adı açıklamada");
        (await ConfirmsAsync(bare, a.Tt.WpfCustomerId, "DENEME ALICI")).Should().BeFalse("yalnız tutar ve zaman");
        (await ConfirmsAsync(person, other.Id, "BASKA KISI")).Should().BeFalse("başka kişinin dekontu, adı da yok");
        person.Row.MatcherVersion = null;
        (await ConfirmsAsync(person, a.Tt.WpfCustomerId, "DENEME ALICI")).Should().BeFalse(
            "(koruma) satır düzeyi öneride öbür satır başka müşteridir (S2b planı Karar 4)");
    }

    [Fact]
    public async Task Onceden_kurulan_bag_durum_gonderen_adi_ya_da_son_elle_esleme_denetimiyle_dogrulanir()
    {
        // ExistingLinkVerifiedAsync: değerlendirme önceden dekonta bağlanmış satırı bununla kapatır ya da bağı çözer (tasarım §3 "önceden
        // dekonta bağlanmış None satır", S3a planı Karar 4(4)). Bağ doğrulanmış = durum ConfirmedByHuman, dekontun gönderen adı açıklamada
        // ya da hareketin en yeni elle eşleme/kaldırma denetimi elle eşleme (dekont yönetici kararına iliştirilmiş, Karar 12). Yalnız tutar
        // ve zamana dayanan bağ, son denetimi kaldırma olan (eşitlikte de) bağ, başka hareketin denetimi ve bağsız satır doğrulanmış değildir.
        using var db = NewDb(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-3);
        var recon = Recon(db);
        var amount = 500m;
        (PaymentMatch Row, BankTransaction Tx) Linked(string description, PaymentMatchStatus status, string payer, params (string Event, int Hour)[] audits)
        {
            var tx = Tx(db, s.LicenseId, ++amount, when, description);
            var payment = Approved(db, s.LicenseId, s.ShopperId, tx.Amount, when, payer);
            foreach (var (eventType, hour) in audits)
                db.AuditLogs.Add(MatchAudit(tx.Id, eventType, when.AddHours(hour)));
            db.SaveChanges();
            return (new PaymentMatch { Id = Guid.NewGuid(), LicenseId = s.LicenseId, BankTransactionId = tx.Id, Status = status,
                Layer = PaymentMatchLayer.None, Evidence = "no-signal", MatcherVersion = PaymentMatcher.PersonLevelVersion,
                ActualWpfCustomerId = s.WpfCustomerId, DecidedAt = when, PaymentId = payment.Id, CreatedAt = when, UpdatedAt = when }, tx);
        }
        var manual = AuditEvents.BankMatchManual; var unmatch = AuditEvents.BankMatchUnmatch;
        (string Case, (PaymentMatch Row, BankTransaction Tx) Link, bool Expected)[] cases =
        [
            ("ConfirmedByHuman", Linked("EFT GELEN", PaymentMatchStatus.ConfirmedByHuman, "DENEME ALICI"), true),
            ("gönderen adı açıklamada", Linked("FAST ORNEK MUSTERI odeme", PaymentMatchStatus.Contradicted, "ORNEK MUSTERI"), true),
            ("son denetim elle eşleme", Linked("EFT GELEN", PaymentMatchStatus.ManualOnly, "DENEME ALICI", (manual, 1)), true),
            ("yeniden elle eşleme", Linked("EFT GELEN", PaymentMatchStatus.ManualOnly, "DENEME ALICI", (manual, 1), (unmatch, 2), (manual, 3)), true),
            ("yalnız tutar ve zaman", Linked("EFT GELEN", PaymentMatchStatus.ManualOnly, "DENEME ALICI"), false),
            ("son denetim kaldırma", Linked("EFT GELEN", PaymentMatchStatus.ManualOnly, "DENEME ALICI", (manual, 1), (unmatch, 2)), false),
            ("aynı anda eşleme ve kaldırma", Linked("EFT GELEN", PaymentMatchStatus.ManualOnly, "DENEME ALICI", (manual, 1), (unmatch, 1)), false),
        ];
        var unlinked = Linked("EFT GELEN", PaymentMatchStatus.ConfirmedByHuman, "DENEME ALICI", (manual, 1));
        unlinked.Row.PaymentId = null;
        var foreign = Linked("EFT GELEN", PaymentMatchStatus.ManualOnly, "DENEME ALICI");
        db.AuditLogs.Add(MatchAudit(Guid.NewGuid(), manual, when.AddHours(1)));
        db.SaveChanges();

        foreach (var (@case, link, expected) in cases)
            (await recon.ExistingLinkVerifiedAsync(link.Row, link.Tx, CancellationToken.None)).Should().Be(expected, @case);
        (await recon.ExistingLinkVerifiedAsync(unlinked.Row, unlinked.Tx, CancellationToken.None)).Should().BeFalse("bağsız satır");
        (await recon.ExistingLinkVerifiedAsync(foreign.Row, foreign.Tx, CancellationToken.None)).Should().BeFalse(
            "başka hareketin elle eşleme denetimi sayılmaz");
    }

    [Fact]
    public async Task Yoneticinin_bag_kaldirdigi_hareket_son_elle_esleme_ya_da_kaldirma_denetiminden_bilinir()
    {
        // AdminUnlinkedAsync: değerlendirmenin gap planı yöneticinin bağ kaldırdığı harekete doğrulanmış bağ kurmaz (sınıf özeti, "Kaldırma
        // dekontu ölçümden düşürmez": admin'in kaldırdığı bağ kendiliğinden geri gelmez). Hareketin en yeni elle eşleme/kaldırma denetimi
        // kaldırmaysa doğru; denetim yoksa, en yenisi elle eşlemeyse ya da yalnız başka hareketin kaldırma denetimi varsa yanlış. Aynı anlı
        // iki denetimde kaldırma önde (ExistingLinkVerifiedAsync'in kuralı).
        using var db = NewDb(); var s = SeedShopper(db);
        var when = DateTimeOffset.UtcNow.AddHours(-3);
        var recon = Recon(db);
        BankTransaction Audited(params (string Event, int Hour)[] audits)
        {
            var tx = Tx(db, s.LicenseId, 500m, when, "EFT GELEN");
            foreach (var (eventType, hour) in audits)
                db.AuditLogs.Add(MatchAudit(tx.Id, eventType, when.AddHours(hour)));
            db.SaveChanges();
            return tx;
        }
        var manual = AuditEvents.BankMatchManual; var unmatch = AuditEvents.BankMatchUnmatch;
        (string Case, BankTransaction Tx, bool Expected)[] cases =
        [
            ("denetim yok", Audited(), false),
            ("yalnız elle eşleme", Audited((manual, 1)), false),
            ("elle eşleme sonra kaldırma", Audited((manual, 1), (unmatch, 2)), true),
            ("kaldırma sonra yeniden elle eşleme", Audited((manual, 1), (unmatch, 2), (manual, 3)), false),
            ("aynı anda elle eşleme ve kaldırma", Audited((manual, 1), (unmatch, 1)), true),
        ];
        // Başka hareketin kaldırma denetimi depodaki en yeni denetimdir: hedef süzgeci olmasa bu durum kendi başına doğru dönerdi.
        var foreign = Audited();
        db.AuditLogs.Add(MatchAudit(Guid.NewGuid(), unmatch, when.AddHours(4)));
        db.SaveChanges();

        foreach (var (@case, tx, expected) in cases)
            (await recon.AdminUnlinkedAsync(tx, CancellationToken.None)).Should().Be(expected, @case);
        (await recon.AdminUnlinkedAsync(foreign, CancellationToken.None)).Should().BeFalse(
            "yalnız başka hareketin kaldırma denetimi sayılmaz");
    }

    [Fact]
    public async Task Dogrulanmis_bag_verilen_satira_yazilir_gap_kapanir_kaydedilmez()
    {
        // LinkVerifiedAsync (S3a planı Karar 4(6)): doğrulanmış tek aday bağı değerlendirmenin izlediği satıra yazılır (dekont, gerçek
        // müşteri, karar anı, durum), IBAN HumanApproval ile öğrenilir, gap kapanır; hiçbiri kaydedilmez, değerlendirmenin tek
        // SaveChanges'i hepsini kararla birlikte yazar.
        using var db = NewDb(); var s = SeedShopper(db);
        var paidAt = DateTimeOffset.UtcNow.AddHours(-5);
        var payment = Approved(db, s.LicenseId, s.ShopperId, 760m, paidAt);
        var recon = Recon(db);
        await recon.ReconcileApprovalAsync(payment, CancellationToken.None);
        var late = Tx(db, s.LicenseId, 760m, paidAt.AddHours(4), "HAVALE ornek_musteri34", Hasher.HashIban(BankHasherTests.TestIban()));
        db.ChangeTracker.Clear();
        var plan = (await recon.PlanGapAsync(late, CancellationToken.None))!;
        var row = new PaymentMatch { Id = Guid.NewGuid(), LicenseId = late.LicenseId, BankTransactionId = late.Id, CreatedAt = DateTimeOffset.UtcNow };
        PaymentMatcher.Apply(row, await recon.Matcher.ComputeAsync(late, null, CancellationToken.None));
        db.PaymentMatches.Add(row);

        await recon.LinkVerifiedAsync(row, late, plan, CancellationToken.None);

        (row.PaymentId, row.ActualWpfCustomerId, row.Status).Should().Be(
            ((Guid?)payment.Id, (Guid?)s.WpfCustomerId, PaymentMatchStatus.ConfirmedByHuman));
        row.DecidedAt.Should().NotBeNull();
        row.IbanConfirmedAt.Should().NotBeNull("bağı doğrulayan karar işaretlenir");
        (await db.PaymentMatches.AsNoTracking().CountAsync()).Should().Be(0, "kaydedilmez");
        (await db.PaymentMatchGaps.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull("kaydedilmez");
        (await db.CustomerIbanMemories.AsNoTracking().CountAsync()).Should().Be(0, "kaydedilmez");

        await db.SaveChangesAsync();

        var gap = await db.PaymentMatchGaps.AsNoTracking().SingleAsync();
        (gap.Id, gap.ResolvedBankTransactionId).Should().Be((plan.GapId, (Guid?)late.Id));
        gap.ResolvedAt.Should().NotBeNull();
        var bond = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        (bond.WpfCustomerId, bond.LearnedFrom, bond.SourceBankTransactionId).Should().Be(
            (s.WpfCustomerId, IbanMemorySource.HumanApproval, (Guid?)late.Id));
        (await RowAsync(db, late)).PaymentId.Should().Be(payment.Id);
    }

    /// <summary>Banka Eşleştirme sayfasının elle eşleme ya da kaldırma denetim satırı (hedef hareket, anı <paramref name="at"/>).</summary>
    private static AuditLogEntry MatchAudit(Guid txId, string eventType, DateTimeOffset at) => new()
    {
        Id = Guid.NewGuid(), EventType = eventType, TargetType = AuditTargets.BankTransaction, TargetId = txId.ToString(),
        OccurredAt = at, AdminId = Guid.NewGuid(), AdminUsername = "admin",
    };

    /// <summary>K4a'nın okuma sayacı ve bayat seçim testinin kancası, sınıf boyunca tek örnek. Tekil (singleton) kesmecidir: her yeni
    /// örnek EF'e yeni iç servis sağlayıcı kurdurur (bağlamın <c>OnConfiguring</c>'i yüzünden iki), süreçte 20'yi aşan sağlayıcı
    /// <c>ManyServiceProvidersCreatedWarning</c> ile düşer. Teorinin satırları aynı örneği paylaşır (sınıfın testleri sırayla koşar),
    /// her test başta sıfırlar.</summary>
    private static readonly TransactionReads Reads = new();

    /// <summary>İzlenen hareketin varlık olarak kaç kez okunduğunu sayar (izlenmeden okuma dahil): bir seçim sorgusu onu döndürdüyse
    /// okunmuştur. Kilitli satırı eşleştirici yine dokunmadan döndürdüğü için seçim sonuç durumunda görünmez; sayaç görünür kılar.
    /// İstenirse ilk okumada öteki bağlamın yazısını bir kez koşturur (<see cref="Interleave"/>).</summary>
    private sealed class TransactionReads : IMaterializationInterceptor
    {
        public Guid? Watch { get; set; }
        public int Count { get; private set; }

        /// <summary>İzlenen hareketin ilk okunuşunda bir kez koşan yazı: aday sorgusu hareketi okurken, satır izlenerek okunmadan
        /// (bayat seçim penceresi; <c>PaymentMatchRaceTests</c>'in kalıbı). Kanca eşzamanlıdır: yazı doğrudan, eşzamanlı yapılır.</summary>
        public Action? Interleave { get; set; }

        /// <summary>İzlenen hareketi, sayacı ve yazıyı sıfırlar (paylaşılan örnek, testin başında).</summary>
        public TransactionReads Reset()
        {
            Watch = null;
            Count = 0;
            Interleave = null;
            return this;
        }

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is BankTransaction t && t.Id == Watch)
            {
                Count++;
                if (Interleave is { } interleave)
                {
                    Interleave = null;
                    interleave();
                }
            }
            return entity;
        }
    }

    /// <summary>Kararsız satırın yeniden hesap kaydını düşürür (DB kesintisi benzetimi): satır kayıttan önce de sonra da
    /// kararsız. Elle eşlemenin kendi kaydı kararsız satıra karar yazar, buna uymaz.</summary>
    private sealed class ReevaluationFailure : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public int Fired { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<PaymentMatch>().Any(e => e.State == EntityState.Modified
                    && e.Entity.DecidedAt is null && e.OriginalValues.GetValue<DateTimeOffset?>(nameof(PaymentMatch.DecidedAt)) is null))
            {
                Fired++;
                throw new DbUpdateException("DB kesintisi benzetimi");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>Kaldırmanın kaydettiği satırın sürümü ve IBAN desteği.</summary>
    private sealed record UnmatchWrite(Guid TransactionId, int? MatcherVersion, bool SupportedByIbanMemory);

    /// <summary>Kaldırmanın kendi kaydını yakalar (insan kararı kalkan satır: karar anı dolu → boş). Açık bağlantıda yeniden hesap onun
    /// üstüne yazar; kaldırmanın yazdığı yalnız burada görünür.</summary>
    private sealed class UnmatchWrites : SaveChangesInterceptor
    {
        public List<UnmatchWrite> Rows { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var e in eventData.Context!.ChangeTracker.Entries<PaymentMatch>().Where(e => e.State == EntityState.Modified
                         && e.Entity.DecidedAt is null
                         && e.OriginalValues.GetValue<DateTimeOffset?>(nameof(PaymentMatch.DecidedAt)) is not null))
                Rows.Add(new UnmatchWrite(e.Entity.BankTransactionId, e.Entity.MatcherVersion, e.Entity.SupportedByIbanMemory));
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>Kaldırmanın kendi kaydından (insan kararı kalkan satır: karar anı dolu → boş) hemen önce öteki bağlamın yazısını
    /// koşturur, sonra o kaydı jeton çakışmasıyla düşürür; bir kez. InMemory jetonu uygular ama işlemsel değildir: düşen kaydın
    /// eklediği gap depoda kalırdı (SQL Server'da kayıt bütünüyle geri alınır); kayıt burada hiç koşmaz.</summary>
    private sealed class UnmatchSaveConflict(Func<Task> interleave) : SaveChangesInterceptor
    {
        public int Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Fired == 0 && eventData.Context!.ChangeTracker.Entries<PaymentMatch>().Any(e => e.State == EntityState.Modified
                    && e.Entity.DecidedAt is null
                    && e.OriginalValues.GetValue<DateTimeOffset?>(nameof(PaymentMatch.DecidedAt)) is not null))
            {
                Fired++;
                await interleave();
                throw new DbUpdateConcurrencyException("Jeton çakışması benzetimi");
            }
            return result;
        }
    }
}
