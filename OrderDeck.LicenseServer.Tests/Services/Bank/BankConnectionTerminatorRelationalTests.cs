using System.Data.Common;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Payments;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>BankConnectionTerminator gerçek SQL Server'da (göçlerle kurulmuş şema, FK'ler, CHECK kısıtları): partili yerel silme,
/// bağlantının en son silinmesi (<c>BankConnections</c> → <c>ObifinConnections</c> FK sırası), eşleşme jetonu çakışmasında bir kez
/// yeniden deneme, imha kaydının partiyle aynı işlemde yazılması ve hesap reddinin IBAN bağı süre kuralı (sorgu çevirisi).
/// Korunan alanlar sahte: kimlik çözülmez, Obifin'e gidilmez ("ulaşılamadı").
/// <para>Karar kilidi (S4 planı Görev 2, Karar 4): durdurma, "Kaldır ve sil"in durdurma adımı ve hesap reddinin onay kaldırma adımı
/// açık işlemde lisansın karar kilidini özel alır (<see cref="BankDecisionExclusiveLock"/>). Uçuştaki karar yazımı (açık işlem,
/// paylaşımlı kilit, commit'ten önce bekletilir) bitmeden ilk adım commit etmez; sonraki karar kilit altı kapıda (Görev 1) durdurmayı
/// ya da reddi görür. RCSI açık (prod gibi): önce sonuç, en sonda bekleme iddia edilir (<see cref="AppLockWaiterProbe"/>).</para></summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class BankConnectionTerminatorRelationalTests : IAsyncLifetime
{
    private sealed class HookedFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public SaveHookInterceptor Hook { get; } = new();
        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);
    }

    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();

    // Bekleyen isteğin ya da bekletilen kaydın görülmesi için üst sınır: bu sürede ne bekleyen ne biten iş testi düşürür.
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private static readonly BankActor Owner = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);

    /// <summary>Karar yazarlarının banka ayarı: geçerli anahtar (32 bayttan uzun, üretilir); yoksa hiçbir lisans <c>enabled</c> olmaz.</summary>
    private readonly BankOptions _bank = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    private readonly SqlServerContainerFixture _sql;
    private HookedFactory _factory = null!;
    private string _connStr = null!;
    public BankConnectionTerminatorRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        _factory = new HookedFactory(_connStr);
        _ = _factory.Services; // göçleri şimdi kur
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>64 hex karakterlik sahte özet (DB CHECK kısıtının biçimi); IBAN değil.</summary>
    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Lisans + bağlantı + yerel banka bağlantısı (#501) + onaylı hesap 6 + onaysız hesap 9 + hesap 6'da
    /// <paramref name="transactions"/> hareket (her birinin eşleşmesi) + IBAN bağı + gap. İlk eşleşmenin kimliğini de döner.</summary>
    private async Task<(Guid License, Guid FirstMatchId)> SeedAsync(int transactions)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var customer = new Customer { Id = Guid.NewGuid(), Email = $"bt-{Guid.NewGuid():N}@example.test", Name = "Bt",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now };
        var lic = Guid.NewGuid();
        db.Customers.Add(customer);
        db.Licenses.Add(new License { Id = lic, CustomerId = customer.Id, LicenseKey = "bt-" + Guid.NewGuid().ToString("N")[..12],
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddYears(1) });
        var connId = Guid.NewGuid();
        db.ObifinConnections.Add(new ObifinConnection { Id = connId, LicenseId = lic, BaseUrl = "https://example.invalid",
            UserCode = $"u-{Guid.NewGuid():N}@x", PasswordProtected = $"p-{Guid.NewGuid():N}", ApiKeyProtected = $"a-{Guid.NewGuid():N}",
            Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now });
        var bankConnId = Guid.NewGuid();
        db.BankConnections.Add(new BankConnection { Id = bankConnId, LicenseId = lic, ObifinConnectionId = connId, BankaKodu = "qnb",
            BankaApiId = 501, Label = "QNB", Status = BankConnectionStatus.Active, CreatedAt = now });
        db.BankAccounts.Add(new BankAccount { Id = Guid.NewGuid(), LicenseId = lic, BankConnectionId = bankConnId, ObifinAccountId = 6,
            BankaKodu = "qnb", IbanMasked = "TR12…345", IbanHash = NewHash(), NotificationNote = "bildirim", Currency = "TL",
            RefreshedAt = now, ApprovedAt = now, ApprovedBy = "test" });
        db.BankAccounts.Add(new BankAccount { Id = Guid.NewGuid(), LicenseId = lic, ObifinAccountId = 9, BankaKodu = "garanti",
            IbanMasked = "?", Currency = "TL", RefreshedAt = now });
        var firstMatch = Guid.Empty;
        for (var i = 0; i < transactions; i++)
        {
            var tx = new BankTransaction { Id = Guid.NewGuid(), LicenseId = lic, ObifinId = i + 1, ObifinAccountId = 6, BankaKodu = "qnb",
                Direction = BankTransactionDirection.Incoming, Amount = 10m, Currency = "TL", OccurredAt = now, FetchedAt = now,
                Description = "aciklama" };
            var match = new PaymentMatch { Id = Guid.NewGuid(), LicenseId = lic, BankTransactionId = tx.Id,
                Status = PaymentMatchStatus.NoProposal, CreatedAt = now, UpdatedAt = now };
            if (i == 0) firstMatch = match.Id;
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(match);
        }
        db.CustomerIbanMemories.Add(new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = Guid.NewGuid(),
            IbanHash = NewHash(), IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.ManualMatch, CreatedAt = now });
        db.PaymentMatchGaps.Add(new PaymentMatchGap { Id = Guid.NewGuid(), LicenseId = lic, PaymentId = Guid.NewGuid(), CreatedAt = now });
        await db.SaveChangesAsync();
        return (lic, firstMatch);
    }

    /// <summary>Yerel silme yalnız durdurulmuş bağlantıda koşar (hizmet sonu işinin seçimi; <c>PurgeLocalDataAsync</c> denetler).</summary>
    private async Task StopAsync(Guid lic)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<BankConnectionTerminator>().StopAsync(lic, CancellationToken.None);
    }

    [Fact]
    public async Task Kaldir_ve_sil_gercek_SQL_Serverda_parti_parti_siler_baglanti_en_son_gider_teyit_kaydi_kalir()
    {
        var total = BankConnectionTerminator.BatchSize + 1;
        var (lic, _) = await SeedAsync(total);
        var (other, _) = await SeedAsync(1);
        // S4 planı Görev 12 (Karar 17): lisansın IBAN durumu satırları da gider (CHECK'li özet, lisans FK'sı); başka lisansınki kalır.
        var sharedHash = NewHash();
        using (var scope = _factory.Services.CreateScope())
        {
            var seedDb = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var now = DateTimeOffset.UtcNow;
            seedDb.BankIbanStates.AddRange(
                new BankIbanState { Id = Guid.NewGuid(), LicenseId = lic, IbanHash = sharedHash, Disputed = true, Shared = true,
                    LastTransferAt = now, UpdatedAt = now },
                new BankIbanState { Id = Guid.NewGuid(), LicenseId = other, IbanHash = sharedHash, LastTransferAt = now, UpdatedAt = now });
            await seedDb.SaveChangesAsync();
        }

        BankRemovalResult r;
        using (var scope = _factory.Services.CreateScope())
            r = await scope.ServiceProvider.GetRequiredService<BankConnectionTerminator>()
                .RemoveAndDeleteAsync(lic, DataDestruction.Triggers.AdminRemove, "yonetici-1", CancellationToken.None);

        r.ObifinUnreachable.Should().BeTrue("korunan alanlar sahte: Obifin'e gidilmedi");
        (r.Transactions, r.Matches, r.Memories, r.Gaps, r.Accounts, r.BankConnections).Should().Be((total, total, 1, 1, 2, 1));
        r.IbanStates.Should().Be(1);
        using var verify = _factory.Services.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.BankTransactions.CountAsync(t => t.LicenseId == lic)).Should().Be(0);
        (await db.PaymentMatches.CountAsync(m => m.LicenseId == lic)).Should().Be(0);
        (await db.BankAccounts.CountAsync(a => a.LicenseId == lic)).Should().Be(0);
        (await db.BankConnections.CountAsync(b => b.LicenseId == lic)).Should().Be(0);
        (await db.ObifinConnections.CountAsync(c => c.LicenseId == lic)).Should().Be(0);
        (await db.BankTransactions.CountAsync(t => t.LicenseId == other)).Should().Be(1, "başka lisansa dokunulmaz");
        (await db.ObifinConnections.CountAsync(c => c.LicenseId == other)).Should().Be(1);
        (await db.BankIbanStates.CountAsync(s => s.LicenseId == lic)).Should().Be(0);
        (await db.BankIbanStates.CountAsync(s => s.LicenseId == other)).Should().Be(1, "aynı özetli başka lisansın satırı");
        var copy = await db.ObifinCopyDeletions.AsNoTracking().SingleAsync(d => d.LicenseId == lic);
        (copy.Id, copy.RequestedBy, copy.ConfirmedAt).Should().Be((r.ObifinCopyDeletionId!.Value, "yonetici-1", (DateTimeOffset?)null));
        var records = await db.DataDestructionRecords.AsNoTracking().Where(x => x.LicenseId == lic).ToListAsync();
        var txRecords = records.Where(x => x.Target == "BankTransactions").ToList();
        txRecords.Should().HaveCount(2, "iki parti, her biri kendi kaydıyla");
        txRecords.Sum(x => x.RowCount).Should().Be(total);
        records.Where(x => x.Target == "PaymentMatches").Sum(x => x.RowCount).Should().Be(total);
        records.Should().Contain(x => x.Target == "ObifinConnections" && x.RowCount == 1);
        records.Should().ContainSingle(x => x.Target == BankSubjectScrub.IbanStateTarget).Which.RowCount.Should().Be(1);
        records.Should().OnlyContain(x => x.Trigger == DataDestruction.Triggers.AdminRemove && x.Actor == "yonetici-1");
    }

    [Fact]
    public async Task Yerel_silme_gercek_SQL_Serverda_kimligi_banka_baglantisini_ve_onayli_hesabi_IBANsiz_tutar_isaret_yazar()
    {
        var (lic, _) = await SeedAsync(3);
        await StopAsync(lic);

        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<BankConnectionTerminator>()
                .PurgeLocalDataAsync(lic, DataDestruction.Triggers.ServiceEnd, DataDestruction.SystemActor, CancellationToken.None);

        using var verify = _factory.Services.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.BankTransactions.CountAsync(t => t.LicenseId == lic)).Should().Be(0);
        (await db.PaymentMatches.CountAsync(m => m.LicenseId == lic)).Should().Be(0);
        var kept = await db.BankAccounts.AsNoTracking().SingleAsync(a => a.LicenseId == lic);
        (kept.ObifinAccountId, kept.ApprovedAt is not null, kept.IbanMasked, kept.IbanHash, kept.NotificationNote)
            .Should().Be((6L, true, "", (string?)null, (string?)null), "onaylı hesap Kaldır ve sil'in sahiplik kanıtı, IBAN'sız");
        (await db.BankConnections.CountAsync(b => b.LicenseId == lic)).Should().Be(1, "yönetici Obifin tarafını sonra kapatır");
        (await db.ObifinConnections.AsNoTracking().SingleAsync(c => c.LicenseId == lic)).BankDataPurgedAt.Should().NotBeNull();
        (await db.ObifinCopyDeletions.AnyAsync(d => d.LicenseId == lic)).Should().BeFalse("teyit kaydını yalnız Kaldır ve sil açar");
    }

    [Fact]
    public async Task Eszamanli_eslestirme_yazisiyla_carpisan_silme_bir_kez_yeniden_denenir_sayilar_birikir()
    {
        var (lic, firstMatch) = await SeedAsync(2);
        await StopAsync(lic);
        _factory.Hook.BeforeSave = async () =>
        {
            _factory.Hook.BeforeSave = null;   // yalnız ilk parti çakışsın
            using var scope = _factory.Services.CreateScope();
            var other = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var m = await other.PaymentMatches.SingleAsync(x => x.Id == firstMatch);
            m.Evidence = "eşzamanlı yazı";
            m.UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(1);
            await other.SaveChangesAsync();
        };

        BankRemovalResult r;
        try
        {
            using var scope = _factory.Services.CreateScope();
            r = await scope.ServiceProvider.GetRequiredService<BankConnectionTerminator>()
                .PurgeLocalDataAsync(lic, DataDestruction.Triggers.ServiceEnd, DataDestruction.SystemActor, CancellationToken.None);
        }
        finally
        {
            _factory.Hook.Reset();
        }

        (r.Transactions, r.Matches).Should().Be((2, 2));
        using var verify = _factory.Services.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.PaymentMatches.CountAsync(m => m.LicenseId == lic)).Should().Be(0);
        (await db.DataDestructionRecords.AsNoTracking()
                .Where(x => x.LicenseId == lic && x.Target == "BankTransactions").SumAsync(x => x.RowCount))
            .Should().Be(2, "düşen partinin kaydı işlemle birlikte geri alındı, iki kez sayılmadı");
    }

    [Fact]
    public async Task Teyit_alindi_ayni_anda_iki_kez_basilinca_gercek_SQL_Serverda_ikincisi_reddedilir_tek_imha_kaydi_kalir()
    {
        // ConfirmedAt jetonu UPDATE ... WHERE ConfirmedAt IS NULL'a çevrilir: ikinci teyit 0 satır etkiler, imha kaydı aynı işlemde
        // geri alınır (çift tık ya da iki yönetici ikinci bir imha kaydı ve denetim satırı açmaz).
        var (lic, _) = await SeedAsync(1);
        Guid id;
        using (var scope = _factory.Services.CreateScope())
            id = (await scope.ServiceProvider.GetRequiredService<BankConnectionTerminator>()
                .RemoveAndDeleteAsync(lic, DataDestruction.Triggers.AdminRemove, "yonetici-1", CancellationToken.None))
                .ObifinCopyDeletionId!.Value;
        _factory.Hook.BeforeSave = async () =>
        {
            _factory.Hook.BeforeSave = null;   // öbür yöneticinin teyidi önce iner
            using var scope = _factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<BankConnectionTerminator>()
                .ConfirmObifinCopyDeletedAsync(id, "yonetici-2", CancellationToken.None);
        };

        try
        {
            using var scope = _factory.Services.CreateScope();
            var act = () => scope.ServiceProvider.GetRequiredService<BankConnectionTerminator>()
                .ConfirmObifinCopyDeletedAsync(id, "yonetici-1", CancellationToken.None);
            await act.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankConnectionTerminator.AlreadyConfirmedMessage);
        }
        finally
        {
            _factory.Hook.Reset();
        }

        using var verify = _factory.Services.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.ObifinCopyDeletions.AsNoTracking().SingleAsync(d => d.Id == id)).ConfirmedBy.Should().Be("yonetici-2");
        (await db.DataDestructionRecords.AsNoTracking()
                .Where(x => x.LicenseId == lic && x.Trigger == DataDestruction.Triggers.ProcessorConfirmation)
                .Select(x => x.Actor).ToListAsync())
            .Should().Equal(new[] { "yonetici-2" }, "ikinci teyidin imha kaydı işlemle birlikte geri alındı");
    }

    [Fact]
    public async Task Hesap_reddi_gercek_SQL_Serverda_parti_parti_siler_dekont_gapi_acar_IBAN_bagi_suresini_kalan_dogrulamaya_ceker()
    {
        // Görev 10 kuralının sorgu çevirisi: silinen küme (reddedilen hesabın bütün hareketleri) kalan doğrulamadan ve öğreten
        // havale denetiminden ifadeyle dışlanır.
        var (lic, _) = await SeedAsync(1);
        var now = DateTimeOffset.UtcNow;
        var customer = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        var refreshedHash = NewHash();
        var orphanHash = NewHash();
        var taughtHash = NewHash();
        var total = BankConnectionTerminator.BatchSize + 2;
        Guid account9;
        Guid teacherId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            account9 = (await db.BankAccounts.SingleAsync(a => a.LicenseId == lic && a.ObifinAccountId == 9)).Id;
            BankTransaction Add(long obifinId, long account, string? hash, DateTimeOffset at, Guid? decidedFor,
                DateTimeOffset? confirmed, Guid? payment = null)
            {
                var tx = new BankTransaction { Id = Guid.NewGuid(), LicenseId = lic, ObifinId = obifinId, ObifinAccountId = account,
                    BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 10m, Currency = "TL",
                    OccurredAt = at, FetchedAt = at, CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null };
                db.BankTransactions.Add(tx);
                db.PaymentMatches.Add(new PaymentMatch { Id = Guid.NewGuid(), LicenseId = lic, BankTransactionId = tx.Id,
                    Status = decidedFor is null ? PaymentMatchStatus.NoProposal : PaymentMatchStatus.ManualOnly,
                    ActualWpfCustomerId = decidedFor, DecidedAt = decidedFor is null ? null : at, IbanConfirmedAt = confirmed,
                    PaymentId = payment, CreatedAt = at, UpdatedAt = at });
                return tx;
            }
            // Hesap 9: iki partiyi dolduran hareketler; biri dekonta bağlı, biri bağ öğretmiş, ikisi başka bağları tazelemiş.
            for (var i = 0; i < total - 4; i++) Add(10_000 + i, 9, null, now, null, null);
            Add(20_001, 9, null, now, customer, null, paymentId);
            var taught = Add(20_002, 9, taughtHash, now.AddDays(-4), customer, now.AddDays(-4));
            Add(20_003, 9, refreshedHash, now.AddDays(-5), customer, now.AddDays(-5));
            Add(20_004, 9, orphanHash, now.AddDays(-3), customer, now.AddDays(-3));
            // Hesap 6: refreshedHash bağını 20 gün önce öğreten havale (kalan doğrulama).
            var teacher = Add(30_001, 6, refreshedHash, now.AddDays(-20), customer, now.AddDays(-20));
            teacherId = teacher.Id;
            db.CustomerIbanMemories.AddRange(
                new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = customer, IbanHash = refreshedHash,
                    IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.ManualMatch, SourceBankTransactionId = teacher.Id,
                    CreatedAt = now.AddDays(-20), LastConfirmedAt = now.AddDays(-5) },
                new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = customer, IbanHash = orphanHash,
                    IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.ManualMatch, SourceBankTransactionId = Guid.NewGuid(),
                    CreatedAt = now.AddDays(-200), LastConfirmedAt = now.AddDays(-3) },
                new CustomerIbanMemory { Id = Guid.NewGuid(), LicenseId = lic, WpfCustomerId = customer, IbanHash = taughtHash,
                    IbanMasked = "TR12…345", LearnedFrom = IbanMemorySource.HumanApproval, SourceBankTransactionId = taught.Id,
                    CreatedAt = now.AddDays(-4), LastConfirmedAt = now.AddDays(-4) });
            // S4 planı Görev 12 (Karar 16) sorgu çevirisi: hareketi ve bağı kalmayan iki özetin durumu silinir; refreshedHash'in
            // hesap 6'da hareketi (ve bağı) kalır, son havalesi oraya geri çekilir, bayrakları kalır.
            db.BankIbanStates.AddRange(
                new BankIbanState { Id = Guid.NewGuid(), LicenseId = lic, IbanHash = refreshedHash, Disputed = true, Shared = true,
                    LastTransferAt = now.AddDays(-5), UpdatedAt = now },
                new BankIbanState { Id = Guid.NewGuid(), LicenseId = lic, IbanHash = orphanHash, LastTransferAt = now.AddDays(-3),
                    UpdatedAt = now },
                new BankIbanState { Id = Guid.NewGuid(), LicenseId = lic, IbanHash = taughtHash, Disputed = true,
                    LastTransferAt = now.AddDays(-4), UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        BankAccountRejectionResult r;
        using (var scope = _factory.Services.CreateScope())
            r = await scope.ServiceProvider.GetRequiredService<BankConnectionTerminator>()
                .RejectAccountAsync(account9, "yonetici-1", CancellationToken.None);

        (r.Transactions, r.Matches, r.Memories, r.GapsReopened).Should().Be((total, total, 2, 1));
        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await vdb.BankTransactions.CountAsync(t => t.LicenseId == lic && t.ObifinAccountId == 9)).Should().Be(0);
        (await vdb.BankTransactions.CountAsync(t => t.LicenseId == lic && t.ObifinAccountId == 6)).Should().Be(2);
        (await vdb.BankTransactions.AnyAsync(t => t.Id == teacherId)).Should().BeTrue();
        var memories = await vdb.CustomerIbanMemories.AsNoTracking().Where(m => m.LicenseId == lic && m.WpfCustomerId == customer)
            .ToListAsync();
        memories.Should().ContainSingle("öğrettiği bağ ve kalan doğrulaması olmayan bağ silindi")
            .Which.IbanHash.Should().Be(refreshedHash);
        memories[0].LastConfirmedAt!.Value.Should().BeCloseTo(now.AddDays(-20), TimeSpan.FromMilliseconds(1),
            "başlangıç kalan doğrulamaya (hesap 6'nın öğreten havalesi) döner");
        var gap = await vdb.PaymentMatchGaps.AsNoTracking().SingleAsync(g => g.PaymentId == paymentId);
        (gap.Reason, gap.ResolvedAt).Should().Be((PaymentMatchGapReason.UnlinkedByAdmin, (DateTimeOffset?)null));
        var records = await vdb.DataDestructionRecords.AsNoTracking().Where(x => x.LicenseId == lic).ToListAsync();
        records.Should().OnlyContain(x => x.Trigger == DataDestruction.Triggers.AccountRejected && x.Actor == "yonetici-1");
        records.Where(x => x.Target == "BankTransactions").Sum(x => x.RowCount).Should().Be(total);
        records.Should().ContainSingle(x => x.Target == "CustomerIbanMemories" && x.Criterion.Contains("kalan doğrulama yok"));
        (await vdb.BankAccounts.AsNoTracking().SingleAsync(a => a.Id == account9)).ApprovedAt.Should().BeNull();
        r.IbanStates.Should().Be(2);
        var state = await vdb.BankIbanStates.AsNoTracking().SingleAsync(s => s.LicenseId == lic);
        (state.IbanHash, state.Disputed, state.Shared).Should().Be((refreshedHash, true, true));
        state.LastTransferAt.Should().BeCloseTo(now.AddDays(-20), TimeSpan.FromMilliseconds(1),
            "son havale kalan hareketin (hesap 6'nın öğreten havalesi) tarihine geri çekilir");
        records.Where(x => x.Target == BankSubjectScrub.IbanStateTarget).Sum(x => x.RowCount).Should().Be(2);
    }

    // ---- Karar kilidi (S4 planı Görev 2, Karar 4): durdurma, "Kaldır ve sil" ve hesap reddinin ilk adımı özel kilitle ----

    [Fact]
    public async Task Durdurma_ucustaki_Evet_bitmeden_commit_etmez_sonraki_Evet_reddedilir()
    {
        // "Evet" (açık işlem, paylaşımlı karar kilidi) banka satırını kaydetti, commit'ten önce bekletiliyor. Durdurmanın özel kilit
        // isteği uygulama kilidinde bekler; "Evet" commit eder, sonra durdurma (seri sıra: önce "Evet"). Sonraki "Evet"i kilitten
        // önceki HumanGateAsync durdurulmuş bağlantıda reddeder. Kilitsiz durdurma beklemeden commit ederdi (son iddia).
        await RcsiShouldBeOnAsync();
        var s = await SeedDecisionAsync();
        var now = DateTimeOffset.UtcNow;
        var first = Incoming(s.LicenseId, 450m, now.AddHours(-1), "HAVALE ornek_musteri34", NewHash());
        var second = Incoming(s.LicenseId, 300m, now.AddHours(-1), "HAVALE ornek_musteri34", NewHash());
        await using (var db = NewDb(interceptor: null))
        {
            db.BankTransactions.AddRange(first, second);
            db.PaymentMatches.AddRange(Awaiting(s.LicenseId, first, s.CustomerId), Awaiting(s.LicenseId, second, s.CustomerId));
            await db.SaveChangesAsync();
        }
        var hold = new HoldBeforeCommit();
        var confirm = Task.Run(async () =>
        {
            await using var confirming = NewDb(hold);
            return await ConfirmAsync(confirming, s, first.Id);
        });
        await using var stopDb = NewDb(interceptor: null);
        Task? stop = null;
        bool waited;
        try
        {
            // "Evet" kaydetti ve commit'ten önce bekliyor; düştüyse istisnası burada görünür.
            if (await Task.WhenAny(hold.Held, confirm).WaitAsync(WaitLimit) == confirm) await confirm;
            await hold.Held.WaitAsync(WaitLimit);
            stop = Task.Run(() => Terminator(stopDb).StopAsync(s.LicenseId, CancellationToken.None));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        }
        finally
        {
            hold.Release();
        }
        var reply = await confirm.WaitAsync(WaitLimit);
        await stop!.WaitAsync(WaitLimit);

        reply.Kind.Should().Be(BankDecisionReplyKind.Ok, "uçuştaki Evet kararını commit etti");
        await using (var verify = NewDb(interceptor: null))
        {
            (await verify.Payments.AsNoTracking().CountAsync(p => p.BankTransactionId == first.Id && p.Source == PaymentSource.Bank))
                .Should().Be(1, "seri sıra: önce Evet");
            var conn = await verify.ObifinConnections.AsNoTracking().SingleAsync(c => c.LicenseId == s.LicenseId);
            (conn.Status, conn.DisabledByAdmin).Should().Be((ObifinConnectionStatus.Disabled, true), "durdurma da commit etti");
        }
        await using (var next = NewDb(interceptor: null))
            (await ConfirmAsync(next, s, second.Id)).Kind.Should().Be(BankDecisionReplyKind.MatchingStopped,
                "sonraki Evet durdurulmuş bağlantıda reddedilir (K-6)");
        await using (var verify = NewDb(interceptor: null))
            (await verify.Payments.AsNoTracking().CountAsync(p => p.BankTransactionId == second.Id)).Should().Be(0);
        waited.Should().BeTrue("durdurmanın özel kilit isteği uçuştaki Evet'in paylaşımlı kilidinde bekledi");
    }

    [Fact]
    public async Task Kaldir_ve_sil_ucustaki_degerlendirmeyi_bekler_sonra_satirlari_siler()
    {
        // Değerlendirme yeni satırı ve olayı kaydetti, commit'ten önce bekletiliyor (RCSI'da düz okuma onu görmez). "Kaldır ve sil"in
        // durdurma adımı özel kilitte bekler; değerlendirme commit edince durdurma commit eder ve partiler satırı görüp imha kaydına
        // sayar. Kilitsiz silme satırı görmeden hareketi silmeye kalkar: kaskad satırı jetonsuz ve kayıtsız silerdi.
        await RcsiShouldBeOnAsync();
        var s = await SeedDecisionAsync();
        var tx = Incoming(s.LicenseId, 450m, DateTimeOffset.UtcNow.AddHours(-1), "HAVALE ornek_musteri34", hash: null);
        await using (var db = NewDb(interceptor: null))
        {
            db.BankTransactions.Add(tx);
            await db.SaveChangesAsync();
        }
        var hold = new HoldBeforeCommit();
        var evaluation = Task.Run(async () =>
        {
            await using var evaluator = NewDb(hold);
            return await BankServiceGraph.Build(evaluator, _bank).Decisions
                .EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);
        });
        await using var removeDb = NewDb(interceptor: null);
        Task<BankRemovalResult>? remove = null;
        bool waited;
        try
        {
            if (await Task.WhenAny(hold.Held, evaluation).WaitAsync(WaitLimit) == evaluation) await evaluation;
            await hold.Held.WaitAsync(WaitLimit);
            remove = Task.Run(() => Terminator(removeDb).RemoveAndDeleteAsync(s.LicenseId, DataDestruction.Triggers.AdminRemove,
                "yonetici-1", CancellationToken.None));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        }
        finally
        {
            hold.Release();
        }
        var outcome = await evaluation.WaitAsync(WaitLimit);
        var r = await remove!.WaitAsync(WaitLimit);

        outcome.Should().NotBe(BankEvaluationOutcome.GaveUp, "değerlendirme kararını commit etti");
        (r.Transactions, r.Matches).Should().Be((1, 1), "silme değerlendirmenin satırını gördü");
        await using var verify = NewDb(interceptor: null);
        (await verify.PaymentMatches.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0);
        (await verify.BankTransactions.AsNoTracking().CountAsync(t => t.LicenseId == s.LicenseId)).Should().Be(0);
        (await verify.DataDestructionRecords.AsNoTracking()
                .Where(x => x.LicenseId == s.LicenseId && x.Target == "PaymentMatches").SumAsync(x => x.RowCount))
            .Should().Be(1, "imha kaydı değerlendirmenin satırını sayar");
        waited.Should().BeTrue("Kaldır ve sil'in durdurma adımı uçuştaki değerlendirmenin paylaşımlı kilidinde bekledi");
    }

    [Fact]
    public async Task Hesap_reddi_ucustaki_Evet_bitince_onayi_kaldirir_sonraki_Evet_reddedilir()
    {
        // Reddedilen hesabın iki hareketi. Birincisinin "Evet"i uçuşta (commit'ten önce bekletiliyor); reddin onay kaldırma adımı özel
        // kilitte bekler. "Evet" commit eder, onay kaldırılır; ikinci harekete "Evet" onay kaldırma commit edildikten sonra, ilk silme
        // partisinden önce (AfterApprovalRevokedForTest) verilir ve kilit altı kapıda 409 matching-stopped alır (Görev 1 kapısı).
        await RcsiShouldBeOnAsync();
        var s = await SeedDecisionAsync();
        var now = DateTimeOffset.UtcNow;
        var first = Incoming(s.LicenseId, 450m, now.AddHours(-1), "HAVALE ornek_musteri34", NewHash());
        var second = Incoming(s.LicenseId, 300m, now.AddHours(-1), "HAVALE ornek_musteri34", NewHash());
        var accountId = Guid.NewGuid();
        await using (var db = NewDb(interceptor: null))
        {
            db.BankAccounts.Add(new BankAccount
            {
                Id = accountId, LicenseId = s.LicenseId, ObifinAccountId = first.ObifinAccountId, BankaKodu = "qnb",
                IbanMasked = "TR..", Currency = "TL", Active = true, RefreshedAt = now, ApprovedAt = now.AddDays(-10),
                ApprovedBy = "test",
            });
            db.BankTransactions.AddRange(first, second);
            db.PaymentMatches.AddRange(Awaiting(s.LicenseId, first, s.CustomerId), Awaiting(s.LicenseId, second, s.CustomerId));
            await db.SaveChangesAsync();
        }
        var hold = new HoldBeforeCommit();
        var confirm = Task.Run(async () =>
        {
            await using var confirming = NewDb(hold);
            return await ConfirmAsync(confirming, s, first.Id);
        });
        await using var rejectDb = NewDb(interceptor: null);
        var terminator = Terminator(rejectDb);
        BankDecisionReply? afterRevoke = null;
        terminator.AfterApprovalRevokedForTest = async _ =>
        {
            await using var next = NewDb(interceptor: null);
            afterRevoke = await ConfirmAsync(next, s, second.Id);
        };
        Task<BankAccountRejectionResult>? reject = null;
        bool waited;
        try
        {
            if (await Task.WhenAny(hold.Held, confirm).WaitAsync(WaitLimit) == confirm) await confirm;
            await hold.Held.WaitAsync(WaitLimit);
            reject = Task.Run(() => terminator.RejectAccountAsync(accountId, "yonetici-1", CancellationToken.None));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        }
        finally
        {
            hold.Release();
        }
        var reply = await confirm.WaitAsync(WaitLimit);
        var r = await reject!.WaitAsync(WaitLimit);

        reply.Kind.Should().Be(BankDecisionReplyKind.Ok, "uçuştaki Evet kararını commit etti");
        afterRevoke.Should().NotBeNull("kanca onay kaldırıldıktan sonra çağrıldı");
        afterRevoke!.Kind.Should().Be(BankDecisionReplyKind.MatchingStopped, "kilit altı kapı onayı kaldırılmış hesabı görür (K-6)");
        r.Transactions.Should().Be(2, "reddedilen hesabın iki hareketi silindi");
        await using var verify = NewDb(interceptor: null);
        (await verify.BankAccounts.AsNoTracking().SingleAsync(a => a.Id == accountId)).ApprovedAt.Should().BeNull();
        (await verify.Payments.AsNoTracking().CountAsync(p => p.BankTransactionId == second.Id)).Should().Be(0,
            "ikinci harekete banka satırı yazılmadı");
        waited.Should().BeTrue("hesap reddinin özel kilit isteği uçuştaki Evet'in paylaşımlı kilidinde bekledi");
    }

    [Fact]
    public async Task Hesap_reddinden_sonra_dekont_onayi_reddedilen_hesabin_sorusunu_kapatmaz()
    {
        // Kontrolcü kararı 32: reddedilen hesabın hareketinde müşteriye önerili açık soru ve aynı tutarda, pencere içinde, o müşterinin
        // bekleyen dekontu. Dekont, onay kaldırma commit edildikten sonra, ilk silme partisinden önce (AfterApprovalRevokedForTest)
        // onaylanır. Dekont onaylanır ama soru kapanmaz: onayı kaldırılmış hesabın hareketine ClosedByReceipt, HumanApproval IBAN bağı
        // ve ReceiptClosed olayı yazılmaz (K-6; onay bağdaştırmasının aday seçimi ve kilit altı kapıyla aynı kural, kontrolcü kararı
        // 24). Eski kodda soru dekontla kapanıyordu.
        var s = await SeedDecisionAsync();
        var now = DateTimeOffset.UtcNow;
        var hash = NewHash();
        var tx = Incoming(s.LicenseId, 450m, now.AddHours(-2), "EFT GELEN", hash);
        var accountId = Guid.NewGuid();
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ShopperId = s.ShopperId, WpfCustomerId = s.CustomerId,
            PayerName = "DEKONT GONDEREN", Amount = 450m, PaidAt = now.AddHours(-1), ReferansNo = $"r-{Guid.NewGuid():N}",
            Status = PaymentStatus.Pending, CreatedAt = now, UpdatedAt = now,
        };
        await using (var db = NewDb(interceptor: null))
        {
            db.BankAccounts.Add(new BankAccount
            {
                Id = accountId, LicenseId = s.LicenseId, ObifinAccountId = tx.ObifinAccountId, BankaKodu = "qnb",
                IbanMasked = "TR..", Currency = "TL", Active = true, RefreshedAt = now, ApprovedAt = now.AddDays(-10),
                ApprovedBy = "test",
            });
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(Awaiting(s.LicenseId, tx, s.CustomerId));
            db.Payments.Add(receipt);
            await db.SaveChangesAsync();
        }
        await using var rejectDb = NewDb(interceptor: null);
        var terminator = Terminator(rejectDb);
        ReceiptApprovalResult? approval = null;
        PaymentMatch? questionAfterApproval = null;
        terminator.AfterApprovalRevokedForTest = async _ =>
        {
            await using (var approving = NewDb(interceptor: null))
                approval = await BankServiceGraph.Build(approving, _bank).Decisions.ApproveReceiptAsync(receipt.Id, s.OwnerId,
                    choice: null, new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.ReceiptApproval),
                    CancellationToken.None);
            // Silme partileri satırı birazdan siler: sorunun hâli onaydan hemen sonra okunur.
            await using var read = NewDb(interceptor: null);
            questionAfterApproval = await read.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == tx.Id);
        };

        await terminator.RejectAccountAsync(accountId, "yonetici-1", CancellationToken.None);

        approval.Should().NotBeNull("kanca onay kaldırıldıktan sonra çağrıldı");
        approval!.Outcome.Should().Be(PaymentDecisionOutcome.Decided, "dekont onaylanır");
        (questionAfterApproval!.Decision, questionAfterApproval.PaymentId, questionAfterApproval.ActualWpfCustomerId)
            .Should().Be((PaymentMatchDecision.Awaiting, (Guid?)null, (Guid?)null),
                "onayı kaldırılmış hesabın sorusu dekontla kapanmaz");
        await using var verify = NewDb(interceptor: null);
        (await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == receipt.Id)).Status.Should().Be(PaymentStatus.Approved);
        (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0,
            "HumanApproval IBAN bağı yok");
        (await verify.BankDecisionEvents.AsNoTracking().CountAsync(e => e.LicenseId == s.LicenseId
            && e.Action == BankDecisionActions.ReceiptClosed)).Should().Be(0, "ReceiptClosed olayı yok");
    }

    [Fact]
    public async Task Kilit_alinamazsa_durdurma_hicbir_sey_yazmaz_iletisi_BusyMessage()
    {
        var s = await SeedDecisionAsync();
        await using var holder = NewDb(interceptor: null);
        await using var held = await holder.Database.BeginTransactionAsync();
        await BankDecisionAppLock.AcquireSharedAsync(holder, s.LicenseId, CancellationToken.None);

        await using (var db = NewDb(interceptor: null))
        {
            var terminator = Terminator(db);
            terminator.DecisionLockTimeout = TimeSpan.FromSeconds(1);
            var act = () => terminator.StopAsync(s.LicenseId, CancellationToken.None);
            await act.Should().ThrowAsync<ObifinValidationException>().WithMessage(BankDecisionExclusiveLock.BusyMessage);
            db.ChangeTracker.HasChanges().Should().BeFalse("düşen durdurma kapsamın sonraki bir kaydında tamamlanmaz");
        }
        await held.RollbackAsync();

        await using var verify = NewDb(interceptor: null);
        var conn = await verify.ObifinConnections.AsNoTracking().SingleAsync(c => c.LicenseId == s.LicenseId);
        (conn.Status, conn.DisabledByAdmin, conn.DisabledAt).Should().Be((ObifinConnectionStatus.Verified, false,
            (DateTimeOffset?)null), "hiçbir şey yazılmadı");
    }

    [Fact]
    public async Task Durdurma_kilit_bekleyen_bagdastirmayi_yazdirmaz()
    {
        // Durdurma özel kilidi tutar ve commit'ten önce bekletilir. Onaylı dekontun gecikmeli bağdaştırması kilitten önceki kapıyı
        // (RCSI'da bağlantı henüz açık) geçer, paylaşımlı kilitte bekler; durdurma commit edince özel kilit + kilitten sonraki okuma
        // (PlanApprovalAsync'in MatchingStateAsync'i) durdurmayı görür ve hiçbir şey yazılmaz. Kilitsiz durdurma işlem açmaz,
        // bekletilecek commit'i olmaz.
        await RcsiShouldBeOnAsync();
        var s = await SeedDecisionAsync();
        var now = DateTimeOffset.UtcNow;
        var hash = NewHash();
        var tx = Incoming(s.LicenseId, 450m, now.AddHours(-2), "HAVALE ornek_musteri34", hash);
        var lastTransfer = now.AddDays(-10);
        var receipt = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ShopperId = s.ShopperId, WpfCustomerId = s.CustomerId,
            PayerName = "DEKONT GONDEREN", Amount = 450m, PaidAt = tx.OccurredAt.AddMinutes(10), ReferansNo = $"r-{Guid.NewGuid():N}",
            Status = PaymentStatus.Approved, ApprovedAt = now, CreatedAt = now, UpdatedAt = now,
        };
        await using (var db = NewDb(interceptor: null))
        {
            db.BankTransactions.Add(tx);
            db.Payments.Add(receipt);
            db.BankIbanStates.Add(new BankIbanState
            {
                Id = Guid.NewGuid(), LicenseId = s.LicenseId, IbanHash = hash, LastTransferAt = lastTransfer, UpdatedAt = lastTransfer,
            });
            await db.SaveChangesAsync();
        }
        var hold = new HoldBeforeCommit();
        await using var stopDb = NewDb(hold);
        var stop = Task.Run(() => Terminator(stopDb).StopAsync(s.LicenseId, CancellationToken.None));
        Task<bool>? reconcile = null;
        bool waited;
        try
        {
            // Durdurma kaydetti ve commit'ten önce bekliyor; bekletilecek commit'i yoksa (kilitsiz durdurma) burada düşer.
            if (await Task.WhenAny(hold.Held, stop).WaitAsync(WaitLimit) == stop) await stop;
            await hold.Held.WaitAsync(WaitLimit);
            reconcile = Task.Run(async () =>
            {
                await using var db = NewDb(interceptor: null);
                return await BankServiceGraph.Build(db, _bank).Decisions.ReconcileReceiptAsync(receipt.Id, CancellationToken.None);
            });
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connStr, WaitLimit, CancellationToken.None);
        }
        finally
        {
            hold.Release();
        }
        await stop.WaitAsync(WaitLimit);
        var written = await reconcile!.WaitAsync(WaitLimit);

        written.Should().BeFalse(
            "özel kilit + kilitten sonraki okuma (PlanApprovalAsync'in MatchingStateAsync'i) durdurmayı görür: dal yazmaz");
        await using var verify = NewDb(interceptor: null);
        (await verify.PaymentMatches.AsNoTracking().CountAsync(m => m.BankTransactionId == tx.Id)).Should().Be(0,
            "ClosedByReceipt satırı yok");
        (await verify.CustomerIbanMemories.AsNoTracking().CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0,
            "HumanApproval bağı yok");
        (await verify.BankDecisionEvents.AsNoTracking().CountAsync(e => e.LicenseId == s.LicenseId
            && e.Action == BankDecisionActions.Evaluated)).Should().Be(0, "Evaluated yok");
        (await verify.BankIbanStates.AsNoTracking().SingleAsync(x => x.LicenseId == s.LicenseId && x.IbanHash == hash))
            .LastTransferAt.Should().BeCloseTo(lastTransfer, TimeSpan.FromMilliseconds(1), "IBAN durumunun son havalesi ilerlemez");
        (await verify.ObifinConnections.AsNoTracking().SingleAsync(c => c.LicenseId == s.LicenseId)).Status
            .Should().Be(ObifinConnectionStatus.Disabled);
        waited.Should().BeTrue("bağdaştırma durdurmanın özel kilidinde bekledi");
    }

    private sealed record DecisionSeed(Guid LicenseId, Guid OwnerId, Guid CustomerId, Guid ShopperId);

    private LicenseDbContext NewDb(IInterceptor? interceptor)
    {
        var opt = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr);
        if (interceptor is not null) opt.AddInterceptors(interceptor);
        return new LicenseDbContext(opt.Options);
    }

    /// <summary>Terminatör, verilen bağlamla (üretimdeki gibi bağdaştırıcı aynı bağlamı paylaşır). Korunan alanlar çözülmez: Obifin'e
    /// gidilmez.</summary>
    private BankConnectionTerminator Terminator(LicenseDbContext db)
        => new(db, new NullObifinClient(), Protection, BankServiceGraph.Build(db, _bank).Reconciler,
            NullLogger<BankConnectionTerminator>.Instance);

    private Task<BankDecisionReply> ConfirmAsync(LicenseDbContext db, DecisionSeed s, Guid transactionId)
        => BankServiceGraph.Build(db, _bank).Decisions.ConfirmAsync(s.LicenseId, transactionId,
            new BankConfirmInput(s.CustomerId, Revision: 1, RequestId: Guid.NewGuid(), ReceiptPaymentId: null, ReceiptStatus: null,
                Requests: []),
            Owner, s.OwnerId, DataDestruction.AdminActor, CancellationToken.None);

    /// <summary>Önkoşul: kilit testleri satır sürümlü okumaya dayanır (prod'da RCSI açık).</summary>
    private async Task RcsiShouldBeOnAsync()
        => (await ReadCommittedSnapshot.IsOnAsync(_connStr)).Should().BeTrue("önkoşul: veritabanında RCSI açık");

    /// <summary>Lisans (bayrak açık, <c>Since</c> hareketlerden önce), eşleştirmeye açık Obifin bağlantısı (korunan alanlar sahte),
    /// müşteri ve onun shopper bağı (<c>BankDecisionSkeletonRelationalTests</c>'in tohumundan). Kimlik alanları ve telefon üretilir.</summary>
    private async Task<DecisionSeed> SeedDecisionAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new Customer
        {
            Id = Guid.NewGuid(), Email = $"bk-{Guid.NewGuid():N}@example.test", Name = "Yayinci",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = owner.Id, LicenseKey = $"bk-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true,
            BankQuestionsSince = now.AddDays(-3),
        };
        var customer = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, Platform = "youtube", Username = "ornek_musteri34",
            FullName = "Ornek Musteri", UpdatedAt = now,
        };
        var shopper = new Shopper
        {
            Id = Guid.NewGuid(), FullName = "Ornek Musteri", Phone = TestPhone.NewE164(), PasswordHash = $"h-{Guid.NewGuid():N}",
            Address = "-", CreatedAt = now, UpdatedAt = now,
        };
        await using var db = NewDb(interceptor: null);
        db.Customers.Add(owner);
        db.Licenses.Add(license);
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, BaseUrl = "https://example.invalid", UserCode = $"u-{Guid.NewGuid():N}@x",
            PasswordProtected = $"p-{Guid.NewGuid():N}", ApiKeyProtected = $"a-{Guid.NewGuid():N}",
            Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
        });
        db.WpfCustomerProjections.Add(customer);
        db.Shoppers.Add(shopper);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = license.Id, Platform = "youtube",
            Username = "ornek_musteri34", WpfCustomerId = customer.Id, JoinedAt = now,
        });
        await db.SaveChangesAsync();
        return new DecisionSeed(license.Id, owner.Id, customer.Id, shopper.Id);
    }

    private static BankTransaction Incoming(Guid licenseId, decimal amount, DateTimeOffset at, string description, string? hash) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
        BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
        Description = description, TransactionCode = "FT", FetchedAt = at,
        // KVKK Ö-7 kesmesinden sonraki çekim: özet geçerli IBAN'dan.
        CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null,
    };

    /// <summary>Hareketin bekleyen sorusu: öneri verilen müşteri (kullanıcı adı katmanı), revizyon 1.</summary>
    private static PaymentMatch Awaiting(Guid licenseId, BankTransaction tx, Guid customer) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.Proposed,
        ProposedWpfCustomerId = customer, Layer = PaymentMatchLayer.UsernameInDescription,
        Confidence = PaymentMatcher.UsernameConfidence, Evidence = "username=ornekmusteri34",
        MatcherVersion = PaymentMatcher.PersonLevelVersion, Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
        AskReasons = "UsernameOnly", DecidedVia = BankDecisionSurface.Sink, CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
    };

    /// <summary>İşlemi commit'ten hemen önce bir kez bekletir (<c>ObifinConnectionServiceConcurrencyTests</c>'ten): kayıt yapılmış,
    /// işlem (karar kilidi ve satır kilitleri) açık. Bekletilen işlemin oturumu <see cref="Held"/>'dadır; test <see cref="Release"/>
    /// diyene dek commit edilmez.</summary>
    private sealed class HoldBeforeCommit : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource<int> _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Commit'i bekletilen işlemin oturumu (SPID).</summary>
        public Task<int> Held => _held.Task;

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (_held.TrySetResult(((SqlConnection)transaction.Connection!).ServerProcessId)) await _released.Task;
            return result;
        }
    }
}
