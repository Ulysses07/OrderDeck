using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltme önizlemesinin gövdesi (spec 2026-12-22 §6, §7, §8, §16-2; plan Görev 4 dilim B),
/// <see cref="UsernameFixPreviewService.BuildAsync"/> doğrudan, kilitsiz özneyle. Temel çift uygundur: formdan gelen
/// telefonlu T ("ornekhesap…") ve sohbetten gelen telefonsuz R ("ornek_hesap…"), ikisi de grupsuz, aynı platformda; her
/// senaryo yalnız kendi verisini ekler. Sayılar satırın kendisi ve kopyaları üzerindendir; kopyalı, gruplu ve istekli tohum
/// ve sorguların SQL çevirisi <see cref="UsernameFixPreviewRelationalTests"/>'te. Kişisel veri yoktur: adlar ve metinler
/// kimliklerden üretilir, telefonlar <see cref="TestPhone"/>'dan, TCKN <see cref="TestTckn"/>'den.
/// </summary>
public sealed class UsernameFixPreviewTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public UsernameFixPreviewTests(ApiFactory factory) => _factory = factory;

    /// <summary>
    /// Ret önizlemeyi kesmez (spec §16-2): <c>phones-differ</c>'de de iki sütun, sayılar, sürüm belirteçleri ve sonuçlar
    /// gelir, <c>eligible</c> false'tur. Telefon yalnız son iki haneyle görünür ve hiçbir zaman seçim birimi değildir.
    /// </summary>
    [Fact]
    public async Task Ret_varken_govde_yine_tam_doner_eligible_false()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrongPhone = NewPhone();
        var realPhone = NewPhone(wrongPhone);
        var wrong = await kit.RowAsync(wrongName, wrongPhone, shape: r => r.FullName = NewName());
        var real = await kit.RowAsync(realName, realPhone);
        await kit.OrderAsync(wrong);
        await kit.OrderAsync(real);
        await kit.OrderAsync(real);

        var preview = await kit.PreviewAsync(wrong, real);

        preview.Eligible.Should().BeFalse();
        preview.Reasons.Should().Equal("phones-differ");
        (preview.Wrong.CustomerId, preview.Wrong.Handle, preview.Wrong.FullName, preview.Wrong.OrderCount)
            .Should().Be((Hex(wrong), wrongName, wrong.FullName, 1));
        preview.Wrong.PhoneMasked.Should().Be("*** ** " + wrongPhone[^2..]);
        (preview.Real.CustomerId, preview.Real.Handle, preview.Real.OrderCount).Should().Be((Hex(real), realName, 2));
        preview.Real.PhoneMasked.Should().Be("*** ** " + realPhone[^2..]);
        preview.Moves.Orders.Should().Be(1);
        Convert.FromBase64String(preview.WrongVersion).Should().HaveCount(8, "sürüm belirteci ChangeSeq'in 8 baytıdır");
        Convert.FromBase64String(preview.RealVersion).Should().HaveCount(8);
        preview.RepresentativeAfter.CustomerId.Should().Be(Hex(real));
        preview.Conflicts.Should().BeEmpty("telefon hiçbir zaman seçim birimi değildir");
        preview.AliasOwner.Should().BeNull();
    }

    /// <summary>
    /// Sipariş, kargo dosyası, bakiye, iade paketi, değişim notu, bağ, ödeme ve sohbet ret değildir (S6, spec §6 "İzin
    /// verilenler"). <c>moves</c> satır sayılarıdır: bakiye satırı 1, tutarı T'nin sütunundadır.
    /// </summary>
    [Fact]
    public async Task Siparisli_dosyali_bakiyeli_iadeli_T_uygundur()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var sold = await kit.OrderAsync(wrong);
        var returned = await kit.OrderAsync(wrong);
        await kit.FileAsync(wrong, ShipmentStatus.Shipped, sold, returned);
        await kit.BalanceAsync(wrong, 120.50m);
        await kit.BalanceTransactionAsync(wrong, 100m);
        await kit.BalanceTransactionAsync(wrong, 20.50m);
        await kit.ReturnAsync(wrong, returned);
        await kit.ShopperLinkAsync(wrong);
        await kit.IbanMemoryAsync(wrong);
        await kit.PaymentAsync(wrong);
        await kit.WaConversationAsync(wrong);

        var preview = await kit.PreviewAsync(wrong, real);

        preview.Eligible.Should().BeTrue("sipariş ve kargo dosyası için ret kodu yoktur (S6)");
        preview.Reasons.Should().BeEmpty();
        preview.Moves.Should().Be(new UsernameFixMovesDto(
            Orders: 2, Shipments: 1, Balance: 1, BalanceTransactions: 2, ReturnBatches: 1, PendingExchanges: 1,
            ShopperLinks: 1, IbanMemories: 1, Payments: 1, WaConversations: 1));
        preview.Wrong.Balance.Should().Be(120.50m, "tutar sütundadır; moves.balance satır sayısıdır");
        (preview.Wrong.OrderCount, preview.Wrong.ShipmentFileCount, preview.Wrong.ReturnBatchCount,
                preview.Wrong.PendingExchangeCount)
            .Should().Be((2, 1, 1, 1));
        (preview.Real.OrderCount, preview.Real.ShipmentFileCount, preview.Real.Balance, preview.Real.ReturnBatchCount,
                preview.Real.PendingExchangeCount)
            .Should().Be((0, 0, 0m, 0, 0));
    }

    /// <summary>
    /// Yön uyarısı (S6) canlı siparişleri sayar: iptal edilmemiş, kargo ücreti ve onaysız yedek olmayan; basılmamış da
    /// canlıdır (spec §20). Eşitlikte uyarı yoktur; T'ninki çoksa uyarı çıkar ve düzeltme uygun kalır.
    /// </summary>
    [Fact]
    public async Task Yon_uyarisi_yalniz_canli_siparis_coksa()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        await kit.OrderAsync(wrong);
        await kit.OrderAsync(wrong);
        await kit.OrderAsync(wrong, shape: o => o.PrintedAt = null);
        await kit.OrderAsync(wrong, shape: o => o.CancelledAt = DateTimeOffset.UtcNow);
        await kit.OrderAsync(wrong, shape: o => o.CancelledAt = DateTimeOffset.UtcNow);
        await kit.OrderAsync(wrong, shape: o => o.IsShippingFee = true);
        await kit.OrderAsync(wrong, shape: o => o.IsTentativeBackup = true);
        for (var i = 0; i < 3; i++) await kit.OrderAsync(real);

        var even = await kit.PreviewAsync(wrong, real);
        (even.Wrong.LiveOrderCount, even.Wrong.OrderCount, even.Real.LiveOrderCount).Should().Be((3, 7, 3));
        even.DirectionWarning.Should().BeFalse("eşitlikte uyarı yok; iptal, kargo ücreti ve onaysız yedek sayılmaz");

        await kit.OrderAsync(wrong);
        var more = await kit.PreviewAsync(wrong, real);
        more.Wrong.LiveOrderCount.Should().Be(4);
        more.DirectionWarning.Should().BeTrue();
        more.Eligible.Should().BeTrue("yön uyarısı ret değildir");
    }

    /// <summary>
    /// Sohbet siparişi notu (spec §6): T'nin yayın dışı olmayan bir oturumda siparişi varsa. Yayın dışı satış oturumundaki ve
    /// oturumsuz sipariş sayılmaz; R'nin sohbet siparişi T'nin notunu açmaz.
    /// </summary>
    [Fact]
    public async Task Sohbet_notu_yalniz_yayin_ici_siparisle()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        await kit.OrderAsync(wrong, await kit.SessionAsync(DateOnly.FromDateTime(DateTime.UtcNow)));
        await kit.OrderAsync(wrong, shape: o => o.SessionId = null);
        await kit.OrderAsync(real);

        (await kit.PreviewAsync(wrong, real)).WrongHasChatOrders.Should().BeFalse(
            "T'nin yalnız yayın dışı ve oturumsuz siparişi var");

        await kit.OrderAsync(wrong);

        (await kit.PreviewAsync(wrong, real)).WrongHasChatOrders.Should().BeTrue();
    }

    /// <summary>
    /// İki tarafın da açık (Pending/Held) dosyası varsa R düzeltmeden sonra iki açık dosyayla kalır (spec §7). Gönderilmiş ve
    /// alıcı ödemeli dosya açık değildir; açık dosyalardaki etiket iptal edilmemiş bağlı siparişlerdir.
    /// </summary>
    [Fact]
    public async Task Iki_acik_dosyada_openShipmentFilesAfter_2_ve_acik_etiket_sayisi()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var labelled = await kit.OrderAsync(wrong);
        var cancelled = await kit.OrderAsync(wrong, shape: o => o.CancelledAt = DateTimeOffset.UtcNow);
        await kit.FileAsync(wrong, ShipmentStatus.Pending, labelled, cancelled);
        await kit.FileAsync(wrong, ShipmentStatus.Shipped, await kit.OrderAsync(wrong));
        await kit.FileAsync(real, ShipmentStatus.Held, await kit.OrderAsync(real));
        await kit.FileAsync(real, ShipmentStatus.RecipientPays, await kit.OrderAsync(real));

        var preview = await kit.PreviewAsync(wrong, real);

        preview.OpenShipmentFilesAfter.Should().Be(2);
        (preview.Wrong.ShipmentFileCount, preview.Wrong.OpenShipmentFileCount, preview.Wrong.OpenFileLabelCount)
            .Should().Be((2, 1, 1), "iptal edilmiş sipariş açık dosyanın etiketi sayılmaz");
        (preview.Real.ShipmentFileCount, preview.Real.OpenShipmentFileCount, preview.Real.OpenFileLabelCount)
            .Should().Be((2, 1, 1), "alıcı ödemeli dosya açık değildir");
        preview.Moves.Shipments.Should().Be(2);
        preview.Eligible.Should().BeTrue();
    }

    /// <summary>
    /// Çakışma yalnız iki tarafı dolu ve farklı birimlerdedir (spec §7): tek tarafta dolu e-posta ve yalnız harf farkıyla
    /// yazılmış adres çakışma değildir. Telefon hiçbir zaman çakışma birimi olmaz; iki dolu ve farklı telefon reddedilir (S3).
    /// </summary>
    [Fact]
    public async Task Cakisma_yalniz_iki_dolu_ve_farkli_birimde_telefon_hic_yok()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var (district, city) = ($"ilce-{Guid.NewGuid():N}"[..12], $"il-{Guid.NewGuid():N}"[..10]);
        var wrongTckn = TestTckn.NewValid();
        var realTckn = OtherTckn(wrongTckn);
        var wrongPhone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, wrongPhone, shape: r =>
        {
            r.FullName = NewName();
            r.Email = $"{wrongName}@example.com";
            (r.Address, r.District, r.City) = ("satir-1", district, city);
            r.TcknProtected = kit.Protect(wrongTckn);
        });
        var real = await kit.RowAsync(realName, NewPhone(wrongPhone), shape: r =>
        {
            r.FullName = NewName();
            (r.Address, r.District, r.City) = ("SATIR-1", district.ToUpperInvariant(), city.ToUpperInvariant());
            r.TcknProtected = kit.Protect(realTckn);
        });

        var preview = await kit.PreviewAsync(wrong, real);

        preview.Reasons.Should().Equal("phones-differ");
        preview.Conflicts.Should().Equal(
            new UsernameFixConflictDto("fullName", wrong.FullName!, real.FullName!, "wrong"),
            new UsernameFixConflictDto("tckn", "*** ** " + wrongTckn[^2..], "*** ** " + realTckn[^2..], "real"));
        preview.Wrong.EmailMasked.Should().Be($"***{wrongName[^2..]}@***.com");
        preview.Real.EmailMasked.Should().BeNull();
    }

    /// <summary>
    /// Ön seçim (spec §7): ad soyadda formun (T) değeri, damgası ne olursa olsun; adreste R'nin damgası daha yeniyse R, değilse
    /// T; e-posta ve TCKN'de damgası daha yeni olan, eşitse R. Adres çakışması "İlçe / İl" metniyle gelir.
    /// </summary>
    [Fact]
    public async Task On_secimler_fullName_wrong_adres_ve_email_damgaya_gore()
    {
        var kit = await CreateAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var (older, newer) = (now.AddDays(-2), now.AddHours(-1));

        var (realNewer, wrong, real) = await StampedConflictsAsync(kit,
            name: (older, newer), address: (older, newer), email: (newer, older), tckn: (older, older));
        Preselects(realNewer).Should().Equal(
            ("fullName", "wrong"), ("address", "real"), ("email", "wrong"), ("tckn", "real"));
        realNewer.Conflicts.Single(c => c.Unit == "address").Should().Be(new UsernameFixConflictDto(
            "address", $"{wrong.District} / {wrong.City}", $"{real.District} / {real.City}", "real"));

        var (wrongNewer, _, _) = await StampedConflictsAsync(kit,
            name: (null, null), address: (newer, older), email: (older, newer), tckn: (newer, older));
        Preselects(wrongNewer).Should().Equal(
            ("fullName", "wrong"), ("address", "wrong"), ("email", "real"), ("tckn", "wrong"));

        var (unstamped, _, _) = await StampedConflictsAsync(kit,
            name: (null, null), address: (null, null), email: (null, null), tckn: (null, null));
        Preselects(unstamped).Should().Equal(
            ("fullName", "wrong"), ("address", "wrong"), ("email", "real"), ("tckn", "real"));
    }

    /// <summary>
    /// TCKN çözülmüş değeriyle karşılaştırılır (spec §7): aynı değerin iki şifresi farklıdır, çakışma değildir. Maskeli
    /// gösterim de çözülmüş değerin son iki hanesidir.
    /// </summary>
    [Fact]
    public async Task Ayni_TCKN_farkli_sifrede_cakisma_degildir()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var tckn = TestTckn.NewValid();
        var (wrongCipher, realCipher) = (kit.Protect(tckn), kit.Protect(tckn));
        wrongCipher.Should().NotBe(realCipher, "ön koşul: aynı değerin şifreleri farklıdır");
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.TcknProtected = wrongCipher);
        var real = await kit.RowAsync(realName, shape: r => r.TcknProtected = realCipher);

        var same = await kit.PreviewAsync(wrong, real);

        same.Conflicts.Should().BeEmpty();
        (same.Wrong.TcknMasked, same.Real.TcknMasked).Should().Be(("*** ** " + tckn[^2..], "*** ** " + tckn[^2..]));

        var other = OtherTckn(tckn);
        await kit.UpdateAsync(real, r => r.TcknProtected = kit.Protect(other));

        (await kit.PreviewAsync(wrong, real)).Conflicts.Should().Equal(
            new UsernameFixConflictDto("tckn", "*** ** " + tckn[^2..], "*** ** " + other[^2..], "real"));
    }

    /// <summary>
    /// Seçimsiz sonuçlar (spec §7) yalnız iki taraf farklıyken gelir: izinler ve alıcı öder damga kuralıyla (en yeni cevap),
    /// kara liste iki tarafın VEYA'sıyla; T'nin daha yeni "listede değil"i R'yi listeden çıkarmaz.
    /// </summary>
    [Fact]
    public async Task Otomatik_sonuclar_ve_kara_liste_VEYA()
    {
        var kit = await CreateAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var (older, newer) = (now.AddDays(-2), now.AddHours(-1));
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r =>
        {
            (r.WhatsAppConsent, r.WhatsAppConsentChangedAt) = (true, newer);
            (r.SmsConsent, r.SmsConsentChangedAt) = (false, newer);
            (r.RecipientPaysActive, r.RecipientPaysChangedAt) = (true, newer);
            (r.IsBlacklisted, r.BlacklistChangedAt) = (false, newer);
        });
        var real = await kit.RowAsync(realName, shape: r =>
        {
            (r.WhatsAppConsent, r.WhatsAppConsentChangedAt) = (false, older);
            (r.SmsConsent, r.SmsConsentChangedAt) = (true, older);
            (r.RecipientPaysActive, r.RecipientPaysChangedAt) = (true, older);
            (r.IsBlacklisted, r.BlacklistReason, r.BlacklistedAt, r.BlacklistChangedAt) = (true, "sebep", older, older);
        });

        var preview = await kit.PreviewAsync(wrong, real);

        preview.Automatic.Should().Equal(
            new UsernameFixAutomaticDto("whatsAppConsent", "yes"),
            new UsernameFixAutomaticDto("smsConsent", "no"),
            new UsernameFixAutomaticDto("blacklist", "yes"));
        (preview.Wrong.Blacklisted, preview.Real.Blacklisted).Should().Be((false, true));

        var (laterName, earlierName) = NewSpellings();
        var stale = await kit.RowAsync(laterName, NewPhone(), shape: r =>
            (r.WhatsAppConsent, r.WhatsAppConsentChangedAt) = (true, older));
        var current = await kit.RowAsync(earlierName, shape: r =>
            (r.WhatsAppConsent, r.WhatsAppConsentChangedAt) = (false, newer));

        (await kit.PreviewAsync(stale, current)).Automatic.Should().Equal(
            new UsernameFixAutomaticDto("whatsAppConsent", "no"));
    }

    /// <summary>
    /// Düzeltmeden sonraki temsil satırı (spec §7, Q14): kişi kipinde hedef gruptaki canlı üyeler eksi T arasından temsil
    /// kuralıyla, telefonlu üçüncü üye X; ad kişinin adıdır (X'in). Satır kipinde (<c>CustomerPersonScope:Enabled=false</c>)
    /// R; siparişsiz R'nin adı projeksiyon adıdır.
    /// </summary>
    [Fact]
    public async Task Temsil_satiri_kisi_kipinde_telefonlu_X_satir_kipinde_R()
    {
        var kit = await CreateAsync(_factory);
        var group = NewGroup();
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName);
        var real = await kit.RowAsync(realName, group: group, shape: r => r.FullName = NewName());
        var other = await kit.RowAsync(phone: TestPhone.NewE164(), group: group, platform: "youtube",
            shape: r => r.FullName = NewName());

        var person = await kit.PreviewAsync(wrong, real);

        person.Eligible.Should().BeTrue();
        person.RepresentativeAfter.Should().Be(new UsernameFixRepresentativeDto(Hex(other), other.Username, other.FullName));

        var row = await kit.PreviewAsync(wrong, real, new CustomerPersonScopeOptions { Enabled = false });

        row.RepresentativeAfter.Should().Be(new UsernameFixRepresentativeDto(Hex(real), realName, real.FullName));
    }

    /// <summary>
    /// Tek telefon kuralı (<c>UsernameFixFieldRules.PhoneAfter</c>; plan Görev 7 dilim E): R'nin telefonu rakamsız
    /// ("-"), yani boştur; T'nin geçerli cebi R'ye geçer. Hedef grupta aynı cepli X var. Uygulama R'ye T'nin cebini yazar ve
    /// temsil kuralı iki cepli üyeden Id sırasıyla R'yi seçer; önizlemenin temsil satırı da odur. Önizleme "boş"u ayrı
    /// tanımlasaydı R'yi "-" ile telefonsuz sayar, X'i gösterirdi.
    /// </summary>
    [Fact]
    public async Task R_nin_rakamsiz_telefonunda_temsil_satiri_uygulamanin_sectigi_satirdir()
    {
        var kit = await CreateAsync(_factory);
        var group = NewGroup();
        var phone = TestPhone.NewE164();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() }.OrderBy(id => id.ToString("N"), StringComparer.Ordinal).ToArray();
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName, "-", group, shape: r => r.Id = ids[0]);
        var other = await kit.RowAsync(phone: phone, group: group, platform: "youtube", shape: r => r.Id = ids[1]);

        var preview = await kit.PreviewAsync(wrong, real);

        preview.Eligible.Should().BeTrue("R'nin rakamsız telefonu boştur: satır kuralı ret vermez");
        var applied = await kit.ReloadAsync(real);
        UsernameFixFieldRules.Write(await kit.ReloadAsync(wrong), applied, new UsernameFixChoices(null, null, null, null),
            _factory.Services.GetRequiredService<TcknProtector>(), DateTimeOffset.UtcNow);
        applied.Phone.Should().Be(phone, "uygulama T'nin cebini R'ye yazar");
        PersonRepresentativeRule.Pick([
                new PersonMembership.MemberRow(applied.Id, false, applied.Phone),
                new PersonMembership.MemberRow(other.Id, false, other.Phone),
            ])
            .Should().Be(real.Id, "uygulamadan sonra iki cepli üyeden Id sırası R'yi seçer");
        preview.RepresentativeAfter.CustomerId.Should().Be(Hex(real), "önizleme uygulamanın seçeceği satırı gösterir");
    }

    /// <summary>
    /// Kartın düzeltmeden sonraki adı ad soyad seçimine bağlıysa boştur ve başlık değişir (spec §7, Q9). Aynı gruptaki telefonlu
    /// üçüncü üye temsil satırıyken başlık onundur: ad seçimden bağımsızdır, düzeltme başlığı değiştirmez.
    /// </summary>
    [Fact]
    public async Task Ad_soyad_cakisirken_displayName_null_ve_titleChanges_true()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.FullName = NewName());
        var real = await kit.RowAsync(realName, shape: r => r.FullName = NewName());

        var conflict = await kit.PreviewAsync(wrong, real);

        conflict.Conflicts.Select(c => c.Unit).Should().Equal("fullName");
        conflict.RepresentativeAfter.Should().Be(new UsernameFixRepresentativeDto(Hex(real), realName, null),
            "kartın adı operatörün ad soyad seçimine bağlı");
        conflict.TitleChanges.Should().BeTrue();

        var group = NewGroup();
        var (groupedWrongName, groupedRealName) = NewSpellings();
        var groupedWrong = await kit.RowAsync(groupedWrongName, group: group, shape: r => r.FullName = NewName());
        var groupedReal = await kit.RowAsync(groupedRealName, group: group, shape: r => r.FullName = NewName());
        var representative = await kit.RowAsync(phone: TestPhone.NewE164(), group: group, platform: "youtube",
            shape: r => r.FullName = NewName());

        var kept = await kit.PreviewAsync(groupedWrong, groupedReal);

        kept.Conflicts.Select(c => c.Unit).Should().Equal("fullName");
        kept.RepresentativeAfter.Should().Be(new UsernameFixRepresentativeDto(
            Hex(representative), representative.Username, representative.FullName));
        kept.TitleChanges.Should().BeFalse("kartın başlığı düzeltmeden önce de sonra da temsil satırının");
    }

    /// <summary>
    /// Tek hesaplı siparişli kart başlığını en son siparişten okur (spec §7, Q9): T siparişsizken düzeltmeden sonraki ad ve
    /// tanıtıcı R'nin en son siparişinindir. Ad soyadlar çakışsa da ad seçimden bağımsızdır, boş kalmaz.
    /// </summary>
    [Fact]
    public async Task Tek_hesapta_T_siparissizken_kart_R_nin_son_siparisinden()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.FullName = NewName());
        var real = await kit.RowAsync(realName, shape: r => r.FullName = NewName());
        var order = await kit.OrderAsync(real, shape: o => o.Username = realName.ToUpperInvariant());

        var preview = await kit.PreviewAsync(wrong, real);

        preview.Conflicts.Select(c => c.Unit).Should().Equal("fullName");
        order.DisplayName.Should().NotBeNullOrWhiteSpace("ön koşul: siparişin kendi takma adı var");
        preview.RepresentativeAfter.Should().Be(new UsernameFixRepresentativeDto(Hex(real), order.Username, order.DisplayName),
            "ad ve tanıtıcı siparişin; ad soyad seçimi onları değiştirmez");
        preview.TitleChanges.Should().BeTrue();
    }

    /// <summary>
    /// T'nin taşınan siparişleri en yenidir ama kartın kimliğini belirlemez (spec §7 kimlik kuralı): T'nin siparişi varken
    /// tek hesaplı kartın adı R'nin projeksiyon adı, tanıtıcısı R'ninkidir; R'nin kendi son siparişinin adı okunmaz. T'nin
    /// kartı bugün T'nin son siparişini gösterdiği için başlık değişir.
    /// </summary>
    [Fact]
    public async Task Tek_hesapta_T_siparisliyken_kart_R_nin_projeksiyonundan()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName, shape: r => r.FullName = NewName());
        await kit.OrderAsync(wrong);
        var realOrder = await kit.OrderAsync(real);

        var preview = await kit.PreviewAsync(wrong, real);

        preview.Conflicts.Should().BeEmpty();
        realOrder.DisplayName.Should().NotBe(real.FullName, "ön koşul: siparişin adı projeksiyonunkinden farklı");
        preview.RepresentativeAfter.Should().Be(new UsernameFixRepresentativeDto(Hex(real), realName, real.FullName));
        preview.TitleChanges.Should().BeTrue("T'nin kartı T'nin son siparişinin adını ve tanıtıcısını gösteriyordu");
    }

    /// <summary>
    /// Gruplu kişinin tanıtıcısı kartın iki dalı gibidir: temsil satırı okunabilir adı olmayan kanal kimlikli bir YouTube
    /// hesabıysa siparişsiz kişide tanıtıcı <c>YouTube …XXXX</c> etiketidir, siparişli kişide kişinin adı (burada R'nin adı).
    /// </summary>
    [Fact]
    public async Task Gruplu_kiside_tanitici_kartin_siparissiz_ve_siparisli_dalina_uyar()
    {
        var kit = await CreateAsync(_factory);
        var group = NewGroup();
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName);
        var real = await kit.RowAsync(realName, group: group, shape: r => r.FullName = NewName());
        var channel = await kit.RowAsync("UC" + Guid.NewGuid().ToString("N")[..22], TestPhone.NewE164(), group, "youtube");

        var orderless = await kit.PreviewAsync(wrong, real);

        orderless.RepresentativeAfter.Should().Be(new UsernameFixRepresentativeDto(Hex(channel),
                CustomerHandle.FallbackPrefix + channel.Username[^CustomerHandle.FallbackTailLength..], real.FullName),
            "siparişsiz kart tanıtıcıya kişinin adını vermez");

        await kit.OrderAsync(real);
        var ordered = await kit.PreviewAsync(wrong, real);

        ordered.RepresentativeAfter.Should().Be(new UsernameFixRepresentativeDto(Hex(channel), real.FullName, real.FullName),
            "siparişli kartta okunabilir adı olmayan kanal kimliğinin tanıtıcısı kişinin adıdır");
    }

    /// <summary>
    /// Düzeltmeden önceki kartın tanıtıcısı da kartın iki dalına uyar: T, R ve X aynı grupta; X temsil satırıdır (telefonlu),
    /// okunabilir adı olmayan kanal kimlikli bir YouTube hesabı. Ad soyad yalnız R'de: kişinin adı önce de sonra da R'ninki.
    /// Tanıtıcı kişinin siparişine bağlıdır (X'in siparişi varken kişinin adı, yokken <c>YouTube …XXXX</c>) ve iki hâlde de
    /// önce ve sonra aynıdır: başlık değişmez. Önceki kartın sipariş dalı yanlış okunsaydı (hep siparişli ya da hep
    /// siparişsiz) hâllerden birinde iki tanıtıcı ayrışır, başlık değişti görünürdü.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ayni_gruptaki_kanal_kimlikli_temsil_satirinda_baslik_degismez(bool memberHasOrder)
    {
        var kit = await CreateAsync(_factory);
        var group = NewGroup();
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, group: group);
        var real = await kit.RowAsync(realName, group: group, shape: r => r.FullName = NewName());
        var channel = await kit.RowAsync("UC" + Guid.NewGuid().ToString("N")[..22], TestPhone.NewE164(), group, "youtube");
        if (memberHasOrder) await kit.OrderAsync(channel);

        var preview = await kit.PreviewAsync(wrong, real);

        preview.Eligible.Should().BeTrue("ön koşul: düzeltme uygun");
        var handle = memberHasOrder
            ? real.FullName
            : CustomerHandle.FallbackPrefix + channel.Username[^CustomerHandle.FallbackTailLength..];
        preview.RepresentativeAfter.Should().Be(new UsernameFixRepresentativeDto(Hex(channel), handle, real.FullName),
            "ön koşul: temsil satırı X, tanıtıcısı kişinin sipariş dalından");
        preview.TitleChanges.Should().BeFalse("kartın adı ve tanıtıcısı düzeltmeden önce de sonra da aynı");
    }

    /// <summary>
    /// Grubu değişecek hesaplar (spec §8): 1. durumda T'nin grubundaki canlı asıl üyeler R'nin grubuna taşınır (silinmiş üye
    /// ve kopya taşınmaz), 2. durumda R T'nin grubuna girer. T'deki dolu not kaybolacak diye gösterilir (spec §7).
    /// </summary>
    [Fact]
    public async Task Grup_degisenler_ve_kaybolacak_not_listelenir()
    {
        var kit = await CreateAsync(_factory);
        var wrongGroup = NewGroup();
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), wrongGroup, shape: r => r.Notes = $"not-{Guid.NewGuid():N}");
        var moved = await kit.RowAsync(group: wrongGroup, platform: "youtube");
        await kit.RowAsync(group: wrongGroup, platform: "tiktok", shape: r => r.MarkPurged(DateTimeOffset.UtcNow));
        await kit.RowAsync(group: wrongGroup, shape: r => r.MergedIntoId = moved.Id);
        var real = await kit.RowAsync(realName, group: NewGroup());

        var intoReal = await kit.PreviewAsync(wrong, real);

        intoReal.GroupChanges.Should().Equal(new UsernameFixAccountDto(Hex(moved), moved.Username));
        intoReal.LostNotes.Should().BeTrue();

        var joinedGroup = NewGroup();
        var (joiningWrongName, joiningRealName) = NewSpellings();
        var joiningWrong = await kit.RowAsync(joiningWrongName, NewPhone(), joinedGroup);
        await kit.RowAsync(group: joinedGroup, platform: "youtube");
        var joiningReal = await kit.RowAsync(joiningRealName);

        var intoWrongGroup = await kit.PreviewAsync(joiningWrong, joiningReal);

        intoWrongGroup.GroupChanges.Should().Equal(new UsernameFixAccountDto(Hex(joiningReal), joiningRealName));
        intoWrongGroup.LostNotes.Should().BeFalse("T'de not yok");
    }

    /// <summary>
    /// Eski yazımla farklı telefonlu form sayısı (S5 kural 3): kiracının, T'nin platform alanı T'nin anahtarına eşleşen
    /// (kırpılmış, harf duyarsız) ve telefonu dolu olup ne T'ninkine ne R'ninkine eşit gönderimleri. Telefonsuz form, başka
    /// yazım, başka platform alanı ve başka kiracının formu sayılmaz. YouTube'da kanal kimliği doluysa o eşleşir.
    /// </summary>
    [Fact]
    public async Task Farkli_telefonlu_form_sayisi()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrongPhone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, wrongPhone);
        var real = await kit.RowAsync(realName);
        await kit.FormAsync(wrongPhone, f => f.InstagramUsername = wrongName);
        await kit.FormAsync(null, f => f.InstagramUsername = wrongName);
        await kit.FormAsync(NewPhone(wrongPhone), f => f.InstagramUsername = wrongName);
        await kit.FormAsync(NewPhone(wrongPhone), f => f.InstagramUsername = $" {wrongName.ToUpperInvariant()} ");
        await kit.FormAsync(NewPhone(wrongPhone), f => f.InstagramUsername = realName);
        await kit.FormAsync(NewPhone(wrongPhone), f => f.TikTokUsername = wrongName);
        var stranger = await CreateAsync(_factory);
        await stranger.FormAsync(NewPhone(wrongPhone), f => f.InstagramUsername = wrongName);

        (await kit.PreviewAsync(wrong, real)).OtherPhoneForms.Should().Be(2);

        var (phonelessName, phonedName) = NewSpellings();
        var realPhone = NewPhone();
        var phoneless = await kit.RowAsync(phonelessName);
        var phoned = await kit.RowAsync(phonedName, realPhone);
        await kit.FormAsync(realPhone, f => f.InstagramUsername = phonelessName);
        await kit.FormAsync(NewPhone(realPhone), f => f.InstagramUsername = phonelessName);

        (await kit.PreviewAsync(phoneless, phoned)).OtherPhoneForms.Should().Be(1, "R'nin telefonuyla gelen form listededir");

        var channel = "UC" + Guid.NewGuid().ToString("N")[..22];
        var channelPhone = NewPhone();
        var youTubeWrong = await kit.RowAsync(channel, channelPhone, platform: "youtube");
        var youTubeReal = await kit.RowAsync(platform: "youtube");
        await kit.FormAsync(NewPhone(channelPhone),
            f => (f.YouTubeChannelId, f.YouTubeUsername) = (channel, $"h{Guid.NewGuid():N}"));
        await kit.FormAsync(NewPhone(channelPhone),
            f => (f.YouTubeChannelId, f.YouTubeUsername) = ("UC" + Guid.NewGuid().ToString("N")[..22], channel));

        (await kit.PreviewAsync(youTubeWrong, youTubeReal)).OtherPhoneForms.Should().Be(1,
            "kanal kimliği doluysa form onunla eşleşir, tanıtıcı alanıyla değil");
    }

    /// <summary>
    /// Form eşleşmesi masaüstünün formu müşteriye bağlama kuralıyladır (<see cref="UsernameFixForms.HandleKeyOf"/>): alan
    /// kırpılır, baştaki '@'ler atılır, sonra kimlik anahtarı. Form sayfası alanı 2026-08-02'ye dek yalnız kırparak sakladı;
    /// "@" ile yazılmış eski gönderim masaüstünde T'ye bağlıdır ve T'nin formu sayılır: farklı telefonluysa
    /// <c>otherPhoneForms</c>'a, T'nin telefonuyla gönderim listesine (<see cref="UsernameFixForms.Classify"/>). YouTube
    /// tanıtıcısında da aynı. Platform alanı olmayan eski gönderim ("form" platformlu satır) bilinçli olarak kapsam dışıdır.
    /// </summary>
    [Fact]
    public async Task Eski_at_onekli_form_alani_masaustundeki_gibi_eslesir()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrongPhone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, wrongPhone);
        var real = await kit.RowAsync(realName);
        var own = await kit.FormAsync(wrongPhone, f => f.InstagramUsername = $"@{wrongName}");
        await kit.FormAsync(NewPhone(wrongPhone), f => f.InstagramUsername = $" @{wrongName} ");
        await kit.FormAsync(NewPhone(wrongPhone), f => f.InstagramUsername = $"@{wrongName.ToUpperInvariant()}");

        (await kit.PreviewAsync(wrong, real)).OtherPhoneForms.Should().Be(2);
        UsernameFixForms.Classify(await kit.MatchingFormsAsync(wrong), wrong.Phone, real.Phone).Listed
            .Should().Equal(new[] { own.Id }, "T'nin telefonuyla gelmiş eski '@'li form T'nin formudur, gönderim listesine girer");

        var (handleWrongName, handleRealName) = NewSpellings();
        var handlePhone = NewPhone();
        var handleWrong = await kit.RowAsync(handleWrongName, handlePhone, platform: "youtube");
        var handleReal = await kit.RowAsync(handleRealName, platform: "youtube");
        await kit.FormAsync(NewPhone(handlePhone), f => f.YouTubeUsername = $"@{handleWrongName}");

        (await kit.PreviewAsync(handleWrong, handleReal)).OtherPhoneForms.Should().Be(1);

        var (legacyWrongName, legacyRealName) = NewSpellings();
        var legacyPhone = NewPhone();
        var legacyWrong = await kit.RowAsync(legacyWrongName, legacyPhone, platform: "form");
        var legacyReal = await kit.RowAsync(legacyRealName, platform: "form");
        await kit.FormAsync(NewPhone(legacyPhone), f => f.Username = legacyWrongName);

        (await kit.PreviewAsync(legacyWrong, legacyReal)).OtherPhoneForms.Should().Be(0,
            "eski tek Username alanına bakılmaz: 'form' platformlu satırın formları kapsam dışıdır");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private static string NewGroup() => $"g-{Guid.NewGuid():N}";

    private static string NewName() => $"ad-{Guid.NewGuid():N}";

    /// <summary>Verilenden farklı geçerli bir TCKN.</summary>
    private static string OtherTckn(string than)
    {
        while (true)
        {
            var tckn = TestTckn.NewValid();
            if (tckn != than) return tckn;
        }
    }

    private static IEnumerable<(string Unit, string Preselect)> Preselects(UsernameFixPreviewDto preview) =>
        preview.Conflicts.Select(c => (c.Unit, c.Preselect));

    /// <summary>Dört seçim biriminin dördü de iki tarafta dolu ve farklı bir uygun çift, birimlerin damgaları verilen
    /// (T, R) çiftleriyle; önizlemesi ve iki satır.</summary>
    private static async Task<(UsernameFixPreviewDto Preview, WpfCustomerProjection Wrong, WpfCustomerProjection Real)>
        StampedConflictsAsync(UsernameFixTestKit kit,
            (DateTimeOffset? Wrong, DateTimeOffset? Real) name, (DateTimeOffset? Wrong, DateTimeOffset? Real) address,
            (DateTimeOffset? Wrong, DateTimeOffset? Real) email, (DateTimeOffset? Wrong, DateTimeOffset? Real) tckn)
    {
        var (wrongName, realName) = NewSpellings();
        var wrongTckn = TestTckn.NewValid();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r =>
            Fill(r, kit.Protect(wrongTckn), name.Wrong, address.Wrong, email.Wrong, tckn.Wrong));
        var real = await kit.RowAsync(realName, shape: r =>
            Fill(r, kit.Protect(OtherTckn(wrongTckn)), name.Real, address.Real, email.Real, tckn.Real));
        return (await kit.PreviewAsync(wrong, real), wrong, real);

        static void Fill(WpfCustomerProjection r, string tcknCipher, DateTimeOffset? nameAt, DateTimeOffset? addressAt,
            DateTimeOffset? emailAt, DateTimeOffset? tcknAt)
        {
            (r.FullName, r.FullNameChangedAt) = (NewName(), nameAt);
            (r.Address, r.District, r.City, r.AddressChangedAt) =
                ($"satir-{Guid.NewGuid():N}", $"ilce-{Guid.NewGuid():N}"[..12], $"il-{Guid.NewGuid():N}"[..10], addressAt);
            (r.Email, r.EmailChangedAt) = ($"e{Guid.NewGuid():N}@example.com", emailAt);
            (r.TcknProtected, r.TcknChangedAt) = (tcknCipher, tcknAt);
        }
    }
}
