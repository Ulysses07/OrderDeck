using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin alan kuralları (spec 2026-12-22 §7 tablosu; plan Görev 6), <see cref="UsernameFixFieldRules.Write"/> ve
/// <see cref="UsernameFixFieldRules.MissingChoices"/> doğrudan. Saf, fikstürsüz: satırlar bellekte kurulur, hiçbir şey
/// kaydedilmez. Kuralın anı (<c>now</c>) testin verdiği sabittir: taze damga bu andır, saati ileri bir bilgisayarın damgası onu
/// geçmişse onun 1 ms sonrası. Masaüstünün yönlendirmede yerel T'yi R'ye birim kuralıyla katması (<c>RekeyCore</c>) sunucunun
/// aynı kuralıyla (<see cref="CustomerFieldMerge.Apply"/>) taklit edilir. Kişisel veri yoktur: adlar ve metinler kimliklerden
/// üretilir, telefonlar <see cref="TestPhone"/>'dan, TCKN <see cref="TestTckn"/>'den, VKN <see cref="TestVkn"/>'den.
/// </summary>
public sealed class UsernameFixFieldRulesTests
{
    private static readonly TcknProtector Tckn =
        new(new EphemeralDataProtectionProvider(), NullLogger<TcknProtector>.Instance);

    private static readonly UsernameFixChoices NoChoices = new(null, null, null, null);

    /// <summary>
    /// Görünen ad ve notlar R'nin kalır (spec §7): form adı sohbet adını silmez, T'nin notu kaybolur (önizleme söyler). T'ninki
    /// farklıysa birim taze damgalanır, R'ninki boşken de; yoksa masaüstü yönlendirmede T'nin daha yeni damgalı değerini R'ye
    /// yazardı. İki taraf aynıysa damga değişmez.
    /// </summary>
    [Fact]
    public void DisplayName_ve_notlar_R_de_kalir_T_farkliysa_taze_damgalanir()
    {
        var (now, older, newer) = Moments();
        var wrong = Row(r =>
        {
            (r.DisplayName, r.DisplayNameChangedAt) = (NewText("takma"), newer);
            (r.Notes, r.NotesChangedAt) = (NewText("not"), newer);
        });
        var real = Row(r =>
        {
            (r.DisplayName, r.DisplayNameChangedAt) = (NewText("takma"), older);
            (r.Notes, r.NotesChangedAt) = (NewText("not"), older);
        });
        var (displayName, notes) = (real.DisplayName, real.Notes);

        UsernameFixFieldRules.Write(wrong, real, NoChoices, Tckn, now);

        real.DisplayName.Should().Be(displayName);
        real.DisplayNameChangedAt.Should().Be(now);
        real.Notes.Should().Be(notes);
        real.NotesChangedAt.Should().Be(now);
        CustomerFieldMerge.Apply(real, CustomerSyncFields.From(wrong));
        real.DisplayName.Should().Be(displayName, "T'nin daha yeni damgası artık R'ninkini geçmez");
        real.Notes.Should().Be(notes);

        var blank = Row();
        UsernameFixFieldRules.Write(wrong, blank, NoChoices, Tckn, now);
        blank.DisplayName.Should().BeNull("boş görünen ad T'den doldurulmaz");
        blank.Notes.Should().BeNull();
        blank.DisplayNameChangedAt.Should().Be(now);
        blank.NotesChangedAt.Should().Be(now);

        var same = Row(r =>
        {
            (r.DisplayName, r.DisplayNameChangedAt) = (wrong.DisplayName, older);
            (r.Notes, r.NotesChangedAt) = (wrong.Notes, older);
        });
        UsernameFixFieldRules.Write(wrong, same, NoChoices, Tckn, now);
        same.DisplayNameChangedAt.Should().Be(older, "iki taraf aynı: damga değişmez");
        same.NotesChangedAt.Should().Be(older);
    }

