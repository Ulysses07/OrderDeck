using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Pages.Public;
using OrderDeck.LicenseServer.Services.IntakeForm;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Pages.Public;

/// <summary>
/// Şirket adına fatura: kayıt formundaki "Fatura türü: Bireysel | Kurumsal" bölümünün çizimi, yeniden çizimi ve istemci
/// aynası (spec 2026-12-23 §6). Anahtar açıkken (<see cref="CompanyInvoiceFactory"/>) bölüm WhatsApp Numarası'ndan sonra,
/// izinlerden önce çizilir; kapalıyken (düz <see cref="ApiFactory"/>) sayfa bugünkü gibidir. Sunucunun çizdiği bölümde
/// koşullu girdiler required/disabled/hidden taşımaz: JS kapalıyken iki taraf da görünür, karar sunucunundur. JS motoru
/// yok; istemci aynası betiğin metninden okunur. Gönderimin kayda etkisi <see cref="IntakeFormCompanyInvoiceSubmitTests"/>'te.
/// </summary>
public sealed class IntakeFormCompanyInvoicePageTests : IClassFixture<CompanyInvoiceFactory>, IClassFixture<ApiFactory>
{
    private const string Title = "Örnek Tekstil Ltd. Şti.";
    private const string TaxOffice = "Kozyatağı";
    private const string InvoiceAddress = "Fatura Sk. No:3";
    private const string BadEmail = "bozuk-eposta";

    /// <summary>Bölümün metin ve seçim girdileri ve özet iletisindeki etiketleri (istemcideki <c>labelOf</c>: etiket metni,
    /// yıldızsız).</summary>
    private static readonly (string Name, string Label)[] InvoiceFields =
    [
        ("Input.InvoiceTaxNumber", "VKN/TCKN"),
        ("Input.InvoiceTaxOffice", "Vergi Dairesi"),
        ("Input.InvoiceTitle", "Firma Adı"),
        ("Input.InvoiceCity", "Fatura ili"),
        ("Input.InvoiceDistrict", "Fatura ilçesi"),
        ("Input.InvoiceAddress", "Fatura adresi"),
    ];

    private readonly CompanyInvoiceFactory _factory;
    private readonly ApiFactory _keyOff;

    public IntakeFormCompanyInvoicePageTests(CompanyInvoiceFactory factory, ApiFactory keyOff)
    {
        _factory = factory;
        _keyOff = keyOff;
    }

    // ─── Çizim ──────────────────────────────────────────────────────────────

    /// <summary>Anahtar kapalıyken bölüm hiç çizilmez, stil kuralları da; TC Kimlik No bugünkü yerinde ve hâlinde. Bölüm
    /// işaretlemesiyle aranır, ham metinle değil: Görev 5'ten sonra politika kutusu "Fatura türü" sözünü geçirir. Seçici
    /// <see cref="CompanyInvoiceFactory.SectionSelector"/> ve bölümün öbür kapları (legend, #personalPart, #invAddrPart); hepsi
    /// anahtar açık sayfada eşleşir (<see cref="Bolum_birebir_metin_ve_sinirla_cizilir"/>).</summary>
    [Fact]
    public async Task Anahtar_kapaliyken_bolum_cizilmez_TC_alani_bugunku_gibi()
    {
        var (slug, _) = await SeedAsync(_keyOff);
        var doc = await GetPageAsync(_keyOff, slug);

        doc.QuerySelectorAll($"{CompanyInvoiceFactory.SectionSelector}, legend.legend, #personalPart, #invAddrPart")
            .Should().BeEmpty("anahtar kapalıyken Fatura türü bölümü çizilmez");
        doc.QuerySelectorAll("[name^='Input.Invoice']").Should().BeEmpty("hiçbir fatura girdisi çizilmez");
        doc.QuerySelectorAll("style").Select(s => s.TextContent).Should()
            .NotContain(css => css.Contains(".seg-row") || css.Contains("#companyPart"), "bölümün stil kuralları da çizilmez");
        doc.Head!.QuerySelectorAll("script").Should().BeEmpty(
            "ilk çizimin head betiği (belge köküne \"js\", belge üzerinde change dinleyicisi) da çizilmez");

        var tckn = doc.QuerySelectorAll("[name='Input.Tckn']").Should().ContainSingle("TC Kimlik No tek alan").Subject;
        var field = tckn.ParentElement!;
        field.PreviousElementSibling.Should().BeSameAs(FieldOf(doc, "Input.Phone"),
            "TC Kimlik No bugünkü yerinde: WhatsApp Numarası'nın hemen ardında");
        field.NextElementSibling.Should().BeSameAs(WhatsAppConsentLabel(doc), "WhatsApp izninden önce");
        ShouldBeTodaysTcknField(field);
    }

    /// <summary>Global Constraints'teki metinler ve sınırlar birebir (prototip). Yer: WhatsApp Numarası → bölüm kökü
    /// (#invoiceSection: Fatura türü → Bireysel tarafı → Kurumsal tarafı → ilk çizim betiği) → WhatsApp izni. Varsayılan
    /// Bireysel, "kargo adresiyle aynı" işaretli; kök bu seçimi ilk çizim öznitelikleri olarak taşır. Bölümün yokluğunu iddia
    /// eden seçicinin (<see cref="CompanyInvoiceFactory.SectionSelector"/>) her parçası burada eşleşir: o iddialar boşta
    /// kalmaz.</summary>
    [Fact]
    public async Task Bolum_birebir_metin_ve_sinirla_cizilir()
    {
        var (slug, _) = await SeedAsync(_factory);
        var doc = await GetPageAsync(_factory, slug);

        foreach (var part in CompanyInvoiceFactory.SectionSelector.Split(',').Select(p => p.Trim()))
            doc.QuerySelectorAll(part).Should().NotBeEmpty(
                $"anahtar açıkken \"{part}\" bölümde eşleşir; kapalıyken aynı seçicinin boş dönmesi bir şey kanıtlasın");

        var root = doc.QuerySelectorAll("#invoiceSection").Should().ContainSingle().Subject;
        var seg = doc.QuerySelectorAll("fieldset.seg").Should().ContainSingle().Subject;
        var personal = doc.GetElementById("personalPart");
        var company = doc.GetElementById("companyPart");
        personal.Should().NotBeNull();
        company.Should().NotBeNull();
        FieldOf(doc, "Input.Phone").NextElementSibling.Should().BeSameAs(root, "bölüm WhatsApp Numarası'ndan sonra");
        root.FirstElementChild.Should().BeSameAs(seg, "bölüm Fatura türü seçimiyle başlar");
        seg.NextElementSibling.Should().BeSameAs(personal);
        personal!.NextElementSibling.Should().BeSameAs(company);
        var firstPaint = company!.NextElementSibling;
        firstPaint.Should().NotBeNull();
        firstPaint!.LocalName.Should().Be("script", "bölümün hemen ardında ilk çizim betiği");
        firstPaint.NextElementSibling.Should().BeNull("ilk çizim betiği bölüm kökünün son çocuğu");
        root.NextElementSibling.Should().BeSameAs(WhatsAppConsentLabel(doc), "bölüm WhatsApp/SMS izinlerinden önce");
        ShouldCarryRenderedChoices(doc, IntakeFormModel.InvoiceKindPersonal, same: true);

        // Fatura türü: fieldset + legend, iki parçalı düğme görünümünde iki radyo; varsayılan Bireysel.
        var legend = seg.FirstElementChild!;
        legend.LocalName.Should().Be("legend");
        legend.ClassList.Should().Contain("legend");
        Text(legend).Should().Be("Fatura türü");
        var options = seg.QuerySelectorAll(".seg-row > label").ToList();
        options.Select(Text).Should().Equal("Bireysel", "Kurumsal");
        var radios = options.Select(l => l.QuerySelector("input") as IHtmlInputElement).ToList();
        radios.Should().AllSatisfy(r => r.Should().NotBeNull());
        radios.Select(r => r!.Type).Should().AllBe("radio");
        radios.Select(r => r!.Name).Should().AllBe("Input.InvoiceKind");
        radios.Select(r => r!.Value).Should().Equal(IntakeFormModel.InvoiceKindPersonal, IntakeFormModel.InvoiceKindCompany);
        radios.Select(r => r!.Id).Should().Equal("kindPersonal", "kindCompany");
        radios.Select(r => r!.IsChecked).Should().Equal(new[] { true, false }, "varsayılan Bireysel");

        // Bireysel: bugünkü TC Kimlik No alanı, değişmeden.
        var tckn = doc.QuerySelectorAll("[name='Input.Tckn']").Should().ContainSingle().Subject;
        personal.Children.Should().ContainSingle().Which.Should().BeSameAs(tckn.ParentElement,
            "Bireysel tarafı yalnız TC Kimlik No alanıdır");
        ShouldBeTodaysTcknField(tckn.ParentElement!);

        // Kurumsal, sırayla: not, [VKN/TCKN | Vergi Dairesi], [Firma Adı | E-fatura], "aynı", ayrı fatura adresi.
        var parts = company.Children.ToList();
        parts.Select(Describe).Should().Equal("p.info", "div.row2", "div.row2", "label.check", "div#invAddrPart");
        Text(parts[0]).Should().Be("ⓘ Şahıs şirketiyseniz vergi no yerine TC kimlik numaranızı yazın.");

        parts[1].Children.Should().HaveCount(2);
        ShouldBeTextField(parts[1].Children[0], "Input.InvoiceTaxNumber", "VKN/TCKN *", "10 ya da 11 hane", "11");
        var taxNumber = parts[1].Children[0].QuerySelector("input")!;
        taxNumber.GetAttribute("type").Should().Be("text");
        taxNumber.GetAttribute("inputmode").Should().Be("numeric");
        ShouldBeTextField(parts[1].Children[1], "Input.InvoiceTaxOffice", "Vergi Dairesi *", "Örn. Kadıköy", "100");

        parts[2].Children.Should().HaveCount(2);
        ShouldBeTextField(parts[2].Children[0], "Input.InvoiceTitle", "Firma Adı *", "Vergi levhasındaki unvan", "200");
        var eInvoiceCell = parts[2].Children[1];
        eInvoiceCell.ClassList.Should().Contain("chk-cell");
        var eInvoiceLabel = eInvoiceCell.Children.Should().ContainSingle().Subject;
        eInvoiceLabel.ClassList.Should().Contain("check");
        Text(eInvoiceLabel).Should().Be("E-fatura mükellefiyim");
        Checkbox(eInvoiceLabel, "Input.InvoiceEInvoiceDeclared").IsChecked.Should().BeFalse("beyan isteğe bağlı");

        Text(parts[3]).Should().Be("Fatura adresi kargo adresiyle aynı");
        Checkbox(parts[3], "Input.InvoiceAddressSameAsShipping").IsChecked.Should().BeTrue("varsayılan işaretli");

        var address = parts[4].Children.ToList();
        address.Select(Describe).Should().Equal("div.row2", "div.field");
        address[0].Children.Should().HaveCount(2);
        var invCity = SelectIn(address[0].Children[0], "Input.InvoiceCity", "invCitySel", "Fatura ili *");
        var invDistrict = SelectIn(address[0].Children[1], "Input.InvoiceDistrict", "invDistrictSel", "Fatura ilçesi *");
        ShouldBeTextField(address[1], "Input.InvoiceAddress", "Fatura adresi *", "Mahalle, cadde, sokak, bina/daire no", "500");
        var addressBox = address[1].QuerySelector("[name='Input.InvoiceAddress']")!;
        addressBox.LocalName.Should().Be("textarea");
        addressBox.GetAttribute("rows").Should().Be("2");

        // İl ve ilçe kargo listesiyle aynı; ilçe bütün ilçelerle optgroup'lu gelir, JS kapalıyken de seçilebilsin
        // (betik seçilen ile göre daraltır, il yokken ilk seçenek "Önce il seçin" olur).
        invCity.Options.First().Text.Should().Be("Seçin");
        invCity.Options.First().Value.Should().BeEmpty();
        invCity.Options.Skip(1).Select(o => o.Value).Should().Equal(TurkeyRegions.Cities);
        invDistrict.Options.First().Text.Should().Be("Seçin");
        invDistrict.Options.First().Value.Should().BeEmpty();
        var shippingDistricts = Groups(doc.GetElementById("districtSel")!);
        shippingDistricts.Should().HaveCount(TurkeyRegions.Cities.Count);
        Groups(invDistrict).Should().Equal(shippingDistricts);
    }

