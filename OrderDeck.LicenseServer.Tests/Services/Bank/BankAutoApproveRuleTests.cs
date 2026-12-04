using FluentAssertions;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Otomatik onay kuralı (banka havalesi spec'i 2026-10-10 §5.1-5.2; S3a planı Karar 7, Görev 8). Saf: girdi düz alanlardır,
/// veritabanı ve saat yok. Durumlar <see cref="AllHold"/>'dan tek şeyi değiştirir. Temel girdinin yaşı tam 3 gündür: koşul 7
/// sınırda tutar, böylece her durum yalnız kendi kodunu verir.
/// </summary>
public sealed class BankAutoApproveRuleTests
{
    /// <summary>Bütün koşulların tuttuğu girdi: IBAN hafızasının önerisi, geçerli özet, kümede tek kişi, önerinin kişisinde
    /// <c>BankConfirm</c> çifti, IBAN ne <c>Shared</c> ne <c>Disputed</c>, asıl kayıt, tek eşit beklenti, senkron hazır, çift ödeme
    /// izi yok, yaş tam 3 gün, başka kişinin dekont gap'i yok.</summary>
    private static readonly BankRuleInput AllHold = new(
        HasProposal: true,
        Layer: PaymentMatchLayer.IbanMemory,
        SupportedByIban: true,
        TxHashPresent: true,
        TxHashValid: true,
        IbanPersonCount: 1,
        ProposalHasBankConfirm: true,
        IbanShared: false,
        IbanDisputed: false,
        CustomerCanonical: true,
        Amount: AmountRuleOutcome.SingleEqual,
        AnyOpenUnreliable: false,
        RequestedAgainAfterPayment: false,
        LiveLease: false,
        SalesSyncReady: true,
        PendingReceipt: false,
        UnlinkedApprovedPayment: false,
        UnallocatedSinceStream: false,
        Age: TimeSpan.FromDays(3),
        UnverifiedGapReceipt: false,
        CandidateReasons: []);

    private static readonly TimeSpan JustOverThreeDays = TimeSpan.FromDays(3) + TimeSpan.FromMinutes(1);

    /// <summary>§5.1: bütün koşullar tutarsa neden yok, <c>WouldAutoApprove</c> doğru. Koşul 2 katmana bakmaz: kullanıcı adı ve
    /// IBAN birlikte tuttuğunda katman <c>UsernameInDescription</c> yazılır, en güçlü durum da tutar. Tutar kuralının iki "kapanır"
    /// sonucu (tek eşit, toplam eşit) aynıdır.</summary>
    [Fact]
    public void Butun_kosullar_tutarsa_neden_yok_WouldAutoApprove()
    {
        Expect(AllHold, wouldAutoApprove: true);
        Expect(AllHold with { Layer = PaymentMatchLayer.UsernameInDescription }, wouldAutoApprove: true);
        Expect(AllHold with { Amount = AmountRuleOutcome.AllSumEqual }, wouldAutoApprove: true);
    }

    /// <summary>
    /// Her tutmayan koşulun kodu (§5.2, Karar 7): öneriyle doğan 17 kod (§5.2'nin 18'i; <c>IbanOtherCustomer</c> yalnız önerisizde
    /// doğar, §2.4) ve Karar 7'nin alt durumları. Her durum yalnız kendi kodunu verir, <c>WouldAutoApprove</c> yanlış. Alt durumlar
    /// tek alanla kurulur: "bağ yok" kümede kişi olmamasıdır (kişinin <c>BankConfirm</c> bayrağı da gelse tutmaz), "özet yok"
    /// özetin olmamasıdır (geçerlilik bayrağından bağımsız). Yaş: temel girdinin tam 3 günü tutar, 3 gün 1 dakika <c>TooOld</c>.
    /// </summary>
    [Theory]
    [InlineData("yalnız kullanıcı adı", BankAskReason.UsernameOnly)]
    [InlineData("ad katmanı", BankAskReason.NameOnly)]
    [InlineData("bağ yok", BankAskReason.IbanNotConfirmed)]
    [InlineData("BankConfirm yok", BankAskReason.IbanNotConfirmed)]
    [InlineData("küme 2", BankAskReason.IbanShared)]
    [InlineData("Shared", BankAskReason.IbanShared)]
    [InlineData("Disputed", BankAskReason.IbanDisputed)]
    [InlineData("özet yok", BankAskReason.IbanHashUnverified)]
    [InlineData("özet geçersiz", BankAskReason.IbanHashUnverified)]
    [InlineData("birleştirilmiş ya da silinmiş müşteri", BankAskReason.CustomerNotCanonical)]
    [InlineData("uygun beklenti yok", BankAskReason.NoExpectation)]
    [InlineData("tek beklenti eşit değil", BankAskReason.AmountMismatch)]
    [InlineData("ne tek ne toplam eşit", BankAskReason.AmbiguousExpectations)]
    [InlineData("açık güvenilmez kayıt", BankAskReason.ExpectationUnreliable)]
    [InlineData("ödemeden sonra yinelenmiş istek", BankAskReason.ExpectationUnreliable)]
    [InlineData("canlı kira", BankAskReason.RequestInProgress)]
    [InlineData("senkron hazır değil", BankAskReason.SalesSyncNotReady)]
    [InlineData("(a) bekleyen dekont", BankAskReason.PendingReceipt)]
    [InlineData("(b) harekete bağlanmamış onaylı ödeme", BankAskReason.UnlinkedApprovedPayment)]
    [InlineData("(c) yayından beri tahsissiz ödeme", BankAskReason.UnlinkedApprovedPayment)]
    [InlineData("başka kişinin doğrulanmamış dekont gap'i", BankAskReason.ReceiptOtherCustomer)]
    [InlineData("3 gün 1 dk", BankAskReason.TooOld)]
    public void Her_kosulun_kodu(string durum, BankAskReason beklenen)
    {
        var input = durum switch
        {
            "yalnız kullanıcı adı" => AllHold with { Layer = PaymentMatchLayer.UsernameInDescription, SupportedByIban = false },
            "ad katmanı" => AllHold with { Layer = PaymentMatchLayer.NameAmount, SupportedByIban = false },
            "bağ yok" => AllHold with { IbanPersonCount = 0 },
            "BankConfirm yok" => AllHold with { ProposalHasBankConfirm = false },
            "küme 2" => AllHold with { IbanPersonCount = 2 },
            "Shared" => AllHold with { IbanShared = true },
            "Disputed" => AllHold with { IbanDisputed = true },
            "özet yok" => AllHold with { TxHashPresent = false },
            "özet geçersiz" => AllHold with { TxHashValid = false },
            "birleştirilmiş ya da silinmiş müşteri" => AllHold with { CustomerCanonical = false },
            "uygun beklenti yok" => AllHold with { Amount = AmountRuleOutcome.NoExpectation },
            "tek beklenti eşit değil" => AllHold with { Amount = AmountRuleOutcome.Mismatch },
            "ne tek ne toplam eşit" => AllHold with { Amount = AmountRuleOutcome.Ambiguous },
            "açık güvenilmez kayıt" => AllHold with { AnyOpenUnreliable = true },
            "ödemeden sonra yinelenmiş istek" => AllHold with { RequestedAgainAfterPayment = true },
            "canlı kira" => AllHold with { LiveLease = true },
            "senkron hazır değil" => AllHold with { SalesSyncReady = false },
            "(a) bekleyen dekont" => AllHold with { PendingReceipt = true },
            "(b) harekete bağlanmamış onaylı ödeme" => AllHold with { UnlinkedApprovedPayment = true },
            "(c) yayından beri tahsissiz ödeme" => AllHold with { UnallocatedSinceStream = true },
            "başka kişinin doğrulanmamış dekont gap'i" => AllHold with { UnverifiedGapReceipt = true },
            "3 gün 1 dk" => AllHold with { Age = JustOverThreeDays },
            _ => throw new ArgumentOutOfRangeException(nameof(durum), durum, null),
        };

        Expect(input, wouldAutoApprove: false, beklenen);
    }

    /// <summary>§5.1: ilk tutmayan koşulda durulmaz. Yalnız kullanıcı adına dayanan, IBAN bağı olmayan, açık isteği olmayan ve 3
    /// günden eski havale dört kodu birlikte, enum sırasıyla verir.</summary>
    [Fact]
    public void Kosullar_durmadan_degerlendirilir()
    {
        var input = AllHold with
        {
            Layer = PaymentMatchLayer.UsernameInDescription,
            SupportedByIban = false,
            IbanPersonCount = 0,
            ProposalHasBankConfirm = false,
            Amount = AmountRuleOutcome.NoExpectation,
            Age = JustOverThreeDays,
        };

        Expect(input, wouldAutoApprove: false,
            BankAskReason.UsernameOnly, BankAskReason.IbanNotConfirmed, BankAskReason.NoExpectation, BankAskReason.TooOld);
    }

    /// <summary>§5.1: öneri yoksa (yalnız aday) kişiye bağlı koşullar (2-6) hesaplanmaz, nedenler adayınkidir: kanıttan
    /// <c>IbanShared</c> ve <c>IbanOtherCustomer</c>, doğrulanmamış dekont gap'inden <c>ReceiptOtherCustomer</c>, 3 gün 1 dakikada
    /// <c>TooOld</c>; ayrık ve enum sırasıyla. 2-6'nın girdilerinin hiçbiri tutmasa da kodları yazılmaz; aday nedeni de yoksa
    /// neden yok, <c>WouldAutoApprove</c> yine yanlış.</summary>
    [Fact]
    public void Oneri_yoksa_yalniz_aday_nedenleri_ve_TooOld_WouldAutoApprove_false()
    {
        var personConditionsFail = new BankRuleInput(
            HasProposal: false,
            Layer: PaymentMatchLayer.None,
            SupportedByIban: false,
            TxHashPresent: false,
            TxHashValid: false,
            IbanPersonCount: 2,
            ProposalHasBankConfirm: false,
            IbanShared: true,
            IbanDisputed: true,
            CustomerCanonical: false,
            Amount: AmountRuleOutcome.NoExpectation,
            AnyOpenUnreliable: true,
            RequestedAgainAfterPayment: true,
            LiveLease: true,
            SalesSyncReady: false,
            PendingReceipt: true,
            UnlinkedApprovedPayment: true,
            UnallocatedSinceStream: true,
            Age: TimeSpan.FromDays(3),
            UnverifiedGapReceipt: false,
            CandidateReasons: []);

        Expect(personConditionsFail with
            {
                CandidateReasons = [BankAskReason.IbanOtherCustomer, BankAskReason.IbanShared, BankAskReason.IbanOtherCustomer],
                UnverifiedGapReceipt = true,
                Age = JustOverThreeDays,
            },
            wouldAutoApprove: false,
            BankAskReason.IbanShared, BankAskReason.IbanOtherCustomer, BankAskReason.ReceiptOtherCustomer, BankAskReason.TooOld);

        Expect(personConditionsFail, wouldAutoApprove: false);
    }

    private static void Expect(BankRuleInput input, bool wouldAutoApprove, params BankAskReason[] reasons)
    {
        var result = BankAutoApproveRule.Evaluate(input);

        result.Reasons.Should().Equal(reasons);
        result.WouldAutoApprove.Should().Be(wouldAutoApprove);
    }
}
