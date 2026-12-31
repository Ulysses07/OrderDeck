using FluentAssertions;
using OrderDeck.App.Formatting;
using OrderDeck.App.Services;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Chat;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage.Repositories;
using Xunit;

namespace OrderDeck.Tests.Customers;

/// <summary>
/// "Görünen ad boşsa kullanıcı adı" diyen kopyaların tek tanıma (<see cref="CustomerIdentity.NameOf"/> /
/// <see cref="CustomerIdentity.HandleOf"/>) bağlandığını sabitler: YouTube kanal kimlikli müşteride handle
/// görünür, kimlik görünmez; handle bilinmiyorsa Ad Soyad ya da yer tutucu (ortak sözleşme 2026-12-19).
/// </summary>
public sealed class CustomerDisplayRuleTests
{
    private static string ChannelId(string tail = "a1B2") => "UC" + new string('x', 22 - tail.Length) + tail;

    private static Customer Cust(string platform, string username, string? displayName, string? fullName = null) =>
        new("c1", platform, username, displayName, null, 1, 1, false, null, null, 0, 0m, null, null, null,
            FullName: fullName);

    private static Label Lbl(string platform, string username, string? displayName) =>
        new(Id: "l1", SessionId: "s1", CustomerId: "c1", Platform: platform, Username: username,
            MessageText: "kod 5", Code: "5", Price: 100m, AddedAt: 1000, PrintedAt: 2000, DisplayName: displayName);

    private static ChatMessageViewModel Chat(string platform, string username, string? displayName) =>
        new(new ChatMessage(Guid.NewGuid().ToString("N"), platform, null, username, displayName, null,
            "A12", 1000, Array.Empty<string>()), isSenderBlacklisted: false);

    // ── Customer.Display ────────────────────────────────────────────────

    [Fact]
    public void Customer_Display_kanal_kimliginde_handle_yoksa_Ad_Soyad_yoksa_yer_tutucu_verir()
    {
        var id = ChannelId("Zq_7");

        Cust("youtube", id, "@ornekkanal", "Örnek Müşteri").Display.Should().Be("@ornekkanal");
        Cust("youtube", id, null, "Örnek Müşteri").Display.Should().Be("Örnek Müşteri");
        Cust("youtube", id, "  ", null).Display.Should().Be("YouTube …Zq_7");
        Cust("youtube", id, "", "").Display.Should().NotContain(id);
    }

    [Theory]
    [InlineData("Örnek Müşteri", "Örnek Müşteri")]
    [InlineData(null, "ornek.hesap")]
    [InlineData("", "ornek.hesap")]
    public void Customer_Display_obur_platformda_gorunen_ad_yoksa_kullanici_adidir(string? displayName, string expected)
        => Cust("instagram", "ornek.hesap", displayName, "Başka Ad").Display.Should().Be(expected);

    // ── Kimlik rozeti ve "@"lı yazım ────────────────────────────────────

    [Fact]
    public void Handle_kanal_kimliginde_gorunen_adi_verir()
        => CustomerIdentityText.Handle(Cust("youtube", ChannelId(), "@ornekkanal")).Should().Be("@ornekkanal");

    [Fact]
    public void Handle_platformu_bilinmeyen_kanal_kimliginde_de_kimligi_basmaz()
    {
        var id = ChannelId("k9Lm");

        CustomerIdentityText.Handle(Cust("", id, "@ornekkanal")).Should().Be("@ornekkanal");
        CustomerIdentityText.Handle(Cust(" YouTube ", id, null)).Should().Be("YouTube …k9Lm");
    }

    [Theory]
    [InlineData("instagram", "ornek.hesap", "Örnek Müşteri", "ornek.hesap")]   // öbür platform: kullanıcı adı
    [InlineData("tiktok", "ornek.hesap", null, "ornek.hesap")]
    [InlineData("youtube", "ornekkanal", "Örnek Müşteri", "Örnek Müşteri")]     // form satırı: gösterilen ad
    [InlineData("youtube", "ornekkanal", null, "ornekkanal")]
    [InlineData("YouTube", "ornekkanal", "Örnek Müşteri", "Örnek Müşteri")]     // eski denetim harf duyarsız
    [InlineData(" youtube ", "ornekkanal", "Örnek Müşteri", "ornekkanal")]      // …ama kırpmaz: eskisi gibi
    public void Handle_kanal_kimligi_olmayan_satirda_bu_isten_onceki_sonucu_verir(
        string platform, string username, string? displayName, string expected)
    {
        var c = Cust(platform, username, displayName, fullName: "Başka Ad");

        // Bu işten önceki tanım, birebir: YouTube'da gösterilen ad, öbür platformlarda kullanıcı adı.
        var before = c.Platform.ToLowerInvariant() == "youtube"
            ? (string.IsNullOrWhiteSpace(c.DisplayName) ? c.Username : c.DisplayName!)
            : c.Username;

        CustomerIdentityText.Handle(c).Should().Be(before).And.Be(expected);
    }