    /// <summary>Spec §6 ters hedef: gizli bölümde kalan zorunlu alan gönderimi sessizce kilitler. Sunucu bölümü
    /// required/disabled/hidden'sız çizer (bölüm kökü dahil); seçilmeyen tarafı betik gizler ve kapatır. JS kapalıyken iki
    /// taraf da görünür ve doldurulur, seçili türün alanları geçerli sayılır, öbürü düşer.</summary>
    [Fact]
    public async Task Kosullu_alanlarda_required_disabled_hidden_yok()
    {
        var (slug, _) = await SeedAsync(_factory);
        var doc = await GetPageAsync(_factory, slug);

        foreach (var selector in new[] { "#invoiceSection", "fieldset.seg", "#personalPart", "#companyPart", "#invAddrPart" })
        {
            var part = doc.QuerySelector(selector);
            part.Should().NotBeNull($"{selector} çizilmeli");
            var elements = new[] { part! }.Concat(part!.QuerySelectorAll("*")).ToList();
            elements.Should().Contain(e => e.LocalName == "input" || e.LocalName == "select" || e.LocalName == "textarea",
                $"{selector} girdi taşır; iddia boş kapta anlamsız olurdu");
            foreach (var element in elements)
            foreach (var attribute in new[] { "required", "disabled", "hidden" })
                element.HasAttribute(attribute).Should().BeFalse(
                    $"{selector} içindeki <{element.LocalName}{NameOf(element)}> {attribute} taşımamalı: JS kapalıyken "
                    + "iki taraf da görünür ve doldurulur, karar sunucunun");
        }
    }

    /// <summary>Spec 2026-12-23 §10 (T5B incelemesi K1): aydınlatma paragrafı ve politika kutusu anahtardan bağımsız, iki
    /// formda birebir aynı; metnin fatura cümlelerini <see cref="IntakeFormKvkkTests"/> anahtar kapalı varsayılan formda
    /// okur, bu test aynı metnin bölüm açıkken de değişmeden çizildiğini bağlar. Fatura bilgisinin hukuki sebebi kanuni
    /// yükümlülük: bölüm açıkken de onay kutusu eklenmez, formun tek zorunlu kutusu KVKK "okudum" beyanı. Sınıfın iki
    /// fabrikası (yeni fikstür yok). Bölümün iki sayfadan birinde çizildiği, öbüründe çizilmediği
    /// <see cref="CompanyInvoiceFactory.SectionSelector"/> ile iddia edilir (bölümün yokluğunu iddia eden öbür testlerin
    /// seçicisi).</summary>
    [Fact]
    public async Task Aydinlatma_ve_politika_anahtardan_bagimsiz_bolum_acikken_tek_zorunlu_kutu_KVKK_onayi()
    {
        var (onSlug, _) = await SeedAsync(_factory);
        var (offSlug, _) = await SeedAsync(_keyOff);
        var on = await GetPageAsync(_factory, onSlug);
        var off = await GetPageAsync(_keyOff, offSlug);
        on.QuerySelectorAll(CompanyInvoiceFactory.SectionSelector).Should().NotBeEmpty("anahtar açık sayfada bölüm çizilir");
        off.QuerySelectorAll(CompanyInvoiceFactory.SectionSelector).Should().BeEmpty("anahtar kapalı sayfada bölüm çizilmez");

        foreach (var selector in new[] { "p.kvkk", "details.policy .policy-box" })
        {
            var onText = Text(on.QuerySelectorAll(selector).Should().ContainSingle($"anahtar açık: {selector} tek").Subject);
            var offText = Text(off.QuerySelectorAll(selector).Should().ContainSingle($"anahtar kapalı: {selector} tek").Subject);
            onText.Should().NotBeEmpty($"{selector} metin taşır; boş iki metnin eşitliği bir şey kanıtlamazdı");
            onText.Should().Be(offText, $"{selector} anahtardan bağımsız: bölüm açıkken de aynı metin");
        }

        on.QuerySelectorAll("input[type='checkbox'][required]").Should()
            .ContainSingle("bölüm açıkken de ayrı onay kutusu yok, yalnız okudum beyanı zorunlu")
            .Which.GetAttribute("name").Should().Be("Input.KvkkAcknowledged");
    }

    /// <summary>Her metin ve seçim girdisi <c>.field</c> &gt; <c>.lbl</c> + girdi + <c>span.err</c> yapısında: istemcinin
    /// <c>showError</c>'ı alandaki ilk <c>.err</c>'e yazar, <c>labelOf</c> özet iletinin etiketini <c>.lbl</c>'den okur,
    /// sunucunun iletisi <c>asp-validation-for</c> kutusuna düşer. Bölümde düğme yok.</summary>
    [Fact]
    public async Task Her_fatura_girdisi_field_lbl_err_yapisinda_ve_bolumde_dugme_yok()
    {
        var (slug, _) = await SeedAsync(_factory);
        var doc = await GetPageAsync(_factory, slug);

        foreach (var (name, label) in InvoiceFields.Append(("Input.Tckn", "TC Kimlik No (opsiyonel — fatura için)")))
        {
            var input = doc.QuerySelectorAll($"[name='{name}']").Should().ContainSingle($"{name} tek girdi").Subject;
            var field = input.ParentElement!;
            field.ClassList.Should().Contain("field", $"{name} bir .field'ın doğrudan çocuğu");
            field.Children.Select(c => c.LocalName).Should().Equal(new[] { "label", input.LocalName, "span" },
                $"{name}: .lbl + girdi + span.err");
            var lbl = field.Children[0];
            var err = field.Children[2];
            lbl.ClassList.Should().Contain("lbl");
            lbl.GetAttribute("for").Should().Be(input.Id, $"{name}: etikete dokunmak girdiye odaklansın");
            err.ClassList.Should().Contain("err");
            err.GetAttribute("data-valmsg-for").Should().Be(name, $"{name}: sunucunun iletisi bu kutuya düşer");
            field.QuerySelector(".err").Should().BeSameAs(err, $"{name}: showError alandaki ilk .err'e yazar");
            field.QuerySelector(".lbl").Should().BeSameAs(lbl);
            LabelOf(field).Should().Be(label, $"{name}: özet iletideki etiket (labelOf)");
        }

        doc.QuerySelectorAll("fieldset.seg button, #personalPart button, #companyPart button")
            .Should().BeEmpty("bölüme düğme eklenmez: formun içindeki düğme Enter'la gönderimi ele geçirebilir");
    }

    /// <summary><see cref="IntakeFormKvkkTests.Sayfa_csp_ile_uyumlu_kalir"/>'ın kuralları bölüm açıkken de geçerli. Stilde
    /// üç [hidden] kuralı var (.yt-confirm[hidden] emsali). Seçili ve odaklı segmentin JS yedekleri (label.is-on,
    /// label.is-focus) :has'lı kurallardan ayrı kuraldır: :has'ı tanımayan tarayıcı virgüllü listenin tamamını atar.</summary>
    [Fact]
    public async Task Acik_bolumle_sayfa_csp_ile_uyumlu_ve_gizli_bolum_kurali_var()
    {
        var (slug, _) = await SeedAsync(_factory);
        var html = await NewClient(_factory).GetStringAsync($"/musteri-kayit/{slug}");
        var doc = await ParseAsync(html);
        doc.GetElementById("companyPart").Should().NotBeNull("iddialar bölüm çizilmiş sayfada");

        Regex.Matches(html, "<[a-z]+[^>]*\\son[a-z]+\\s*=", RegexOptions.IgnoreCase)
            .Should().BeEmpty("satır içi olay işleyicisi yok");
        Regex.Matches(html, "<[a-z]+[^>]*\\sstyle\\s*=", RegexOptions.IgnoreCase)
            .Should().BeEmpty("style özniteliği yok");
        html.Should().NotContainEquivalentOf("javascript:");
        Regex.Matches(html, "<(script|img|iframe|link|embed|object)[^>]*\\s(src|href)\\s*=\\s*\"(https?:)?//",
                RegexOptions.IgnoreCase)
            .Should().BeEmpty("dış kaynak yüklenmiyor");
        foreach (Match form in Regex.Matches(html, "<form[^>]*>"))
        {
            var action = Regex.Match(form.Value, "action=\"([^\"]*)\"").Groups[1].Value;
            action.Should().StartWith("/", "form-action 'self'");
            action.Should().NotStartWith("//");
        }
        Regex.Matches(html, "formaction\\s*=\\s*\"(https?:)?//", RegexOptions.IgnoreCase)
            .Should().BeEmpty();

        var rules = CssRules(doc);
        foreach (var hidden in new[] { "#personalPart[hidden]", "#companyPart[hidden]", "#invAddrPart[hidden]" })
            rules.Should().Contain(r => r.Selectors.Contains(hidden) && r.Body.Contains("display:none"),
                $"{hidden}: kapların ya da çocuklarının display'i [hidden]'ı ezmesin");

        ShouldHaveSeparateFallback(rules, ".seg-row label.is-on", ".seg-row label:has(input:checked)");
        ShouldHaveSeparateFallback(rules, ".seg-row label.is-focus", ".seg-row label:has(input:focus-visible)");
    }

    /// <summary>Radyoyu görünmez yapan kural <c>@supports selector(:has(*))</c> içinde (F2 incelemesi): <c>:has</c>'ı tanımayan
    /// ve JS'i kapalı tarayıcıda seçimi ne :has'lı kural ne JS yedeği (.is-on) gösterir; yerel radyo görünür kalır, seçili tür
    /// görülür. <c>:has</c>'ı tanımayan ama JS'i açık tarayıcıda da yerel radyo görünür, .is-on'lu etiketin içinde yazının
    /// yanında durur: işlevsel, yalnız eski tarayıcılarda, prototipten bilinçli görsel sapma (kabul; F2S incelemesi K6).
    /// Blokta yalnız o kural: seçili ve odaklı segmentin JS yedekleri ve :has'lı kurallar blok dışında, aynı. Razor'da kaçış
    /// <c>@@</c> (sayfanın <c>@@keyframes</c>'i gibi): çizilen HTML'de tek at-işareti.</summary>
    [Fact]
    public async Task Radyoyu_gizleyen_kural_yalniz_has_taniyan_tarayicida_gecerli()
    {
        var (slug, _) = await SeedAsync(_factory);
        var html = await NewClient(_factory).GetStringAsync($"/musteri-kayit/{slug}");

        html.Should().Contain("@supports selector(:has(*))", "Razor'ın kaçışı çizilen HTML'de tek at-işaretine döner")
            .And.NotContain("@@supports");
        var css = StyleText(await ParseAsync(html));
        var block = Regex.Match(css, "@supports selector\\(:has\\(\\*\\)\\)\\s*\\{(?<body>(?:[^{}]|\\{[^{}]*\\})*)\\}");
        block.Success.Should().BeTrue("bölümün stilinde @supports selector(:has(*)) bloğu olmalı");
        var inside = RulesOf(block.Groups["body"].Value);
        inside.Should().ContainSingle("blokta yalnız radyoyu gizleyen kural; JS yedekleri :has'ı tanımayan tarayıcı için dışarıda")
            .Which.Selectors.Should().Equal(".seg-row input");
        inside[0].Body.Should().Contain("opacity:0").And.Contain("position:absolute");
        RulesOf(css.Remove(block.Index, block.Length)).Should().NotContain(r => r.Selectors.Contains(".seg-row input"),
            "blok dışında radyoyu koşulsuz gizleyen kural kalmaz");
    }