    /// <summary>
    /// Biri boşsa dolu olan (spec §7), damgadan bağımsız: boş taraf daha yeni damgalı olsa da (bilinçli silme) dolu değer kalır
    /// ya da R'ye geçer. İki yönde de sonuç boş taraftan farklıdır, birim taze damgalanır. Adres tek birimdir: üç parça birlikte.
    /// TCKN şifreli değeriyle kopyalanır.
    /// </summary>
    [Theory]
    [InlineData(FullNameUnit)]
    [InlineData(PhoneUnit)]
    [InlineData(EmailUnit)]
    [InlineData(TcknUnit)]
    [InlineData(AddressUnit)]
    public void Biri_bossa_dolu_olan_yazilir(string unit)
    {
        var (now, older, newer) = Moments();

        var filledWrong = Row(r => Set(r, unit, filled: true, older));
        var emptyReal = Row(r => Set(r, unit, filled: false, newer));
        UsernameFixFieldRules.Write(filledWrong, emptyReal, NoChoices, Tckn, now);
        ValueOf(emptyReal, unit).Should().Be(ValueOf(filledWrong, unit), "R boş: T'nin değeri geçer");
        StampOf(emptyReal, unit).Should().Be(now);

        var filledReal = Row(r => Set(r, unit, filled: true, older));
        var value = ValueOf(filledReal, unit);
        var emptyWrong = Row(r => Set(r, unit, filled: false, newer));
        UsernameFixFieldRules.Write(emptyWrong, filledReal, NoChoices, Tckn, now);
        ValueOf(filledReal, unit).Should().Be(value, "T boş: R'ninki kalır, T'nin daha yeni boşu silmez");
        StampOf(filledReal, unit).Should().Be(now);
    }

    /// <summary>
    /// Çakışan birimde (<see cref="UsernameFixFieldRules.ConflictsOf"/>) operatörün seçtiği taraf yazılır ve iki damgadan yeni
    /// bir damga alır (spec §7): seçilen R'ninki olsa da, yoksa T'nin damgası yönlendirmede onu geri alırdı.
    /// </summary>
    [Theory]
    [InlineData(FullNameUnit, "wrong")]
    [InlineData(FullNameUnit, "real")]
    [InlineData(AddressUnit, "wrong")]
    [InlineData(AddressUnit, "real")]
    [InlineData(EmailUnit, "wrong")]
    [InlineData(EmailUnit, "real")]
    [InlineData(TcknUnit, "wrong")]
    [InlineData(TcknUnit, "real")]
    public void Secilen_deger_iki_damgadan_yeni_damgayla_yazilir(string unit, string choice)
    {
        var (now, older, newer) = Moments();
        var wrong = Row(r => Set(r, unit, filled: true, older));
        var real = Row(r => Set(r, unit, filled: true, newer));
        UsernameFixFieldRules.ConflictsOf(wrong, real, Tckn).Should().Equal(new[] { unit }, "ön koşul: yalnız bu birim çakışır");
        var expected = ValueOf(choice == "wrong" ? wrong : real, unit);

        UsernameFixFieldRules.Write(wrong, real, ChoicesOf(unit, choice), Tckn, now);

        ValueOf(real, unit).Should().Be(expected);
        StampOf(real, unit).Should().Be(now).And.BeAfter(newer);
    }

    /// <summary>
    /// Saati ileri bir bilgisayarın damgası da geçilir (spec §7, B3): T'nin damgası iki gün ilerideyse sonuç damgası onun 1 ms
    /// sonrasıdır; yönlendirmede T'nin değeri seçilen R değerini geri almaz.
    /// </summary>
    [Fact]
    public void Gelecek_damgali_bilgisayar_gecilir()
    {
        var (now, older, _) = Moments();
        var future = now.AddDays(2);
        var wrong = Row(r => (r.FullName, r.FullNameChangedAt) = (NewText("ad"), future));
        var real = Row(r => (r.FullName, r.FullNameChangedAt) = (NewText("ad"), older));
        var name = real.FullName;

        UsernameFixFieldRules.Write(wrong, real, NoChoices with { FullName = "real" }, Tckn, now);

        real.FullName.Should().Be(name);
        real.FullNameChangedAt.Should().Be(future.AddMilliseconds(1));
        CustomerFieldMerge.Apply(real, CustomerSyncFields.From(wrong));
        real.FullName.Should().Be(name, "T'nin gelecek damgası artık R'ninkini geçmez");
    }

