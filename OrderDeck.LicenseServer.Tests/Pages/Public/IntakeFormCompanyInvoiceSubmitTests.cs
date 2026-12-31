using System.Net;
using AngleSharp;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.IntakeForm;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Pages.Public;

/// <summary>
/// Şirket adına fatura: kayıt formunun gönderimi (spec 2026-12-23 §6, §7). Anahtar açıkken (<see cref="CompanyInvoiceFactory"/>)
/// "Fatura türü: Kurumsal" gönderimi fatura bilgisini kayda yazar, vergi no TCKN gibi şifreli; TC Kimlik No düşer ve
/// denetlenmez. Bireysel seçim, tanınmayan tür ya da kapalı anahtar (düz <see cref="ApiFactory"/>): kayıt bugünkü gibi, TCKN
/// bugünkü kuralla, fatura kolonları boş, hata yok. Fatura bilgisi WhatsApp taslağına ve günlüğe girmez. Alanlar burada
/// elle postalanır (tarayıcının gönderdiği biçimde); bölümün çizimi ayrı sınanır.
/// </summary>
public sealed class IntakeFormCompanyInvoiceSubmitTests : IClassFixture<CompanyInvoiceFactory>, IClassFixture<ApiFactory>
{
    private const string Title = "Örnek Tekstil Ltd. Şti.";
    private const string TaxOffice = "Kozyatağı";
    private const string FullName = "Örnek Müşteri";

    private readonly CompanyInvoiceFactory _factory;
    private readonly ApiFactory _keyOff;

    public IntakeFormCompanyInvoiceSubmitTests(CompanyInvoiceFactory factory, ApiFactory keyOff)
    {
        _factory = factory;
        _keyOff = keyOff;
    }

    [Fact]
    public async Task Kurumsal_gecerli_VKN_ile_kayit_acilir_vergi_no_sifreli()
    {
        var (slug, customerId) = await SeedAsync(_factory);
        var vkn = TestVkn.NewValid();

        var resp = await SubmitAsync(_factory, slug,
            ("Input.InvoiceKind", "company"),
            ("Input.InvoiceTaxNumber", $" {vkn} "),
            ("Input.InvoiceTaxOffice", $"  {TaxOffice}  "),
            ("Input.InvoiceTitle", $"  {Title}  "),
            ("Input.InvoiceEInvoiceDeclared", "true"), ("Input.InvoiceEInvoiceDeclared", "false"),
            ("Input.InvoiceAddressSameAsShipping", "true"), ("Input.InvoiceAddressSameAsShipping", "false"));

        resp.StatusCode.Should().Be(HttpStatusCode.Redirect, "geçerli Kurumsal gönderim kayıt açar");
        var row = (await RowsAsync(_factory, customerId)).Should().ContainSingle().Subject;
        row.InvoiceTitle.Should().Be(Title);
        row.InvoiceTaxOffice.Should().Be(TaxOffice);
        row.InvoiceTaxNumberProtected.Should().StartWith("CfDJ8", "vergi no TCKN gibi şifreli saklanır");
        Protector(_factory).Unprotect(row.InvoiceTaxNumberProtected).Should().Be(vkn, "dış boşluk kırpılmış");
        row.InvoiceEInvoiceDeclared.Should().BeTrue();
        row.InvoiceAddressSameAsShipping.Should().BeTrue();
        row.InvoiceCity.Should().BeNull("kargo adresiyle aynı seçiliyken fatura adresi yazılmaz");
        row.InvoiceDistrict.Should().BeNull();
        row.InvoiceAddress.Should().BeNull();
        row.TcknProtected.Should().BeNull();
    }