    /// <summary>İlk çizim (F2 incelemesi): bölüm sunucudan hidden'sız gelir (JS kapalıyken iki taraf görünür), asıl
    /// syncInvoice sayfanın sonundaki betikte, taslak geri yüklendikten sonra koşar. Arada (yavaş telefonda) bölüm iki
    /// tarafıyla görünüp kapanmasın: içerik ayrıştırılmadan head'deki ".js" kuralları bölüm kökünün özniteliğiyle gizler
    /// (<see cref="Ilk_boyamadan_once_head_betigi_ve_kurallari_secilmeyen_tarafi_gizler"/>); bölümün hemen ardındaki küçük
    /// betik işaretli Kurumsal radyosuna ve "aynı" kutusuna bakıp üç kabın hidden'ını ve kökün iki özniteliğini atar,
    /// disabled'a dokunmaz (onu syncInvoice kurar). JS motoru yok: atamaların
    /// mantığı metinden tam ifadesiyle bağlı (F2S incelemesi S2/K1). Yüklemede ilk çizimin koştuğu (hemen çağrılan
    /// fonksiyon, tek erken dönüş olan koruma, son ve koşulsuz deyim olan ilk çizim çağrısı)
    /// <see cref="Ilk_cizim_betigi_tur_ve_ayni_kutusu_degisince_uc_kabi_yeniden_atar"/>'ta metinden bağlı; bu üç atamanın
    /// dışındaki hidden yazımları (mantıksal bileşik atama: <c>||=</c>, <c>&amp;&amp;=</c>, <c>??=</c>; tırnaklı köşeli ya da
    /// öznitelik biçimi) da orada aranır. Sayfanın betikleri nonce
    /// taşımıyor (CSP <c>script-src 'unsafe-inline'</c>, deploy/Caddyfile): bu betik ana betikle aynı biçimde,
    /// öznitelikleri aynı. Anahtar kapalıyken çizilmez.</summary>
    [Fact]
    public async Task Ilk_cizim_betigi_bolumun_ardinda_uc_kabin_gorunurlugunu_atar()
    {
        var (slug, _) = await SeedAsync(_factory);
        var doc = await GetPageAsync(_factory, slug);

        var firstPaint = FirstPaintScript(doc);
        doc.GetElementById("companyPart")!.NextElementSibling.Should().BeSameAs(firstPaint, "bölümün hemen ardında");
        var text = Text(firstPaint);

        // Beklenen doğruluk tablosu (c: Kurumsal işaretli, s: "kargo adresiyle aynı" işaretli; gizli = hidden true):
        //   Bireysel (c yanlış, s ne olursa olsun):  #personalPart görünür, #companyPart gizli,  #invAddrPart gizli
        //   Kurumsal + aynı (c doğru, s doğru):      #personalPart gizli,  #companyPart görünür, #invAddrPart gizli
        //   Kurumsal + ayrı adres (c doğru, s yanlış): #personalPart gizli, #companyPart görünür, #invAddrPart görünür
        // Yani personalPart.hidden = c, companyPart.hidden = !c, invAddrPart.hidden = !(c && !s) (syncInvoice'ın kuralı).
        // Sağ taraflar boşluğu tekleştirilmiş metinden birebir; ters çevrilmiş bir atama düşer. Atama ifadesi boşluktan
        // bağımsız ve karşılaştırmayı (==) dışarıda tutar: boşluksuz yazılmış dördüncü bir atama da sayılır. Yalnız düz
        // atamayı okur: düz atamanın yerine yazılmış bileşik atama (||= gibi) eksik atama olarak düşer. Eklenmiş mantıksal
        // bileşik atamayı (||=, &&=, ??=) ve tırnaklı 'hidden' dizesiyle yapılan köşeli ya da öznitelik yazımını ikinci test
        // bağlar.
        var c = VarOf(text, "kindCompany");
        var s = VarOf(text, "Input_InvoiceAddressSameAsShipping");
        Regex.Matches(text, "(\\w+)\\.hidden\\s*=(?!=)\\s*([^;]+);")
            .Select(m => (Target: m.Groups[1].Value, Value: m.Groups[2].Value.Trim()))
            .Should().BeEquivalentTo(new[]
                {
                    (Target: VarOf(text, "personalPart"), Value: $"{c}.checked"),
                    (Target: VarOf(text, "companyPart"), Value: $"!{c}.checked"),
                    (Target: VarOf(text, "invAddrPart"), Value: $"!({c}.checked && !{s}.checked)"),
                },
                "üç kabın hidden'ı yalnız Kurumsal radyosuna ve \"aynı\" kutusuna göre, doğruluk tablosuyla atanır:\n" + text);
        // Bölüm kökünün öznitelikleri aynı seçimi izler: head'deki ".js" kuralları onlarla gizliyor, güncellenmezse betik
        // Kurumsal'ı açsa da kural açmazdı. Değerler sunucunun bastığı biçimde (personal | company, true | false).
        var root = VarOf(text, "invoiceSection");
        Regex.Matches(text, "(\\w+)\\.setAttribute\\(\\s*'([^']*)'\\s*,\\s*([^;]+)\\);")
            .Select(m => (Target: m.Groups[1].Value, Name: m.Groups[2].Value, Value: m.Groups[3].Value.Trim()))
            .Should().BeEquivalentTo(new[]
                {
                    (Target: root, Name: "data-kind", Value: $"{c}.checked ? '{IntakeFormModel.InvoiceKindCompany}' : '{IntakeFormModel.InvoiceKindPersonal}'"),
                    (Target: root, Name: "data-same", Value: $"{s}.checked ? 'true' : 'false'"),
                },
                "kökün iki özniteliği yalnız Kurumsal radyosuna ve \"aynı\" kutusuna göre atanır:\n" + text);
        text.Should().NotContain("dataset", "öznitelikler yalnız yukarıdaki iki setAttribute ile yazılır")
            .And.NotContain("removeAttribute", "öznitelik silinmez: head kuralı değeri okur");
        text.Should().NotContain("disabled", "disabled'ı asıl syncInvoice kurar");
        var main = doc.QuerySelectorAll("script").Single(e => e.TextContent.Contains("function syncInvoice"));
        firstPaint.Attributes.Select(a => a.Name).Should().Equal(main.Attributes.Select(a => a.Name),
            "sayfanın betikleriyle aynı biçim: bugün öznitelik yok (CSP 'unsafe-inline', nonce yok)");

        var (offSlug, _) = await SeedAsync(_keyOff);
        (await GetPageAsync(_keyOff, offSlug)).QuerySelectorAll("#intakeForm script")
            .Should().BeEmpty("anahtar kapalıyken ilk çizim betiği çizilmez");
    }

    /// <summary>İlk çizim betiği iki radyonun ve "aynı" kutusunun change'ine de bağlanır (F2S incelemesi K2): asıl betik
    /// oraya varmadan düşerse de Kurumsal'a dokunmak Kurumsal alanlarını açar. Dinleyici üç hidden atamasını ve bölüm kökünün
    /// iki özniteliğini (data-kind, data-same; head'deki ".js" kuralları onlarla gizler) taşıyan tek fonksiyondur (mantığı
    /// <see cref="Ilk_cizim_betigi_bolumun_ardinda_uc_kabin_gorunurlugunu_atar"/>'ta), yüklemede de bir kez koşar; betikte
    /// başka setAttribute yok. O fonksiyonun dışında hidden'a yazılmadığı şu biçimlerle bağlı (F5S incelemesi K2): sayım düz ve bileşik
    /// atamayı (<c>||=</c>, <c>&amp;&amp;=</c>, <c>??=</c>) sayar, karşılaştırmayı (<c>==</c>, <c>===</c>) saymaz; köşeli
    /// atamaya ve öznitelik yazımına (<c>setAttribute</c>, <c>toggleAttribute</c>) karşı betikte <c>'hidden'</c> ya da
    /// <c>"hidden"</c> dizesi yok. Betikte iki dinleyici kaydı var, ikisi de change: iki radyoya ortak (seçilen radyo change
    /// alır, bırakılan almaz) ve "aynı" kutusuna. disabled'a dokunmaz; asıl syncInvoice aynı change'lerde her şeyi kurar.
    /// Yüklemede ilk çizimin koştuğu metinden üç özellikle bağlı (JS motoru yok; F4S ve F5S incelemeleri K1): metin hemen
    /// çağrılan bir fonksiyondur (<c>(function () {</c> … <c>})();</c>); betikteki tek <c>return</c> korumanınkidir, yani
    /// erken dönüş yalnız yedi öğeden (altısı ve bölüm kökü) biri eksikse olur; ilk çizim çağrısı fonksiyonun son ve
    /// koşulsuz deyimidir, yani
    /// korumadan ve iki dinleyici kaydından sonra gelir: metin "aynı" kutusunun kaydı, çağrı ve <c>})();</c> ile biter
    /// (koşula bağlanmış çağrı düşer). Betikte yorum da yoktur (F6S incelemesi S1/K1): boşluk tekleşince satır sınırı
    /// kaybolur, önceki deyimle aynı satırda başlayan bir satır yorumu çağrıyı, korumayı ya da bir kaydı metinden
    /// görünmeden kapatabilirdi.</summary>
    [Fact]
    public async Task Ilk_cizim_betigi_tur_ve_ayni_kutusu_degisince_uc_kabi_yeniden_atar()
    {
        var (slug, _) = await SeedAsync(_factory);
        var text = Text(FirstPaintScript(await GetPageAsync(_factory, slug)));
        var personal = VarOf(text, "kindPersonal");
        var company = VarOf(text, "kindCompany");
        var same = VarOf(text, "Input_InvoiceAddressSameAsShipping");

        text.Should().StartWith("(function () {", "betik bir fonksiyon ifadesidir:\n" + text)
            .And.EndWith("})();", "ve hemen çağrılır: çağrısız fonksiyon ifadesi hiç koşmaz");
        text.Should().NotContain("//", "betikte satır yorumu yok: boşluk tekleşince satır sınırı kaybolur, önceki deyimle aynı "
                + "satırda başlayan bir yorum çağrıyı, korumayı ya da bir kaydı metinden görünmeden kapatabilirdi")
            .And.NotContain("/*", "blok yorumu da yok (betiğin açıklaması çizilmeyen Razor yorumunda)");
        var root = VarOf(text, "invoiceSection");
        var guard = $"if (!{personal} || !{company} || !{same} || !{VarOf(text, "personalPart")} || "
                    + $"!{VarOf(text, "companyPart")} || !{VarOf(text, "invAddrPart")} || !{root}) return;";
        text.Should().Contain(guard,
            "erken dönüş yalnız yedi öğeden (altı ve bölüm kökü) biri eksikse; olumlu ya da ters bir koruma betiği bölüm "
            + "çizilmişken de durdururdu");
        Regex.Matches(text, "\\breturn\\b").Should().ContainSingle(
            "tek erken dönüş korumadır: korumanın ardında ya da ilk çizimden önce ikinci bir return çizimi atlatırdı:\n" + text);

        // hidden yazımı: düz ve bileşik atama (||=, &&=, ??=); karşılaştırma (==, ===) sayılmaz.
        const string hiddenWrite = "\\.hidden\\s*(?:\\|\\||&&|\\?\\?)?=(?!=)";
        var paintMatch = Regex.Matches(text, "function (\\w+) ?\\(\\) ?\\{([^{}]*)\\}")
            .Where(m => Regex.Matches(m.Groups[2].Value, hiddenWrite).Count == 3)
            .Should().ContainSingle("üç hidden ataması tek fonksiyonda; ilk çizim de dinleyiciler de onu çağırır:\n" + text)
            .Subject;
        var paint = paintMatch.Groups[1].Value;
        Regex.Matches(text, hiddenWrite).Should().HaveCount(3, "o fonksiyonun dışında hidden ataması yok (bileşik atama dahil)");
        // Kökün iki özniteliği de aynı fonksiyonda (ilk çizimde ve her change'te kaplarla birlikte güncellenir), dışında yok.
        Regex.Matches(paintMatch.Groups[2].Value, $"\\b{root}\\.setAttribute\\(").Should().HaveCount(2,
            "data-kind ve data-same üç hidden atamasıyla aynı fonksiyonda:\n" + text);
        Regex.Matches(text, "setAttribute\\(").Should().HaveCount(2, "o fonksiyonun dışında öznitelik yazımı yok");
        text.Should().NotContain("'hidden'",
                "hidden köşeli atamayla ya da öznitelik olarak (setAttribute, toggleAttribute) da yazılmaz")
            .And.NotContain("\"hidden\"", "çift tırnaklı dizeyle de");
        Regex.Matches(text, "addEventListener\\(").Should().HaveCount(2, "iki dinleyici kaydı: radyolar ve \"aynı\" kutusu");
        var radios = Regex.Match(text,
            "\\[ ?" + personal + ", ?" + company + " ?\\]\\.forEach\\(function ?\\((?<r>\\w+)\\) ?\\{ ?\\k<r>\\.addEventListener\\("
            + "'change', ?" + paint + "\\); ?\\}\\);");
        radios.Success.Should().BeTrue("iki radyonun change'i üç kabı yeniden atar:\n" + text);
        var sameListener = $"{same}.addEventListener('change', {paint});";
        text.Should().Contain(sameListener, "\"aynı\" kutusunun change'i de");
        var call = $"{paint}();";
        text.Should().Contain(call, "yüklemede bir kez koşar: ilk çizim");
        text.Should().EndWith($"{sameListener} {call} }})();",
            "ilk çizim, hemen çağrılan fonksiyonun son ve koşulsuz deyimi: yoruma alınmış ya da koşula bağlanmış çağrı koşmaz:\n"
            + text);
        var callAt = text.IndexOf(call, StringComparison.Ordinal);
        callAt.Should().BeGreaterThan(text.IndexOf(guard, StringComparison.Ordinal),
            "ilk çizim korumadan sonra: öğeler varken koşar");
        callAt.Should().BeGreaterThan(radios.Index, "ilk çizim radyoların dinleyicisi kurulduktan sonra")
            .And.BeGreaterThan(text.IndexOf(sameListener, StringComparison.Ordinal),
                "ve \"aynı\" kutusunun dinleyicisi kurulduktan sonra");
        text.Should().NotContain("disabled", "disabled'a dokunmaz");
    }