    /// <summary>
    /// Adres (adres satırı + ilçe + il) tek birimdir (spec §7): seçilen tarafın bloğu bütün alınır. T seçilince R'nin parçaları
    /// kalmaz; R seçilince T'nin parçası R'nin boş satırına karışmaz (o satır başka ilçenindir).
    /// </summary>
    [Fact]
    public void Adres_ilce_il_tek_birimdir()
    {
        var (now, older, newer) = Moments();
        var city = NewText("il");
        var district = NewText("ilce");
        var wrong = Row(r => (r.Address, r.District, r.City, r.AddressChangedAt) = (NewText("satir"), NewText("ilce"), city, older));
        WpfCustomerProjection Real() => Row(r => (r.District, r.City, r.AddressChangedAt) = (district, city, newer));
        UsernameFixFieldRules.ConflictsOf(wrong, Real(), Tckn).Should().Equal(new[] { AddressUnit }, "ön koşul: ilçeler farklı");

        var tookWrong = Real();
        UsernameFixFieldRules.Write(wrong, tookWrong, NoChoices with { Address = "wrong" }, Tckn, now);
        (tookWrong.Address, tookWrong.District, tookWrong.City).Should().Be((wrong.Address, wrong.District, city));
        tookWrong.AddressChangedAt.Should().Be(now);

        var keptReal = Real();
        UsernameFixFieldRules.Write(wrong, keptReal, NoChoices with { Address = "real" }, Tckn, now);
        keptReal.Address.Should().BeNull("seçilen R bloğu T'nin adres satırıyla tamamlanmaz");
        (keptReal.District, keptReal.City).Should().Be((district, city));
        keptReal.AddressChangedAt.Should().Be(now);
    }

    /// <summary>
    /// Çakışmayan iki dolu adreste R'nin boş parçaları T'den tamamlanır (<c>CustomerFieldMerge</c>'in doldurma kipiyle aynı
    /// sonuç): R'de yalnız il, T'de aynı il (harf farkıyla), ilçe ve adres satırı. Yoksa T'nin ilçesi ve satırı T boşaltılırken
    /// kaybolurdu. R'nin dolu parçası R'nin yazımıyla kalır.
    /// </summary>
    [Fact]
    public void Uyumlu_iki_adreste_R_nin_bos_parcalari_T_den_tamamlanir()
    {
        var (now, older, newer) = Moments();
        var city = NewText("il");
        var wrong = Row(r =>
            (r.Address, r.District, r.City, r.AddressChangedAt) = (NewText("satir"), NewText("ilce"), city.ToUpperInvariant(), older));
        var real = Row(r => (r.City, r.AddressChangedAt) = (city, newer));
        UsernameFixFieldRules.ConflictsOf(wrong, real, Tckn).Should().BeEmpty("ön koşul: aynı il, R'nin öbür parçaları boş");

        UsernameFixFieldRules.Write(wrong, real, NoChoices, Tckn, now);

        (real.Address, real.District, real.City).Should().Be((wrong.Address, wrong.District, city));
        real.AddressChangedAt.Should().Be(now);
    }

    /// <summary>
    /// Yalnız harf farkı çakışma değildir (<c>CustomerFieldMerge.SameText</c>): ad soyadda ve e-postada R'nin değeri kalır ama
    /// T'ninki ordinal farklı olduğu için birim taze damgalanır. TCKN çözülmüş değeriyle karşılaştırılır: aynı değerin farklı
    /// şifresi birimi değiştirmez, damga da değişmez.
    /// </summary>
    [Fact]
    public void Yalniz_harf_farkinda_R_nin_degeri_kalir_ve_taze_damgalanir_sifresi_farkli_ayni_TCKN_damgalanmaz()
    {
        var (now, older, newer) = Moments();
        var name = NewText("ad");
        var email = $"e{Guid.NewGuid():N}@example.com";
        var tckn = TestTckn.NewValid();
        var (wrongCipher, realCipher) = (Tckn.Protect(tckn), Tckn.Protect(tckn));
        wrongCipher.Should().NotBe(realCipher, "ön koşul: aynı değerin şifreleri farklıdır");
        var wrong = Row(r =>
        {
            (r.FullName, r.FullNameChangedAt) = (name.ToUpperInvariant(), newer);
            (r.Email, r.EmailChangedAt) = (email.ToUpperInvariant(), newer);
            (r.TcknProtected, r.TcknChangedAt) = (wrongCipher, newer);
        });
        var real = Row(r =>
        {
            (r.FullName, r.FullNameChangedAt) = (name, older);
            (r.Email, r.EmailChangedAt) = (email, older);
            (r.TcknProtected, r.TcknChangedAt) = (realCipher, older);
        });
        UsernameFixFieldRules.ConflictsOf(wrong, real, Tckn).Should().BeEmpty("ön koşul: harf farkı çakışma değildir");

        UsernameFixFieldRules.Write(wrong, real, NoChoices, Tckn, now);

        (real.FullName, real.Email, real.TcknProtected).Should().Be((name, email, realCipher));
        real.FullNameChangedAt.Should().Be(now);
        real.EmailChangedAt.Should().Be(now);
        real.TcknChangedAt.Should().Be(older, "çözülmüş değer aynı: birim değişmez");
    }

