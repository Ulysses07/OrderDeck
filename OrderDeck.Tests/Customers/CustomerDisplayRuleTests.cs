using FluentAssertions;
using OrderDeck.App.Formatting;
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
    public void Handle_formdan_acilan_youtube_satirinda_kullanici_adini_verir_Ad_Soyadi_degil()
        => CustomerIdentityText.Handle(Cust("youtube", "ornekkanal", "Örnek Müşteri")).Should().Be("ornekkanal");

    [Fact]
    public void Handle_kanal_kimliginde_gorunen_adi_verir()
        => CustomerIdentityText.Handle(Cust("youtube", ChannelId(), "@ornekkanal")).Should().Be("@ornekkanal");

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
}