    /// <summary>Gizlemenin üç kuralının seçicileri (head'deki stil): <c>.js</c> + bölüm kökünün sunucunun bastığı
    /// öznitelikleri.</summary>
    private static readonly string[] FirstPaintHideSelectors =
    [
        ".js #invoiceSection[data-kind=\"personal\"] #companyPart",
        ".js #invoiceSection[data-kind=\"company\"] #personalPart",
        ".js #invoiceSection[data-same=\"true\"] #invAddrPart",
    ];

    /// <summary>İlk çizim içerikten önce (plan Görev 12 Step 4 "yavaş telefonda bölüm ilk çizimde açılıp kapanmaz"; uçtan
    /// uca turu B5): bölümün ardındaki betik ancak büyük bölümün (fatura ilçesi seçimi bütün ilçeleri taşır) sonunda koşar,
    /// ayrıştırıcı ortada durunca tarayıcı yarım bölümü boyuyordu. Gizleme bu yüzden head'de kurulur: head'in başındaki betik
    /// (meta charset'in ardında, her stilden ve body'den önce) belge köküne "js" sınıfını koyar; head'deki üç kural ".js" +
    /// bölüm kökünün data-kind / data-same özniteliğiyle seçilmeyen tarafı ve ayrı fatura adresini gizler. Kurallar :has'sız,
    /// supports ve media bloklarının dışında: her tarayıcıda geçerli. JS motoru yok: kuralların seçicileri çizilen belgede
    /// AngleSharp'la eşlenir, doğruluk tablosu kökün öznitelikleri değiştirilerek sınanır (kap ya da atası eşleşirse gizli);
    /// "js" sınıfı yokken (JS kapalı ya da betiği koşamayan tarayıcı) hiçbir kap gizlenmez, iki taraf görünür.</summary>
    [Fact]
    public async Task Ilk_boyamadan_once_head_betigi_ve_kurallari_secilmeyen_tarafi_gizler()
    {
        var (slug, _) = await SeedAsync(_factory);
        var html = await NewClient(_factory).GetStringAsync($"/musteri-kayit/{slug}");
        var doc = await ParseAsync(html);

        var head = doc.Head!;
        var headScript = head.QuerySelectorAll("script").Should().ContainSingle("head'de yalnız ilk çizim betiği").Subject;
        head.FirstElementChild!.GetAttribute("charset").Should().Be("utf-8");
        head.FirstElementChild.NextElementSibling.Should().BeSameAs(headScript, "betik head'in başında: meta charset'in ardında");
        Text(headScript).Should().StartWith("if (document.addEventListener) { document.documentElement.className += ' js'; ",
            "betik önce sınıfı koyar; bölümün betiğini koşamayacak kadar eski tarayıcıda koymaz (iki taraf görünür kalır). "
            + $"Betiğin tamamı (change dinleyicisi dahil) {nameof(Head_betigi_yuklenirken_secimi_bolum_kokune_yazar)}'da birebir");
        headScript.Attributes.Select(a => a.Name).Should().BeEmpty("sayfanın öbür betikleri gibi: CSP 'unsafe-inline', nonce yok");
        var scriptAt = html.IndexOf("document.documentElement.className += ' js'", StringComparison.Ordinal);
        scriptAt.Should().BePositive();
        scriptAt.Should().BeLessThan(html.IndexOf("<style", StringComparison.Ordinal), "sınıf her stilden önce konur")
            .And.BeLessThan(html.IndexOf("<body", StringComparison.Ordinal), "ve body'den önce");

        var css = StyleText(doc);
        var outside = RulesOf(Regex.Replace(css, "@(supports|media)[^{]*\\{(?:[^{}]|\\{[^{}]*\\})*\\}", ""));
        foreach (var selector in FirstPaintHideSelectors)
            outside.Should().Contain(r => r.Selectors.Contains(selector) && r.Body == "display:none;",
                $"{selector}: supports ve media bloklarının dışında, her tarayıcıda geçerli bir gizleme kuralı");
        RulesOf(css).SelectMany(r => r.Selectors).Where(s => s.StartsWith(".js ", StringComparison.Ordinal))
            .Should().BeEquivalentTo(FirstPaintHideSelectors, "\".js\" ile başlayan başka kural yok");
        outside.Where(r => r.Selectors.Any(s => s.StartsWith(".js ", StringComparison.Ordinal)))
            .Should().AllSatisfy(r => r.Selectors.Should().NotContain(s => s.Contains(":has"),
                ":has'lı seçiciyle aynı listede olsaydı :has'ı tanımayan tarayıcı gizlemeyi de atardı"));
        doc.QuerySelectorAll("style").Where(s => s.TextContent.Contains(".js #invoiceSection")).Should().ContainSingle()
            .Which.ParentElement.Should().BeSameAs(head, "kurallar head'de: bölümün ilk boyamasından önce yüklü");

        var root = doc.GetElementById("invoiceSection")!;
        var parts = new[] { "personalPart", "companyPart", "invAddrPart" }.Select(id => doc.GetElementById(id)!).ToList();
        string[] HiddenParts(bool js, string kind, string same)
        {
            if (js) doc.DocumentElement.ClassList.Add("js"); else doc.DocumentElement.ClassList.Remove("js");
            root.SetAttribute("data-kind", kind);
            root.SetAttribute("data-same", same);
            return parts.Where(p => AncestorsAndSelf(p).Any(e => FirstPaintHideSelectors.Any(e.Matches)))
                .Select(p => p.Id!).ToArray();
        }

        var company = IntakeFormModel.InvoiceKindCompany;
        var personal = IntakeFormModel.InvoiceKindPersonal;
        HiddenParts(true, personal, "true").Should().Equal(new[] { "companyPart", "invAddrPart" },
            "Bireysel: Kurumsal tarafı ve içindeki ayrı fatura adresi gizli, TC Kimlik No görünür");
        HiddenParts(true, personal, "false").Should().Equal(new[] { "companyPart", "invAddrPart" },
            "Bireysel'de \"aynı\" kutusu bir şey açmaz");
        HiddenParts(true, company, "true").Should().Equal(new[] { "personalPart", "invAddrPart" },
            "Kurumsal + aynı adres: TC Kimlik No ve ayrı fatura adresi gizli");
        HiddenParts(true, company, "false").Should().Equal(new[] { "personalPart" },
            "Kurumsal + ayrı adres: yalnız TC Kimlik No gizli");
        foreach (var (kind, same) in new[] { (personal, "true"), (personal, "false"), (company, "true"), (company, "false") })
            HiddenParts(false, kind, same).Should().BeEmpty(
                $"\"js\" sınıfı yokken ({kind}, aynı={same}) hiçbir kap gizlenmez: JS kapalıyken iki taraf görünür");
    }

    /// <summary>Yükleme sürerken dokunulan seçim hemen görünür (Görev 12 uçtan uca turu, B5 incelemesi): bölümün ardındaki
    /// betik ancak bölümün sonunda koşar; ona dek tür radyosunun ve "aynı" kutusunun change'ini dinleyen yoktu, Kurumsal'a
    /// dokunan kullanıcı TC Kimlik No'yu görmeye devam ediyordu (head kuralları sunucunun bastığı data-kind'ı okur). head
    /// betiği bu yüzden belge üzerinde, yakalama evresinde (üçüncü değişken true) tek bir change dinleyicisi kurar: türün iki
    /// radyosundan biri değişince kökün data-kind'ını, "aynı" kutusu değişince data-same'ini yazar. Öğe henüz yoksa sessizce
    /// geçer: kök yoksa erken döner; ayrıştırılmamış radyo ya da kutu olayın hedefi olamaz (null'la eşitlik tutmaz), Kurumsal
    /// radyosu henüz yoksa tür Bireysel yazılır. Değerler sunucunun bastığı biçimde, bölümün ardındaki betiğin (paintParts) ve
    /// syncInvoice'ın kuralıyla aynı (onların ifadeleri <see cref="Ilk_cizim_betigi_bolumun_ardinda_uc_kabin_gorunurlugunu_atar"/>
    /// ve <see cref="Asil_betik_secimi_bolum_kokune_yazar_taslaktan_sonra"/>'da): onlar sonra aynı değeri yeniden yazar, çift
    /// yazım zararsız. Dinleyici hidden'a, disabled'a ve sınıfa dokunmaz; sınıf gibi yalnız addEventListener'ı olan tarayıcıda
    /// kurulur. Betik yorumsuz: boşluk tekleşince satır sınırı kaybolur. JS motoru yok: metin birebir; hedeflediği kimlikler
    /// çizilen belgede bölüm kökü, türün iki radyosu ve "aynı" kutusu.</summary>
    [Fact]
    public async Task Head_betigi_yuklenirken_secimi_bolum_kokune_yazar()
    {
        var (slug, _) = await SeedAsync(_factory);
        var doc = await GetPageAsync(_factory, slug);
        var text = Text(doc.Head!.QuerySelectorAll("script").Should().ContainSingle("head'de yalnız ilk çizim betiği").Subject);

        var root = VarOf(text, "invoiceSection");
        var personal = VarOf(text, "kindPersonal");
        var company = VarOf(text, "kindCompany");
        var same = VarOf(text, "Input_InvoiceAddressSameAsShipping");
        var listener = Regex.Match(text, "document\\.addEventListener\\('change', function \\((?<e>\\w+)\\) \\{");
        listener.Success.Should().BeTrue("belge üzerinde change dinleyicisi olmalı:\n" + text);
        var e = listener.Groups["e"].Value;
        var (c, p) = (IntakeFormModel.InvoiceKindCompany, IntakeFormModel.InvoiceKindPersonal);
        text.Should().Be(
            "if (document.addEventListener) { document.documentElement.className += ' js'; "
            + $"document.addEventListener('change', function ({e}) {{ "
            + $"var {root} = document.getElementById('invoiceSection'); var {personal} = document.getElementById('kindPersonal'); "
            + $"var {company} = document.getElementById('kindCompany'); "
            + $"var {same} = document.getElementById('Input_InvoiceAddressSameAsShipping'); "
            + $"if (!{root}) return; "
            + $"if ({e}.target === {personal} || {e}.target === {company}) "
            + $"{root}.setAttribute('data-kind', {company} && {company}.checked ? '{c}' : '{p}'); "
            + $"if ({e}.target === {same}) {root}.setAttribute('data-same', {same}.checked ? 'true' : 'false'); "
            + "}, true); }",
            "sınıf bir kez konur; dinleyici yalnız türün radyosu değişince data-kind'ı, \"aynı\" kutusu değişince data-same'i "
            + "bölümün betiğinin kuralıyla yazar, başka hiçbir şeye dokunmaz");
        text.Should().EndWith("}, true); }", "dinleyici yakalama evresinde: hedefin kendi dinleyicilerinden önce koşar, "
            + "kabarcık evresinde durdurulan bir olayda da kök güncellenir");
        text.Should().NotContain("//").And.NotContain("/*", "betikte yorum yok; açıklaması çizilmeyen Razor yorumunda");

        // Hedeflediği kimlikler bölümün öğeleri: kök, türün iki radyosu (Bireysel, Kurumsal) ve "aynı" kutusu, hepsi kökün içinde.
        var section = doc.QuerySelectorAll("#invoiceSection").Should().ContainSingle("bölüm kökü").Subject;
        doc.QuerySelectorAll("[name='Input.InvoiceKind']").Select(r => r.Id).Should()
            .Equal(new[] { "kindPersonal", "kindCompany" }, "türün iki radyosu var, dinleyici ikisini de hedefliyor");
        foreach (var (id, value) in new[] { ("kindPersonal", p), ("kindCompany", c) })
        {
            var radio = Input(doc, id);
            radio.Type.Should().Be("radio", id);
            radio.Value.Should().Be(value, $"{id}: data-kind'a yazılan değer radyonun değeri");
            AncestorsAndSelf(radio).Should().Contain(section, $"{id} bölüm kökünün içinde");
        }
        Checkbox(section, "Input.InvoiceAddressSameAsShipping").Id.Should()
            .Be("Input_InvoiceAddressSameAsShipping", "dinleyici \"aynı\" kutusunu bu kimlikle buluyor; kutu kökün içinde");
    }