    /// <summary>
    /// Telefonda "dolu" anahtarı olan telefondur (<see cref="UsernameFixPhone.IsFilled"/>): rakamsız değer boş sayılır. R'nin
    /// rakamsız değeri daha yeni damgalı olsa da T'nin gerçek telefonu R'ye geçer, taze damgayla; yoksa birleştirme anlamsız
    /// değeri korur, T'nin telefonu T boşaltılırken silinir ve takma adın telefon kanıtı (spec §9) hiç tutmazdı. İki taraf da
    /// rakamsızsa R'nin değeri ve damgası değişmez.
    /// </summary>
    [Fact]
    public void Telefonda_rakamsiz_deger_bos_sayilir()
    {
        var (now, older, newer) = Moments();
        var wrong = Row(r => (r.Phone, r.PhoneChangedAt) = (TestPhone.NewE164(), older));
        var real = Row(r => (r.Phone, r.PhoneChangedAt) = ("-", newer));

        UsernameFixFieldRules.Write(wrong, real, NoChoices, Tckn, now);

        real.Phone.Should().Be(wrong.Phone);
        real.PhoneChangedAt.Should().Be(now);

        var noDigitsWrong = Row(r => (r.Phone, r.PhoneChangedAt) = ("yok", newer));
        var noDigitsReal = Row(r => (r.Phone, r.PhoneChangedAt) = ("-", older));
        UsernameFixFieldRules.Write(noDigitsWrong, noDigitsReal, NoChoices, Tckn, now);
        noDigitsReal.Phone.Should().Be("-");
        noDigitsReal.PhoneChangedAt.Should().Be(older, "iki taraf da boş: birim değişmez");
    }

    /// <summary>
    /// Kara liste hiç kaybolmaz (spec §7): sonuç iki tarafın VEYA'sıdır; sebep ve tarih listede olan taraftan, ikisi de
    /// listedeyse R'ninki. T'nin daha yeni "listede değil"i R'yi çıkarmaz, yönlendirmede de: R'nin damgası tazelenir. İkisi de
    /// listede değilse birim değişmez.
    /// </summary>
    [Fact]
    public void Kara_liste_VEYA_T_nin_daha_yeni_listede_degili_R_yi_cikarmaz()
    {
        var (now, older, newer) = Moments();
        void Listed(WpfCustomerProjection r) =>
            (r.IsBlacklisted, r.BlacklistReason, r.BlacklistedAt, r.BlacklistChangedAt) = (true, NewText("sebep"), older, older);
        void Unlisted(WpfCustomerProjection r) => (r.IsBlacklisted, r.BlacklistChangedAt) = (false, newer);

        var listedReal = Row(Listed);
        var (reason, at) = (listedReal.BlacklistReason, listedReal.BlacklistedAt);
        var unlistedWrong = Row(Unlisted);
        UsernameFixFieldRules.Write(unlistedWrong, listedReal, NoChoices, Tckn, now);
        (listedReal.IsBlacklisted, listedReal.BlacklistReason, listedReal.BlacklistedAt).Should().Be((true, reason, at));
        listedReal.BlacklistChangedAt.Should().Be(now);
        CustomerFieldMerge.Apply(listedReal, CustomerSyncFields.From(unlistedWrong));
        listedReal.IsBlacklisted.Should().BeTrue("T'nin daha yeni 'listede değil'i yönlendirmede de R'yi çıkarmaz");

        var listedWrong = Row(Listed);
        var unlistedReal = Row(Unlisted);
        UsernameFixFieldRules.Write(listedWrong, unlistedReal, NoChoices, Tckn, now);
        (unlistedReal.IsBlacklisted, unlistedReal.BlacklistReason, unlistedReal.BlacklistedAt)
            .Should().Be((true, listedWrong.BlacklistReason, listedWrong.BlacklistedAt), "sebep ve tarih listede olan T'den");
        unlistedReal.BlacklistChangedAt.Should().Be(now);

        var bothReal = Row(Listed);
        var (realReason, realAt) = (bothReal.BlacklistReason, bothReal.BlacklistedAt);
        UsernameFixFieldRules.Write(Row(r => { Listed(r); r.BlacklistedAt = newer; }), bothReal, NoChoices, Tckn, now);
        (bothReal.IsBlacklisted, bothReal.BlacklistReason, bothReal.BlacklistedAt)
            .Should().Be((true, realReason, realAt), "ikisi de listede: R'ninki");
        bothReal.BlacklistChangedAt.Should().Be(now);

        var neither = Row(r => (r.IsBlacklisted, r.BlacklistChangedAt) = (false, older));
        UsernameFixFieldRules.Write(Row(Unlisted), neither, NoChoices, Tckn, now);
        neither.IsBlacklisted.Should().BeFalse();
        neither.BlacklistChangedAt.Should().Be(older, "ikisi de listede değil: birim değişmez");
    }

