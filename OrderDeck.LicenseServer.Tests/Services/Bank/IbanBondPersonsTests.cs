using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>Bağ kişileri (<see cref="IbanBondPersons"/>; S3b planı Karar 3) ve "Evet"in IBAN çifti
/// (<see cref="PaymentMatchReconciler.ConfirmIbanAsync"/>; Karar 2). InMemory: sayım kuralı ve çiftin alanları; aynı çifte
/// eşzamanlı öğretim gerçek SQL Server'da (<c>PaymentMatchReconcilerConcurrencyTests</c>). Kimlik ve özetler üretilir.</summary>
public sealed class IbanBondPersonsTests
{
    private static LicenseDbContext NewDb()
        => new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase($"bond-persons-{Guid.NewGuid():N}").Options);

    /// <summary>Üretilmiş 64 hex IBAN özeti.</summary>
    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    private static PaymentMatcher Matcher(LicenseDbContext db)
        => new(db, Options.Create(new BankOptions()), NullLogger<PaymentMatcher>.Instance);

    private static PaymentMatchReconciler Recon(LicenseDbContext db)
        => new(db, Matcher(db), Options.Create(new BankOptions()), NullLogger<PaymentMatchReconciler>.Instance);

    private static WpfCustomerProjection Customer(LicenseDbContext db, Guid lic, string? groupId = null, Guid? mergedInto = null,
        bool provisional = false, bool purged = false)
    {
        var c = new WpfCustomerProjection { Id = Guid.NewGuid(), LicenseId = lic, Platform = "youtube", Username = $"u_{Guid.NewGuid():N}",
            GroupId = groupId, MergedIntoId = mergedInto, CreatedByShopper = provisional, PurgedAt = purged ? DateTimeOffset.UtcNow : null,
            UpdatedAt = DateTimeOffset.UtcNow };
        db.WpfCustomerProjections.Add(c); db.SaveChanges();
        return c;
    }

    /// <summary>Bağ; son doğrulaması <paramref name="confirmed"/>, oluşturma anı ondan bir gün önce, öğreten havalesi üretilmiş.</summary>
    private static CustomerIbanMemory Bond(LicenseDbContext db, Guid lic, Guid customer, string hash, DateTimeOffset confirmed,
        IbanMemorySource source = IbanMemorySource.HumanApproval)
    {
        var bond = new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR..",
            LearnedFrom = source, SourceBankTransactionId = Guid.NewGuid(), CreatedAt = confirmed.AddDays(-1), LastConfirmedAt = confirmed };
        db.CustomerIbanMemories.Add(bond); db.SaveChanges();
        return bond;
    }

    private static BankTransaction Tx(LicenseDbContext db, Guid lic, string? hash, DateTimeOffset when, string? code = null,
        string currency = "TL", bool hashValid = true)
    {
        var t = new BankTransaction { Id = Guid.NewGuid(), LicenseId = lic, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000),
            ObifinAccountId = 1, BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 250m, Currency = currency,
            OccurredAt = when, FetchedAt = when, Description = "EFT GELEN aciklamasiz", TransactionCode = code,
            CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null && hashValid };
        db.BankTransactions.Add(t); db.SaveChanges();
        return t;
    }

    /// <summary>Hareketin önerisiz eşleşme satırı (çağıranın "Evet" verdiği satır).</summary>
    private static PaymentMatch Row(LicenseDbContext db, BankTransaction tx)
    {
        var row = new PaymentMatch { Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id,
            Status = PaymentMatchStatus.NoProposal, Evidence = "no-signal", CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt };
        db.PaymentMatches.Add(row); db.SaveChanges();
        return row;
    }

    [Fact]
    public async Task Bag_kisileri_eslestiricinin_IBAN_kumesiyle_ayni()
    {
        // Karar 3: sayım kuralı tek yerde. Sayılan: kişinin iki satırının bağları (IG, TT), başka kişinin canlı kopyadaki bağı (asıl
        // kayda, Q'ya). Sayılmayan: geçici ya da silinmiş kopyadan geçen, silinmiş asıl kayda varan, zinciri başka lisansın kaydına
        // varan, başka lisansta duran bağ ve izleyicide silinmek üzere işaretli (Deleted) bağ: aynı denemede sarılan elle kararın
        // çifti (Karar 2), kayıttan sonra yoktur. Okuma izlemez. Eşleştiricinin IBAN kümesi aynı kişileri aynı sırayla görür.
        using var db = NewDb(); var lic = Guid.NewGuid(); var otherLic = Guid.NewGuid();
        var group = $"G-{Guid.NewGuid():N}";
        var ig = Customer(db, lic, group); var tt = Customer(db, lic, group);
        var q = Customer(db, lic);
        var purged = Customer(db, lic, purged: true);
        var foreign = Customer(db, otherLic);
        var hash = NewHash(); var now = DateTimeOffset.UtcNow;
        var igBond = Bond(db, lic, ig.Id, hash, now.AddDays(-20));
        var ttBond = Bond(db, lic, tt.Id, hash, now.AddDays(-5), IbanMemorySource.BankConfirm);
        var qCopy = Customer(db, lic, mergedInto: q.Id);
        var qBond = Bond(db, lic, qCopy.Id, hash, now.AddDays(-10));
        Bond(db, lic, Customer(db, lic, mergedInto: tt.Id, provisional: true).Id, hash, now.AddDays(-1));
        Bond(db, lic, Customer(db, lic, mergedInto: q.Id, purged: true).Id, hash, now.AddDays(-1));
        Bond(db, lic, purged.Id, hash, now.AddDays(-1));
        Bond(db, lic, Customer(db, lic, mergedInto: foreign.Id).Id, hash, now.AddDays(-1));
        Bond(db, otherLic, foreign.Id, hash, now.AddDays(-1));
        var unwound = Bond(db, lic, q.Id, hash, now.AddDays(-1));
        var tx = Tx(db, lic, hash, now.AddHours(-1));
        db.ChangeTracker.Clear();
        db.CustomerIbanMemories.Remove(await db.CustomerIbanMemories.SingleAsync(m => m.Id == unwound.Id));

        var bonds = await IbanBondPersons.ReadAsync(db, lic, hash, CancellationToken.None);

        var person = PaymentPersonKey.ForCanonical(ig.Id, group); var qPerson = PaymentPersonKey.ForCanonical(q.Id, null);
        bonds.Select(b => (b.MemoryId, b.WpfCustomerId, b.Canonical, b.PersonKey, b.LearnedFrom, b.Confirmed)).Should().BeEquivalentTo(new[]
        {
            (igBond.Id, ig.Id, ig.Id, person, IbanMemorySource.HumanApproval, now.AddDays(-20)),
            (ttBond.Id, tt.Id, tt.Id, person, IbanMemorySource.BankConfirm, now.AddDays(-5)),
            (qBond.Id, qCopy.Id, q.Id, qPerson, IbanMemorySource.HumanApproval, now.AddDays(-10)),
        });
        db.ChangeTracker.Entries<CustomerIbanMemory>().Should().ContainSingle("okuma izlemez")
            .Which.State.Should().Be(EntityState.Deleted);

        var computed = await Matcher(db).ComputeAsync(tx, null, CancellationToken.None);
        computed.IbanPersonCount.Should().Be(bonds.Select(b => b.PersonKey).Distinct().Count()).And.Be(2);
        computed.Candidates.Should().Equal(new[] { tt.Id, q.Id },
            "kişiler son doğrulamaya göre: IG/TT kişisinin en yeni bağı TT'de (-5), Q'nunki kopyada (-10)");
    }

    [Fact]
    public async Task Evet_cifti_BankConfirma_yukseltir_ogreten_havale_ve_CreatedAt_ayni_sure_yalniz_ileri()
    {
        // Karar 2 (tasarım §2.5): bu satırın çifti BankConfirm'e yükselir; öğreten havale ve CreatedAt değişmez. Süre yalnız ileri:
        // eski havalenin "Evet"i de yükseltir ve kararı işaretler ama süreyi geri çekmez. Kaydetmez: çağıranın SaveChanges'i yazar.
        using var db = NewDb(); var lic = Guid.NewGuid();
        var c = Customer(db, lic);
        var hash = NewHash(); var now = DateTimeOffset.UtcNow;
        Bond(db, lic, c.Id, hash, now.AddDays(-10));
        var before = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        var older = Tx(db, lic, hash, now.AddDays(-20)); var olderRow = Row(db, older);
        var recon = Recon(db);

        var first = await recon.ConfirmIbanAsync(olderRow, older, c.Id, CancellationToken.None);

        first.Should().Be(new IbanConfirmOutcome(Taught: true, MemoryId: before.Id, PriorSource: IbanMemorySource.HumanApproval,
            Learned: false, PersonCount: 1));
        olderRow.IbanConfirmedAt.Should().Be(older.OccurredAt, "karar işaretlenir, süre ilerlemese de");
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).LearnedFrom.Should().Be(IbanMemorySource.HumanApproval, "kaydetmez");
        await db.SaveChangesAsync();
        var afterOlder = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        (afterOlder.Id, afterOlder.LearnedFrom, afterOlder.LastConfirmedAt, afterOlder.SourceBankTransactionId, afterOlder.CreatedAt)
            .Should().Be((before.Id, IbanMemorySource.BankConfirm, before.LastConfirmedAt, before.SourceBankTransactionId, before.CreatedAt),
                "eski havale süreyi geri çekmez");

        var newer = Tx(db, lic, hash, now.AddDays(-1)); var newerRow = Row(db, newer);
        var second = await recon.ConfirmIbanAsync(newerRow, newer, c.Id, CancellationToken.None);
        await db.SaveChangesAsync();

        second.Should().Be(new IbanConfirmOutcome(true, before.Id, IbanMemorySource.BankConfirm, false, 1));
        newerRow.IbanConfirmedAt.Should().Be(newer.OccurredAt);
        var afterNewer = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        (afterNewer.LearnedFrom, afterNewer.LastConfirmedAt, afterNewer.SourceBankTransactionId, afterNewer.CreatedAt).Should().Be(
            (IbanMemorySource.BankConfirm, (DateTimeOffset?)newer.OccurredAt, before.SourceBankTransactionId, before.CreatedAt), "süre ileri");
    }

    [Fact]
    public async Task Evet_baska_kisinin_bagi_varken_ikinci_cifti_yazar_kisi_sayisi_iki()
    {
        // Karar 2: başka kişinin çifti engel değildir; bu satıra BankConfirm çift eklenir, öbürüne dokunulmaz. Kişi sayısı kendi kişisini
        // de sayar (yeni çift okumada yoktur): iki, çağıran Shared yazar. Aynı kişinin IG ve TT çifti tek kişidir: TT'ye "Evet"
        // IG'nin çifti varken de kişi sayısı bir.
        using var db = NewDb(); var lic = Guid.NewGuid();
        var other = Customer(db, lic); var c = Customer(db, lic);
        var shared = NewHash(); var now = DateTimeOffset.UtcNow;
        var otherBond = Bond(db, lic, other.Id, shared, now.AddDays(-30));
        var otherBefore = await db.CustomerIbanMemories.AsNoTracking().SingleAsync(m => m.Id == otherBond.Id);
        var tx = Tx(db, lic, shared, now.AddDays(-2)); var row = Row(db, tx);
        var recon = Recon(db);

        var outcome = await recon.ConfirmIbanAsync(row, tx, c.Id, CancellationToken.None);
        await db.SaveChangesAsync();

        (outcome.Taught, outcome.PriorSource, outcome.Learned, outcome.PersonCount).Should().Be((true, (IbanMemorySource?)null, true, 2));
        var pairs = await db.CustomerIbanMemories.AsNoTracking().Where(m => m.IbanHash == shared).ToListAsync();
        pairs.Should().HaveCount(2);
        var created = pairs.Single(m => m.WpfCustomerId == c.Id);
        (created.Id, created.LearnedFrom, created.SourceBankTransactionId, created.LastConfirmedAt).Should().Be(
            (outcome.MemoryId!.Value, IbanMemorySource.BankConfirm, (Guid?)tx.Id, (DateTimeOffset?)tx.OccurredAt));
        pairs.Single(m => m.WpfCustomerId == other.Id).Should().BeEquivalentTo(otherBefore, o => o.Excluding(m => m.License),
            "başka kişinin çifti aynı");
        row.IbanConfirmedAt.Should().Be(tx.OccurredAt);

        var group = $"G-{Guid.NewGuid():N}";
        var ig = Customer(db, lic, group); var tt = Customer(db, lic, group);
        var own = NewHash();
        Bond(db, lic, ig.Id, own, now.AddDays(-30));
        var ttTx = Tx(db, lic, own, now.AddDays(-2)); var ttRow = Row(db, ttTx);

        var samePerson = await recon.ConfirmIbanAsync(ttRow, ttTx, tt.Id, CancellationToken.None);

        (samePerson.Taught, samePerson.Learned, samePerson.PersonCount).Should().Be((true, true, 1), "IG ve TT aynı kişi");
    }

    [Fact]
    public async Task Evet_gecersiz_ozetli_ya_da_dislanan_harekette_ogretmez()
    {
        // Tasarım §2.5: "Evet" yalnız özeti geçerli IBAN'dan üretilmiş ve dışlanmamış harekette öğretir (gölgenin KVKK Ö-7 kapısı).
        // Kesmeden önce çekilmiş özet, dışlanan kod (POS), TL dışı para birimi ve IBAN'sız havale: çift yazılmaz ve yükseltilmez,
        // karar işaretlenmez, kişi sayılmaz (çağıran BankIbanState'e dokunmaz).
        using var db = NewDb(); var lic = Guid.NewGuid();
        var c = Customer(db, lic);
        var hash = NewHash(); var now = DateTimeOffset.UtcNow;
        Bond(db, lic, c.Id, hash, now.AddDays(-10));
        var before = await db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        var recon = Recon(db);
        BankTransaction[] txs =
        [
            Tx(db, lic, hash, now.AddDays(-1), hashValid: false),
            Tx(db, lic, hash, now.AddDays(-1), code: "CCP"),
            Tx(db, lic, hash, now.AddDays(-1), currency: "USD"),
            Tx(db, lic, null, now.AddDays(-1)),
        ];

        foreach (var tx in txs)
        {
            var row = Row(db, tx);
            (await recon.ConfirmIbanAsync(row, tx, c.Id, CancellationToken.None)).Should().Be(
                new IbanConfirmOutcome(Taught: false, MemoryId: null, PriorSource: null, Learned: false, PersonCount: 0), tx.Id.ToString());
            row.IbanConfirmedAt.Should().BeNull("doğrulama sayılmaz");
        }

        db.ChangeTracker.Entries<CustomerIbanMemory>().Should().NotContain(e => e.State != EntityState.Unchanged, "çift yazılmaz");
        await db.SaveChangesAsync();
        (await db.CustomerIbanMemories.AsNoTracking().SingleAsync()).Should().BeEquivalentTo(before, o => o.Excluding(m => m.License));
    }
}