    /// <summary>11 hane şahıs şirketidir (sahibinin TC kimlik nosu). Ayrı fatura adresi de bu gönderimde: il ve ilçe
    /// listedeki yazımıyla, adres kırpılmış kayda geçer.</summary>
    [Fact]
    public async Task Kurumsal_sahis_sirketi_on_bir_haneli_TCKN_ile_kabul_edilir()
    {
        var (slug, customerId) = await SeedAsync(_factory);
        var ownerTckn = TestTckn.NewValid();

        var resp = await SubmitAsync(_factory, slug,
            ("Input.InvoiceKind", "company"),
            ("Input.InvoiceTaxNumber", ownerTckn),
            ("Input.InvoiceTaxOffice", TaxOffice),
            ("Input.InvoiceTitle", Title),
            ("Input.InvoiceAddressSameAsShipping", "false"),
            ("Input.InvoiceCity", "ankara"),
            ("Input.InvoiceDistrict", "çankaya"),
            ("Input.InvoiceAddress", "  Fatura Sk. No:3  "));

        resp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var row = (await RowsAsync(_factory, customerId)).Should().ContainSingle().Subject;
        Protector(_factory).Unprotect(row.InvoiceTaxNumberProtected).Should().Be(ownerTckn);
        row.InvoiceAddressSameAsShipping.Should().BeFalse();
        row.InvoiceCity.Should().Be("Ankara");
        row.InvoiceDistrict.Should().Be("Çankaya");
        row.InvoiceAddress.Should().Be("Fatura Sk. No:3");
        row.InvoiceEInvoiceDeclared.Should().BeFalse("kutu işaretlenmedi");
        row.TcknProtected.Should().BeNull("vergi no TC Kimlik No alanına yazılmaz");
    }

    /// <summary>Kurumsal seçiliyken TC Kimlik No gönderilmez ve kişinin kayıtlı TCKN'sine dokunulmaz (spec §6). Geçersiz
    /// değer ikisini birden sınar: denetlenseydi sayfa hatayla dönerdi, düşmeseydi kayda şifreli yazılırdı.</summary>
    [Fact]
    public async Task Kurumsal_secilince_TC_Kimlik_No_dusurulur_ve_denetlenmez()
    {
        var (slug, customerId) = await SeedAsync(_factory);

        var resp = await SubmitAsync(_factory, slug, [.. CompanyFields(TestVkn.NewValid()), ("Input.Tckn", "abc")]);

        resp.StatusCode.Should().Be(HttpStatusCode.Redirect, "Kurumsal'da TC Kimlik No denetlenmez");
        var row = (await RowsAsync(_factory, customerId)).Should().ContainSingle().Subject;
        row.TcknProtected.Should().BeNull("Kurumsal'da TC Kimlik No kayda gitmez");
        row.InvoiceTaxNumberProtected.Should().NotBeNull();
    }