    /// <summary>
    /// Yazım yalnız çekirdeğin damga kuralından çıkarılan birimleri yazar (<see cref="UsernameFixFieldRules.ExcludedUnits"/>):
    /// WhatsApp ve SMS izni ile alıcı öder çekirdeğin damga kuralıyladır (önizlemenin otomatik satırı da o kuralla hesaplanır);
    /// T'ninkiler daha yeni damgalı ve farklı olsa da R'de değişmez. Grubu da yazmaz: o <see cref="UsernameFixGroupRule.WriteAsync"/>'tir.
    /// </summary>
    [Fact]
    public void Izinler_ve_alici_oder_Write_tarafindan_yazilmaz()
    {
        var (now, older, newer) = Moments();
        var wrong = Row(r =>
        {
            (r.WhatsAppConsent, r.WhatsAppConsentChangedAt) = (true, newer);
            (r.SmsConsent, r.SmsConsentChangedAt) = (true, newer);
            (r.RecipientPaysActive, r.RecipientPaysChangedAt) = (true, newer);
            (r.GroupId, r.GroupIdChangedAt) = (NewText("g"), newer);
        });
        var real = Row(r =>
        {
            (r.WhatsAppConsentChangedAt, r.SmsConsentChangedAt, r.RecipientPaysChangedAt) = (older, older, older);
            (r.GroupId, r.GroupIdChangedAt) = (NewText("g"), older);
        });
        var group = real.GroupId;

        UsernameFixFieldRules.Write(wrong, real, NoChoices, Tckn, now);

        (real.WhatsAppConsent, real.SmsConsent, real.RecipientPaysActive).Should().Be((false, false, false));
        real.WhatsAppConsentChangedAt.Should().Be(older);
        real.SmsConsentChangedAt.Should().Be(older);
        real.RecipientPaysChangedAt.Should().Be(older);
        real.GroupId.Should().Be(group);
        real.GroupIdChangedAt.Should().Be(older);
    }

    /// <summary>
    /// Eksik seçim (spec §16-3, 400 <c>invalid-request</c>): çakışan birimlerden seçimi olmayan ya da değeri <c>wrong|real</c>
    /// olmayanlar <see cref="UsernameFixFieldRules.ConflictsOf"/>'un sırasıyla döner; çakışmayan birimin seçimi okunmaz. Eksik
    /// seçimle yazım atar ve hiçbir birimi yazmaz.
    /// </summary>
    [Fact]
    public void Eksik_ya_da_gecersiz_secim_birimi_bildirir()
    {
        var (now, older, newer) = Moments();
        var wrong = Row(r => SetAll(r, older));
        var real = Row(r => SetAll(r, newer));
        UsernameFixFieldRules.ConflictsOf(wrong, real, Tckn).Should().Equal(FullNameUnit, AddressUnit, EmailUnit, TcknUnit);

        UsernameFixFieldRules.MissingChoices(wrong, real, new UsernameFixChoices("wrong", null, "WRONG", "hepsi"), Tckn)
            .Should().Equal(AddressUnit, EmailUnit, TcknUnit);
        UsernameFixFieldRules.MissingChoices(wrong, real, new UsernameFixChoices("wrong", "real", "real", "wrong"), Tckn)
            .Should().BeEmpty();

        var name = real.FullName;
        var write = () => UsernameFixFieldRules.Write(wrong, real, new UsernameFixChoices("wrong", null, "real", "real"), Tckn, now);
        write.Should().Throw<ArgumentException>().WithMessage($"*{AddressUnit}*");
        real.FullName.Should().Be(name, "eksik seçimde hiçbir birim yazılmaz");
        real.FullNameChangedAt.Should().Be(newer);

        var empty = Row();
        var garbage = new UsernameFixChoices("x", "y", "z", "w");
        UsernameFixFieldRules.MissingChoices(wrong, empty, garbage, Tckn).Should().BeEmpty("çakışma yok: seçim okunmaz");
        UsernameFixFieldRules.Write(wrong, empty, garbage, Tckn, now);
        empty.FullName.Should().Be(wrong.FullName);
    }

