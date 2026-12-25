using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Pagination;
using OrderDeck.LicenseServer.Tests.Services.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary><see cref="BankTransfersApiFactory"/> + uygulamanın günlük satırlarının toplayıcısı (<see cref="LogRecorderProvider"/>;
/// <see cref="LogApiFactory"/>'nin deseni): havale aramasının sorguyu ve sonucu günlüğe yazmadığını sınar.</summary>
public sealed class BankTransfersLogApiFactory : BankTransfersApiFactory
{
    public LogRecorderProvider Log { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureLogging(l => l.AddProvider(Log));
    }
}

/// <summary>
/// Havale araması (<c>POST /api/panel/bank-transfers/search</c>; sahibin isteği 25.12), InMemory. Gönderen adı saklanmaz: arama
/// listede görünen (maskeli, silinmemiş) açıklamada ve havaleye bağlı müşterinin kullanıcı adı, ad soyadı ve görünen adında yapılır;
/// bütün listeleri kapsar, en yeniden döner, her sonuç hâliyle ve listedeki öğenin aynısıyla. Kapsam listeninkidir (Ödemeler
/// yetkisi, banka lisansı, rol penceresi, sorular kapalıyken yalnız Onaylananlar). Sorgu gövdededir, ne olaya ne günlüğe yazılır.
/// SQL'e çevrilmesi ve pencerenin ölçümü <see cref="PanelBankTransfersRelationalTests"/>'te. Tohumlar üretilir; adlar "Örnek"
/// kökünden ve üretilmiş harflerden.
/// </summary>
public sealed partial class PanelBankTransfersControllerTests
{
    private const string SearchRoute = Route + "/search";

    /// <summary>Açıklamada eşleştiricinin normalleştirmesiyle arar (<see cref="BankTextNormalizer"/>): Türkçe karakter, büyük/küçük
    /// harf ve ayraç farkı yok, parçalar bitişik de yazılabilir; sorgunun her parçası geçmeli. Sorgu gövdededir: GET 405.</summary>
    [Fact]
    public async Task Arama_aciklamada_Turkce_harf_buyuk_kucuk_ve_ayrac_farki_gozetmez()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var tag = NewLetters(8);
        var found = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1),
            tx: t => t.Description = $"HAVALE ÖRNEK ALICI {tag.ToUpperInvariant()}");
        await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2),
            tx: t => t.Description = $"HAVALE ÖRNEK VELİ {NewLetters(8)}");

        foreach (var q in new[]
                 {
                     $"ornek alici {tag}", $"Örnek-Alıcı {tag}", $"ÖRNEKALICI{tag.ToUpperInvariant()}",
                     $"  örnek   alıcı   {tag}  ", $"alıcı {tag[..4]}",
                 })
            (await TransferSearchAsync(tenant.Client, q)).Items.Select(h => h.Transfer.Id)
                .Should().Equal(new[] { found.Id }, "'{0}' aynı metni arar", q);
        (await TransferSearchAsync(tenant.Client, $"ornek veli {tag}")).Items.Should().BeEmpty("sorgunun her parçası geçmeli");
        (await tenant.Client.GetAsync($"{SearchRoute}?q={tag}")).StatusCode
            .Should().Be(HttpStatusCode.MethodNotAllowed, "sorgu URL'de taşınmaz");
    }

    /// <summary>Normalleşmiş sorgu 2 karakterden kısaysa (<see cref="BankCustomerSearch.MinQueryLength"/>, seçicinin kuralı) sonuç
    /// boş, okuma denetimi yazılmaz; 2 karakter yeter.</summary>
    [Fact]
    public async Task Arama_iki_karakterden_kisa_sorguda_bos_doner_okuma_denetimi_yazmaz()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        await AddTransferAsync(license, PaymentMatchDecision.Awaiting, DateTimeOffset.UtcNow.AddHours(-1),
            tx: t => t.Description = $"HAVALE {NewLetters(8)}");

        foreach (var q in new[] { null, "", " ", "h", "@h", "h.", "ı" })
            (await TransferSearchAsync(tenant.Client, q)).Should().BeEquivalentTo(BankTransferSearchResult.Empty,
                "'{0}' normalleşince 2 karakterden kısa", q);
        (await ListViewedAsync(license)).Should().BeEmpty("boş arama okuma denetimi yazmaz");
        (await TransferSearchAsync(tenant.Client, "ha")).Items.Should().ContainSingle("2 karakter yeter");
    }

    /// <summary>Sorgunun kenar boşlukları atılmış ilk <see cref="BankTransferReader.SearchQueryMaxLength"/> karakteri ve ilk
    /// <see cref="BankTransferReader.SearchQueryMaxTokens"/> parçası aranır; fazlası sessizce düşer, uç 200 döner (seçicinin deseni:
    /// kısa sorgu da hata değil, boş sonuçtur). Hiçbir metinde olmayan kısım sınırın dışındaysa havale bulunur, içindeyse
    /// bulunmaz.</summary>
    [Fact]
    public async Task Arama_sorgunun_ilk_100_karakterini_ve_ilk_10_parcasini_okur_fazlasi_kirpilir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var words = Enumerable.Range(0, BankTransferReader.SearchQueryMaxTokens).Select(_ => NewLetters(5)).ToList();
        var found = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, DateTimeOffset.UtcNow.AddHours(-1),
            tx: t => t.Description = $"HAVALE {string.Join(' ', words)}");
        // Açıklama yalnız harf: rakamla başlayan parça hiçbir metinde yok.
        var stray = $"9{NewLetters(8)}";
        async Task<IEnumerable<Guid>> FoundAsync(string q) =>
            (await TransferSearchAsync(tenant.Client, q)).Items.Select(h => h.Transfer.Id);

        var head = words[0].PadRight(BankTransferReader.SearchQueryMaxLength, '-');
        (await FoundAsync(head + stray)).Should().Equal(new[] { found.Id }, "100. karakterden sonrası okunmaz");
        (await FoundAsync(head[..^1] + stray)).Should().BeEmpty("100. karakter okunur");
        (await FoundAsync(new string(' ', 2 * BankTransferReader.SearchQueryMaxLength) + words[0]))
            .Should().Equal(new[] { found.Id }, "kenar boşlukları sınırdan önce atılır");
        (await FoundAsync($"{string.Join(' ', words)} {stray}")).Should().Equal(new[] { found.Id }, "11. parça aranmaz");
        (await FoundAsync($"{string.Join(' ', words.SkipLast(1))} {stray}")).Should().BeEmpty("10. parça aranır");
    }

    /// <summary>Arama dört listeyi kapsar (Onay bekleyen, Eşleşmeyen, Kapatılanlar, Onaylananlar'ın iki kaynağı: dekontla kapanan ve
    /// "Evet"le onaylanan banka ödemesi), en yeniden (<c>OccurredAt</c> azalan) döner; her sonuç hâliyle ve o listenin öğesinin
    /// aynısıyla. Listelerin dışındakiler bulunmaz: değerlendirilmemiş hareket ve sahibin 30 günlük penceresinden eski onay.</summary>
    [Fact]
    public async Task Arama_dort_listeyi_kapsar_en_yeniden_hal_ve_liste_ogesiyle_doner()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var tag = NewLetters(10);
        Action<BankTransaction> text = t => t.Description = $"HAVALE {tag} {NewLetters(5)}";
        var payer = await AddCustomerAsync(license, NewUsername());
        var awaiting = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), tx: text);
        var unmatched = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-2), tx: text);
        var dismissed = await AddTransferAsync(license, PaymentMatchDecision.Dismissed, now.AddHours(-3), tx: text,
            row: m => m.DismissReason = BankDismissReason.Refund);
        var closed = await AddTransferAsync(license, PaymentMatchDecision.ClosedByReceipt, now.AddHours(-4), tx: text, row: m =>
        {
            m.DecidedAt = now.AddHours(-3.5);
            m.Status = PaymentMatchStatus.ConfirmedByHuman;
        });
        var approved = await AddBankApprovedAsync(license, now.AddHours(-5), payer, now.AddHours(-4.5), text);
        await AddTransferAsync(license, PaymentMatchDecision.None, now.AddMinutes(-30), tx: text);
        await AddTransferAsync(license, PaymentMatchDecision.ClosedByReceipt, now.AddDays(-31).AddMinutes(-30), tx: text, row: m =>
        {
            m.DecidedAt = now.AddDays(-31);
            m.Status = PaymentMatchStatus.ConfirmedByHuman;
        });

        var result = await TransferSearchAsync(tenant.Client, tag);
        result.Items.Select(h => (h.State, h.Transfer.Id)).Should().Equal(
            ("awaiting", awaiting.Id), ("unmatched", unmatched.Id), ("dismissed", dismissed.Id), ("approved", closed.Id),
            ("approved", approved.Id));
        (result.NextCursor, result.OlderNotSearched).Should().Be(((string?)null, false));
        foreach (var hit in result.Items)
        {
            var listed = (await ListAsync(tenant.Client, hit.State)).Items.Single(i => i.Id == hit.Transfer.Id);
            hit.Transfer.Should().BeEquivalentTo(listed, "{0} listesindeki öğenin aynısı", hit.State);
        }
    }

    /// <summary>Havaleye bağlı müşterinin kullanıcı adında, ad soyadında ve görünen adında arar (Türkçe katlamayla): Onay bekleyen'de
    /// öneri, Eşleşmeyenler'de elle eşlenen (karar anı dolu, dekontsuz; karar anı boş satırın gerçek müşterisi değil), Onaylananlar'da
    /// yalnız ödemenin müşterisi (satırın yanlış çıkmış önerisi eşleşmez). Silinmiş müşteri ve birleşmiş kopya adıyla bulunmaz.</summary>
    [Fact]
    public async Task Arama_bagli_musterinin_adlarinda_arar_onaylananda_yalniz_odeyen_silinmis_ve_kopya_bulunmaz()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var proposedUsername = $"ornek_{NewLetters(8)}";
        var fullName = $"Örnek Ad {NewLetters(8)}";
        var displayName = $"Görünen {NewLetters(8)}";
        var proposed = await AddCustomerAsync(license, proposedUsername, shape: c =>
        {
            c.FullName = fullName;
            c.DisplayName = displayName;
        });
        var proposedRow = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), row: m =>
        {
            m.ProposedWpfCustomerId = proposed;
            m.Layer = PaymentMatchLayer.IbanMemory;
        });
        var manualUsername = NewUsername();
        var manual = await AddCustomerAsync(license, manualUsername, "tiktok");
        var manualRow = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-2), row: m =>
        {
            m.Status = PaymentMatchStatus.ManualOnly;
            m.ActualWpfCustomerId = manual;
            m.DecidedAt = now.AddHours(-1.5);
        });
        var undecidedUsername = NewUsername();
        var undecided = await AddCustomerAsync(license, undecidedUsername);
        await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-2.5), row: m => m.ActualWpfCustomerId = undecided);
        var payerUsername = NewUsername();
        var payer = await AddCustomerAsync(license, payerUsername);
        var wrongUsername = NewUsername();
        var wrong = await AddCustomerAsync(license, wrongUsername);
        var approved = await AddBankApprovedAsync(license, now.AddHours(-3), payer, now.AddHours(-2.8),
            row: m => m.ProposedWpfCustomerId = wrong);
        var purgedUsername = NewUsername();
        var purged = await AddCustomerAsync(license, purgedUsername, shape: c => c.PurgedAt = now);
        await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-4), row: m => m.ProposedWpfCustomerId = purged);
        var copyUsername = NewUsername();
        var copy = await AddCustomerAsync(license, copyUsername, shape: c => c.MergedIntoId = proposed);
        await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-5), row: m => m.ProposedWpfCustomerId = copy);

        async Task<IEnumerable<Guid>> FoundAsync(string q) =>
            (await TransferSearchAsync(tenant.Client, q)).Items.Select(h => h.Transfer.Id);
        foreach (var q in new[] { proposedUsername, fullName.ToUpper(System.Globalization.CultureInfo.GetCultureInfo("tr-TR")),
                     displayName, $"ad {fullName[^8..]}" })
            (await FoundAsync(q)).Should().Equal(new[] { proposedRow.Id }, "önerinin adı: '{0}'", q);
        (await FoundAsync(manualUsername)).Should().Equal(new[] { manualRow.Id }, "elle eşlenen müşteri");
        (await FoundAsync(undecidedUsername)).Should().BeEmpty("karar anı boş satırın gerçek müşterisi elle eşleme değildir");
        (await FoundAsync(payerUsername)).Should().Equal(new[] { approved.Id }, "Onaylananlar'da ödemenin müşterisi");
        (await FoundAsync(wrongUsername)).Should().BeEmpty("Onaylananlar'da satırın önerisi aranmaz");
        (await FoundAsync(purgedUsername)).Should().BeEmpty("silinmiş müşterinin adıyla bulunmaz");
        (await FoundAsync(copyUsername)).Should().BeEmpty("birleşmiş kopyanın adıyla bulunmaz");
    }

    /// <summary>Açıklama listede göründüğü gibi, maskeli aranır (<see cref="BankDescriptionMasker.Mask"/>): IBAN'ın ve kimlik
    /// numarasının tamamı bulunmaz, dönen açıklama maskelidir. Silinmiş açıklamada aranmaz; havale bağlı müşterisiyle yine
    /// bulunur, açıklaması boş ve "silindi" işaretli döner.</summary>
    [Fact]
    public async Task Arama_maskeli_aciklamada_arar_silinmis_aciklamada_aramaz()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var tag = NewLetters(10);
        var iban = BankHasherTests.TestIban();
        var tckn = TestTckn.NewValid();
        var description = $"HAVALE {tag} {iban} {tckn}";
        var masked = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1),
            tx: t => t.Description = description);
        var linkedUsername = NewUsername();
        var linked = await AddCustomerAsync(license, linkedUsername);
        var purgedText = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-2), tx: t =>
        {
            t.Description = $"HAVALE {tag}";
            t.DescriptionPurgedAt = now.AddMinutes(-5);
        }, row: m => m.ProposedWpfCustomerId = linked);

        var hit = (await TransferSearchAsync(tenant.Client, tag)).Items.Should().ContainSingle("silinmiş açıklamada aranmaz").Subject;
        hit.Transfer.Id.Should().Be(masked.Id);
        hit.Transfer.Description.Should().Be(BankDescriptionMasker.Mask(description)).And.NotContain(iban).And.NotContain(tckn);
        foreach (var q in new[] { iban, iban.ToLowerInvariant(), tckn })
            (await TransferSearchAsync(tenant.Client, q)).Items.Should().BeEmpty("maskeli metinde '{0}' yok", q);
        var byCustomer = (await TransferSearchAsync(tenant.Client, linkedUsername)).Items.Should().ContainSingle().Subject;
        (byCustomer.Transfer.Id, byCustomer.Transfer.Description, byCustomer.Transfer.DescriptionPurged)
            .Should().Be((purgedText.Id, (string?)null, true));
    }

    /// <summary>Gönderen adı saklanmış olsa da aranmaz ve yanıtta yoktur; IBAN ve vergi özeti ve RawJson da (ne alan adı ne değer).
    /// Tel: <c>{items: [{state, transfer}], nextCursor, olderNotSearched}</c>, <c>transfer</c> listenin alanlarıyla.</summary>
    [Fact]
    public async Task Arama_gonderen_adinda_aramaz_yanitta_gonderen_adi_ozet_ve_RawJson_yok()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var tag = NewLetters(10);
        var payerName = $"ÖRNEK GÖNDEREN {NewLetters(8).ToUpperInvariant()}";
        var ibanHash = NewHash();
        var taxIdHash = NewHash();
        var rawMarker = $"raw-{Guid.NewGuid():N}";
        await AddTransferAsync(license, PaymentMatchDecision.Awaiting, DateTimeOffset.UtcNow.AddHours(-1), tx: t =>
        {
            t.Description = $"HAVALE {tag}";
            t.CounterpartyName = payerName;
            t.CounterpartyIbanHash = ibanHash;
            t.CounterpartyIbanHashValid = true;
            t.CounterpartyTaxIdHash = taxIdHash;
            t.RawJson = $"{{\"marker\":\"{rawMarker}\"}}";
        });

        (await TransferSearchAsync(tenant.Client, payerName)).Items.Should().BeEmpty("gönderen adında aranmaz");
        var raw = await TransferSearchRawAsync(tenant.Client, tag);
        var body = await raw.Content.ReadAsStringAsync();
        raw.StatusCode.Should().Be(HttpStatusCode.OK, body);
        foreach (var leaked in new[] { payerName, ibanHash, taxIdHash, rawMarker })
            body.Should().NotContain(leaked, "gönderen adı, özetler ve RawJson yanıtta yok");
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("items", "nextCursor", "olderNotSearched");
        var hit = doc.RootElement.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        hit.EnumerateObject().Select(p => p.Name).Should().Equal("state", "transfer");
        hit.GetProperty("transfer").EnumerateObject().Select(p => p.Name).Should().Equal(
            "id", "decisionRevision", "decision", "amount", "occurredAt", "ibanMasked", "description", "descriptionPurged",
            "proposal", "manualCustomer", "layer", "candidates", "askReasons", "requests", "dismissReason", "decidedAt",
            "approvalSource", "approvedBy", "paymentId", "customer", "transactionDeleted", "shipmentState", "shipmentReason",
            "shipmentDifference");
    }

    /// <summary>Onaylananlar arama da rol penceresindedir (listenin kuralı, <see cref="BankTransferReader.ApprovedWindowStart"/>):
    /// personel son 48 saati, sahip son 30 günü bulur; soru listeleri pencereyle sınırlı değildir.</summary>
    [Fact]
    public async Task Arama_personel_48_saatten_eski_onayi_bulmaz_sahip_30_gune_kadar_bulur()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var staff = await OperatorClientAsync(tenant.Client, OperatorRoles.Staff);
        var now = DateTimeOffset.UtcNow;
        var tag = NewLetters(10);
        Task<BankTransaction> ClosedAsync(DateTimeOffset decidedAt) =>
            AddTransferAsync(license, PaymentMatchDecision.ClosedByReceipt, decidedAt.AddMinutes(-30),
                tx: t => t.Description = $"DEKONTLU {tag}", row: m =>
                {
                    m.DecidedAt = decidedAt;
                    m.Status = PaymentMatchStatus.ConfirmedByHuman;
                });
        var h47 = await ClosedAsync(now.AddHours(-47));
        var h49 = await ClosedAsync(now.AddHours(-49));
        var d29 = await ClosedAsync(now.AddDays(-29));
        await ClosedAsync(now.AddDays(-31));
        var asked = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddDays(-40),
            tx: t => t.Description = $"HAVALE {tag}");

        (await TransferSearchAsync(staff.Client, tag)).Items.Select(h => h.Transfer.Id).Should().Equal(h47.Id, asked.Id);
        (await TransferSearchAsync(tenant.Client, tag)).Items.Select(h => h.Transfer.Id)
            .Should().Equal(h47.Id, h49.Id, d29.Id, asked.Id);
    }

    /// <summary><c>enabled</c> değilken (§2.7) arama yalnız Onaylananlar'dadır: açıklamada aranmaz (KVKK K-6), ödemenin müşterisiyle
    /// bulunur; öğe Onaylananlar listesindeki gibi yalnız ödeme alanlarıyla döner.</summary>
    [Theory]
    [InlineData("off")]
    [InlineData("stopped")]
    public async Task Arama_enabled_degilken_yalniz_onaylananlarda_odeyenle_bulur_odeme_alanlariyla_doner(string hal)
    {
        var tenant = await TenantAsync();
        var stopped = hal == "stopped";
        var license = await AddLicenseAsync(tenant.CustomerId, flag: stopped,
            connection: stopped ? ObifinConnectionStatus.Disabled : ObifinConnectionStatus.Verified);
        (await GateAsync(license)).Should().Be(stopped ? BankQuestionState.Stopped : BankQuestionState.Off, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var tag = NewLetters(10);
        var payerUsername = NewUsername();
        var payer = await AddCustomerAsync(license, payerUsername);
        var receipt = await AddReceiptAsync(license, payer, 100m, now.AddHours(-6));
        await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1),
            tx: t => t.Description = $"HAVALE {tag} {payerUsername}", row: m => m.ProposedWpfCustomerId = payer);
        var closed = await AddTransferAsync(license, PaymentMatchDecision.ClosedByReceipt, now.AddHours(-5),
            tx: t => t.Description = $"HAVALE {tag}", row: m =>
            {
                m.DecidedAt = now.AddHours(-4);
                m.Status = PaymentMatchStatus.ConfirmedByHuman;
                m.PaymentId = receipt.Id;
            });

        (await TransferSearchAsync(tenant.Client, tag)).Items.Should().BeEmpty("enabled değilken açıklamada aranmaz");
        var hit = (await TransferSearchAsync(tenant.Client, payerUsername)).Items
            .Should().ContainSingle("soru listeleri kapalı: yalnız Onaylananlar").Subject;
        (hit.State, hit.Transfer.Id).Should().Be(("approved", closed.Id));
        var listed = (await ListAsync(tenant.Client, "approved")).Items.Should().ContainSingle().Subject;
        hit.Transfer.Should().BeEquivalentTo(listed, "Onaylananlar'daki öğenin aynısı");
        (hit.Transfer.Description, hit.Transfer.IbanMasked, hit.Transfer.Proposal)
            .Should().Be(((string?)null, (string?)null, (BankCustomerRef?)null), "yalnız ödeme alanları");
    }

    /// <summary>Kapsam listeninkidir: kiracının banka lisansı olmayan öbür lisansının ve başka kiracının havalesi, daha yeni olsa da
    /// gelmez; banka lisansı olmayan kiracıda 200 ve boş (Karar 16).</summary>
    [Fact]
    public async Task Arama_baska_kiracinin_ve_banka_lisansi_olmayan_lisansin_havalesini_getirmez_bankasiz_kiracida_bos()
    {
        var tenant = await TenantAsync();
        var now = DateTimeOffset.UtcNow;
        var license = await AddLicenseAsync(tenant.CustomerId, issuedAt: now.AddDays(-2));
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var plain = await AddLicenseAsync(tenant.CustomerId, flag: false, withSince: false, connection: null);
        var stranger = await AddLicenseAsync((await TenantAsync()).CustomerId);
        var tag = NewLetters(10);
        Action<BankTransaction> text = t => t.Description = $"HAVALE {tag}";
        var own = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-3), tx: text);
        await AddTransferAsync(plain, PaymentMatchDecision.Awaiting, now.AddHours(-1), tx: text);
        await AddTransferAsync(stranger, PaymentMatchDecision.Awaiting, now.AddHours(-2), tx: text);

        (await TransferSearchAsync(tenant.Client, tag)).Items.Select(h => h.Transfer.Id).Should().Equal(own.Id);
        var bankless = await TenantAsync();
        var banklessLicense = await AddLicenseAsync(bankless.CustomerId, flag: false, withSince: false, connection: null);
        await AddTransferAsync(banklessLicense, PaymentMatchDecision.Awaiting, now.AddHours(-1), tx: text);
        (await TransferSearchAsync(bankless.Client, tag)).Should().BeEquivalentTo(BankTransferSearchResult.Empty,
            "banka lisansı yok: arama boş (Karar 16)");
    }

    /// <summary>Okuma denetimi (Karar 18): sonuç dönen arama sayfası tek <c>ListViewed</c> yazar, <c>ReasonCode</c>
    /// <see cref="BankTransferReader.SearchReason"/>, <c>DetailsJson</c> yalnız sonuçların hareket Id'leri, sonuç sırasında; aktör
    /// listedeki gibi. Sorgu olayın hiçbir alanında yok. Sonuçsuz arama yazmaz.</summary>
    [Fact]
    public async Task Arama_sonuc_donunce_tek_ListViewed_yazar_yalniz_Idlerle_sorgu_yazilmaz()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var staff = await OperatorClientAsync(tenant.Client, OperatorRoles.Staff);
        var now = DateTimeOffset.UtcNow;
        var tag = NewLetters(10);
        var older = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-2),
            tx: t => t.Description = $"HAVALE {tag}");
        var newer = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1),
            tx: t => t.Description = $"HAVALE {tag}");

        await TransferSearchAsync(tenant.Client, tag);
        await TransferSearchAsync(staff.Client, tag, take: 1);
        (await TransferSearchAsync(tenant.Client, NewLetters(12))).Items.Should().BeEmpty();

        var events = await ListViewedAsync(license);
        events.Select(e => (e.ActorKind, e.OperatorId, e.Surface, e.ReasonCode)).Should().Equal(
            (BankDecisionActorKind.Owner, (Guid?)null, BankDecisionSurface.Panel, "search"),
            (BankDecisionActorKind.Staff, (Guid?)staff.OperatorId, BankDecisionSurface.Panel, "search"));
        TxIdsOf(events[0]).Should().Equal(newer.Id, older.Id);
        TxIdsOf(events[1]).Should().Equal(newer.Id);
        events.Should().AllSatisfy(e =>
        {
            e.TxId.Should().BeNull();
            new[] { e.Action, e.ReasonCode, e.AskReasons, e.DetailsJson }
                .Should().NotContain(text => text != null && text.Contains(tag), "sorgu olaya yazılmaz");
        });
    }

    /// <summary>Pencere (<see cref="BankTransferReader.SearchWindow"/>; burada küçültülür) listelerin en yeni havaleleridir, eşleşsin
    /// eşleşmesin: dışında havale kalınca <c>olderNotSearched</c>, tam dolu pencere dolmuş sayılmaz. Sonuçlar <c>TickCursor</c>
    /// imleciyle sayfalanır (son sonucun anı ve Id'si); çözülemeyen imleç baştan başlar. Uçta imleç ve <c>take</c> gövdededir.</summary>
    [Fact]
    public async Task Arama_penceresi_dolunca_daha_eskilerde_aranmadi_der_imlecle_sayfalanir()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var tag = NewLetters(10);
        Action<BankTransaction> text = t => t.Description = $"HAVALE {tag}";
        var m1 = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-1), tx: text);
        await AddTransferAsync(license, PaymentMatchDecision.Dismissed, now.AddHours(-2), tx: t => t.Description = "PAZARYERI");
        var m2 = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-3), tx: text);
        var m3 = await AddTransferAsync(license, PaymentMatchDecision.Awaiting, now.AddHours(-4), tx: text);
        var m4 = await AddTransferAsync(license, PaymentMatchDecision.Dismissed, now.AddHours(-5), tx: text);
        var owner = new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);

        async Task<BankTransferSearchResult> ReadAsync(string? cursor, int take, int window)
        {
            using var scope = _factory.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<BankTransferReader>()
                .SearchAsync(license, tag, cursor, take, owner, CancellationToken.None, window);
        }

        static IEnumerable<Guid> Ids(BankTransferSearchResult r) => r.Items.Select(h => h.Transfer.Id);
        var first = await ReadAsync(null, 1, window: 3);
        Ids(first).Should().Equal(m1.Id);
        first.NextCursor.Should().Be(TickCursor.Encode(m1.OccurredAt, m1.Id));
        first.OlderNotSearched.Should().BeTrue("pencere (3) doldu: en eski iki havale aranmadı");
        var second = await ReadAsync(first.NextCursor, 1, window: 3);
        Ids(second).Should().Equal(m2.Id);
        (second.NextCursor, second.OlderNotSearched).Should().Be(((string?)null, true));

        var wide = await ReadAsync(null, 2, window: 50);
        Ids(wide).Should().Equal(m1.Id, m2.Id);
        wide.OlderNotSearched.Should().BeFalse("pencere dolmadı");
        var rest = await ReadAsync(wide.NextCursor, 2, window: 50);
        Ids(rest).Should().Equal(m3.Id, m4.Id);
        (rest.NextCursor, rest.OlderNotSearched).Should().Be(((string?)null, false));
        (await ReadAsync(null, 50, window: 5)).OlderNotSearched.Should().BeFalse("pencere tam dolu: dışında havale yok");
        foreach (var unreadable in new[] { "bogus", $"-1|{Guid.NewGuid():N}" })
            Ids(await ReadAsync(unreadable, 1, window: 50)).Should().Equal(new[] { m1.Id }, "çözülemeyen imleç ({0}) baştan", unreadable);

        var page = await TransferSearchAsync(tenant.Client, tag, take: 2);
        Ids(page).Should().Equal(m1.Id, m2.Id);
        Ids(await TransferSearchAsync(tenant.Client, tag, cursor: page.NextCursor, take: 2)).Should().Equal(m3.Id, m4.Id);
        Ids(await TransferSearchAsync(tenant.Client, tag, take: 500)).Should().HaveCount(4, "take 1-50'ye kırpılır");
    }

    /// <summary>Eşit anlı havaleler (aynı <c>OccurredAt</c>) iki kaynaktan gelir (karar satırları ve banka ödemeleri, bellekte
    /// birleşir) ve hareket Id'si azalan sırada döner (InMemory'de <see cref="Guid.CompareTo(Guid)"/>; SQL Server'ın sırası
    /// <see cref="PanelBankTransfersRelationalTests"/>'te). 1'lik sayfalarla her sayfa sınırı eşit anlı iki havalenin arasına da
    /// düşer: imlecin eşitlik kolu (an aynı, Id'si küçük) kayıp ve tekrar bırakmaz. İmleç son sonucun anı ve Id'si.</summary>
    [Fact]
    public async Task Arama_esit_anli_havalelerde_iki_kaynak_Id_sirasiyla_birlesir_sayfa_siniri_aralarina_duser()
    {
        var tenant = await TenantAsync();
        var license = await AddLicenseAsync(tenant.CustomerId);
        (await GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var now = DateTimeOffset.UtcNow;
        var tieAt = now.AddHours(-2);
        var tag = NewLetters(10);
        Action<BankTransaction> text = t => t.Description = $"HAVALE {tag}";
        var payer = await AddCustomerAsync(license, NewUsername());
        var newer = await AddTransferAsync(license, PaymentMatchDecision.Unmatched, now.AddHours(-1), tx: text);
        // İki kaynaktan ikişer eşit anlı havale: hangi sırada üretilseler de en az bir sayfa sınırı iki kaynağın arasına düşer.
        var tied = new[]
        {
            await AddTransferAsync(license, PaymentMatchDecision.Awaiting, tieAt, tx: text),
            await AddBankApprovedAsync(license, tieAt, payer, now.AddHours(-1.5), text),
            await AddTransferAsync(license, PaymentMatchDecision.ClosedByReceipt, tieAt, tx: text, row: m =>
            {
                m.DecidedAt = now.AddHours(-1.5);
                m.Status = PaymentMatchStatus.ConfirmedByHuman;
            }),
            await AddBankApprovedAsync(license, tieAt, payer, now.AddHours(-1.4), text),
        };
        var older = await AddTransferAsync(license, PaymentMatchDecision.Dismissed, now.AddHours(-3), tx: text,
            row: m => m.DismissReason = BankDismissReason.Refund);
        var expected = new[] { newer.Id }.Concat(tied.Select(t => t.Id).OrderDescending()).Append(older.Id).ToList();

        var pages = new List<BankTransferSearchResult> { await TransferSearchAsync(tenant.Client, tag, take: 1) };
        while (pages[^1].NextCursor is { } cursor && pages.Count <= expected.Count)
            pages.Add(await TransferSearchAsync(tenant.Client, tag, cursor: cursor, take: 1));

        pages.SelectMany(p => p.Items.Select(h => h.Transfer.Id)).Should().Equal(expected,
            "eşit anlılar iki kaynaktan da hareket Id'si azalan; sayfa sınırında kayıp ve tekrar yok");
        pages.Should().HaveCount(expected.Count).And.AllSatisfy(p => p.Items.Should().ContainSingle());
        foreach (var page in pages.SkipLast(1))
            page.NextCursor.Should().Be(TickCursor.Encode(page.Items[0].Transfer.OccurredAt, page.Items[0].Transfer.Id),
                "imleç son sonucun anı ve Id'si");
        pages[^1].NextCursor.Should().BeNull("son sayfa");
    }

    /// <summary>Sorgu da sonuç da günlüğe yazılmaz (seçicinin ve yöneticinin aramasının kuralı): açıklamadaki ve müşteri adındaki
    /// işaretler ve uzun sorgunun kırpılan kısmı (<see cref="BankTransferReader.SearchQueryMaxLength"/>) uygulamanın hiçbir günlük
    /// satırında yok.</summary>
    [Fact]
    public async Task Arama_sorguyu_ve_sonucu_gunluge_yazmaz()
    {
        await using var factory = new BankTransfersLogApiFactory();
        var t = new PanelBankTransfersControllerTests(factory);
        var tenant = await t.TenantAsync();
        var license = await t.AddLicenseAsync(tenant.CustomerId);
        (await t.GateAsync(license)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        var tag = NewLetters(12);
        var fullName = $"Örnek Günlükad {NewLetters(8)}";
        var cut = NewLetters(12);
        var customer = await t.AddCustomerAsync(license, NewUsername(), shape: c => c.FullName = fullName);
        await t.AddTransferAsync(license, PaymentMatchDecision.Awaiting, DateTimeOffset.UtcNow.AddHours(-1),
            tx: x => x.Description = $"HAVALE {tag}", row: m => m.ProposedWpfCustomerId = customer);

        (await TransferSearchAsync(tenant.Client, tag)).Items.Should().ContainSingle();
        (await TransferSearchAsync(tenant.Client, fullName)).Items.Should().ContainSingle();
        (await TransferSearchAsync(tenant.Client, tag.PadRight(BankTransferReader.SearchQueryMaxLength, '-') + cut)).Items
            .Should().ContainSingle("kırpılan sorgu da arar");
        factory.Log.Messages.Should().NotBeEmpty("ön koşul: günlük toplanıyor");
        factory.Log.Messages.Should().NotContain(
            m => m.Contains(tag) || m.Contains(fullName) || m.Contains("Günlükad") || m.Contains(cut),
            "sorgu da, kırpılan kısmı da, sonuç da günlüğe yazılmaz");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>Havale araması: POST, sorgu, imleç ve sayfa boyu gövdede (URL'de değil).</summary>
    private static Task<HttpResponseMessage> TransferSearchRawAsync(HttpClient client, string? q, string? cursor = null,
        int? take = null) =>
        client.PostAsJsonAsync(SearchRoute, new { q, cursor, take });

    private static async Task<BankTransferSearchResult> TransferSearchAsync(HttpClient client, string? q, string? cursor = null,
        int? take = null)
    {
        var resp = await TransferSearchRawAsync(client, q, cursor, take);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankTransferSearchResult>())!;
    }

    /// <summary>"Evet"le onaylanmış havale (kaydeder; S3b'nin biçimi): hareket, onaylı banka ödemesi (<c>BankHuman</c>, müşterisi
    /// <paramref name="payer"/>, onay anı <paramref name="approvedAt"/>) ve ona bağlı <c>Approved</c> karar satırı.</summary>
    private async Task<BankTransaction> AddBankApprovedAsync(Guid license, DateTimeOffset occurredAt, Guid payer,
        DateTimeOffset approvedAt, Action<BankTransaction>? tx = null, Action<PaymentMatch>? row = null)
    {
        var transfer = await AddTxAsync(license, occurredAt, shape: tx);
        var payment = new Payment
        {
            Id = Guid.NewGuid(), LicenseId = license, Source = PaymentSource.Bank, Status = PaymentStatus.Approved,
            ApprovalSource = PaymentApprovalSource.BankHuman, Amount = transfer.Amount, PaidAt = occurredAt, PayerName = "",
            ReferansNo = $"bank:{transfer.Id:N}:1", WpfCustomerId = payer, BankTransactionId = transfer.Id,
            ApprovedAt = approvedAt, CreatedAt = approvedAt, UpdatedAt = approvedAt,
        };
        await WithDbAsync(async db =>
        {
            db.Payments.Add(payment);
            await db.SaveChangesAsync();
        });
        await AddRowAsync(license, transfer, PaymentMatchDecision.Approved, m =>
        {
            m.Status = PaymentMatchStatus.ConfirmedByHuman;
            m.ActualWpfCustomerId = payer;
            m.PaymentId = payment.Id;
            m.DecidedAt = approvedAt;
            row?.Invoke(m);
        });
        return transfer;
    }
}
