using System;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Tests.TestHelpers;
using Moq;
using Xunit;

namespace OrderDeck.Tests.Customers;

public class CustomerServiceTests
{
    private static CustomerService MakeSvc(InMemorySqlite db, IClock clock,
        out CustomerRepository customers, out SessionRepository sessions, out LabelRepository labels)
    {
        customers = new CustomerRepository(db);
        sessions = new SessionRepository(db);
        labels = new LabelRepository(db);
        return new CustomerService(customers, sessions, labels, clock);
    }

    [Fact]
    public void GetOrCreate_creates_customer_with_zero_aggregates()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 1234L);
        var svc = MakeSvc(db, clock, out _, out _, out _);

        var customer = svc.GetOrCreate("instagram", "@ayse_y", "Ayşe", null);

        customer.TotalLabelsPrinted.Should().Be(0);
        customer.TotalAmount.Should().Be(0m);
        customer.IsBlacklisted.Should().BeFalse();
        customer.BlacklistedAt.Should().BeNull();
    }

    [Fact]
    public void GetOrCreate_returns_existing_on_second_call()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 1234L);
        var svc = MakeSvc(db, clock, out _, out _, out _);

        var first  = svc.GetOrCreate("instagram", "@ayse_y", "Ayşe", null);
        var second = svc.GetOrCreate("instagram", "@ayse_y", "Ayşe", null);

        second.Id.Should().Be(first.Id);
    }

    [Fact]
    public void AddToBlacklist_flips_flag_with_timestamp()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 7000L);
        var svc = MakeSvc(db, clock, out var repo, out _, out _);
        var c = svc.GetOrCreate("instagram", "@bad", null, null);

        svc.AddToBlacklist(c.Id, "Ödemedi 3 kez");

        var fresh = repo.GetById(c.Id)!;
        fresh.IsBlacklisted.Should().BeTrue();
        fresh.BlacklistReason.Should().Be("Ödemedi 3 kez");
        fresh.BlacklistedAt.Should().Be(7000L);
    }

    [Fact]
    public void RemoveFromBlacklist_clears_flag_reason_timestamp()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 7000L);
        var svc = MakeSvc(db, clock, out var repo, out _, out _);
        var c = svc.GetOrCreate("instagram", "@bad", null, null);
        svc.AddToBlacklist(c.Id, "test");

        svc.RemoveFromBlacklist(c.Id);

        var fresh = repo.GetById(c.Id)!;
        fresh.IsBlacklisted.Should().BeFalse();
        fresh.BlacklistReason.Should().BeNull();
        fresh.BlacklistedAt.Should().BeNull();
    }

    [Fact]
    public void EnsureBlacklistedManual_creates_then_blacklists_when_missing()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 9000L);
        var svc = MakeSvc(db, clock, out _, out _, out _);

        var c = svc.EnsureBlacklistedManual("tiktok", "@spammer", "Spam");

        c.Platform.Should().Be("tiktok");
        c.Username.Should().Be("spammer", "elle kara liste de kimliği \"@\"sız açar");
        c.IsBlacklisted.Should().BeTrue();
        c.BlacklistReason.Should().Be("Spam");
        c.BlacklistedAt.Should().Be(9000L);
    }

    [Fact]
    public void EnsureBlacklistedManual_blacklists_existing_customer()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 9000L);
        var svc = MakeSvc(db, clock, out _, out _, out _);
        var existing = svc.GetOrCreate("instagram", "@a", null, null);

        var blacklisted = svc.EnsureBlacklistedManual("instagram", "@a", "Reason");

        blacklisted.Id.Should().Be(existing.Id);
        blacklisted.IsBlacklisted.Should().BeTrue();
    }

    // ── YouTube handle (ortak sözleşme 2026-12-19) ───────────────────────────

    /// <summary>Kalıba uyan YouTube kanal kimliği: "UC" + 22 karakter (her çağrıda farklı).</summary>
    private static string ChannelId() => "UC" + Guid.NewGuid().ToString("N")[..22];

    [Fact]
    public void EnsureBlacklistedManual_keeps_the_shown_name_of_a_new_youtube_sender()
    {
        // Sohbetten kara listeye alınan, henüz etiketi olmayan YouTube izleyicisi: kimlik kanal kimliği.
        // Görünen ad geçmezse satır adsız açılır ve kara liste sayfasında okunabilir adı olmaz.
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 9000L), out _, out _, out _);
        var channelId = ChannelId();

        var c = svc.EnsureBlacklistedManual("youtube", channelId, "Spam", displayName: "@ornekkanal");

        c.Username.Should().Be(channelId, "kimlik değişmez");
        c.IsBlacklisted.Should().BeTrue();
        c.DisplayName.Should().Be("@ornekkanal");
        c.Display.Should().Be("@ornekkanal");
    }

    [Fact]
    public void EnsureBlacklistedManual_without_a_shown_name_still_never_displays_the_channel_id()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 9000L), out _, out _, out _);
        var channelId = ChannelId();

        var c = svc.EnsureBlacklistedManual("youtube", channelId, "Spam", displayName: "  ");

        c.DisplayName.Should().BeNull();
        c.Display.Should().Be("YouTube …" + channelId[^4..]);
    }

    [Fact]
    public void EnsureBlacklistedManual_never_stores_a_channel_id_as_the_shown_name()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 9000L), out _, out _, out _);
        var channelId = ChannelId();

        svc.EnsureBlacklistedManual("youtube", channelId, "Spam", displayName: channelId).DisplayName.Should().BeNull();
    }

    [Theory]
    [InlineData("instagram", "ornek.hesap")]
    [InlineData("tiktok", "ornek.hesap")]
    [InlineData("youtube", "ornekkanal")]      // kanal kimliğiyle kayıtlı olmayan YouTube
    public void EnsureBlacklistedManual_opens_rows_without_a_channel_id_nameless_as_before(string platform, string username)
    {
        // Öbür platformlar değişmez: görünen ad verilse de satır bu işten önceki gibi adsız açılır.
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 9000L), out _, out _, out _);

        var c = svc.EnsureBlacklistedManual(platform, username, "Spam", displayName: "Görünen Ad");

        c.IsBlacklisted.Should().BeTrue();
        c.DisplayName.Should().BeNull();
        c.Display.Should().Be(username);
    }

    /// <summary>Form: bir kişi Instagram hesabını ve YouTube handle'ını bildirdi (tek grup).</summary>
    private static void SeedFormPerson(CustomerRepository customers) =>
        customers.UpsertPersonFromIntake(
            new (string, string, string?)[] { ("instagram", "ornek.hesap", null), ("youtube", "ornekkanal", null) },
            "Örnek Müşteri", "İstanbul", null, null, null, false, false, 1000,
            formId: Guid.NewGuid(), submittedAtMs: 1_000_000);

    [Fact]
    public void EnsureBlacklistedManual_does_not_change_groups_the_scope_stays_the_row()
    {
        // Görünen ad satıra yazılır ama grup benimsemesini TETİKLEMEZ: benimseme görünen ad eşleşmesine
        // dayanır ve "@"sız görünen adlar tekil değildir — kara listeye alma yanlış kişiyi bütün
        // platformlarda kara listeye almamalı. Kapsam bu işten önceki gibi: yalnız o satır.
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 9000L), out var customers, out _, out _);
        SeedFormPerson(customers);
        var channelId = ChannelId();

        var blacklisted = svc.EnsureBlacklistedManual("youtube", channelId, "Spam", displayName: "@ornekkanal");

        blacklisted.IsBlacklisted.Should().BeTrue();
        blacklisted.DisplayName.Should().Be("@ornekkanal");
        blacklisted.GroupId.Should().BeNullOrEmpty("kara listeye alma satırı kimsenin grubuna bağlamaz");
        customers.FindByPlatformAndUsername("instagram", "ornek.hesap")!.IsBlacklisted.Should().BeFalse();
        customers.FindByPlatformAndUsername("youtube", "ornekkanal")!.IsBlacklisted.Should().BeFalse();

        // Sohbet yolu değişmedi: aynı görünen adla gelen etiket/çekiliş mesajı eskisi gibi benimsenir.
        svc.GetOrCreate("youtube", ChannelId(), "@ornekkanal", null).GroupId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void EnsureBlacklistedManual_on_a_known_sender_neither_adopts_nor_renames()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 9000L), out var customers, out _, out _);
        var channelId = ChannelId();
        var known = svc.GetOrCreate("youtube", channelId, displayName: null, avatarUrl: null);   // adsız açılmış satır
        SeedFormPerson(customers);

        var blacklisted = svc.EnsureBlacklistedManual("youtube", channelId, "Spam", displayName: "@ornekkanal");

        blacklisted.Id.Should().Be(known.Id);
        blacklisted.IsBlacklisted.Should().BeTrue();
        blacklisted.GroupId.Should().BeNullOrEmpty();
        blacklisted.DisplayName.Should().BeNull("mevcut müşterinin adı bu yoldan değişmez");
        customers.FindByPlatformAndUsername("instagram", "ornek.hesap")!.IsBlacklisted.Should().BeFalse();
    }

    [Fact]
    public void BlacklistTyped_finds_the_channel_id_customer_by_the_typed_handle()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 9000L), out var customers, out _, out _);
        var chat = svc.GetOrCreate("youtube", ChannelId(), "@ornekkanal", null);

        var blacklisted = svc.BlacklistTyped("youtube", "ornekkanal", "Spam");

        blacklisted!.Id.Should().Be(chat.Id, "yeni satır açılmaz: sohbetle eşleşen kanal kimlikli satır kara listeye girer");
        blacklisted.IsBlacklisted.Should().BeTrue();
        blacklisted.BlacklistReason.Should().Be("Spam");
        customers.CountAll().Should().Be(1);
        svc.IsBlacklisted("youtube", chat.Username).Should().BeTrue("sohbet kimlikle sorar");
    }

    [Fact]
    public void BlacklistTyped_does_nothing_when_the_typed_name_matches_several_customers()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 9000L), out var customers, out _, out _);
        var first = svc.GetOrCreate("youtube", ChannelId(), "@ornekkanal", null);
        var second = svc.GetOrCreate("youtube", ChannelId(), "@ornekkanal", null);

        svc.BlacklistTyped("youtube", "@ornekkanal", "Spam").Should().BeNull();

        customers.CountAll().Should().Be(2, "yeni satır da açılmaz");
        customers.GetById(first.Id)!.IsBlacklisted.Should().BeFalse();
        customers.GetById(second.Id)!.IsBlacklisted.Should().BeFalse();
    }

    [Fact]
    public void BlacklistTyped_creates_the_row_as_before_when_nobody_matches()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 9000L), out _, out _, out _);

        var c = svc.BlacklistTyped("tiktok", "@spammer", "Spam");

        c!.Username.Should().Be("spammer");
        c.IsBlacklisted.Should().BeTrue();
    }

    // --- Phase 4g Task 6: GetLastStreamShoppers ---

    [Fact]
    public void GetLastStreamShoppers_NoEndedSession_ReturnsEmpty()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 1L);
        var svc = MakeSvc(db, clock, out _, out _, out _);

        svc.GetLastStreamShoppers().Should().BeEmpty();
    }

    [Fact]
    public void GetLastStreamShoppers_HydratesCustomersFromLatestEndedSession()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 1L);
        var svc = MakeSvc(db, clock, out var customers, out var sessions, out var labels);
        var telefon = TestPhone.NewE164();

        customers.Insert(new Customer("c1", "twitch", "alice", "Alice", null,
            100, 100, false, null, null, 0, 0m, null, null, telefon));

        sessions.Insert(new StreamSession("s1", "Live", 100, null, Array.Empty<string>(), null));
        labels.Insert(new Label("l1", "s1", "c1", "twitch", "alice",
            "Apple aldım", "APPLE", 50m, AddedAt: 110, PrintedAt: 120));
        sessions.End("s1", 200);

        var result = svc.GetLastStreamShoppers();

        result.Should().HaveCount(1);
        result[0].Id.Should().Be("c1");
        result[0].Phone.Should().Be(telefon);
    }

    [Fact]
    public void GetLastStreamShoppers_UnprintedLabelsExcluded()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 1L);
        var svc = MakeSvc(db, clock, out var customers, out var sessions, out var labels);

        customers.Insert(new Customer("c1", "twitch", "bob", "Bob", null,
            100, 100, false, null, null, 0, 0m, null, null, null));
        sessions.Insert(new StreamSession("s1", "Live", 100, null, Array.Empty<string>(), null));
        labels.Insert(new Label("l1", "s1", "c1", "twitch", "bob",
            "Apple", "APPLE", 50m, AddedAt: 110, PrintedAt: null));
        sessions.End("s1", 200);

        svc.GetLastStreamShoppers().Should().BeEmpty();
    }

    [Fact]
    public void Blacklisting_one_grouped_identity_blacklists_the_whole_group()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 1000L);
        var svc = MakeSvc(db, clock, out var customers, out _, out _);

        // Kişi iki platformda kayıtlı (tek grup).
        customers.UpsertPersonFromIntake(
            new (string, string, string?)[] { ("instagram", "sibel_ig", null), ("facebook", "sibel_fb", null) },
            "Sibel", "İstanbul", null, null, null, false, false, 1000,
            formId: Guid.NewGuid(), submittedAtMs: 1_000_000);

        // Instagram kimliğinden kara listeye al → grup yayılımı.
        var ig = customers.FindByPlatformAndUsername("instagram", "sibel_ig")!;
        svc.AddToBlacklist(ig.Id, "spam");

        // Diğer platform da kara listede olmalı (çapraz-platform açığı kapandı).
        customers.FindByPlatformAndUsername("facebook", "sibel_fb")!.IsBlacklisted.Should().BeTrue();

        // Grup un-blacklist → hepsi temizlenir.
        svc.RemoveFromBlacklist(ig.Id);
        customers.FindByPlatformAndUsername("facebook", "sibel_fb")!.IsBlacklisted.Should().BeFalse();
    }

    [Fact]
    public void YouTube_chat_channelId_is_adopted_into_group_and_inherits_blacklist()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 1000L);
        var svc = MakeSvc(db, clock, out var customers, out _, out _);

        // Form: kişi Instagram + YouTube @handle bildirdi (grup).
        customers.UpsertPersonFromIntake(
            new (string, string, string?)[] { ("instagram", "sibel_ig", null), ("youtube", "SibelGelibolu", null) },
            "Sibel", "İstanbul", null, null, null, false, false, 1000,
            formId: Guid.NewGuid(), submittedAtMs: 1_000_000);

        // Instagram'dan kara listeye al → tüm grup.
        var ig = customers.FindByPlatformAndUsername("instagram", "sibel_ig")!;
        svc.AddToBlacklist(ig.Id, "spam");

        // YouTube chat mesajı channelId ile gelir, DisplayName = @handle (farklı case).
        var yt = svc.GetOrCreate("youtube", "UCabc123channel", "@sibelgelibolu", null);

        // channelId satırı gruba adopte edildi ve kara listeyi devraldı.
        yt.GroupId.Should().NotBeNullOrEmpty();
        yt.IsBlacklisted.Should().BeTrue();
    }

    // ── Instagram "@" bölünmesi (2026-10-08) ─────────────────────────────────
    // 2026-08-05'ten bu sürüme dek Instagram API yolu kullanıcı adını "@ad" diye yazdı;
    // form ve eski eklenti "@"sız yazar. Kimlik "@"sız tutulur, eski "@ad" satırı yine bulunur.

    private static Customer SeedChatRow(CustomerRepository customers, string platform, string username)
    {
        var c = new Customer(Guid.NewGuid().ToString("N"), platform, username, username, null,
            100, 100, false, null, null, 0, 0m, null, null, null);
        customers.Insert(c);
        return c;
    }

    [Theory]
    [InlineData("instagram")]
    [InlineData("tiktok")]
    [InlineData("facebook")]
    public void Sohbetten_acilan_musteri_bastaki_at_isareti_olmadan_saklanir(string platform)
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 1234L), out var customers, out _, out _);

        var c = svc.GetOrCreate(platform, "@yeni_kisi", "yeni_kisi", null);

        c.Username.Should().Be("yeni_kisi");
        customers.CountAll().Should().Be(1);
    }

    [Fact]
    public void YouTube_kullanici_adina_dokunulmaz()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 1234L), out _, out _, out _);

        svc.GetOrCreate("youtube", "@kanal_adi", null, null).Username.Should().Be("@kanal_adi");
    }

    [Fact]
    public void Yalniz_eski_at_satiri_olan_musteri_yeni_satir_acmadan_bulunur()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 1234L), out var customers, out _, out _);
        var eski = SeedChatRow(customers, "instagram", "@musteri_a");

        svc.GetOrCreate("instagram", "musteri_a", "musteri_a", null).Id.Should().Be(eski.Id);
        svc.Find("instagram", "musteri_a")!.Id.Should().Be(eski.Id);
        customers.CountAll().Should().Be(1, "bölünme yeni satırla sürmemeli");
    }

    [Fact]
    public void Iki_yazim_da_varsa_her_arama_kendi_yazimini_bulur()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 1234L), out var customers, out _, out _);
        var duz = SeedChatRow(customers, "instagram", "musteri_b");
        var atli = SeedChatRow(customers, "instagram", "@musteri_b");

        // Yeni yorum (artık "@"sız) form/eski satıra gider; eski etiketlerin "@ad"ı kendi satırını bulur.
        svc.GetOrCreate("instagram", "musteri_b", null, null).Id.Should().Be(duz.Id);
        svc.GetOrCreate("instagram", "@musteri_b", null, null).Id.Should().Be(duz.Id,
            "sohbet yolu adı \"@\"sız arar — iki kayıt varken yeni etiket formlu satıra gider");
        customers.FindByPlatformAndUsername("instagram", "@musteri_b")!.Id.Should().Be(atli.Id);
        customers.FindByPlatformAndUsername("instagram", "musteri_b")!.Id.Should().Be(duz.Id);
    }

    [Fact]
    public void Eski_at_yazimi_aramasi_yalniz_duz_satir_varsa_onu_bulur()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 1234L), out var customers, out _, out _);
        var duz = SeedChatRow(customers, "instagram", "musteri_c");

        customers.FindByPlatformAndUsername("instagram", "@musteri_c")!.Id.Should().Be(duz.Id);
    }

    [Fact]
    public void YouTube_aramasi_at_yazimlarini_birbirine_eslemez()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 1234L), out var customers, out _, out _);
        SeedChatRow(customers, "youtube", "@kanal_b");

        customers.FindByPlatformAndUsername("youtube", "kanal_b").Should().BeNull();
    }

    [Fact]
    public void Form_yalniz_eski_at_satiri_olan_musteriye_baglanir()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 1234L), out var customers, out _, out _);
        var eski = SeedChatRow(customers, "instagram", "@musteri_d");
        var phone = TestPhone.NewE164();

        customers.UpsertPersonFromIntake(
            new (string, string, string?)[] { ("instagram", "musteri_d", null) },
            "Deneme Kisi", "Deneme adres", phone, null, null, false, false, 1000,
            formId: Guid.NewGuid(), submittedAtMs: 1_000_000);

        customers.CountAll().Should().Be(1, "form sohbet satırına bağlanmalı, ayrı satır açmamalı");
        customers.GetById(eski.Id)!.Phone.Should().Be(phone);
    }

    [Fact]
    public void Adin_bir_yaziminda_kara_listedeki_kisi_kara_listede_sayilir()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 1234L), out var customers, out _, out _);
        SeedChatRow(customers, "instagram", "musteri_k");
        var atli = SeedChatRow(customers, "instagram", "@musteri_k");
        svc.IsBlacklisted("instagram", "musteri_k").Should().BeFalse();

        svc.AddToBlacklist(atli.Id, "ödemedi");

        svc.IsBlacklisted("instagram", "musteri_k").Should().BeTrue(
            "Ağustos–Ekim'de \"@ad\" satırında kara listeye alınan kişinin yorumu artık \"@\"sız gelir");
        svc.IsBlacklisted("instagram", "@musteri_k").Should().BeTrue();
        customers.IsBlacklistedAnySpelling("instagram", "musteri_k").Should().BeTrue();
        svc.Find("instagram", "musteri_k")!.IsBlacklisted.Should().BeFalse(
            "satırların kendisi değişmez — ikizler sunucuda birleşir");
    }

    [Fact]
    public void Duz_satirda_kara_listedeki_kisi_eski_at_yazimiyla_da_kara_listede()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 1234L), out var customers, out _, out _);
        var duz = SeedChatRow(customers, "instagram", "musteri_l");
        SeedChatRow(customers, "instagram", "@musteri_l");

        svc.AddToBlacklist(duz.Id, "ödemedi");

        customers.IsBlacklistedAnySpelling("instagram", "@musteri_l").Should().BeTrue();
    }

    [Fact]
    public void YouTube_kara_listesi_at_yazimlarini_birbirine_eslemez()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var svc = MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 1234L), out var customers, out _, out _);
        var kanal = SeedChatRow(customers, "youtube", "@kanal_c");
        svc.AddToBlacklist(kanal.Id, "spam");

        svc.IsBlacklisted("youtube", "kanal_c").Should().BeFalse();
    }

    [Fact]
    public void Taze_bilgisayarin_doldurma_kipindeki_formu_da_eski_at_satirina_baglanir()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        MakeSvc(db, Mock.Of<IClock>(c => c.UnixNow() == 1234L), out var customers, out _, out _);
        var eski = SeedChatRow(customers, "instagram", "@musteri_m");
        var phone = TestPhone.NewE164();

        customers.UpsertPersonFromIntake(
            new (string, string, string?)[] { ("instagram", "musteri_m", null) },
            "Deneme Kisi", "Deneme adres", phone, null, null, false, false, 1000,
            formId: Guid.NewGuid(), submittedAtMs: 1_000_000, mode: IntakeApplyMode.FillOnly);

        customers.CountAll().Should().Be(1);
        customers.GetById(eski.Id)!.Phone.Should().Be(phone);
    }
}