    // ── Fatura bloğu (şirket adına fatura, spec 2026-12-23 §9) ────────────────

    /// <summary>
    /// Fatura bloğu seçim birimi değildir, damga kuralıyla R'ye taşınır: T damgalı ve (R damgasız ya da T daha yeni) →
    /// T'nin bloğu (damgalı boş blok kaldırmadır); değilse R damgalıysa R'ninki; ikisi de damgasızsa R doluysa R'ninki, değilse
    /// T'ninki. Sonuç iki taraftan birinin bloğundan farklıysa blok bütün yazılır ve taze damgalanır (yönlendirmede T'nin
    /// damgası onu geri almaz); iki taraf aynıysa — vergi no çözülmüş değeriyle, şifresi farklı olsa da — birim değişmez.
    /// Vergi no şifreli metniyle kopyalanır, yeniden şifrelenmez: çözülemeyen (anahtar kaybı) vergi no da seçilen tarafın
    /// şifreli metniyle birebir yazılır, boş değer yazılmaz. R'nin kaldırması (damgalı boş) T'nin damgasız bloğuna, eşit
    /// damgada R'nin bloğu T'ninkine yenilmez.
    /// </summary>
    [Theory]
    [InlineData("T yeni")]
    [InlineData("R yeni")]
    [InlineData("T damgalı boş ve yeni")]
    [InlineData("ikisi damgasız, R boş")]
    [InlineData("iki taraf aynı, şifresi farklı")]
    [InlineData("R damgalı boş, T damgasız dolu")]
    [InlineData("eşit damga, farklı blok")]
    [InlineData("R yeni, vergi nosu çözülemez")]
    [InlineData("T yeni, vergi nosu çözülemez")]
    public void Fatura_blogu_damga_kuraliyla_tasinir_sonuc_farkliysa_taze_damgalanir(string scenario)
    {
        var (now, older, newer) = Moments();
        var sameVkn = TestVkn.NewValid();
        var (wrong, real, winner, stamp) = scenario switch
        {
            "T yeni" => (Row(r => SetInvoice(r, newer)), Row(r => SetInvoice(r, older)), "wrong", (DateTimeOffset?)now),
            "R yeni" => (Row(r => SetInvoice(r, older)), Row(r => SetInvoice(r, newer)), "real", now),
            "T damgalı boş ve yeni" => (Row(r => r.InvoiceChangedAt = newer), Row(r => SetInvoice(r, older)), "wrong", now),
            "ikisi damgasız, R boş" => (Row(r => SetInvoice(r, null)), Row(), "wrong", now),
            "iki taraf aynı, şifresi farklı" =>
                (Row(r => SetInvoice(r, older, sameVkn)), Row(r => SetInvoice(r, newer, sameVkn)), "real", newer),
            "R damgalı boş, T damgasız dolu" => (Row(r => SetInvoice(r, null)), Row(r => r.InvoiceChangedAt = newer), "real", now),
            "eşit damga, farklı blok" => (Row(r => SetInvoice(r, older)), Row(r => SetInvoice(r, older)), "real", now),
            "R yeni, vergi nosu çözülemez" => (Row(r => SetInvoice(r, older)), Row(r => SetInvoice(r, newer)), "real", now),
            "T yeni, vergi nosu çözülemez" => (Row(r => SetInvoice(r, newer)), Row(r => SetInvoice(r, older)), "wrong", now),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "bilinmeyen senaryo"),
        };
        if (scenario == "iki taraf aynı, şifresi farklı")
        {
            (wrong.InvoiceTitle, wrong.InvoiceTaxOffice) = (real.InvoiceTitle, real.InvoiceTaxOffice);
            (wrong.InvoiceCity, wrong.InvoiceDistrict, wrong.InvoiceAddress) =
                (real.InvoiceCity, real.InvoiceDistrict, real.InvoiceAddress);
            wrong.InvoiceTaxNumberProtected.Should().NotBe(real.InvoiceTaxNumberProtected, "ön koşul: şifreler farklı");
        }
        if (scenario.EndsWith("vergi nosu çözülemez", StringComparison.Ordinal))
        {
            // Anahtar kaybı: CfDJ8 önekli ama çözülemeyen yük, kazanan tarafta.
            var winnerRow = winner == "wrong" ? wrong : real;
            winnerRow.InvoiceTaxNumberProtected = $"CfDJ8{Guid.NewGuid():N}";
            Tckn.Unprotect(winnerRow.InvoiceTaxNumberProtected).Should().BeNull("ön koşul: vergi no çözülemez");
        }
        var expected = InvoiceValues(winner == "wrong" ? wrong : real);