    /// <summary>Asıl betiğin syncInvoice'ı da kökün özniteliklerini seçime göre yazar (head kuralları onlarla gizler): taslaktan
    /// geri gelen (OAuth dönüşü) ya da sonradan seçilen taraf açılır. syncInvoice taslak geri yüklendikten SONRA koşar: OAuth
    /// dönüşünde sunucu Bireysel çizer, taslak Kurumsal'ı geri koyar, kök onu izler. Bölüm kökü olmayan sayfada fatura kodu
    /// atlanır (invoiceOn).</summary>
    [Fact]
    public async Task Asil_betik_secimi_bolum_kokune_yazar_taslaktan_sonra()
    {
        var (slug, _) = await SeedAsync(_factory);
        var script = ScriptOf(await GetPageAsync(_factory, slug));

        script.Should().Contain("var invoiceSection = document.getElementById('invoiceSection');")
            .And.Contain("var invoiceOn = !!(kindPersonal && kindCompany && personalPart && companyPart && invAddrPart && invoiceSection);")
            .And.Contain("var sameAddr = document.getElementById('Input_InvoiceAddressSameAsShipping');");
        var syncAt = script.IndexOf("function syncInvoice()", StringComparison.Ordinal);
        syncAt.Should().BePositive();
        var sync = BlockAt(script, syncAt);
        sync.Should().Contain("var company = kindCompany.checked;")
            .And.Contain($"invoiceSection.setAttribute('data-kind', company ? '{IntakeFormModel.InvoiceKindCompany}' : '{IntakeFormModel.InvoiceKindPersonal}');")
            .And.Contain("invoiceSection.setAttribute('data-same', sameAddr.checked ? 'true' : 'false');");

        var restoredAt = script.IndexOf("sessionStorage.removeItem(DRAFT_KEY); // tek kullanımlık", StringComparison.Ordinal);
        restoredAt.Should().BePositive("taslak geri yüklemesinin sonu");
        script.LastIndexOf("syncInvoice();", StringComparison.Ordinal).Should().BeGreaterThan(restoredAt,
            "yüklemedeki syncInvoice taslak geri yüklendikten sonra: geri gelen seçim kökü de belirler");
    }

    public static TheoryData<string, string, bool> RenderedChoiceCases => new()
    {
        { "ilk-get", IntakeFormModel.InvoiceKindPersonal, true },
        { "kurumsal-ayni-adres-hatali", IntakeFormModel.InvoiceKindCompany, true },
        { "kurumsal-ayri-adres-hatali", IntakeFormModel.InvoiceKindCompany, false },
        { "bireysel-hatali", IntakeFormModel.InvoiceKindPersonal, true },
    };

    /// <summary>Bölüm kökü sunucunun çizdiği seçimi taşır: ilk GET (Bireysel, aynı adres), sunucunun Kurumsal'la yeniden
    /// çizdiği sayfa (aynı adresle ve ayrı adresle) ve Bireysel'in yeniden çizimi (Kurumsal değerleri de postalanmış). Head
    /// kuralları bunlarla gizlediği için yeniden çizilen Kurumsal sayfada TC Kimlik No ilk boyamada da kapalıdır.</summary>
    [Theory]
    [MemberData(nameof(RenderedChoiceCases))]
    public async Task Bolum_koku_sunucunun_cizdigi_secimi_tasir(string scenario, string kind, bool same)
    {
        var (slug, customerId) = await SeedAsync(_factory);
        IDocument doc;
        if (scenario == "ilk-get")
            doc = await GetPageAsync(_factory, slug);
        else
        {
            (string Key, string Value)[] fields = scenario switch
            {
                "kurumsal-ayni-adres-hatali" =>
                [
                    .. CompanyValues(TestVkn.WithWrongCheckDigit()),
                    ("Input.InvoiceAddressSameAsShipping", "true"), ("Input.InvoiceAddressSameAsShipping", "false"),
                ],
                "kurumsal-ayri-adres-hatali" => [.. CompanyValues(TestVkn.WithWrongCheckDigit()), .. SeparateAddress()],
                "bireysel-hatali" =>
                [
                    .. CompanyValues(TestVkn.NewValid()).Where(f => f.Key != "Input.InvoiceKind"),
                    ("Input.InvoiceKind", IntakeFormModel.InvoiceKindPersonal), ("Input.Email", BadEmail),
                ],
                _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "bilinmeyen senaryo"),
            };
            var resp = await SubmitAsync(_factory, slug, fields);
            resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{scenario}: sayfa yeniden çizilir");
            doc = await ParseAsync(await resp.Content.ReadAsStringAsync());
            (await RowsAsync(_factory, customerId)).Should().BeEmpty();
        }