    [Fact]
    public async Task Kurumsal_hatali_girdide_kayit_acilmaz()
    {
        var (slug, customerId) = await SeedAsync(_factory);

        var resp = await SubmitAsync(_factory, slug, CompanyFields(TestVkn.WithWrongCheckDigit()));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "hatalı girdi sayfayı yeniden çizer");
        (await RowsAsync(_factory, customerId)).Should().BeEmpty();
    }

    /// <summary>Bireysel seçimi "değişiklik yok" demektir: Kurumsal taraftan gelen her değer düşer (bozuk vergi no hata
    /// vermez), TC Kimlik No bugünkü kuralla işlenir — geçerlisi şifreli kayda, geçersizi hatayla geri.</summary>
    [Fact]
    public async Task Bireysel_secilince_kurumsal_degerler_dusurulur_TCKN_bugunku_gibi()
    {
        var (slug, customerId) = await SeedAsync(_factory);
        var tckn = TestTckn.NewValid();

        var resp = await SubmitAsync(_factory, slug,
            [("Input.InvoiceKind", "personal"), .. InvoiceValues(TestVkn.WithWrongCheckDigit(), Title, TaxOffice),
                ("Input.Tckn", tckn)]);

        resp.StatusCode.Should().Be(HttpStatusCode.Redirect, "Bireysel'de Kurumsal alanlar denetlenmez");
        var row = (await RowsAsync(_factory, customerId)).Should().ContainSingle().Subject;
        row.TcknProtected.Should().StartWith("CfDJ8", "TCKN düz metin saklanmaz").And.NotContain(tckn);
        Protector(_factory).Unprotect(row.TcknProtected).Should().Be(tckn);
        ShouldHaveNoInvoice(row);

        var invalid = await SubmitAsync(_factory, slug,
            [("Input.InvoiceKind", "personal"), .. InvoiceValues(TestVkn.NewValid(), Title, TaxOffice),
                ("Input.Tckn", WithLastDigitPlusOne(TestTckn.NewValid()))]);

        invalid.StatusCode.Should().Be(HttpStatusCode.OK, "Bireysel'de TC Kimlik No bugünkü gibi denetlenir");
        (await RowsAsync(_factory, customerId)).Should().ContainSingle("geçersiz TCKN kayıt açmaz");
    }

    /// <summary>Plan 2026-12-23 Review Focus 2: anahtar açılmadan önce açılmış sekme, bot ya da elle istek. Tür yalnız birebir "company"
    /// ise Kurumsal'dır; geçerli Kurumsal değerler postalansa da düşer.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("kurumsal")]
    [InlineData("COMPANY")]
    public async Task Fatura_turu_gelmez_ya_da_taninmazsa_bireysel_sayilir(string? kind)
    {
        var (slug, customerId) = await SeedAsync(_factory);
        var tckn = TestTckn.NewValid();
        var fields = InvoiceValues(TestVkn.NewValid(), Title, TaxOffice).ToList();
        if (kind is not null) fields.Add(("Input.InvoiceKind", kind));
        fields.Add(("Input.Tckn", tckn));

        var resp = await SubmitAsync(_factory, slug, [.. fields]);

        resp.StatusCode.Should().Be(HttpStatusCode.Redirect, "Bireysel sayılan gönderim bugünkü gibi kayıt açar");
        var row = (await RowsAsync(_factory, customerId)).Should().ContainSingle().Subject;
        row.TcknProtected.Should().StartWith("CfDJ8", "TCKN düz metin saklanmaz").And.NotContain(tckn);
        Protector(_factory).Unprotect(row.TcknProtected).Should().Be(tckn, "TCKN bugünkü kuralla şifreli kayda geçer");
        ShouldHaveNoInvoice(row);
    }

    /// <summary>Onay ekranındaki WhatsApp taslağı müşterinin kendi bilgilerini taşır; hiçbir fatura alanı (unvan, vergi no,
    /// daire, ayrı fatura adresi) taslağa girmez (spec §6).</summary>
    [Fact]
    public async Task Kurumsal_gonderimin_WhatsApp_taslaginda_fatura_bilgisi_yok()
    {
        var (slug, _) = await SeedAsync(_factory);
        var vkn = TestVkn.NewValid();
        var client = NewClient(_factory);
        var antiForgery = AdminLoginHelper.ExtractAntiForgeryToken(await client.GetStringAsync($"/r/{slug}"));

        var resp = await client.PostAsync($"/r/{slug}?handler=Submit", Form(antiForgery, slug,
            ("Input.InvoiceKind", "company"),
            ("Input.InvoiceTaxNumber", vkn),
            ("Input.InvoiceTaxOffice", TaxOffice),
            ("Input.InvoiceTitle", Title),
            ("Input.InvoiceAddressSameAsShipping", "false"),
            ("Input.InvoiceCity", "Ankara"),
            ("Input.InvoiceDistrict", "Çankaya"),
            ("Input.InvoiceAddress", "Fatura Sk. No:3")));
        resp.StatusCode.Should().Be(HttpStatusCode.Redirect);

        var confirmation = await ParseAsync(await client.GetStringAsync($"/r/{slug}"));
        var href = confirmation.GetElementById("waLink")?.GetAttribute("href");
        href.Should().NotBeNull("onay ekranı WhatsApp bağlantısını çizer");
        var draft = Uri.UnescapeDataString(href!);

        draft.Should().Contain(FullName, "taslak çözülmüş metin olarak okunuyor; müşterinin adı orada");
        draft.Should().NotContain(Title).And.NotContain("Tekstil");
        draft.Should().NotContain(vkn);
        draft.Should().NotContain(TaxOffice);
        draft.Should().NotContain("Ankara").And.NotContain("Çankaya").And.NotContain("Fatura Sk.");
    }

    /// <summary>Vergi no TCKN gibi işlenir: günlüğe girmez, unvan ve daire de girmez (spec §6). Değerler bu teste özgü;
    /// toplayıcı Debug ve üstünü alır.</summary>
    [Fact]
    public async Task Kurumsal_gonderim_gunluge_fatura_bilgisi_yazmaz()
    {
        var (slug, customerId) = await SeedAsync(_factory);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var title = $"{Title} {suffix}";
        var taxOffice = $"{TaxOffice} {suffix}";
        var vkn = TestVkn.NewValid();
        var badVkn = TestVkn.WithWrongCheckDigit();
        var before = _factory.Log.Entries.Count;

        var ok = await SubmitAsync(_factory, slug, CompanyFields(vkn, title, taxOffice));
        var bad = await SubmitAsync(_factory, slug, CompanyFields(badVkn, title, taxOffice));

        ok.StatusCode.Should().Be(HttpStatusCode.Redirect);
        bad.StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowsAsync(_factory, customerId)).Should().ContainSingle();
        _factory.Log.Entries.Count.Should().BeGreaterThan(before, "iki istek günlük satırı üretir; iddia boş günlükte anlamsız olurdu");
        foreach (var entry in _factory.Log.Entries)
        {
            var text = entry.Message + "\n" + entry.Exception;
            text.Should().NotContain(suffix, $"unvan ve vergi dairesi günlüğe girmez ({entry.Category})");
            text.Should().NotContain(vkn, $"vergi no günlüğe girmez ({entry.Category})");
            text.Should().NotContain(badVkn, $"reddedilen vergi no da günlüğe girmez ({entry.Category})");
        }
    }

    [Fact]
    public async Task Anahtar_kapaliyken_kurumsal_gonderim_bireysel_islenir_gecersiz_VKN_hata_vermez()
    {
        _keyOff.Services.GetRequiredService<IOptionsMonitor<IntakeFormOptions>>().CurrentValue.CompanyInvoiceEnabled
            .Should().BeFalse("düz fabrikada anahtar varsayılanında, kapalı");
        var (slug, customerId) = await SeedAsync(_keyOff);
        var tckn = TestTckn.NewValid();

        var resp = await SubmitAsync(_keyOff, slug, [.. CompanyFields(TestVkn.WithWrongCheckDigit()), ("Input.Tckn", tckn)]);

        resp.StatusCode.Should().Be(HttpStatusCode.Redirect, "anahtar kapalıyken Kurumsal alanlar denetlenmez");
        var row = (await RowsAsync(_keyOff, customerId)).Should().ContainSingle().Subject;
        row.TcknProtected.Should().StartWith("CfDJ8", "TCKN düz metin saklanmaz").And.NotContain(tckn);
        Protector(_keyOff).Unprotect(row.TcknProtected).Should().Be(tckn, "gönderim Bireysel işlenir");
        ShouldHaveNoInvoice(row);
    }

    // ─── Yardımcılar ────────────────────────────────────────────────────────

    /// <summary>Kurumsal seçimiyle <see cref="InvoiceValues"/>.</summary>
    private static (string Key, string Value)[] CompanyFields(
        string taxNumber, string title = Title, string taxOffice = TaxOffice) =>
        [("Input.InvoiceKind", "company"), .. InvoiceValues(taxNumber, title, taxOffice)];

    /// <summary>Kurumsal tarafın değerleri, tür alanı olmadan (bağlayıcı aynı adın ilk değerini alır; tür testleri kendi
    /// değerini ekler). "Aynı" kutusu tarayıcının işaretli kutu için gönderdiği biçimde: "true" + tag helper'ın gizli
    /// "false"u.</summary>
    private static (string Key, string Value)[] InvoiceValues(string taxNumber, string title, string taxOffice) =>
    [
        ("Input.InvoiceTaxNumber", taxNumber),
        ("Input.InvoiceTaxOffice", taxOffice),
        ("Input.InvoiceTitle", title),
        ("Input.InvoiceAddressSameAsShipping", "true"),
        ("Input.InvoiceAddressSameAsShipping", "false"),
    ];

    private static void ShouldHaveNoInvoice(IntakeFormSubmission row)
    {
        const string because = "fatura değerleri kayda gitmez";
        row.InvoiceTitle.Should().BeNull(because);
        row.InvoiceTaxNumberProtected.Should().BeNull(because);
        row.InvoiceTaxOffice.Should().BeNull(because);
        row.InvoiceEInvoiceDeclared.Should().BeNull(because);
        row.InvoiceAddressSameAsShipping.Should().BeNull(because);
        row.InvoiceCity.Should().BeNull(because);
        row.InvoiceDistrict.Should().BeNull(because);
        row.InvoiceAddress.Should().BeNull(because);
    }

    private static async Task<(string Slug, Guid CustomerId)> SeedAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"ci-{Guid.NewGuid():N}@example.test",
            Name = "Ci",
            PasswordHash = $"h-{Guid.NewGuid():N}",
            CreatedAt = DateTimeOffset.UtcNow,
            EmailConfirmedAt = DateTimeOffset.UtcNow
        };
        db.Customers.Add(customer);
        db.Licenses.Add(new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = $"LDK-CI-{Guid.NewGuid():N}",
            CustomerId = customer.Id,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        });
        var slug = $"ci-{Guid.NewGuid():N}"[..10];
        db.IntakeFormConfigs.Add(new IntakeFormConfig
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            Slug = slug,
            WhatsAppPhone = TestPhone.NewE164(),
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return (slug, customer.Id);
    }

    private static HttpClient NewClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    private static async Task<HttpResponseMessage> SubmitAsync(
        WebApplicationFactory<Program> factory, string slug, params (string Key, string Value)[] extra)
    {
        var client = NewClient(factory);
        var antiForgery = AdminLoginHelper.ExtractAntiForgeryToken(await client.GetStringAsync($"/r/{slug}"));
        return await client.PostAsync($"/r/{slug}?handler=Submit", Form(antiForgery, slug, extra));
    }

    /// <summary>Kurumsal tarafsız geçerli bir gönderim + <paramref name="extra"/>. Liste, sözlük değil: tarayıcı işaretli
    /// kutu için aynı ada iki değer gönderiyor.</summary>
    private static FormUrlEncodedContent Form(string antiForgery, string slug, params (string Key, string Value)[] extra)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("__RequestVerificationToken", antiForgery),
            new("Slug", slug),
            new("Input.InstagramUsername", $"ci_{Guid.NewGuid():N}"[..20]),
            new("Input.FullName", FullName),
            new("Input.Email", $"musteri-{Guid.NewGuid():N}@example.com"),
            new("Input.City", "İstanbul"),
            new("Input.District", "Kadıköy"),
            new("Input.Address", "Atatürk Cad. No:12"),
            new("Input.Phone", TestPhone.NewNational()),
            new("Input.KvkkAcknowledged", "true"),
            new("Input.KvkkAcknowledged", "false"),
            new("Input.KvkkTextVersion", KvkkNotice.TextVersion),
        };
        fields.AddRange(extra.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));
        return new FormUrlEncodedContent(fields);
    }

    private static async Task<List<IntakeFormSubmission>> RowsAsync(WebApplicationFactory<Program> factory, Guid customerId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.IntakeFormSubmissions.AsNoTracking()
            .Where(s => s.Config.CustomerId == customerId)
            .ToListAsync();
    }

    private static TcknProtector Protector(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<TcknProtector>();

    private static async Task<AngleSharp.Dom.IDocument> ParseAsync(string html)
        => await BrowsingContext.New(AngleSharp.Configuration.Default).OpenAsync(r => r.Content(html));

    /// <summary>Son hanesi bir artırılmış (mod 10) kopya: kontrol hanesi artık tutmaz.</summary>
    private static string WithLastDigitPlusOne(string number)
        => number[..^1] + (char)('0' + (number[^1] - '0' + 1) % 10);
}