        UsernameFixFieldRules.Write(wrong, real, NoChoices, Tckn, now);

        InvoiceValues(real).Should().Equal(expected, "blok bütün: karışık blok yok");
        real.InvoiceChangedAt.Should().Be(stamp);
        CustomerFieldMerge.Apply(real, CustomerSyncFields.From(wrong));
        InvoiceValues(real).Should().Equal(expected, "T'nin damgası yönlendirmede R'ninkini geçmez");
    }

    /// <summary>Fatura bloğu seçim birimi değildir (spec §9): iki dolu ve farklı blok çakışma sayılmaz, seçim istemez;
    /// önizleme ve panel değişmez.</summary>
    [Fact]
    public void Fatura_blogu_secim_birimi_degildir()
    {
        var (now, older, newer) = Moments();
        var wrong = Row(r => SetInvoice(r, older));
        var real = Row(r => SetInvoice(r, newer));

        UsernameFixFieldRules.ConflictsOf(wrong, real, Tckn).Should().BeEmpty("iki dolu ve farklı blok çakışma değildir");
        UsernameFixFieldRules.MissingChoices(wrong, real, NoChoices, Tckn).Should().BeEmpty();
        var write = () => UsernameFixFieldRules.Write(wrong, real, NoChoices, Tckn, now);
        write.Should().NotThrow("blok seçim istemez");
    }

    /// <summary>Birleştirme çekirdeği bloğu alan kuralından çıkarır, onu <see cref="UsernameFixFieldRules.Write"/> yazar
    /// (spec §9): çıkarılmasaydı çekirdeğin damga kuralı T'nin bloğunu Write'ın kararından sonra yeniden yazabilirdi.
    /// Çıkarılanlar <see cref="CustomerFieldUnits"/>'in on biriminin hepsi.</summary>
    [Fact]
    public void ExcludedUnits_fatura_birimini_icerir()
    {
        UsernameFixFieldRules.ExcludedUnits.HasFlag(CustomerFieldUnits.Invoice).Should().BeTrue();
        UsernameFixFieldRules.ExcludedUnits.Should().Be(
            Enum.GetValues<CustomerFieldUnits>().Aggregate(CustomerFieldUnits.None, (all, unit) => all | unit),
            "çekirdeğin damga kuralına yalnız izinler ve alıcı öder kalır");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private const string FullNameUnit = "fullName";
    private const string PhoneUnit = "phone";
    private const string EmailUnit = "email";
    private const string TcknUnit = "tckn";
    private const string AddressUnit = "address";

    private static readonly Guid LicenseId = Guid.NewGuid();

    /// <summary>Kuralın anı ve ondan önceki iki damga (eski, yeni).</summary>
    private static (DateTimeOffset Now, DateTimeOffset Older, DateTimeOffset Newer) Moments()
    {
        var now = DateTimeOffset.UtcNow;
        return (now, now.AddDays(-2), now.AddHours(-1));
    }

    private static string NewText(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    /// <summary>Bellekte bir müşteri satırı; <paramref name="shape"/> alanlarını doldurur.</summary>
    private static WpfCustomerProjection Row(Action<WpfCustomerProjection>? shape = null)
    {
        var row = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(),
            LicenseId = LicenseId,
            Platform = UsernameFixTestKit.Instagram,
            Username = $"ornek_{Guid.NewGuid():N}",
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        shape?.Invoke(row);
        return row;
    }

    /// <summary>Birime üretilmiş bir değer (<paramref name="filled"/>) ya da boş değer yazar, damgasıyla; adres bloğunun üç
    /// parçası birlikte.</summary>
    private static void Set(WpfCustomerProjection r, string unit, bool filled, DateTimeOffset at)
    {
        switch (unit)
        {
            case FullNameUnit:
                (r.FullName, r.FullNameChangedAt) = (filled ? NewText("ad") : null, at);
                break;
            case PhoneUnit:
                (r.Phone, r.PhoneChangedAt) = (filled ? TestPhone.NewE164() : null, at);
                break;
            case EmailUnit:
                (r.Email, r.EmailChangedAt) = (filled ? $"e{Guid.NewGuid():N}@example.com" : null, at);
                break;
            case TcknUnit:
                (r.TcknProtected, r.TcknChangedAt) = (filled ? Tckn.Protect(TestTckn.NewValid()) : null, at);
                break;
            case AddressUnit:
                r.AddressChangedAt = at;
                if (filled) (r.Address, r.District, r.City) = (NewText("satir"), NewText("ilce"), NewText("il"));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(unit), unit, "bilinmeyen birim");
        }
    }

    /// <summary>Dört seçim biriminin dördü de üretilmiş değerlerle dolu (iki satırda kurulunca dördü de çakışır).</summary>
    private static void SetAll(WpfCustomerProjection r, DateTimeOffset at)
    {
        foreach (var unit in new[] { FullNameUnit, AddressUnit, EmailUnit, TcknUnit })
            Set(r, unit, filled: true, at);
    }

    /// <summary>Birimin değeri; adres bloğu "satır|ilçe|il", hepsi boşsa null.</summary>
    private static string? ValueOf(WpfCustomerProjection r, string unit) => unit switch
    {
        FullNameUnit => r.FullName,
        PhoneUnit => r.Phone,
        EmailUnit => r.Email,
        TcknUnit => r.TcknProtected,
        AddressUnit => r.Address is null && r.District is null && r.City is null
            ? null
            : $"{r.Address}|{r.District}|{r.City}",
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "bilinmeyen birim"),
    };

    private static DateTimeOffset? StampOf(WpfCustomerProjection r, string unit) => unit switch
    {
        FullNameUnit => r.FullNameChangedAt,
        PhoneUnit => r.PhoneChangedAt,
        EmailUnit => r.EmailChangedAt,
        TcknUnit => r.TcknChangedAt,
        AddressUnit => r.AddressChangedAt,
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "bilinmeyen birim"),
    };

    /// <summary>Üretilmiş değerlerle tam fatura bloğu (ayrı fatura adresli, beyanı işaretli), damgasıyla; vergi no
    /// <paramref name="vkn"/> ya da yeni bir <see cref="TestVkn"/>, şifrelenmiş.</summary>
    private static void SetInvoice(WpfCustomerProjection r, DateTimeOffset? at, string? vkn = null)
    {
        (r.InvoiceTitle, r.InvoiceTaxNumberProtected, r.InvoiceTaxOffice) =
            (NewText("unvan"), Tckn.Protect(vkn ?? TestVkn.NewValid()), NewText("daire"));
        (r.InvoiceEInvoiceDeclared, r.InvoiceAddressSameAsShipping) = (true, false);
        (r.InvoiceCity, r.InvoiceDistrict, r.InvoiceAddress) = (NewText("il"), NewText("ilce"), NewText("adres"));
        r.InvoiceChangedAt = at;
    }

    /// <summary>Fatura bloğunun sekiz değeri (damga hariç), sabit sırayla.</summary>
    private static object?[] InvoiceValues(WpfCustomerProjection r) =>
    [
        r.InvoiceTitle, r.InvoiceTaxNumberProtected, r.InvoiceTaxOffice, r.InvoiceEInvoiceDeclared,
        r.InvoiceAddressSameAsShipping, r.InvoiceCity, r.InvoiceDistrict, r.InvoiceAddress,
    ];

    private static UsernameFixChoices ChoicesOf(string unit, string choice) => unit switch
    {
        FullNameUnit => NoChoices with { FullName = choice },
        AddressUnit => NoChoices with { Address = choice },
        EmailUnit => NoChoices with { Email = choice },
        TcknUnit => NoChoices with { Tckn = choice },
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "seçim birimi değil"),
    };
}