        ShouldCarryRenderedChoices(doc, kind, same);
    }

    /// <summary>Telefonda (Görev 12 uçtan uca turu, 390 genişlik) Kurumsal tarafın iki üst satırı tek sütun: Firma Adı tam
    /// genişlik (uzun unvan yarım kutuda kesiliyordu), VKN'nin "Vergi numarası geçersiz…" iletisi yarım sütunda dört satıra
    /// kırılmaz. Kırılma noktası kartın en geniş hâlinin (.wrap 480) hemen altı: masaüstünde iki sütun (prototip) değişmez.
    /// Ayrı fatura adresinin il | ilçe satırı (#invAddrPart) kargo adresininki gibi iki sütun kalır: seçici yalnız
    /// #companyPart'ın doğrudan çocuğu olan iki satırı alır. Tek sütunda E-fatura kutusu Firma Adı'nın altına iner: üst
    /// boşluğu (iki sütunda girdiyle hizalayan) sıfırlanır, alt boşluğu öbür kutularınki (10).</summary>
    [Fact]
    public async Task Telefonda_kurumsal_ust_satirlar_tek_sutun()
    {
        var (slug, _) = await SeedAsync(_factory);
        var doc = await GetPageAsync(_factory, slug);
        var css = StyleText(doc);

        RulesOf(css).Should().Contain(r => r.Selectors.Contains(".wrap") && r.Body.Contains("max-width:480px"),
            "kartın en geniş hâli 480: kırılma noktası onun hemen altı");
        var block = Regex.Match(css, "@media \\(max-width: 479\\.98px\\)\\s*\\{(?<body>(?:[^{}]|\\{[^{}]*\\})*)\\}");
        block.Success.Should().BeTrue("bölümün stilinde telefon bloğu olmalı");
        var inside = RulesOf(block.Groups["body"].Value);
        inside.Select(r => string.Join(", ", r.Selectors))
            .Should().Equal(new[] { "#companyPart > .row2", ".chk-cell", ".chk-cell .check" }, "blokta yalnız bu üç kural");
        inside[0].Body.Should().Be("grid-template-columns:1fr;gap:0;", "iki üst satır tek sütun, satır arası .field'ın boşluğu");
        inside[1].Body.Should().Be("padding-top:0;");
        inside[2].Body.Should().Be("margin-bottom:10px;");
        RulesOf(css.Remove(block.Index, block.Length))
            .Should().Contain(r => r.Selectors.Contains(".row2") && r.Body.Contains("grid-template-columns:1fr1fr"),
                "blok dışında .row2 iki sütun: masaüstü düzeni değişmez")
            .And.NotContain(r => r.Selectors.Any(s => s.Contains("#companyPart > .row2")), "tek sütun yalnız telefonda");

        var rows = doc.QuerySelectorAll("#companyPart > .row2").ToList();
        rows.Should().HaveCount(2, "seçici Kurumsal tarafın iki üst satırını alır");
        rows[0].QuerySelectorAll("[name]").Select(e => e.GetAttribute("name"))
            .Should().Equal("Input.InvoiceTaxNumber", "Input.InvoiceTaxOffice");
        rows[1].QuerySelectorAll("[name]").Select(e => e.GetAttribute("name")).Distinct()
            .Should().Equal("Input.InvoiceTitle", "Input.InvoiceEInvoiceDeclared");
        doc.QuerySelectorAll("#invAddrPart .row2").Should().ContainSingle()
            .Which.Matches("#companyPart > .row2").Should().BeFalse("ayrı fatura adresinin il | ilçe satırı iki sütun kalır");
    }

    // ─── İstemci aynası ─────────────────────────────────────────────────────

    /// <summary>Odaklı segmentin JS yedeği (.is-focus) yalnız görünür odakta konur (F2 incelemesi): :focus-visible'ı tanıyan
    /// tarayıcıda dokunuşta halka çıkmaz (:has'lı kural da yalnız :focus-visible'da çizer). Tanımayan tarayıcıda matches
    /// atar; hata yakalanır, varsayılan true ile yedek eskisi gibi konur. blur kaldırmaya devam eder.</summary>
    [Fact]
    public async Task Odak_yedegi_yalniz_gorunur_odakta_konur()
    {
        var (slug, _) = await SeedAsync(_factory);
        var script = ScriptOf(await GetPageAsync(_factory, slug));

        var focusAt = script.IndexOf("r.addEventListener('focus'", StringComparison.Ordinal);
        focusAt.Should().BePositive("radyoların focus dinleyicisi");
        var blurAt = script.IndexOf("r.addEventListener('blur'", focusAt, StringComparison.Ordinal);
        blurAt.Should().BeGreaterThan(focusAt, "blur dinleyicisi focus'unkinin ardında");
        var focus = script[focusAt..blurAt];
        Regex.IsMatch(focus,
                "var\\s+(?<v>\\w+)\\s*=\\s*true\\s*;\\s*try\\s*\\{\\s*\\k<v>\\s*=\\s*r\\.matches\\(\\s*':focus-visible'\\s*\\)\\s*;?\\s*\\}"
                + "\\s*catch\\s*\\(\\s*\\w+\\s*\\)\\s*\\{\\s*\\}\\s*if\\s*\\(\\s*\\k<v>\\s*\\)\\s*r\\.parentNode\\.classList\\.add\\(\\s*'is-focus'\\s*\\)")
            .Should().BeTrue("is-focus yalnız :focus-visible eşleşince konur, matches atarsa varsayılan true ile:\n" + focus);
        Regex.Matches(focus, "classList\\.add\\(\\s*'is-focus'\\s*\\)").Should().ContainSingle("koşulsuz ikinci ekleme yok");
        var blurEnd = script.IndexOf("});", blurAt, StringComparison.Ordinal);
        blurEnd.Should().BeGreaterThan(blurAt);
        script[blurAt..blurEnd].Should().Contain("r.parentNode.classList.remove('is-focus')", "blur kaldırmaya devam eder");
    }

    /// <summary>Sunucu tek otoritedir; istemci aynası aynı iletileri birebir gösterir (spec §6; hız sınırı hatalı denemeleri
    /// de saydığı için ayna şart). İletiler betikte tam metin dize olarak durur, parça birleştirmeyle değil. VKN/TCKN'nin altı
    /// iletisi vergi nosunun aynası taxNoError'un içinde aranır: şahıs şirketinin iki TCKN iletisi Bireysel tarafın
    /// tcknError'undakilerle harfi harfine aynı (Görev 12 uçtan uca turu), betiğin tamamında aramak taxNoError'da eski metin
    /// kalsa da geçerdi. Uzunluk iletisi de 11 haneyi aynı yazımla anar ("TC Kimlik No", alanın etiketi); taxNoError'da eski
    /// küçük harfli yazım ("TC kimlik no") hiçbir iletide kalmaz.</summary>
    [Fact]
    public async Task Istemci_aynasi_sunucunun_iletilerini_birebir_tasir()
    {
        var (slug, _) = await SeedAsync(_factory);
        var script = ScriptOf(await GetPageAsync(_factory, slug));
        var taxNoAt = script.IndexOf("function taxNoError(", StringComparison.Ordinal);
        taxNoAt.Should().BePositive("vergi nosunun istemci aynası");
        var taxNoError = BlockAt(script, taxNoAt);

        foreach (var message in new[]
                 {
                     VknValidator.RequiredMessage, VknValidator.DigitsMessage, VknValidator.LengthMessage,
                     VknValidator.VknInvalidMessage, VknValidator.SoleLeadingZeroMessage, VknValidator.SoleInvalidMessage,
                 })
            taxNoError.Should().Contain($"'{message}'", $"taxNoError sunucunun iletisini birebir taşır: {message}");
        Regex.Matches(taxNoError, "\\btc kimlik no\\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Select(m => m.Value).Should().NotBeEmpty().And.OnlyContain(v => v == "TC Kimlik No",
                "taxNoError'da eski yazım (\"TC kimlik no\") kalmaz: üç ileti de alanın etiketindeki yazımla");
        foreach (var message in new[]
                 {
                     CompanyInvoiceRules.TaxOfficeRequiredMessage, CompanyInvoiceRules.TitleRequiredMessage,
                     CompanyInvoiceRules.InvoiceCityRequiredMessage, CompanyInvoiceRules.InvoiceDistrictRequiredMessage,
                     CompanyInvoiceRules.InvoiceAddressRequiredMessage,
                 })
            script.Should().Contain($"'{message}'", $"istemci aynası sunucunun iletisini birebir taşır: {message}");
    }

    /// <summary>Taslak (sessionStorage) firma adını, vergi dairesini, seçilen fatura türünü, kutuları ve fatura adresini
    /// taşır; VKN/TCKN ve TC Kimlik No taşımaz (spec §6). Taslağı yazan dinleyici ve geri yükleme seçimleri de işler;
    /// fatura ilçesi kargo ilçesi gibi il geri yüklendikten sonra daraltılır.</summary>
    [Fact]
    public async Task Taslak_vergi_nosunu_icermez_secimleri_ve_fatura_adresini_icerir()
    {
        var (slug, _) = await SeedAsync(_factory);
        var doc = await GetPageAsync(_factory, slug);
        var script = ScriptOf(doc);

        var fields = ArrayOf(script, "DRAFT_FIELDS");
        var choices = ArrayOf(script, "DRAFT_CHOICES");
        fields.Should().Contain(new[]
        {
            "Input.FullName", "Input.Email", "Input.City", "Input.District", "Input.Address", "Input.Phone",
            "Input.InstagramUsername", "Input.TikTokUsername",
        }, "bugünkü taslak alanları yerinde");
        fields.Should().Contain(new[]
        {
            "Input.InvoiceTitle", "Input.InvoiceTaxOffice", "Input.InvoiceCity", "Input.InvoiceDistrict",
            "Input.InvoiceAddress",
        });
        choices.Should().Equal("Input.InvoiceKind", "Input.InvoiceEInvoiceDeclared", "Input.InvoiceAddressSameAsShipping");
        fields.Concat(choices).Should().NotContain(new[] { "Input.InvoiceTaxNumber", "Input.Tckn" },
            "VKN/TCKN ve TC Kimlik No taslağa girmez");
        script.Should().NotContain("Input.InvoiceTaxNumber", "betik vergi nosuna adıyla hiç dokunmaz; taslağa giremez");
        foreach (var name in fields.Concat(choices))
            doc.QuerySelectorAll($"[name='{name}']").Should().NotBeEmpty($"taslaktaki {name} sayfada bir alan");

        var saveAt = script.IndexOf("sessionStorage.setItem(DRAFT_KEY", StringComparison.Ordinal);
        saveAt.Should().BePositive();
        var writerAt = script.LastIndexOf("querySelectorAll('.link-start, .keep-draft')", saveAt, StringComparison.Ordinal);
        writerAt.Should().BePositive("taslağı yazan dinleyicinin seçicisi yerinde");
        script[writerAt..saveAt].Should().Contain("DRAFT_FIELDS.forEach").And.Contain("DRAFT_CHOICES.forEach",
            "taslağı yazan dinleyici seçimleri de yazar");

        var loadAt = script.IndexOf("sessionStorage.getItem(DRAFT_KEY)", StringComparison.Ordinal);
        loadAt.Should().BePositive();
        var loadEnd = script.IndexOf("sessionStorage.removeItem(DRAFT_KEY)", loadAt, StringComparison.Ordinal);
        loadEnd.Should().BePositive();
        script[loadAt..loadEnd].Should().Contain("DRAFT_CHOICES.forEach", "geri yükleme seçimleri de geri koyar")
            .And.Contain("draft['Input.InvoiceDistrict']", "fatura ilçesi il geri yüklendikten sonra daraltılarak");
    }

    // ─── Yeniden çizim ──────────────────────────────────────────────────────

    // Satırlar üretilen numarayı değil etiketini taşır (InputOf): xUnit satırın değerini testin görünen adına koyar.
    public static TheoryData<string, string, string> ServerMessageCases => new()
    {
        { "Input.InvoiceTaxNumber", "vkn-kontrol-hanesi-bozuk", VknValidator.VknInvalidMessage },
        { "Input.InvoiceTaxOffice", "", CompanyInvoiceRules.TaxOfficeRequiredMessage },
        { "Input.InvoiceCity", "", CompanyInvoiceRules.InvoiceCityRequiredMessage },
    };

    /// <summary>JS kapalıyken ya da ayna atlatılınca karar sunucunun: iletisi alanın kendi hata kutusunda görünür, kayıt
    /// açılmaz. Fatura adresi alanlarının satırında "kargo adresiyle aynı" işaretsiz gider (yalnız gizli "false"), öbür
    /// adres alanları geçerli.</summary>
    [Theory]
    [MemberData(nameof(ServerMessageCases))]
    public async Task Sunucu_iletisi_alanin_err_kutusunda_gorunur(string field, string label, string message)
    {
        var (slug, customerId) = await SeedAsync(_factory);
        var separateAddress = field is "Input.InvoiceCity" or "Input.InvoiceDistrict" or "Input.InvoiceAddress";
        var address = separateAddress
            ? SeparateAddress()
            : [("Input.InvoiceAddressSameAsShipping", "true"), ("Input.InvoiceAddressSameAsShipping", "false")];
        var fields = CompanyValues(TestVkn.NewValid()).Concat(address)
            .Where(f => f.Key != field)
            .Append((field, InputOf(label)))
            .ToArray();

        var resp = await SubmitAsync(_factory, slug, fields);

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "hatalı Kurumsal gönderim sayfayı yeniden çizer");
        var doc = await ParseAsync(await resp.Content.ReadAsStringAsync());
        var input = doc.QuerySelectorAll($"[name='{field}']").Should().ContainSingle().Subject;
        var box = input.Closest(".field")!.QuerySelector(".err")!;
        box.GetAttribute("data-valmsg-for").Should().Be(field);
        box.TextContent.Trim().Should().Be(message);
        ShouldCarryRenderedChoices(doc, IntakeFormModel.InvoiceKindCompany, same: !separateAddress);
        (await RowsAsync(_factory, customerId)).Should().BeEmpty();
    }

    /// <summary>Hatalı Kurumsal gönderim yeniden çizilirken seçim ve bütün değerler korunur; vergi no öbür alanlar gibi
    /// yazıldığı hâliyle geri gelir.</summary>
    [Fact]
    public async Task Kurumsal_hatali_gonderimde_secim_ve_degerler_korunur()
    {
        var (slug, customerId) = await SeedAsync(_factory);
        var entered = $" {TestVkn.WithWrongCheckDigit()} ";

        var resp = await SubmitAsync(_factory, slug,
            [.. CompanyValues(entered),
                ("Input.InvoiceEInvoiceDeclared", "true"), ("Input.InvoiceEInvoiceDeclared", "false"),
                .. SeparateAddress()]);

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "kontrol hanesi tutmayan VKN sayfayı yeniden çizer");
        var doc = await ParseAsync(await resp.Content.ReadAsStringAsync());
        ErrorOf(doc, "Input.InvoiceTaxNumber").Should().Be(VknValidator.VknInvalidMessage);
        Input(doc, "kindCompany").IsChecked.Should().BeTrue("seçim korunur");
        Input(doc, "kindPersonal").IsChecked.Should().BeFalse();
        Input(doc, "Input_InvoiceTitle").Value.Should().Be(Title);
        Input(doc, "Input_InvoiceTaxOffice").Value.Should().Be(TaxOffice);
        Input(doc, "Input_InvoiceTaxNumber").Value.Should().Be(entered, "vergi no yazıldığı hâliyle geri gelir");
        Input(doc, "Input_InvoiceEInvoiceDeclared").IsChecked.Should().BeTrue();
        Input(doc, "Input_InvoiceAddressSameAsShipping").IsChecked.Should().BeFalse();
        Select(doc, "invCitySel").Value.Should().Be("Ankara");
        Select(doc, "invDistrictSel").Value.Should().Be("Çankaya");
        TextArea(doc, "Input_InvoiceAddress").Value.Should().Be(InvoiceAddress);
        ShouldCarryRenderedChoices(doc, IntakeFormModel.InvoiceKindCompany, same: false);
        (await RowsAsync(_factory, customerId)).Should().BeEmpty();
    }

    /// <summary>Plan 2026-12-23 Review Focus 3. Tarayıcının Bireysel gönderimi: Kurumsal taraf disabled, kutular
    /// gönderilmez ama tag helper'ın formun sonundaki gizli "false"ları gider; JS kapalıyken ya da elle istekte Kurumsal
    /// değerler de gelir. Başka bir alan hatasıyla yeniden çizimde Bireysel seçili, Kurumsal tarafı boş, "aynı"
    /// işaretli.</summary>
    [Fact]
    public async Task Bireysel_hatali_gonderimde_ayni_adres_isaretli_kurumsal_taraf_bos()
    {
        var (slug, customerId) = await SeedAsync(_factory);

        var resp = await SubmitAsync(_factory, slug,
            [("Input.InvoiceKind", "personal"),
                ("Input.InvoiceTaxNumber", TestVkn.NewValid()),
                ("Input.InvoiceTaxOffice", TaxOffice),
                ("Input.InvoiceTitle", Title),
                ("Input.InvoiceEInvoiceDeclared", "false"),
                .. SeparateAddress(),
                ("Input.Email", BadEmail)]);

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "bozuk e-posta sayfayı yeniden çizer");
        var doc = await ParseAsync(await resp.Content.ReadAsStringAsync());
        ErrorOf(doc, "Input.Email").Should().NotBeEmpty("sayfa e-posta hatasıyla döndü");
        ShouldBePersonalWithEmptyCompanySide(doc);
        (await RowsAsync(_factory, customerId)).Should().BeEmpty();
    }

    /// <summary>Plan 2026-12-23 Review Focus 2: alan yok, boş ya da tanınmayan tür Bireysel sayılır; başka bir alan
    /// hatasıyla yeniden çizimde Bireysel işaretli (tag helper tanınmayan türü geri basıp iki radyoyu da boş bırakmaz).</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("kurumsal")]
    [InlineData("COMPANY")]
    public async Task Taninmayan_turle_hatali_gonderimde_Bireysel_isaretli_cizilir(string? kind)
    {
        var (slug, customerId) = await SeedAsync(_factory);
        var fields = CompanyValues(TestVkn.NewValid()).Where(f => f.Key != "Input.InvoiceKind").ToList();
        if (kind is not null) fields.Add(("Input.InvoiceKind", kind));
        fields.Add(("Input.Email", BadEmail));

        var resp = await SubmitAsync(_factory, slug, [.. fields]);

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "bozuk e-posta sayfayı yeniden çizer");
        var doc = await ParseAsync(await resp.Content.ReadAsStringAsync());
        ErrorOf(doc, "Input.Email").Should().NotBeEmpty("sayfa e-posta hatasıyla döndü");
        Input(doc, "kindPersonal").IsChecked.Should().BeTrue("tanınmayan tür Bireysel sayılır");
        Input(doc, "kindCompany").IsChecked.Should().BeFalse();
        Input(doc, "Input_InvoiceTaxNumber").Value.Should().BeEmpty("Bireysel sayılan gönderimde Kurumsal değerler düşer");
        ShouldCarryRenderedChoices(doc, IntakeFormModel.InvoiceKindPersonal, same: true);
        (await RowsAsync(_factory, customerId)).Should().BeEmpty();
    }

    public static TheoryData<string, string> MalformedBoxCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var field in new[] { "Input.InvoiceEInvoiceDeclared", "Input.InvoiceAddressSameAsShipping" })
        foreach (var value in new[] { "on", "1", "evet", "" })
            data.Add(field, value);
        return data;
    }

    /// <summary>Plan 2026-12-23 Review Focus 3: yeni kutulara "true"/"false" dışında değer (bot, elle istek) başka bir alan
    /// hatasıyla yeniden çizimde sayfayı düşürmez (IntakeFormMalformedCheckboxTests'in çökme yolu), iki türde de.
    /// Kurumsal'da bozuk değer işaretsiz sayılır; Bireysel'de Kurumsal taraf varsayılanına döner, "aynı" işaretli.</summary>
    [Theory]
    [MemberData(nameof(MalformedBoxCases))]
    public async Task Yeni_kutularda_bozuk_deger_sayfayi_cokertmez(string field, string value)
    {
        foreach (var kind in new[] { IntakeFormModel.InvoiceKindCompany, IntakeFormModel.InvoiceKindPersonal })
        {
            var (slug, customerId) = await SeedAsync(_factory);
            var fields = CompanyValues(TestVkn.NewValid())
                .Where(f => f.Key != "Input.InvoiceKind")
                .Append(("Input.InvoiceKind", kind))
                .ToList();
            if (field != "Input.InvoiceAddressSameAsShipping")
                fields.AddRange([("Input.InvoiceAddressSameAsShipping", "true"), ("Input.InvoiceAddressSameAsShipping", "false")]);
            fields.Add((field, value));
            fields.Add(("Input.Email", BadEmail));

            var resp = await SubmitAsync(_factory, slug, [.. fields]);

            resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{kind}: normal satır içi doğrulama yanıtı");
            var raw = await resp.Content.ReadAsStringAsync();
            var html = WebUtility.HtmlDecode(raw);
            html.Should().NotContain("is not valid", "bağlayıcının İngilizce mesajı müşteriye sızmamalı");
            html.Should().NotContain("is invalid");
            var doc = await ParseAsync(raw);
            ErrorOf(doc, "Input.Email").Should().NotBeEmpty($"{kind}: sayfa e-posta hatasıyla döndü");
            var box = Input(doc, IdOf(field));
            if (kind == IntakeFormModel.InvoiceKindCompany)
            {
                box.IsChecked.Should().BeFalse("Kurumsal'da bozuk değer işaretsiz sayılır");
                ShouldCarryRenderedChoices(doc, IntakeFormModel.InvoiceKindCompany,
                    same: field != "Input.InvoiceAddressSameAsShipping");
            }
            else
                ShouldBePersonalWithEmptyCompanySide(doc);
            (await RowsAsync(_factory, customerId)).Should().BeEmpty();
        }
    }

    /// <summary>Plan 2026-12-23 Review Focus 3: geçerli Kurumsal formda "kargo adresiyle aynı" kutusuna bozuk değer
    /// işaretsiz sayılır, ayrı fatura adresi istenir; kayıt açılmaz.</summary>
    [Fact]
    public async Task Gecerli_kurumsal_formda_bozuk_ayni_adres_degeri_ayri_adres_ister()
    {
        foreach (var malformed in new[] { "on", "1", "evet", "" })
        {
            var (slug, customerId) = await SeedAsync(_factory);

            var resp = await SubmitAsync(_factory, slug,
                [.. CompanyValues(TestVkn.NewValid()), ("Input.InvoiceAddressSameAsShipping", malformed)]);

            resp.StatusCode.Should().Be(HttpStatusCode.OK, $"\"{malformed}\": ayrı fatura adresi istenir, kayıt açılmaz");
            var doc = await ParseAsync(await resp.Content.ReadAsStringAsync());
            ErrorOf(doc, "Input.InvoiceCity").Should().Be(CompanyInvoiceRules.InvoiceCityRequiredMessage);
            ErrorOf(doc, "Input.InvoiceAddress").Should().Be(CompanyInvoiceRules.InvoiceAddressRequiredMessage);
            Input(doc, "Input_InvoiceAddressSameAsShipping").IsChecked.Should().BeFalse("bozuk değer işaretsiz çizilir");
            ShouldCarryRenderedChoices(doc, IntakeFormModel.InvoiceKindCompany, same: false);
            (await RowsAsync(_factory, customerId)).Should().BeEmpty();
        }
    }

    // ─── Sayfa modeli: fatura girdileri tek kaynaktan ───────────────────────

    /// <summary>Fatura girdi listesi tek kaynaktan (F2 incelemesi): <see cref="IntakeFormModel.IntakeFormInput"/>'un adı
    /// "Invoice" ile başlayan özelliklerinin tamamı, dışlamasız; sıfırlama bunları gezer
    /// (<see cref="Sifirlama_her_fatura_girdisini_varsayilanina_dondurur_ve_ModelState_girdisini_siler"/>). Liste testte
    /// yansımayla kurulur ve çizilen bölüme bağlanır (F2S incelemesi K4; sayfa modeli listeyi dışa açmaz): bölümün
    /// (<c>fieldset.seg</c>, <c>#companyPart</c>) her girdisi listede, listedeki her özellik bölümde çizili. Invoice önekini
    /// taşımayan yeni bir bölüm alanı sıfırlamadan sessizce kaçamaz; yeni bir fatura alanı listeye kendiliğinden girer. Tür
    /// de listede: Bireysel sayılan gönderimde tanınmayan tür Bireysel'e döner, yeniden çizimde iki radyo işaretsiz kalmaz.
    /// Tür, radyoların adıyla bölümde çizildiği için eşitliğe girer. TC Kimlik No (<c>#personalPart</c>) Bireysel tarafın
    /// bugünkü alanıdır, listede değil.</summary>
    [Fact]
    public async Task Fatura_girdi_listesi_Invoice_ile_baslayan_ozelliklerin_tamami()
    {
        var (slug, _) = await SeedAsync(_factory);
        var doc = await GetPageAsync(_factory, slug);

        var names = InvoiceProperties().Select(p => p.Name).ToList();
        doc.QuerySelectorAll("fieldset.seg [name], #companyPart [name]")
            .Select(e => e.GetAttribute("name")!)
            .Distinct()
            .Should().BeEquivalentTo(names.Select(n => $"Input.{n}"),
                "bölümde çizilen her girdi bir fatura özelliği (sıfırlanır), her fatura özelliği bölümde çizili");
    }

    /// <summary>Sıfırlama (Bireysel sayılan gönderim) her fatura özelliğini yeni bir girdinin değerine döndürür ve
    /// ModelState girdisini siler (tag helper postalanan değeri modeldekine tercih eder); öbür alanlara dokunmaz. Bugünkü
    /// varsayılanlar: tür Bireysel, "kargo adresiyle aynı" işaretli.</summary>
    [Fact]
    public void Sifirlama_her_fatura_girdisini_varsayilanina_dondurur_ve_ModelState_girdisini_siler()
    {
        var input = new IntakeFormModel.IntakeFormInput { Email = "korunur@example.com" };
        var modelState = new ModelStateDictionary();
        foreach (var p in InvoiceProperties())
        {
            var changed = ChangedValue(p, p.GetValue(input));
            p.SetValue(input, changed);
            var raw = Convert.ToString(changed, CultureInfo.InvariantCulture);
            modelState.SetModelValue($"Input.{p.Name}", raw, raw);
        }
        modelState.SetModelValue("Input.Email", input.Email, input.Email);

        IntakeFormModel.ResetInvoiceInput(input, modelState);

        var defaults = new IntakeFormModel.IntakeFormInput();
        foreach (var p in InvoiceProperties())
            p.GetValue(input).Should().Be(p.GetValue(defaults), $"{p.Name} varsayılanına döner");
        input.InvoiceKind.Should().Be(IntakeFormModel.InvoiceKindPersonal);
        input.InvoiceAddressSameAsShipping.Should().BeTrue();
        input.Email.Should().Be("korunur@example.com", "fatura dışı alana dokunulmaz");
        modelState.Keys.Should().Equal(new[] { "Input.Email" }, "yalnız fatura girdilerinin ModelState'i silinir");
    }

    private static List<PropertyInfo> InvoiceProperties()
        => typeof(IntakeFormModel.IntakeFormInput).GetProperties()
            .Where(p => p.Name.StartsWith("Invoice", StringComparison.Ordinal))
            .ToList();

    /// <summary>Özelliğin şimdiki değerinden farklı bir değer; tanımadığı tip için atar (yeni tip testi genişletsin).</summary>
    private static object ChangedValue(PropertyInfo p, object? current)
    {
        if (p.PropertyType == typeof(bool)) return !(bool)current!;
        if (p.PropertyType == typeof(string)) return $"degisti-{p.Name}";
        throw new NotSupportedException($"{p.Name}: {p.PropertyType} için değişmiş değer tanımlı değil; testi genişlet.");
    }

    // ─── Yardımcılar ────────────────────────────────────────────────────────

    /// <summary>Bölüm kökünün ilk çizim öznitelikleri (head'deki ".js" kuralları bunlarla gizler) çizilen seçimle aynı:
    /// data-kind işaretli radyonun değeri, data-same "aynı" kutusunun işareti; ikisi de beklenen değerde. Öznitelik seçimden
    /// ayrışsaydı yavaş telefonda ilk boyamada yanlış taraf açık görünürdü.</summary>
    private static void ShouldCarryRenderedChoices(IDocument doc, string kind, bool same)
    {
        var root = doc.QuerySelectorAll("#invoiceSection").Should().ContainSingle("bölüm kökü").Subject;
        var companyChecked = Input(doc, "kindCompany").IsChecked;
        Input(doc, "kindPersonal").IsChecked.Should().Be(!companyChecked, "iki radyodan biri işaretli çizilir");
        root.GetAttribute("data-kind").Should().Be(
            companyChecked ? IntakeFormModel.InvoiceKindCompany : IntakeFormModel.InvoiceKindPersonal,
            "data-kind çizilen radyo seçimiyle aynı");
        root.GetAttribute("data-same").Should().Be(
            Input(doc, "Input_InvoiceAddressSameAsShipping").IsChecked ? "true" : "false",
            "data-same çizilen \"aynı\" kutusuyla aynı");
        root.GetAttribute("data-kind").Should().Be(kind);
        root.GetAttribute("data-same").Should().Be(same ? "true" : "false");
    }

    /// <summary>Öğe ve ataları (belge köküne dek).</summary>
    private static IEnumerable<IElement> AncestorsAndSelf(IElement element)
    {
        for (var e = element; e is not null; e = e.ParentElement)
            yield return e;
    }

    /// <summary><paramref name="from"/>'dan sonraki ilk <c>{</c> ile onu kapatan <c>}</c> arası (ikisi dahil), süslü parantez
    /// sayılarak: fonksiyon gövdesi.</summary>
    private static string BlockAt(string script, int from)
    {
        var open = script.IndexOf('{', from);
        open.Should().BeGreaterThanOrEqualTo(0, "blok açılmalı");
        for (int i = open, depth = 0; i < script.Length; i++)
        {
            if (script[i] == '{') depth++;
            else if (script[i] == '}' && --depth == 0) return script[open..(i + 1)];
        }
        throw new InvalidOperationException("blok kapanmıyor");
    }

    /// <summary>Bireysel seçili, Kurumsal tarafı varsayılanında: metinler ve seçimler boş, e-fatura işaretsiz, "aynı"
    /// işaretli; bölüm kökü de bunu taşır.</summary>
    private static void ShouldBePersonalWithEmptyCompanySide(IDocument doc)
    {
        Input(doc, "kindPersonal").IsChecked.Should().BeTrue("Bireysel seçili çizilir");
        Input(doc, "kindCompany").IsChecked.Should().BeFalse();
        Input(doc, "Input_InvoiceAddressSameAsShipping").IsChecked.Should()
            .BeTrue("disabled kutunun gizli \"false\"u ya da bozuk değer \"aynı\"yı söndürmez");
        ShouldCarryRenderedChoices(doc, IntakeFormModel.InvoiceKindPersonal, same: true);
        Input(doc, "Input_InvoiceEInvoiceDeclared").IsChecked.Should().BeFalse();
        foreach (var id in new[] { "Input_InvoiceTaxNumber", "Input_InvoiceTaxOffice", "Input_InvoiceTitle" })
            Input(doc, id).Value.Should().BeEmpty($"{id}: Bireysel'de Kurumsal değerler düşer, geri basılmaz");
        // Seçili seçenek yok (AngleSharp'ta Value null) ya da "Seçin": il ve ilçe seçilmemiş çizilir.
        Select(doc, "invCitySel").Value.Should().BeNullOrEmpty();
        Select(doc, "invDistrictSel").Value.Should().BeNullOrEmpty();
        TextArea(doc, "Input_InvoiceAddress").Value.Should().BeEmpty();
    }

    private static void ShouldBeTodaysTcknField(IElement field)
    {
        field.ClassList.Should().Contain("field");
        Text(field.QuerySelector("label.lbl")).Should().Be("TC Kimlik No (opsiyonel — fatura için)");
        var input = field.QuerySelector("input[name='Input.Tckn']")!;
        input.Id.Should().Be("Input_Tckn", "betik alanı bu kimlikle buluyor");
        input.GetAttribute("type").Should().Be("text");
        input.GetAttribute("inputmode").Should().Be("numeric");
        input.GetAttribute("maxlength").Should().Be("11");
        input.GetAttribute("placeholder").Should().Be("11 haneli");
        field.QuerySelector("span.err")!.GetAttribute("data-valmsg-for").Should().Be("Input.Tckn");
    }

    private static void ShouldBeTextField(IElement field, string name, string label, string placeholder, string maxLength)
    {
        field.ClassList.Should().Contain("field", name);
        Text(field.QuerySelector("label.lbl")).Should().Be(label);
        var input = field.QuerySelector($"[name='{name}']");
        input.Should().NotBeNull(name);
        input!.GetAttribute("placeholder").Should().Be(placeholder, name);
        input.GetAttribute("maxlength").Should().Be(maxLength, name);
    }

    private static IHtmlSelectElement SelectIn(IElement field, string name, string id, string label)
    {
        field.ClassList.Should().Contain("field", name);
        Text(field.QuerySelector("label.lbl")).Should().Be(label);
        var select = field.QuerySelector($"select[name='{name}']") as IHtmlSelectElement;
        select.Should().NotBeNull(name);
        select!.Id.Should().Be(id, "betik seçimi bu kimlikle buluyor");
        return select;
    }

    private static IHtmlInputElement Checkbox(IElement scope, string name)
    {
        var box = scope.QuerySelectorAll($"input[name='{name}']").Should().ContainSingle(name).Subject;
        box.GetAttribute("type").Should().Be("checkbox", name);
        return (IHtmlInputElement)box;
    }

    private static void ShouldHaveSeparateFallback(
        IReadOnlyList<(string[] Selectors, string Body)> rules, string fallback, string modern)
    {
        var js = rules.Where(r => r.Selectors.Contains(fallback)).ToList();
        js.Should().NotBeEmpty($"{fallback} kuralı olmalı");
        js.Should().AllSatisfy(r => r.Selectors.Should().NotContain(s => s.Contains(":has"),
            $"{fallback} :has'lı seçiciyle aynı listede olursa :has'ı tanımayan tarayıcı yedeği de atar"));
        var css = rules.Where(r => r.Selectors.Contains(modern)).ToList();
        css.Should().NotBeEmpty($"{modern} kuralı olmalı");
        js.Select(r => r.Body).Should().Equal(css.Select(r => r.Body), $"{fallback}, {modern} ile aynı görünümü verir");
    }

    /// <summary>Sayfanın stil kuralları: seçici listesi (virgülle bölünmüş, boşluğu tekleştirilmiş) ve boşluksuz gövde.
    /// Yorumlar atılır.</summary>
    private static List<(string[] Selectors, string Body)> CssRules(IDocument doc) => RulesOf(StyleText(doc));

    /// <summary>Sayfanın bütün <c>&lt;style&gt;</c> metni, yorumları atılmış.</summary>
    private static string StyleText(IDocument doc)
        => Regex.Replace(string.Join("\n", doc.QuerySelectorAll("style").Select(s => s.TextContent)),
            "/\\*.*?\\*/", "", RegexOptions.Singleline);

    /// <summary>CSS metnindeki kurallar: seçici listesi ve boşluksuz gövde. İç içe blokta (<c>@supports</c>,
    /// <c>@keyframes</c>) içteki kural kendi seçicisiyle gelir, bloğun başlığı atlanır.</summary>
    private static List<(string[] Selectors, string Body)> RulesOf(string css)
        => Regex.Matches(css, "([^{}]+)\\{([^{}]*)\\}")
            .Select(m => (
                m.Groups[1].Value.Split(',').Select(s => Regex.Replace(s, "\\s+", " ").Trim()).ToArray(),
                Regex.Replace(m.Groups[2].Value, "\\s+", "")))
            .ToList();

    /// <summary>Sayfanın satır içi betikleri, <c>\uXXXX</c> kaçışları çözülmüş.</summary>
    private static string ScriptOf(IDocument doc)
        => Regex.Replace(string.Join("\n", doc.QuerySelectorAll("script").Select(s => s.TextContent)),
            "\\\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());

    /// <summary>Formun içindeki tek betik: bölümün hemen ardındaki ilk çizim betiği.</summary>
    private static IElement FirstPaintScript(IDocument doc)
        => doc.QuerySelectorAll("#intakeForm script")
            .Should().ContainSingle("formun içindeki tek betik ilk çizim betiği").Subject;

    /// <summary>Betiğin <paramref name="id"/>'li öğeyi aldığı değişkenin adı
    /// (<c>var x = document.getElementById('id');</c>).</summary>
    private static string VarOf(string script, string id)
    {
        var m = Regex.Match(script,
            "var\\s+(\\w+)\\s*=\\s*document\\.getElementById\\(\\s*'" + Regex.Escape(id) + "'\\s*\\)");
        m.Success.Should().BeTrue($"betik #{id}'ı bir değişkene almalı:\n{script}");
        return m.Groups[1].Value;
    }

    private static string[] ArrayOf(string script, string name)
    {
        var m = Regex.Match(script, $"var {name} = \\[([^\\]]*)\\]");
        m.Success.Should().BeTrue($"betikte {name} dizisi olmalı");
        return Regex.Matches(m.Groups[1].Value, "'([^']*)'").Select(x => x.Groups[1].Value).ToArray();
    }

    private static List<string> Groups(IElement select)
        => select.QuerySelectorAll("optgroup")
            .Select(g => g.GetAttribute("label") + ": "
                         + string.Join("|", g.QuerySelectorAll("option").Select(o => o.GetAttribute("value"))))
            .ToList();

    private static string Text(IElement? element) => Regex.Replace(element?.TextContent ?? "", "\\s+", " ").Trim();

    /// <summary>İstemcinin <c>labelOf</c>'unun aynası: alanın <c>.lbl</c> metni, yıldızsız.</summary>
    private static string LabelOf(IElement field) => Text(field.QuerySelector(".lbl")).Replace("*", "").Trim();

    private static string Describe(IElement e)
        => e.LocalName + (string.IsNullOrEmpty(e.Id) ? "." + string.Join(".", e.ClassList) : "#" + e.Id);

    private static string NameOf(IElement e) => e.GetAttribute("name") is { } name ? $" name=\"{name}\"" : "";

    private static IElement FieldOf(IDocument doc, string name) => doc.QuerySelector($"[name='{name}']")!.Closest(".field")!;

    private static IElement WhatsAppConsentLabel(IDocument doc)
        => doc.QuerySelector("input[type='checkbox'][name='Input.WhatsAppConsent']")!.Closest("label")!;

    private static string ErrorOf(IDocument doc, string name)
    {
        var box = doc.QuerySelector($"span.err[data-valmsg-for='{name}']");
        box.Should().NotBeNull($"{name} alanının hata kutusu sayfada olmalı");
        return box!.TextContent.Trim();
    }

    private static IHtmlInputElement Input(IDocument doc, string id)
    {
        var input = doc.GetElementById(id) as IHtmlInputElement;
        input.Should().NotBeNull($"#{id} sayfada olmalı");
        return input!;
    }

    private static IHtmlSelectElement Select(IDocument doc, string id)
    {
        var select = doc.GetElementById(id) as IHtmlSelectElement;
        select.Should().NotBeNull($"#{id} sayfada olmalı");
        return select!;
    }

    private static IHtmlTextAreaElement TextArea(IDocument doc, string id)
    {
        var area = doc.GetElementById(id) as IHtmlTextAreaElement;
        area.Should().NotBeNull($"#{id} sayfada olmalı");
        return area!;
    }

    /// <summary>Kutunun tag helper'ın verdiği kimliği.</summary>
    private static string IdOf(string field) => field.Replace('.', '_');

    /// <summary>Kurumsal seçimiyle geçerli Kurumsal değerler; "aynı" kutusu ve fatura adresi çağıranda.</summary>
    private static (string Key, string Value)[] CompanyValues(string taxNumber) =>
    [
        ("Input.InvoiceKind", IntakeFormModel.InvoiceKindCompany),
        ("Input.InvoiceTaxNumber", taxNumber),
        ("Input.InvoiceTaxOffice", TaxOffice),
        ("Input.InvoiceTitle", Title),
    ];

    /// <summary>"Kargo adresiyle aynı" işaretsiz (yalnız gizli "false") ve geçerli ayrı fatura adresi.</summary>
    private static (string Key, string Value)[] SeparateAddress() =>
    [
        ("Input.InvoiceAddressSameAsShipping", "false"),
        ("Input.InvoiceCity", "Ankara"),
        ("Input.InvoiceDistrict", "Çankaya"),
        ("Input.InvoiceAddress", InvoiceAddress),
    ];

    /// <summary>Teori satırının girdisi. Satırlar üretilen numarayı değil etiketini taşır: xUnit satırın değerini testin
    /// görünen adına koyar, CI bu adları her koşuda herkese açık günlüğe basardı ve ad keşiften keşfe değişirdi. Sabit
    /// satırlar olduğu gibi geçer; bilinmeyen etiket atar.</summary>
    private static string InputOf(string label) => label switch
    {
        "vkn-kontrol-hanesi-bozuk" => TestVkn.WithWrongCheckDigit(),
        "" => label,
        _ => throw new ArgumentOutOfRangeException(nameof(label), label, "bilinmeyen satır etiketi"),
    };

    private static async Task<(string Slug, Guid CustomerId)> SeedAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"cp-{Guid.NewGuid():N}@example.test",
            Name = "Cp",
            PasswordHash = $"h-{Guid.NewGuid():N}",
            CreatedAt = DateTimeOffset.UtcNow,
            EmailConfirmedAt = DateTimeOffset.UtcNow
        };
        db.Customers.Add(customer);
        db.Licenses.Add(new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = $"LDK-CP-{Guid.NewGuid():N}",
            CustomerId = customer.Id,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        });
        var slug = $"cp-{Guid.NewGuid():N}"[..10];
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

    private static async Task<IDocument> GetPageAsync(WebApplicationFactory<Program> factory, string slug)
        => await ParseAsync(await NewClient(factory).GetStringAsync($"/musteri-kayit/{slug}"));

    /// <summary>Geçerli bir Bireysel gönderim; <paramref name="fields"/> aynı adlı alanları ezer ya da ekler. Liste, sözlük
    /// değil: tarayıcı işaretli kutu için aynı ada iki değer gönderiyor ("true" + tag helper'ın gizli "false"u; bağlayıcı
    /// ilkini alır).</summary>
    private static async Task<HttpResponseMessage> SubmitAsync(
        WebApplicationFactory<Program> factory, string slug, params (string Key, string Value)[] fields)
    {
        var client = NewClient(factory);
        var antiForgery = AdminLoginHelper.ExtractAntiForgeryToken(await client.GetStringAsync($"/r/{slug}"));
        var form = new List<KeyValuePair<string, string>>
        {
            new("__RequestVerificationToken", antiForgery),
            new("Slug", slug),
            new("Input.InstagramUsername", $"cp_{Guid.NewGuid():N}"[..20]),
            new("Input.FullName", "Örnek Müşteri"),
            new("Input.Email", $"musteri-{Guid.NewGuid():N}@example.com"),
            new("Input.City", "İstanbul"),
            new("Input.District", "Kadıköy"),
            new("Input.Address", "Atatürk Cad. No:12"),
            new("Input.Phone", TestPhone.NewNational()),
            new("Input.KvkkAcknowledged", "true"),
            new("Input.KvkkAcknowledged", "false"),
            new("Input.KvkkTextVersion", KvkkNotice.TextVersion),
        };
        var overridden = fields.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        form.RemoveAll(f => overridden.Contains(f.Key));
        form.AddRange(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));
        return await client.PostAsync($"/r/{slug}?handler=Submit", new FormUrlEncodedContent(form));
    }

    private static async Task<List<IntakeFormSubmission>> RowsAsync(WebApplicationFactory<Program> factory, Guid customerId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.IntakeFormSubmissions.AsNoTracking()
            .Where(s => s.Config.CustomerId == customerId)
            .ToListAsync();
    }

    private static async Task<IDocument> ParseAsync(string html)
        => await BrowsingContext.New(AngleSharp.Configuration.Default).OpenAsync(r => r.Content(html));
}
