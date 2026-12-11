using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Data;

public sealed class BankModelTests
{
    private static LicenseDbContext NewDb()
        => new(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"bank-model-{Guid.NewGuid():N}").Options);

    /// <summary>Tasarım zamanı modeli. Index filtresi ve CHECK kısıtı gibi ilişkisel üst veri
    /// çalışma zamanı modeline (<c>db.Model</c>) taşınmaz; orada okunamaz.</summary>
    private static IModel DesignModel()
    {
        using var db = NewDb();
        return db.GetService<IDesignTimeModel>().Model;
    }

    /// <summary>SQL Server sağlayıcısının tasarım modeli; bağlantı açmaz. "DB varsayılanı olan sütun eklemede üretilir"
    /// kuralı ilişkisel sağlayıcınındır, InMemory modelinde hiç uygulanmaz.</summary>
    private static IModel SqlServerDesignModel()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer("Server=model-okuma;Database=yok").Options);
        return db.GetService<IDesignTimeModel>().Model;
    }

    [Fact]
    public void BankTransaction_lisans_icinde_ObifinId_tekil()
    {
        using var db = NewDb();
        var et = db.Model.FindEntityType(typeof(BankTransaction))!;
        et.GetIndexes().Should().Contain(i => i.IsUnique
            && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "LicenseId", "ObifinId" }),
            "aynı hareket iki kez yazılamaz — imleç geri sarsa bile");
    }

    [Fact]
    public void ObifinConnection_lisans_basina_tek()
    {
        using var db = NewDb();
        var et = db.Model.FindEntityType(typeof(ObifinConnection))!;
        et.GetIndexes().Should().Contain(i => i.IsUnique
            && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "LicenseId" }));
    }

    [Fact]
    public void Ham_iban_alani_yok_yalniz_hash_ve_maske()
    {
        using var db = NewDb();
        var props = db.Model.FindEntityType(typeof(BankTransaction))!.GetProperties().Select(p => p.Name).ToList();
        props.Should().Contain("CounterpartyIbanHash").And.Contain("CounterpartyIbanMasked");
        props.Should().NotContain("CounterpartyIban", "spec §7: IBAN düz saklanmaz");
    }

    [Fact]
    public void PaymentMatch_hareket_basina_tek()
    {
        using var db = NewDb();
        var et = db.Model.FindEntityType(typeof(PaymentMatch))!;
        et.GetIndexes().Should().Contain(i => i.IsUnique
            && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "BankTransactionId" }));
    }

    [Fact]
    public void PaymentMatch_bir_dekont_iki_harekete_baglanamaz()
    {
        var index = DesignModel().FindEntityType(typeof(PaymentMatch))!.GetIndexes()
            .Single(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "PaymentId" }));
        index.IsUnique.Should().BeTrue("bir dekont iki harekete bağlanamaz");
        index.GetFilter().Should().Be("[PaymentId] IS NOT NULL", "kararsız (null) öneriler birbirine çarpmaz");
    }

    [Fact]
    public void PaymentMatch_UpdatedAt_eszamanlilik_jetonu()
    {
        using var db = NewDb();
        db.Model.FindEntityType(typeof(PaymentMatch))!.FindProperty(nameof(PaymentMatch.UpdatedAt))!.IsConcurrencyToken
            .Should().BeTrue("yeniden hesap arada verilen insan kararını sessizce ezmesin (kayıp güncelleme)");
    }

    /// <summary>Jeton DbContext'te merkezî damgalanır: UpdatedAt'e dokunmayan bir yazan (ör. yalnız kanıtı boşaltan
    /// temizlik) da onu ilerletir, eşzamanlı yazanın bayat kaydı düşer. Özgün damga gelecekte: saat ilerlemese bile jeton
    /// özgün + 1 tick olur.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PaymentMatch_UpdatedAt_atamayan_yazan_da_jetonu_ilerletir(bool useAsyncSave)
    {
        var options = new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"bank-model-{Guid.NewGuid():N}").Options;
        var matchId = Guid.NewGuid();
        var originalStamp = DateTimeOffset.UtcNow.AddDays(1);
        await using (var seed = new LicenseDbContext(options))
        {
            var lic = Guid.NewGuid();
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = lic, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
                BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 100m, Currency = "TL",
                OccurredAt = DateTimeOffset.UtcNow, FetchedAt = DateTimeOffset.UtcNow,
            };
            seed.BankTransactions.Add(tx);
            seed.PaymentMatches.Add(new PaymentMatch
            {
                Id = matchId, LicenseId = lic, BankTransactionId = tx.Id, Layer = PaymentMatchLayer.None,
                Status = PaymentMatchStatus.NoProposal, Evidence = "no-signal", CreatedAt = originalStamp, UpdatedAt = originalStamp,
            });
            await seed.SaveChangesAsync();
        }

        await using var stale = new LicenseDbContext(options);
        await using var writer = new LicenseDbContext(options);
        var staleRow = await stale.PaymentMatches.SingleAsync(m => m.Id == matchId);
        var row = await writer.PaymentMatches.SingleAsync(m => m.Id == matchId);

        // Yazan UpdatedAt atamayı unutur.
        row.Evidence = null;
        if (useAsyncSave) await writer.SaveChangesAsync();
        else writer.SaveChanges();

        row.UpdatedAt.Should().Be(originalStamp.AddTicks(1));
        staleRow.ActualWpfCustomerId = Guid.NewGuid(); staleRow.Status = PaymentMatchStatus.ManualOnly;
        Func<Task> staleWrite = async () =>
        {
            if (useAsyncSave) await stale.SaveChangesAsync();
            else stale.SaveChanges();
        };

        await staleWrite.Should().ThrowAsync<DbUpdateConcurrencyException>();
        await using var read = new LicenseDbContext(options);
        var persisted = await read.PaymentMatches.AsNoTracking().SingleAsync(m => m.Id == matchId);
        persisted.Evidence.Should().BeNull();
        persisted.ActualWpfCustomerId.Should().BeNull();
        persisted.Status.Should().Be(PaymentMatchStatus.NoProposal);
        persisted.UpdatedAt.Should().Be(originalStamp.AddTicks(1));
    }

    /// <summary>KVKK purge (<c>AdminCustomersController.Purge</c>) lisansı siler ve gerisini DB
    /// kaskadına bırakır. Lisansa doğrudan bağlı her banka tablosu Cascade FK taşımalı; FK'sız
    /// bir tablo müşteri silindikten sonra IBAN hash'ini ve karşı taraf adını yetim tutardı.</summary>
    [Theory]
    [InlineData(typeof(ObifinConnection))]
    [InlineData(typeof(BankAccount))]
    [InlineData(typeof(BankTransaction))]
    [InlineData(typeof(CustomerIbanMemory))]
    [InlineData(typeof(PaymentMatchGap))]
    [InlineData(typeof(BankDecisionEvent))]
    [InlineData(typeof(BankIbanState))]
    public void Lisansa_dogrudan_bagli_tablo_lisansla_kaskadla_silinir(Type entity)
    {
        using var db = NewDb();
        var fk = db.Model.FindEntityType(entity)!.GetForeignKeys()
            .Should().ContainSingle(f => f.PrincipalEntityType.ClrType == typeof(License),
                "KVKK purge lisansı siler, bağlı satırlar DB kaskadıyla gider").Subject;
        fk.DeleteBehavior.Should().Be(DeleteBehavior.Cascade);
        fk.Properties.Select(p => p.Name).Should().Equal("LicenseId");
    }

    /// <summary>Bu tablolar lisansa ebeveynleri üzerinden kaskadlanır. Birisi "tutarlılık" diye
    /// doğrudan Licenses FK'sı eklerse SQL Server çoklu kaskad yolu (hata 1785) nedeniyle göçü
    /// reddeder — bu test o eklemeyi daha modelde yakalar.</summary>
    [Theory]
    [InlineData(typeof(PaymentMatch), typeof(BankTransaction))]
    [InlineData(typeof(BankConnection), typeof(ObifinConnection))]
    [InlineData(typeof(PaymentExpectationAllocation), typeof(Payment))]
    [InlineData(typeof(PaymentShipmentStep), typeof(Payment))]
    [InlineData(typeof(PaymentShipmentStepOrder), typeof(PaymentShipmentStep))]
    public void Ebeveyn_uzerinden_kaskadlanan_tablonun_lisansa_FKsi_yok_ebeveyn_FKsi_kaskad(Type entity, Type parent)
    {
        using var db = NewDb();
        var fks = db.Model.FindEntityType(entity)!.GetForeignKeys().ToList();
        fks.Should().NotContain(f => f.PrincipalEntityType.ClrType == typeof(License),
            "ikinci bir Licenses yolu SQL Server'da hata 1785 verir");
        // Yalnız ebeveyn FK'sı sabitlenir; ileride eklenecek NoAction bir FK bu kararı bozmaz.
        var fk = fks.Single(f => f.PrincipalEntityType.ClrType == parent);
        fk.DeleteBehavior.Should().Be(DeleteBehavior.Cascade);
    }

    [Theory]
    [InlineData(typeof(BankTransaction), "BankTransactions", nameof(BankTransaction.CounterpartyIbanHash))]
    [InlineData(typeof(BankTransaction), "BankTransactions", nameof(BankTransaction.CounterpartyTaxIdHash))]
    [InlineData(typeof(CustomerIbanMemory), "CustomerIbanMemories", nameof(CustomerIbanMemory.IbanHash))]
    [InlineData(typeof(BankIbanState), "BankIbanStates", nameof(BankIbanState.IbanHash))]
    public void Hash_sutununa_yalniz_64_hex_yazilabilir(Type entity, string table, string column)
    {
        DesignModel().FindEntityType(entity)!.GetCheckConstraints()
            .Should().ContainSingle(c => c.Name == $"CK_{table}_{column}_Hex64")
            .Which.Sql.Should().Be($"LEN([{column}]) = 64 AND [{column}] NOT LIKE '%[^0-9a-f]%'",
                "ham IBAN/VKN hash sütununa yazılamaz");
    }

    [Theory]
    [InlineData(typeof(ObifinConnection), nameof(ObifinConnection.Status))]
    [InlineData(typeof(BankConnection), nameof(BankConnection.Status))]
    [InlineData(typeof(BankTransaction), nameof(BankTransaction.Direction))]
    [InlineData(typeof(PaymentMatch), nameof(PaymentMatch.Layer))]
    [InlineData(typeof(PaymentMatch), nameof(PaymentMatch.Status))]
    [InlineData(typeof(CustomerIbanMemory), nameof(CustomerIbanMemory.LearnedFrom))]
    [InlineData(typeof(PaymentMatchGap), nameof(PaymentMatchGap.Reason))]
    [InlineData(typeof(Payment), nameof(Payment.Source))]
    [InlineData(typeof(Payment), nameof(Payment.ApprovalSource))]
    [InlineData(typeof(PaymentMatch), nameof(PaymentMatch.Decision))]
    [InlineData(typeof(PaymentMatch), nameof(PaymentMatch.DecidedVia))]
    [InlineData(typeof(PaymentMatch), nameof(PaymentMatch.DismissReason))]
    [InlineData(typeof(BankDecisionEvent), nameof(BankDecisionEvent.ActorKind))]
    [InlineData(typeof(BankDecisionEvent), nameof(BankDecisionEvent.Surface))]
    [InlineData(typeof(PaymentExpectationAllocation), nameof(PaymentExpectationAllocation.Kind))]
    [InlineData(typeof(PaymentShipmentStep), nameof(PaymentShipmentStep.State))]
    [InlineData(typeof(PaymentShipmentStep), nameof(PaymentShipmentStep.Reason))]
    [InlineData(typeof(PaymentShipmentStep), nameof(PaymentShipmentStep.Decision))]
    public void Enum_alanlari_string_saklanir(Type entity, string property)
    {
        using var db = NewDb();
        var p = db.Model.FindEntityType(entity)!.FindProperty(property)!;
        // HasConversion<string>() dönüştürücü nesnesi değil yalnız sağlayıcı tipini kaydeder —
        // GetValueConverter() bu yüzden null döner. Saklanan tip doğrudan sağlayıcı tipidir.
        p.GetProviderClrType().Should().Be(typeof(string), "admin SQL'inde Proposed okunur, 0 değil");
    }

    [Theory]
    [InlineData(typeof(BankTransaction), nameof(BankTransaction.CounterpartyIbanHash), 64)]
    [InlineData(typeof(BankTransaction), nameof(BankTransaction.CounterpartyTaxIdHash), 64)]
    [InlineData(typeof(BankTransaction), nameof(BankTransaction.CounterpartyIbanMasked), 40)]
    [InlineData(typeof(BankTransaction), nameof(BankTransaction.Description), 512)]
    [InlineData(typeof(BankAccount), nameof(BankAccount.IbanHash), 64)]
    [InlineData(typeof(BankAccount), nameof(BankAccount.IbanMasked), 40)]
    [InlineData(typeof(CustomerIbanMemory), nameof(CustomerIbanMemory.IbanHash), 64)]
    [InlineData(typeof(CustomerIbanMemory), nameof(CustomerIbanMemory.IbanMasked), 40)]
    [InlineData(typeof(PaymentMatch), nameof(PaymentMatch.AskReasons), 512)]
    [InlineData(typeof(PaymentMatch), nameof(PaymentMatch.DismissNote), 300)]
    [InlineData(typeof(BankDecisionEvent), nameof(BankDecisionEvent.Action), 32)]
    [InlineData(typeof(BankDecisionEvent), nameof(BankDecisionEvent.ReasonCode), 32)]
    [InlineData(typeof(BankDecisionEvent), nameof(BankDecisionEvent.AskReasons), 512)]
    [InlineData(typeof(BankIbanState), nameof(BankIbanState.IbanHash), 64)]
    [InlineData(typeof(PaymentShipmentStep), nameof(PaymentShipmentStep.CustomerKey), 64)]
    public void Hash_maske_ve_aciklama_sutun_uzunluklari(Type entity, string property, int maxLength)
    {
        using var db = NewDb();
        db.Model.FindEntityType(entity)!.FindProperty(property)!.GetMaxLength().Should().Be(maxLength);
    }

    [Theory]
    [InlineData(typeof(Payment), nameof(Payment.Source), PaymentSource.Receipt)]
    [InlineData(typeof(PaymentMatch), nameof(PaymentMatch.Decision), PaymentMatchDecision.None)]
    public void Eski_imajin_vermedigi_enum_sutunu_DB_varsayilaniyla_dolar(Type entity, string property, object expected)
    {
        var p = SqlServerDesignModel().FindEntityType(entity)!.FindProperty(property)!;
        (p.IsNullable, p.ValueGenerated).Should().Be((false, ValueGenerated.Never), "DEFAULT yalnız eski imaj için; yeni kod değeri her INSERT'te yazar");
        // GetDefaultValue() varsayılan hiç verilmemişken de 0. değeri döner; açıkça verildiğini yalnız TryGet söyler.
        p.TryGetDefaultValue(out var value).Should().BeTrue("varsayılansız NOT NULL sütun eski imajın INSERT'ini 515 ile düşürür");
        value.Should().Be(expected);
    }

    [Theory] // Sığmayan ad yazımda 2628 ile düşerdi.
    [InlineData(typeof(Payment), nameof(Payment.Source))]
    [InlineData(typeof(Payment), nameof(Payment.ApprovalSource))]
    [InlineData(typeof(PaymentMatch), nameof(PaymentMatch.Decision))]
    [InlineData(typeof(PaymentMatch), nameof(PaymentMatch.DecidedVia))]
    [InlineData(typeof(PaymentMatch), nameof(PaymentMatch.DismissReason))]
    [InlineData(typeof(CustomerIbanMemory), nameof(CustomerIbanMemory.LearnedFrom))]
    [InlineData(typeof(BankDecisionEvent), nameof(BankDecisionEvent.ActorKind))]
    [InlineData(typeof(BankDecisionEvent), nameof(BankDecisionEvent.Surface))]
    [InlineData(typeof(PaymentExpectationAllocation), nameof(PaymentExpectationAllocation.Kind))]
    [InlineData(typeof(PaymentShipmentStep), nameof(PaymentShipmentStep.State))]
    [InlineData(typeof(PaymentShipmentStep), nameof(PaymentShipmentStep.Reason))]
    [InlineData(typeof(PaymentShipmentStep), nameof(PaymentShipmentStep.Decision))]
    public void Enum_adlari_sutuna_sigar(Type entity, string property)
    {
        var p = DesignModel().FindEntityType(entity)!.FindProperty(property)!;
        Enum.GetNames(Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType).Max(n => n.Length).Should().BeLessThanOrEqualTo(p.GetMaxLength()!.Value);
    }

    [Theory]
    [InlineData(nameof(Payment.WpfCustomerId))]
    [InlineData(nameof(Payment.ApprovedByOperatorId))]
    [InlineData(nameof(Payment.BankTransactionId))]
    public void Odemenin_banka_baglari_bos_olabilir_ve_FKsizdir(string property)
    {
        var p = DesignModel().FindEntityType(typeof(Payment))!.FindProperty(property)!;
        p.IsNullable.Should().BeTrue();
        p.IsForeignKey().Should().BeFalse("hareket 180. günde silinir; NoAction FK silmeyi 547 ile düşürür (§2.3)");
    }

    [Fact]
    public void Odemenin_musteri_ve_hareket_indeksleri_filtreli()
    {
        var ix = DesignModel().FindEntityType(typeof(Payment))!.GetIndexes().ToList();
        var customer = ix.Single(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "LicenseId", "WpfCustomerId" }));
        (customer.IsUnique, customer.GetFilter()).Should().Be((false, "[WpfCustomerId] IS NOT NULL"), "bir müşterinin çok dekontu olur");
        var transaction = ix.Single(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "LicenseId", "BankTransactionId" }));
        (transaction.IsUnique, transaction.GetFilter()).Should().Be((false, "[BankTransactionId] IS NOT NULL"),
            "geri alınan Rejected satır aynı hareketi taşır; tekil olsaydı yeniden onay 2601 alırdı");
    }

    [Fact]
    public void Havaleler_lisans_icinde_karar_durumuyla_aranir() =>
        DesignModel().FindEntityType(typeof(PaymentMatch))!.GetIndexes().Should().Contain(i =>
            !i.IsUnique && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "LicenseId", "Decision" }));

    [Fact]
    public void Lisansin_banka_bayraklari_kapali_dogar()
    {
        var l = new License();
        (l.BankQuestionsEnabled, l.BankAutoApproveEnabled, l.BankQuestionsSince).Should().Be((false, false, (DateTimeOffset?)null));
    }

    /// <summary>Bir IBAN birden çok kişiye bağlanabilir (spec 2026-10-10 §2.5): tekil olan yalnız (lisans, özet, müşteri). Dar
    /// (LicenseId, IbanHash) tekili S3b göçüyle (<c>BankSharedIbanS3b</c>) düştü.</summary>
    [Fact]
    public void CustomerIbanMemory_tekil_yalniz_lisans_ozet_musteri() =>
        DesignModel().FindEntityType(typeof(CustomerIbanMemory))!.GetIndexes().Where(i => i.IsUnique)
            .Select(i => string.Join(",", i.Properties.Select(p => p.Name)))
            .Should().ContainSingle().Which.Should().Be("LicenseId,IbanHash,WpfCustomerId");

    [Fact]
    public void Karar_olayinin_tek_FKsi_lisans_ve_RequestId_tekil_degil()
    {
        var et = DesignModel().FindEntityType(typeof(BankDecisionEvent))!;
        et.GetForeignKeys().Should().ContainSingle().Which.PrincipalEntityType.ClrType.Should().Be(typeof(License));
        var request = et.GetIndexes().Single(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "LicenseId", "RequestId" }));
        (request.IsUnique, request.GetFilter()).Should().Be((false, "[RequestId] IS NOT NULL"));
    }

    [Fact]
    public void Karar_olayinin_indeksleri_dolu_baglari_arar() =>
        DesignModel().FindEntityType(typeof(BankDecisionEvent))!.GetIndexes()
            .Select(i => $"{string.Join(",", i.Properties.Select(p => p.Name))} {i.GetFilter()}".TrimEnd())
            .Should().BeEquivalentTo("LicenseId,CreatedAt", "LicenseId,TxId [TxId] IS NOT NULL", "PaymentId [PaymentId] IS NOT NULL",
                "RelatedPaymentId [RelatedPaymentId] IS NOT NULL", "LicenseId,RequestId [RequestId] IS NOT NULL");

    [Fact]
    public void IbanState_lisans_icinde_tekil_UpdatedAt_jeton()
    {
        var et = DesignModel().FindEntityType(typeof(BankIbanState))!;
        et.GetIndexes().Should().Contain(i => i.IsUnique && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "LicenseId", "IbanHash" }));
        et.FindProperty(nameof(BankIbanState.UpdatedAt))!.IsConcurrencyToken.Should().BeTrue();
        et.GetIndexes().Should().Contain(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "LastTransferAt" }),
            "12 ay saklaması lisanstan bağımsız, son havaleye göre arar");
    }

    /// <summary><see cref="PaymentMatch_UpdatedAt_atamayan_yazan_da_jetonu_ilerletir"/> ile aynı kural: "Evet" ile "Hayır"
    /// aynı satırda yarışır, UpdatedAt'i atamayı unutan yazan da jetonu ilerletir.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IbanState_UpdatedAt_atamayan_yazan_da_jetonu_ilerletir(bool useAsyncSave)
    {
        var options = new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"bank-model-{Guid.NewGuid():N}").Options;
        var stateId = Guid.NewGuid();
        var originalStamp = DateTimeOffset.UtcNow.AddDays(1);
        await using (var seed = new LicenseDbContext(options))
        {
            seed.BankIbanStates.Add(new BankIbanState
            {
                Id = stateId, LicenseId = Guid.NewGuid(), IbanHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
                LastTransferAt = DateTimeOffset.UtcNow, UpdatedAt = originalStamp,
            });
            await seed.SaveChangesAsync();
        }

        await using var stale = new LicenseDbContext(options);
        await using var writer = new LicenseDbContext(options);
        var staleRow = await stale.BankIbanStates.SingleAsync(s => s.Id == stateId);
        var row = await writer.BankIbanStates.SingleAsync(s => s.Id == stateId);

        // Yazan UpdatedAt atamayı unutur.
        row.Disputed = true;
        if (useAsyncSave) await writer.SaveChangesAsync();
        else writer.SaveChanges();

        row.UpdatedAt.Should().Be(originalStamp.AddTicks(1));
        staleRow.Shared = true;
        Func<Task> staleWrite = async () =>
        {
            if (useAsyncSave) await stale.SaveChangesAsync();
            else stale.SaveChanges();
        };

        await staleWrite.Should().ThrowAsync<DbUpdateConcurrencyException>();
        await using var read = new LicenseDbContext(options);
        var persisted = await read.BankIbanStates.AsNoTracking().SingleAsync(s => s.Id == stateId);
        (persisted.Disputed, persisted.Shared, persisted.UpdatedAt).Should().Be((true, false, originalStamp.AddTicks(1)));
    }

    [Fact]
    public void Tahsis_tek_FKsi_odemeye_bos_olabilir_kaskad_ve_turle_tutarli()
    {
        var et = DesignModel().FindEntityType(typeof(PaymentExpectationAllocation))!;
        var fk = et.GetForeignKeys().Should().ContainSingle().Subject;
        (fk.PrincipalEntityType.ClrType, fk.DeleteBehavior, fk.IsRequired).Should().Be((typeof(Payment), DeleteBehavior.Cascade, false));
        et.GetCheckConstraints().Should().ContainSingle(c => c.Name == "CK_PaymentExpectationAllocations_Kind_Payment").Which.Sql.Should().Be(
            "([Kind] = N'Payment' AND [PaymentId] IS NOT NULL) OR ([Kind] <> N'Payment' AND [PaymentId] IS NULL)");
        et.GetIndexes().Should().Contain(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "LicenseId", "ExpectationId" }));
    }

    /// <summary>Geri alma jetonu (S3b planı Karar 17, 20): aynı tahsisi geri alan iki yol satırda çarpışır; özgün değer boştur,
    /// kazanan doldurur. Başka alan jeton değildir.</summary>
    [Fact]
    public void Tahsisin_geri_alma_ani_eszamanlilik_jetonu() =>
        DesignModel().FindEntityType(typeof(PaymentExpectationAllocation))!.GetProperties().Where(p => p.IsConcurrencyToken)
            .Select(p => p.Name).Should().ContainSingle().Which.Should().Be(nameof(PaymentExpectationAllocation.ReversedAt));

    [Fact]
    public void Kargo_adimi_odeme_musteri_basina_tek_acik_kapanan_ve_cozulen_engellemez()
    {
        var et = DesignModel().FindEntityType(typeof(PaymentShipmentStep))!;
        et.GetForeignKeys().Should().ContainSingle("LicenseId, ProposedShipmentId, LastRequestId FK'sız");
        var open = et.GetIndexes().Single(i => i.GetDatabaseName() == "UX_PaymentShipmentSteps_Open");
        (open.IsUnique, open.GetFilter()).Should().Be((true, "[State] <> N'Closed' AND [State] <> N'Reverting'"));
        open.Properties.Select(p => p.Name).Should().Equal("PaymentId", "CustomerKey");
        et.GetIndexes().Should().Contain(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "PaymentId" }),
            "filtreli bileşik indeks EF'in FK indeksini bastırır; kaskad ve geri alma PaymentId ile arar");
        var due = et.GetIndexes().Single(i => i.GetDatabaseName() == "IX_PaymentShipmentSteps_Due");
        due.GetFilter().Should().Be("[State] IN (N'Waiting', N'Reverting')");
        due.Properties.Select(p => p.Name).Should().Equal("NextAttemptAt");
        et.GetIndexes().Should().Contain(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "LicenseId", "State" }));
        et.FindProperty(nameof(PaymentShipmentStep.CustomerKey))!.GetCollation().Should().Be("Latin1_General_100_BIN2");
        et.FindProperty(nameof(PaymentShipmentStep.Version))!.IsConcurrencyToken.Should().BeTrue();
    }

    [Fact]
    public void Adim_siparisi_anahtari_adim_ve_siparis_Orders_FKsi_yok()
    {
        var et = DesignModel().FindEntityType(typeof(PaymentShipmentStepOrder))!;
        et.FindPrimaryKey()!.Properties.Select(p => p.Name).Should().Equal("StepId", "OrderId");
        et.GetForeignKeys().Should().ContainSingle().Which.PrincipalEntityType.ClrType.Should().Be(typeof(PaymentShipmentStep));
        et.GetIndexes().Should().Contain(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "LicenseId", "OrderId" }));
    }

    [Theory]
    [InlineData(typeof(PaymentExpectationAllocation), nameof(PaymentExpectationAllocation.Amount))]
    [InlineData(typeof(PaymentShipmentStepOrder), nameof(PaymentShipmentStepOrder.PriceAtApproval))]
    public void Tahsis_tutari_ve_onay_fiyati_18_2_saklanir(Type entity, string property)
    {
        var p = DesignModel().FindEntityType(entity)!.FindProperty(property)!;
        (p.GetPrecision(), p.GetScale()).Should().Be(((int?)18, (int?)2));
    }

    /// <summary>İstekteki fiyat ve kargo değerleri (S3a; spec §4.6.1-2, §14): değeri <c>begin</c> yazar, boş = S3a öncesi kira,
    /// kirasız kayıt ya da geri alma penceresi; eşik ve ücret istek anında kargo kapalıyken de boş. Geri doldurma yok: S3a öncesi
    /// kayıtta değer bilinemez.</summary>
    [Theory]
    [InlineData(typeof(PaymentRequestRecordOrder), nameof(PaymentRequestRecordOrder.PriceAtRequest))]
    [InlineData(typeof(PaymentRequestRecord), nameof(PaymentRequestRecord.ShippingThresholdAtRequest))]
    [InlineData(typeof(PaymentRequestRecord), nameof(PaymentRequestRecord.ShippingFeeAtRequest))]
    public void Istekteki_fiyat_ve_kargo_tutarlari_bos_olabilir_18_2_saklanir(Type entity, string property)
    {
        var p = SqlServerDesignModel().FindEntityType(entity)!.FindProperty(property)!;
        (p.IsNullable, p.GetPrecision(), p.GetScale()).Should().Be((true, (int?)18, (int?)2));
    }

    /// <summary>Boş <c>RecordId</c>'yi S3d yazar; boş bırakılabilmesi ondan önce gelir, yoksa S3d geri alınınca önceki imaj S3d'nin
    /// yazdığı satırda düşerdi (spec §14).</summary>
    [Fact]
    public void Adim_siparisinin_istek_kaydi_bos_olabilir() =>
        SqlServerDesignModel().FindEntityType(typeof(PaymentShipmentStepOrder))!
            .FindProperty(nameof(PaymentShipmentStepOrder.RecordId))!.IsNullable.Should().BeTrue();

    /// <summary>Kartta aday olup seçilmeyen donmuş satırın işareti (S3d; spec §4.6.2-3, §14): zorunlu bool, yeni satırda false.
    /// Model varsayılanı yok, düz bool (S2a'nın <c>SupportedByIbanMemory</c>'si gibi): NOT NULL DEFAULT 0'ı göçün
    /// <c>AddColumn</c>'u verir, yalnız sütunu bilmeyen (geri alınan) imajın INSERT'i için; yeni kod değeri her INSERT'te
    /// yazar.</summary>
    [Fact]
    public void Adim_siparisinin_Excluded_alani_zorunlu_varsayilani_false()
    {
        var p = SqlServerDesignModel().FindEntityType(typeof(PaymentShipmentStepOrder))!
            .FindProperty(nameof(PaymentShipmentStepOrder.Excluded))!;
        (p.ClrType, p.IsNullable, p.ValueGenerated).Should().Be((typeof(bool), false, ValueGenerated.Never));
        p.TryGetDefaultValue(out _).Should().BeFalse("düz bool: DB varsayılanını model değil göç verir");
        new PaymentShipmentStepOrder().Excluded.Should().BeFalse();
    }

    /// <summary>Besleme bekçisinin kalıcı tekilleştirmesi (S3c; spec §14 "Gözlem"): lisans × neden başına tek satır, nedeni admin
    /// SQL'inde okunur dize; lisansa doğrudan bağlı, KVKK silmesi lisansı silince DB kaskadıyla gider.</summary>
    [Fact]
    public void Bekci_satirinin_anahtari_lisans_ve_neden_lisansa_kaskad()
    {
        var et = SqlServerDesignModel().FindEntityType(typeof(BankFeedAlert))!;
        et.GetTableName().Should().Be("BankFeedAlerts");
        et.FindPrimaryKey()!.Properties.Select(p => p.Name).Should().Equal("LicenseId", "Reason");

        var fk = et.GetForeignKeys().Should().ContainSingle().Subject;
        (fk.PrincipalEntityType.ClrType, fk.DeleteBehavior).Should().Be((typeof(License), DeleteBehavior.Cascade));
        fk.Properties.Select(p => p.Name).Should().Equal("LicenseId");

        var reason = et.FindProperty(nameof(BankFeedAlert.Reason))!;
        (reason.GetProviderClrType(), reason.GetMaxLength()).Should().Be((typeof(string), (int?)16));
        Enum.GetNames<BankFeedAlertReason>().Should().Equal("Stale", "Stuck", "Connection");
        Enum.GetNames<BankFeedAlertReason>().Should().OnlyContain(n => n.Length <= 16, "sığmayan ad yazımda 2628 ile düşerdi");
    }
}