    [Fact]
    public void AtHandle_at_isaretini_yalniz_eksikse_ve_yalniz_gercek_taniticiya_ekler()
    {
        var id = ChannelId("k9Lm");

        CustomerIdentityText.AtHandle(Cust("instagram", "ornek.hesap", "Örnek Müşteri")).Should().Be("@ornek.hesap");
        CustomerIdentityText.AtHandle(Cust("youtube", id, "@ornekkanal")).Should().Be("@ornekkanal");   // "@@" olmaz
        CustomerIdentityText.AtHandle(Cust("youtube", id, "ornekkanal")).Should().Be("@ornekkanal");
        // Handle bilinmiyor: basılan şey tanıtıcı değil, başına "@" gelmez.
        CustomerIdentityText.AtHandle(Cust("youtube", id, null, "Örnek Müşteri")).Should().Be("Örnek Müşteri");
        CustomerIdentityText.AtHandle(Cust("youtube", id, null)).Should().Be("YouTube …k9Lm");
    }

    // ── Sohbet satırı ───────────────────────────────────────────────────

    [Fact]
    public void Sohbet_satiri_kanal_kimligini_degil_handle_i_gosterir()
    {
        var id = ChannelId();

        var row = Chat("youtube", id, "@ornekkanal");

        row.Display.Should().Be("@ornekkanal");
        row.Username.Should().Be(id, "kimlik değişmez: moderasyon ve müşteri eşleşmesi onu kullanır");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]     // YouTube adı gelmeyen mesajda boş dize verir: "??" bunu kaçırıp boş ad basıyordu
    [InlineData("  ")]
    public void Sohbet_satirinda_adi_gelmeyen_youtube_mesaji_yer_tutucuyla_gorunur(string? displayName)
    {
        var id = ChannelId("Zq_7");

        var row = Chat("youtube", id, displayName);

        row.Display.Should().Be("YouTube …Zq_7");
        row.Display.Should().NotContain(id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Sohbet_satirinda_adi_gelmeyen_obur_platform_mesaji_kullanici_adiyla_gorunur(string? displayName)
        => Chat("tiktok", "ornek.hesap", displayName).Display.Should().Be("ornek.hesap");

    // ── Tanıtıcı (ipucu, şerit, kutu): eskiden ham kullanıcı adı basan yerler ──

    [Fact]
    public void Sohbet_ve_kuyruk_satirinin_taniticisi_obur_platformda_eskisi_gibi_ham_kullanici_adidir()
    {
        // Görünen ad kullanıcı adından farklı olsa da ipucu kullanıcı adını gösterir: bu işten önceki gibi.
        Chat("instagram", "ornek.hesap", "Görünen Ad").Handle.Should().Be("ornek.hesap");
        Chat("tiktok", "ornek.hesap", null).Handle.Should().Be("ornek.hesap");
        new LabelViewModel(Lbl("instagram", "ornek.hesap", "Görünen Ad"), isCustomerBlacklisted: false).Handle
            .Should().Be("ornek.hesap");
        new LabelViewModel(Lbl("youtube", "ornekkanal", "Örnek Müşteri"), isCustomerBlacklisted: false).Handle
            .Should().Be("ornekkanal", "kanal kimliğiyle kayıtlı olmayan YouTube satırı da değişmez");
    }

    [Fact]
    public void Sohbet_ve_kuyruk_satirinin_taniticisi_kanal_kimliginde_handle_dir_kimlik_degil()
    {
        var id = ChannelId("Zq_7");

        Chat("youtube", id, "@ornekkanal").Handle.Should().Be("@ornekkanal");
        Chat("youtube", id, "").Handle.Should().Be("YouTube …Zq_7");
        new LabelViewModel(Lbl("youtube", id, "@ornekkanal"), isCustomerBlacklisted: false).Handle
            .Should().Be("@ornekkanal");
        new LabelViewModel(Lbl("youtube", id, null), isCustomerBlacklisted: false).Handle
            .Should().Be("YouTube …Zq_7");
    }

    [Fact]
    public void Kuyruk_satiri_yerinde_guncellenince_tanitici_da_bildirilir()
    {
        var id = ChannelId();
        var row = new LabelViewModel(Lbl("youtube", id, null), isCustomerBlacklisted: false);
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        row.Replace(Lbl("youtube", id, "@ornekkanal"));

        changed.Should().Contain(nameof(LabelViewModel.Handle));
        row.Handle.Should().Be("@ornekkanal");
    }

    // ── Kuyruk, Basılanlar, rapor satırı ────────────────────────────────

    [Fact]
    public void Kuyruk_satiri_kanal_kimligini_degil_handle_i_ya_da_yer_tutucuyu_gosterir()
    {
        var id = ChannelId("Zq_7");

        new LabelViewModel(Lbl("youtube", id, "@ornekkanal"), isCustomerBlacklisted: false).Display
            .Should().Be("@ornekkanal");
        new LabelViewModel(Lbl("youtube", id, null), isCustomerBlacklisted: false).Display
            .Should().Be("YouTube …Zq_7");
        new LabelViewModel(Lbl("instagram", "ornek.hesap", null), isCustomerBlacklisted: false).Display
            .Should().Be("ornek.hesap");
    }

    [Fact]
    public void Basilanlar_satiri_kanal_kimligini_degil_handle_i_ya_da_yer_tutucuyu_gosterir()
    {
        var id = ChannelId("Zq_7");
        var batch = new PrintBatchViewModel("b1", 2000);
        PrintedLabelRowViewModel Row(string? displayName) =>
            new(new PrintedLabelRow(Lbl("youtube", id, displayName), "b1", 1, null, null), batch, 1, PrintedLabelStatus.None);

        Row("  @ornekkanal ").Display.Should().Be("@ornekkanal");   // kâğıttaki gibi kırpılır
        Row("").Display.Should().Be("YouTube …Zq_7");
    }

    [Fact]
    public void Yayin_raporu_satiri_kanal_kimliginde_handle_yoksa_Ad_Soyad_yoksa_yer_tutucu_gosterir()
    {
        var id = ChannelId("Zq_7");

        new TopCustomer(id, "youtube", 1, 100m, "@ornekkanal").Display.Should().Be("@ornekkanal");
        new TopCustomer(id, "youtube", 1, 100m, DisplayName: null, FullName: "Örnek Müşteri").Display
            .Should().Be("Örnek Müşteri");
        new TopCustomer(id, "youtube", 1, 100m).Display.Should().Be("YouTube …Zq_7");
        new TopCustomer("ornek.hesap", "instagram", 1, 100m).Display.Should().Be("ornek.hesap");
    }

    // ── Emekli yerel ad (göç 055, bütün dal düzeltmesi madde 30; W7D inceleme K2) ──

    /// <summary>
    /// Bekleyen yönlendirmeli kopyanın yerel adı <c>"&lt;ad&gt;#&lt;Id&gt;"</c> olur (<see cref="CustomerIdentity.RetiredUsernameOf"/>);
    /// bu ad yalnız yerel bir işarettir. Gösterim özgün adı basar: kanal kimlikli YouTube satırında görünen ad boşsa Ad Soyad
    /// (kimliğin tamamı hiçbir zaman), öbür platformda özgün kullanıcı adı. Müşteriye giden ödeme mesajının adı da aynı
    /// (<see cref="PaymentRequestService.MessageNameOf"/>); kart rozeti, "@"lı yazım, kargo havuzu satırı ve yayın raporu da.
    /// </summary>
    [Fact]
    public void Emekli_yerel_ad_gosterimde_ve_giden_mesajda_ozgun_adla_basilir()
    {
        var channel = ChannelId("Zq_7");
        var youtube = Cust("youtube", CustomerIdentity.RetiredUsernameOf(channel, "c1"), null, "Örnek Müşteri");
        var youtubeBare = Cust("youtube", CustomerIdentity.RetiredUsernameOf(channel, "c1"), "");
        var instagram = Cust("instagram", CustomerIdentity.RetiredUsernameOf("ornek.hesap", "c1"), null);

        youtube.Display.Should().Be("Örnek Müşteri");
        PaymentRequestService.MessageNameOf(youtube).Should().Be("Örnek Müşteri");
        CustomerIdentityText.Handle(youtube).Should().Be("Örnek Müşteri");
        CustomerIdentityText.AtHandle(youtube).Should().Be("Örnek Müşteri");
        youtubeBare.Display.Should().Be("YouTube …Zq_7");
        CustomerIdentityText.Handle(youtubeBare).Should().Be("YouTube …Zq_7");
        instagram.Display.Should().Be("ornek.hesap");
        PaymentRequestService.MessageNameOf(instagram).Should().Be("ornek.hesap");
        CustomerIdentityText.Handle(instagram).Should().Be("ornek.hesap");
        CustomerIdentityText.AtHandle(instagram).Should().Be("@ornek.hesap");
        CustomerIdentityText.AccountText(new PoolAccount("c1", "instagram", instagram.Username, null, null, Purged: false, 1))
            .Should().Be("Instagram @ornek.hesap");
        CustomerIdentityText.AccountText(new PoolAccount("c1", "youtube", youtube.Username, null, "Örnek Müşteri",
            Purged: false, 1)).Should().Be("YouTube Örnek Müşteri");
        new TopCustomer(instagram.Username, "instagram", 1, 100m, CustomerId: "c1").Display.Should().Be("ornek.hesap");
        new TopCustomer(youtube.Username, "youtube", 1, 100m, CustomerId: "c1", FullName: "Örnek Müşteri").Display
            .Should().Be("Örnek Müşteri");
    }

    /// <summary>Emekli ad yalnız satırın kendi Id'siyle tanınır: başka Id'nin soneki ya da Id'si bilinmeyen satır aynen basılır.</summary>
    [Fact]
    public void Baska_Id_li_sonek_emekli_ad_sayilmaz()
    {
        var other = CustomerIdentity.RetiredUsernameOf("ornek.hesap", "c2");

        Cust("instagram", other, null).Display.Should().Be(other);
        new TopCustomer(other, "instagram", 1, 100m).Display.Should().Be(other);
    }
}
