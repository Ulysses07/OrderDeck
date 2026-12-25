using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.IntakeForm;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixFormsSeed;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmesinin form yolları (spec 2026-12-22 §9 #6–#7, §13; S5 kural 2–3; plan Görev 11). Düzeltmeden sonra T
/// (yanlış yazım) R'nin (gerçek hesap) kopyasıdır; düzeltme kaydının gönderim listesindeki formlar masaüstüne giden akışta
/// (<c>GET api/v1/me/form-submissions</c>) R'nin güncel adıyla iner, böylece yeni bilgisayar formu oynatınca T geri doğmaz.
/// Liste iki yerden dolar: düzeltme anında T'nin formları (çoğunda elle kurulur; spec §21 testi uçtan geçer) ve form
/// alınırken telefonu R'ninkine eşit gelen yeni gönderim. Telefonu dolu ve farklı yeni gönderim listeye girmez, takma adın
/// çakışma işaretine (zaman ve gönderim Id'si) gider; boş telefonlu gönderim ikisine de girmez. Akış okuması hiçbir şey
/// yazmaz, telefon karşılaştırmaz ve takma ad satırının Kaldır'ına bakmaz; kayıtlı gönderim hiç değişmez (KVKK kanıtı).
/// Form alanı masaüstünün formu müşteriye bağladığı anahtarla tanınır (<see cref="UsernameFixForms.HandleKeyOf"/>).
/// Takma ad yolları kapatma anahtarından bağımsızdır (§9): testler anahtar kapalıyken koşar. Fabrika uygulamanın günlük
/// satırlarını da toplar (<see cref="LogApiFactory"/>; kaydı olmayan takma adın uyarısı). Kişisel veri yoktur: adlar
/// kimliklerden, telefonlar <see cref="TestPhone"/>'dan üretilir.
/// </summary>
public sealed class UsernameFixFormsTests : IClassFixture<LogApiFactory>
{
    private readonly LogApiFactory _factory;

    public UsernameFixFormsTests(LogApiFactory factory)
    {
        _factory = factory;
        factory.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("form yolları kapatma anahtarından bağımsızdır; testler anahtar kapalıyken koşar");
    }

    // ── Akış ───────────────────────────────────────────────────────────────────

    /// <summary>Listedeki gönderimin platform alanı ve aynı anahtarı taşıyan eski <c>Username</c>'i akışta R'nin adıyla
    /// iner; öbür alanlar aynen gelir. Listede olmayan eski yazımlı gönderim değişmez. Kayıtlı satır hiç değişmez.</summary>
    [Fact]
    public async Task Listedeki_form_akista_R_nin_adiyla_doner_kayitli_satir_degismez()
    {
        var kit = await CreateAsync(_factory);
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);
        var listed = await SettledFormAsync(kit, realPhone, f =>
        {
            f.InstagramUsername = pair.Wrong.Username;
            f.Username = pair.Wrong.Username;
        });
        var unlisted = await SettledFormAsync(kit, NewPhone(realPhone), f =>
        {
            f.InstagramUsername = pair.Wrong.Username;
            f.Username = pair.Wrong.Username;
        });
        await ListAsync(kit, pair.RecordId, listed.Id);

        var flow = await FlowAsync(kit);

        flow.Single(i => i.Id == listed.Id).Should().BeEquivalentTo(new FlowItem(
            listed.Id, pair.Real.Username, listed.FullName, listed.Phone, YouTubeUsername: null,
            InstagramUsername: pair.Real.Username, FacebookUsername: null, TikTokUsername: null, YouTubeChannelId: null));
        flow.Single(i => i.Id == unlisted.Id).Should().BeEquivalentTo(new
        {
            Username = pair.Wrong.Username, InstagramUsername = pair.Wrong.Username,
        }, "listede olmayan gönderim akışta kendi adlarıyla iner");

        var stored = await kit.Sales.ReadDbAsync(db =>
            db.IntakeFormSubmissions.AsNoTracking().SingleAsync(s => s.Id == listed.Id));
        (stored.Username, stored.InstagramUsername).Should().Be((pair.Wrong.Username, pair.Wrong.Username),
            "yeniden yazım yalnız yanıttadır: kayıtlı gönderim KVKK kanıtıdır, değişmez");
    }

    /// <summary>Review Focus 3: bir formda iki platform, yalnız biri yanlış yazılmış. Yalnız T'nin platformunun alanı
    /// R'nin adıyla değişir; öbür platformun alanı (T'nin yazımını taşısa da) ve başka adı taşıyan eski <c>Username</c>
    /// aynen kalır.</summary>
    [Fact]
    public async Task Iki_platformlu_formda_yalniz_yanlis_alan_degisir()
    {
        var kit = await CreateAsync(_factory);
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);
        var other = $"@baska{Guid.NewGuid():N}";
        var tiktokFirst = await SettledFormAsync(kit, realPhone, f =>
        {
            f.InstagramUsername = pair.Wrong.Username;
            f.TikTokUsername = other;
            f.Username = other;
        });
        var sameHandleOnTiktok = await SettledFormAsync(kit, realPhone, f =>
        {
            f.InstagramUsername = pair.Wrong.Username;
            f.TikTokUsername = pair.Wrong.Username;
            f.Username = pair.Wrong.Username;
        });
        await ListAsync(kit, pair.RecordId, tiktokFirst.Id, sameHandleOnTiktok.Id);

        var flow = await FlowAsync(kit);

        flow.Single(i => i.Id == tiktokFirst.Id).Should().BeEquivalentTo(new
        {
            InstagramUsername = pair.Real.Username, TikTokUsername = other, Username = other,
        }, "eski Username TikTok'un adını taşıyor: yalnız Instagram alanı değişir");
        flow.Single(i => i.Id == sameHandleOnTiktok.Id).Should().BeEquivalentTo(new
        {
            InstagramUsername = pair.Real.Username, TikTokUsername = pair.Wrong.Username, Username = pair.Real.Username,
        }, "T Instagram hesabıdır: TikTok alanı aynı yazımı taşısa da başka platformun hesabıdır, değişmez");
    }

    /// <summary>
    /// Review Focus 3, YouTube: R kanal kimlikliyse (<c>UC</c> + 22 karakter) kanal kimliği alanı R'nin adını alır ve
    /// tanıtıcı boşalır; R tanıtıcılıysa kanal kimliği boşalır, tanıtıcı R'nin adını alır. Masaüstü kanal kimliği doluysa
    /// onunla bağlar: bayat bir alan R'yi değil T'yi bulurdu. Form yalnız tanıtıcılı da olabilir, kanal kimlikli de (o zaman
    /// T'nin anahtarı kanal kimliğidir ve tanıtıcıyı taşıyan eski <c>Username</c> başka anahtardır).
    /// </summary>
    [Theory]
    [InlineData("kanal-kimligi")]
    [InlineData("tanitici")]
    public void YouTube_alani_R_nin_kimligine_gore_yazilir(string realKind)
    {
        var (wrongName, handleName) = NewSpellings();
        var realUsername = realKind == "kanal-kimligi" ? NewChannelId() : handleName;
        (string? ChannelId, string? Handle) expected = realKind == "kanal-kimligi" ? (realUsername, null) : (null, realUsername);

        var byHandle = new IntakeFormSubmission
        {
            Id = Guid.NewGuid(), Username = "@" + wrongName, YouTubeUsername = "@" + wrongName,
        };
        var handleNames = UsernameFixForms.NamesOf(byHandle,
            [new FormNameRewrite("youtube", WpfCustomerProjection.IdentityKeyOf(wrongName), realUsername)]);
        (handleNames.YouTubeChannelId, handleNames.YouTubeUsername).Should().Be(expected);
        handleNames.Username.Should().Be(realUsername, "eski Username tanıtıcıyı, yani T'nin anahtarını taşıyor");

        var wrongChannel = NewChannelId();
        var byChannel = new IntakeFormSubmission
        {
            Id = Guid.NewGuid(), Username = "@" + wrongName, YouTubeUsername = "@" + wrongName,
            YouTubeChannelId = wrongChannel,
        };
        var channelNames = UsernameFixForms.NamesOf(byChannel,
            [new FormNameRewrite("youtube", WpfCustomerProjection.IdentityKeyOf(wrongChannel), realUsername)]);
        (channelNames.YouTubeChannelId, channelNames.YouTubeUsername).Should().Be(expected);
        channelNames.Username.Should().Be("@" + wrongName, "eski Username tanıtıcıyı taşıyor, T'nin anahtarı kanal kimliği");
    }

    /// <summary>Form alanı masaüstünün formu müşteriye bağladığı anahtarla tanınır (kırp, baştaki '@'leri at,
    /// <c>IdentityKeyOf</c>): "@…" ve kenar boşluklu yazım T'nin alanıdır, sonuna karakter eklenmiş yazım değildir. Eski
    /// <c>Username</c> da aynı kuralla.</summary>
    [Theory]
    [InlineData("@{0}", true)]
    [InlineData(" {0} ", true)]
    [InlineData("{0}2", false)]
    public void Akista_alan_masaustunun_anahtariyla_taninir(string written, bool rewritten)
    {
        var (wrongName, realName) = NewSpellings();
        var field = string.Format(written, wrongName);
        var submission = new IntakeFormSubmission { Id = Guid.NewGuid(), Username = field, InstagramUsername = field };

        var names = UsernameFixForms.NamesOf(submission,
            [new FormNameRewrite(UsernameFixTestKit.Instagram, WpfCustomerProjection.IdentityKeyOf(wrongName), realName)]);

        (names.InstagramUsername, names.Username).Should().Be(rewritten ? (realName, realName) : (field, field));
    }

    // ── Alınış ─────────────────────────────────────────────────────────────────

    /// <summary>S5 kural 2: telefonu R'ninkine eşit (normalize edilerek) yeni gönderim alınırken aynı kayıtta düzeltme
    /// kaydının listesine girer ve işaret almaz. Akış telefonu yeniden karşılaştırmaz: R'nin telefonu sonradan değişse de
    /// gönderim R'nin adıyla iner. SMS onayı yok: takma ad adımı formun yapılandırmasını her gönderimde okur.</summary>
    [Fact]
    public async Task R_nin_telefonuyla_gelen_yeni_form_listeye_girer_R_nin_telefonu_degisse_de_yazilir()
    {
        var kit = await CreateAsync(_factory);
        var national = TestPhone.NewNational();
        var pair = await FixedAsync(kit, "0" + national);

        var submission = await SubmitAsync(_factory, kit, "+90" + national, instagram: pair.Wrong.Username);

        (await ListedAsync(kit, pair.RecordId)).Should().Equal(submission.Id);
        (await AliasRowAsync(kit, pair.Alias.Id)).ConflictSeenAt.Should().BeNull();

        await kit.UpdateAsync(pair.Real, r => r.Phone = NewPhone("+90" + national));
        await SettleAsync(kit, submission.Id);
        (await FlowAsync(kit)).Single(i => i.Id == submission.Id).InstagramUsername.Should().Be(pair.Real.Username,
            "liste alınış anında kuruldu; akış R'nin bugünkü telefonuna bakmaz");
    }

    /// <summary>S5 kural 3: eski yazımla ve dolu, R'ninkinden farklı telefonla gelen gönderim listeye girmez; takma ada
    /// yalnız alınış zamanı ve gönderim Id'si yazılır, gönderimin kişisel verisi takma ada geçmez. R'nin telefonu boşsa da
    /// dolu telefon farklıdır. Akışta T'nin yazımıyla iner: masaüstü onu ayrı müşteri açar.</summary>
    [Fact]
    public async Task Farkli_telefonlu_form_yazilmaz_takma_ada_zaman_ve_Id_islenir()
    {
        var kit = await CreateAsync(_factory);
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);
        var phoneless = await FixedAsync(kit, realPhone: null);

        var other = await SubmitAsync(_factory, kit, NewPhone(realPhone), instagram: pair.Wrong.Username);
        var toPhoneless = await SubmitAsync(_factory, kit, NewPhone(), instagram: phoneless.Wrong.Username);

        var alias = await AliasRowAsync(kit, pair.Alias.Id);
        (alias.ConflictSeenAt, alias.ConflictSubmissionId).Should().Be(Mark(other));
        var phonelessAlias = await AliasRowAsync(kit, phoneless.Alias.Id);
        (phonelessAlias.ConflictSeenAt, phonelessAlias.ConflictSubmissionId).Should().Be(
            Mark(toPhoneless), "R'nin telefonu boşken dolu her telefon farklıdır");
        (await ListedAsync(kit, pair.RecordId)).Should().BeEmpty();
        (await ListedAsync(kit, phoneless.RecordId)).Should().BeEmpty();

        var stored = typeof(CustomerUsernameAlias).GetProperties()
            .Select(p => p.GetValue(alias)?.ToString()).OfType<string>().ToList();
        stored.Should().NotContain(v => v.Contains(other.Phone!) || v.Contains(other.FullName) || v.Contains(other.Email!),
            "takma ad gönderimin telefonunu, adını ya da e-postasını taşımaz");

        await SettleAsync(kit, other.Id, toPhoneless.Id);
        var flow = await FlowAsync(kit);
        flow.Single(i => i.Id == other.Id).InstagramUsername.Should().Be(pair.Wrong.Username);
        flow.Single(i => i.Id == toPhoneless.Id).InstagramUsername.Should().Be(phoneless.Wrong.Username);
    }

    /// <summary>Alınışta da form alanı masaüstünün anahtarıyla tanınır: "@…" ve kenar boşluklu yazım takma ada eşleşir ve
    /// R'nin telefonuyla listeye girer; sonuna karakter eklenmiş yazım takma ada eşleşmez, ne listeye ne işarete girer.</summary>
    [Theory]
    [InlineData("@{0}", true)]
    [InlineData(" {0} ", true)]
    [InlineData("{0}2", false)]
    public async Task Alinista_alan_masaustunun_anahtariyla_taninir(string written, bool matches)
    {
        var kit = await CreateAsync(_factory);
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);

        var same = await SubmitAsync(_factory, kit, realPhone, instagram: string.Format(written, pair.Wrong.Username));
        var other = await SubmitAsync(_factory, kit, NewPhone(realPhone),
            instagram: string.Format(written, pair.Wrong.Username));

        (await ListedAsync(kit, pair.RecordId)).Should().Equal(matches ? new[] { same.Id } : Array.Empty<Guid>());
        (await AliasRowAsync(kit, pair.Alias.Id)).ConflictSubmissionId.Should().Be(matches ? other.Id : (Guid?)null);
    }

    /// <summary>Boş telefon hiçbir telefona eşit değildir ve "farklı" da sayılmaz: telefonsuz ya da rakamsız telefonlu
    /// gönderim ne listeye ne çakışma işaretine girer; akışta kendi adıyla iner.</summary>
    [Fact]
    public async Task Bos_telefonlu_form_ne_listeye_ne_isarete_girer()
    {
        var kit = await CreateAsync(_factory);
        var pair = await FixedAsync(kit, NewPhone());

        var none = await SubmitAsync(_factory, kit, phone: null, instagram: pair.Wrong.Username);
        var digitless = await SubmitAsync(_factory, kit, phone: "-", instagram: pair.Wrong.Username);

        (await ListedAsync(kit, pair.RecordId)).Should().BeEmpty();
        var alias = await AliasRowAsync(kit, pair.Alias.Id);
        (alias.ConflictSeenAt, alias.ConflictSubmissionId).Should().Be(NoMark);

        await SettleAsync(kit, none.Id, digitless.Id);
        var flow = await FlowAsync(kit);
        flow.Where(i => i.Id == none.Id || i.Id == digitless.Id).Select(i => i.InstagramUsername)
            .Should().Equal(pair.Wrong.Username, pair.Wrong.Username);
    }

    /// <summary>Kiracı yalıtımı: alınış yalnız formun kiracısının lisanslarındaki takma adlara bakar. Başka bir kiracının
    /// (B) formu A'nın eski yazımıyla ve A'nın R'sinin telefonuyla gelse de A'nın düzeltme kaydına girmez, farklı telefonla
    /// gelse de A'nın takma adını işaretlemez (A'nın takma adına B'nin gönderim Id'si yazılmaz). B'nin akışında iki gönderim
    /// de kendi adlarıyla iner: A'nın müşterisinin adı B'nin masaüstüne geçmez.</summary>
    [Fact]
    public async Task Baska_kiracinin_formu_listeye_ve_isarete_girmez_adi_akisa_gecmez()
    {
        var kit = await CreateAsync(_factory);
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);
        var stranger = await CreateAsync(_factory);

        var samePhone = await SubmitAsync(_factory, stranger, realPhone, instagram: pair.Wrong.Username);
        var otherPhone = await SubmitAsync(_factory, stranger, NewPhone(realPhone), instagram: pair.Wrong.Username);

        (await ListedAsync(kit, pair.RecordId)).Should().BeEmpty("B'nin gönderimi A'nın düzeltme kaydına girmez");
        var alias = await AliasRowAsync(kit, pair.Alias.Id);
        (alias.ConflictSeenAt, alias.ConflictSubmissionId).Should().Be(NoMark, "B'nin gönderimi A'nın takma adını işaretlemez");

        await SettleAsync(stranger, samePhone.Id, otherPhone.Id);
        (await FlowAsync(stranger)).Where(i => i.Id == samePhone.Id || i.Id == otherPhone.Id)
            .Select(i => (i.Username, i.InstagramUsername))
            .Should().Equal(
                new[] { (pair.Wrong.Username, pair.Wrong.Username), (pair.Wrong.Username, pair.Wrong.Username) },
                "A'nın R'sinin adı B'nin akışına geçmez");
    }

    /// <summary>Etkin takma adın düzeltme kaydı yoksa (tutarsız veri: uygulama ikisini aynı işlemde yazar) R'nin
    /// telefonuyla gelen gönderimin gireceği liste yoktur. Gönderim yine kaydedilir, takma ad işaret almaz; ama S5 kural 2
    /// sessiz düşmez: takma adın, lisansın ve gönderimin Id'leriyle bir uyarı yazılır, kişisel veri yazılmaz.</summary>
    [Fact]
    public async Task Kaydi_olmayan_takma_adda_R_nin_telefonlu_formu_uyari_yazar()
    {
        var kit = await CreateAsync(_factory);
        var realPhone = NewPhone();
        var (wrongName, realName) = NewSpellings();
        var real = await kit.RowAsync(realName, realPhone);
        var wrong = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = real.Id);
        var alias = await kit.AliasAsync(wrong, real.Id);

        var submission = await SubmitAsync(_factory, kit, realPhone, instagram: wrong.Username);

        (await kit.Sales.ReadDbAsync(db => db.CustomerUsernameFixSubmissions.AsNoTracking()
            .AnyAsync(s => s.IntakeFormSubmissionId == submission.Id))).Should().BeFalse();
        var row = await AliasRowAsync(kit, alias.Id);
        (row.ConflictSeenAt, row.ConflictSubmissionId).Should().Be(NoMark);
        var aliasId = alias.Id.ToString();
        var warning = _factory.Log.Entries.Should().ContainSingle(e =>
            e.Category == typeof(UsernameFixForms).FullName && e.Message.Contains(aliasId)).Which;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain(kit.LicenseId.ToString()).And.Contain(submission.Id.ToString());
        new[] { realPhone, wrong.Username, real.Username, submission.FullName, submission.Email! }
            .Should().NotContain(v => warning.Message.Contains(v), "günlükte yalnız Id'ler durur");
    }

    /// <summary>Kaldır yalnız yeni kaynakları durdurur (S4, S5 kural 7): listedeki gönderim akışta yine R'nin adıyla
    /// iner; Kaldır'dan sonra eski yazımla gelen gönderim, telefonu R'ninkine eşit olsa da listeye girmez, farklı olsa da
    /// işaret almaz.</summary>
    [Fact]
    public async Task Kaldirdan_sonra_listedeki_form_yazilir_yeni_form_yazilmaz_ve_isaretlenmez()
    {
        var kit = await CreateAsync(_factory);
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);
        var listed = await SettledFormAsync(kit, realPhone, f => f.InstagramUsername = pair.Wrong.Username);
        await ListAsync(kit, pair.RecordId, listed.Id);
        await kit.RemoveAliasAsync(pair.Alias.Id);

        var samePhone = await SubmitAsync(_factory, kit, realPhone, instagram: pair.Wrong.Username);
        var otherPhone = await SubmitAsync(_factory, kit, NewPhone(realPhone), instagram: pair.Wrong.Username);

        (await ListedAsync(kit, pair.RecordId)).Should().Equal(listed.Id);
        var alias = await AliasRowAsync(kit, pair.Alias.Id);
        (alias.ConflictSeenAt, alias.ConflictSubmissionId).Should().Be(NoMark);

        await SettleAsync(kit, samePhone.Id, otherPhone.Id);
        var flow = await FlowAsync(kit);
        flow.Single(i => i.Id == listed.Id).InstagramUsername.Should().Be(pair.Real.Username,
            "akış düzeltme kaydını okur, takma adın Kaldır'ına bakmaz");
        flow.Single(i => i.Id == samePhone.Id).InstagramUsername.Should().Be(pair.Wrong.Username);
        flow.Single(i => i.Id == otherPhone.Id).InstagramUsername.Should().Be(pair.Wrong.Username);
    }

    /// <summary>R'nin KVKK silmesinden sonra telefonu boştur ama liste yeniden yazımı sürdürür: ad R'ninkine döner ve
    /// masaüstünde R'nin mezar taşına çarpar (spec §13); yoksa yeni bilgisayar silinmiş kişinin verisini yeniden açardı.</summary>
    [Fact]
    public async Task R_silindikten_sonra_listedeki_form_R_nin_adiyla_doner()
    {
        var kit = await CreateAsync(_factory);
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);
        var listed = await SettledFormAsync(kit, realPhone, f => f.InstagramUsername = pair.Wrong.Username);
        await ListAsync(kit, pair.RecordId, listed.Id);

        await kit.UpdateAsync(pair.Real, r => r.MarkPurged(DateTimeOffset.UtcNow));

        (await FlowAsync(kit)).Single(i => i.Id == listed.Id).InstagramUsername.Should().Be(pair.Real.Username);
    }

    /// <summary>Review Focus 5: düzeltmeden sonra R başka bir asıl kayda (S) birleşirse T'nin zinciri tek adımdır (T de
    /// S'ye düzleşir). Listedeki form akışta S'nin adıyla iner; yeni gönderim S'nin telefonuyla listeye girer.</summary>
    [Fact]
    public async Task R_S_ye_birlesince_form_S_nin_adiyla_doner()
    {
        var kit = await CreateAsync(_factory);
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);
        var listed = await SettledFormAsync(kit, realPhone, f => f.InstagramUsername = pair.Wrong.Username);
        await ListAsync(kit, pair.RecordId, listed.Id);
        var survivorPhone = NewPhone(realPhone);
        var survivor = await kit.RowAsync($"ornek_s{Guid.NewGuid():N}", survivorPhone);
        await kit.UpdateAsync(pair.Real, r => r.MergedIntoId = survivor.Id);
        await kit.UpdateAsync(pair.Wrong, r => r.MergedIntoId = survivor.Id);

        var viaSurvivor = await SubmitAsync(_factory, kit, survivorPhone, instagram: pair.Wrong.Username);

        (await ListedAsync(kit, pair.RecordId)).Should().BeEquivalentTo(new[] { listed.Id, viaSurvivor.Id },
            "takma ad güncel asıl kaydın telefonuyla kanıtlanır");
        await SettleAsync(kit, viaSurvivor.Id);
        var flow = await FlowAsync(kit);
        flow.Single(i => i.Id == listed.Id).InstagramUsername.Should().Be(survivor.Username);
        flow.Single(i => i.Id == viaSurvivor.Id).InstagramUsername.Should().Be(survivor.Username);
    }

    /// <summary>
    /// Kalıntı zincir (kopyanın kopyası; birleştirme düzleştirir, kalanı bir yarışın izidir): R → S → U. Alınış takma adı
    /// zincirin sonundaki U'nun telefonuyla kanıtlar (takma ad okuyucusunun çözücüsü); akış da adı aynı çözücüyle U'dan
    /// verir. Ara kaydın (S) adı verilseydi yeni bilgisayar S'yi bulamaz (S yönlendirilmiştir), S yazımlı yeni bir müşteri
    /// açardı; iki okuyucu "R'nin güncel asıl kaydı" sorusuna aynı cevabı verir.
    /// </summary>
    [Fact]
    public async Task R_S_U_zincirinde_form_U_nun_adiyla_doner()
    {
        var kit = await CreateAsync(_factory);
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);
        var listed = await SettledFormAsync(kit, realPhone, f => f.InstagramUsername = pair.Wrong.Username);
        await ListAsync(kit, pair.RecordId, listed.Id);
        var headPhone = NewPhone(realPhone);
        var head = await kit.RowAsync($"ornek_u{Guid.NewGuid():N}", headPhone);
        var middle = await kit.RowAsync($"ornek_s{Guid.NewGuid():N}", shape: r => r.MergedIntoId = head.Id);
        await kit.UpdateAsync(pair.Real, r => r.MergedIntoId = middle.Id);

        var viaHead = await SubmitAsync(_factory, kit, headPhone, instagram: pair.Wrong.Username);

        (await ListedAsync(kit, pair.RecordId)).Should().BeEquivalentTo(new[] { listed.Id, viaHead.Id },
            "alınış zinciri sonuna dek izler: kanıt U'nun telefonudur");
        await SettleAsync(kit, viaHead.Id);
        var flow = await FlowAsync(kit);
        flow.Single(i => i.Id == listed.Id).InstagramUsername.Should().Be(head.Username,
            "akış zincirin ara kaydının (S) değil, güncel asıl kaydın (U) adını verir");
        flow.Single(i => i.Id == viaHead.Id).InstagramUsername.Should().Be(head.Username);
    }

    /// <summary>Akış okuması (<c>GET</c>) yazmaz: farklı telefonlu gönderimi işaretlemez, listeye satır eklemez, kayıt
    /// açmaz, gönderimi değiştirmez (spec §9 #7, karar: Claude).</summary>
    [Fact]
    public async Task Akis_okumasi_hicbir_sey_yazmaz()
    {
        var kit = await CreateAsync(_factory);
        var realPhone = NewPhone();
        var pair = await FixedAsync(kit, realPhone);
        var listed = await SettledFormAsync(kit, realPhone, f => f.InstagramUsername = pair.Wrong.Username);
        var otherPhone = await SettledFormAsync(kit, NewPhone(realPhone), f => f.InstagramUsername = pair.Wrong.Username);
        var sameUnlisted = await SettledFormAsync(kit, realPhone, f => f.InstagramUsername = pair.Wrong.Username);
        await ListAsync(kit, pair.RecordId, listed.Id);
        var before = await SnapshotAsync(kit);

        await FlowAsync(kit);
        var flow = await FlowAsync(kit);

        flow.Single(i => i.Id == sameUnlisted.Id).InstagramUsername.Should().Be(pair.Wrong.Username,
            "akış telefonu karşılaştırmaz: yalnız listedeki gönderim yeniden yazılır");
        flow.Single(i => i.Id == otherPhone.Id).InstagramUsername.Should().Be(pair.Wrong.Username);
        var alias = await AliasRowAsync(kit, pair.Alias.Id);
        (alias.ConflictSeenAt, alias.ConflictSubmissionId).Should().Be(NoMark);
        (await SnapshotAsync(kit)).Should().BeEquivalentTo(before);
    }

    // ── Çok lisanslı kiracı ────────────────────────────────────────────────────

    /// <summary>
    /// Spec §21, "Çok lisanslı kiracıda form yeniden yazımı kiracı genelidir" (sahip kararı 23.12: kabul; davranışı bu
    /// test sabitler). Form akışı kiracı başına, düzeltme kaydı lisans başınadır. Kiracının iki lisansı ve tek kayıt formu
    /// var: eski yazımlı form L1'de T'ye katılmıştı, L2'de aynı formdan açılmış eski yazımlı satır düzeltilmeden durur.
    /// L1'de T → R düzeltmesi uçtan yapılır: kayıt ve takma ad yalnız L1'dedir, L2'nin satırına dokunulmaz. Akış isteği
    /// lisans taşımaz (L1'in ve L2'nin bilgisayarları kiracının aynı isteğini atar): akış gönderimi R'nin adıyla verir,
    /// L2'nin bilgisayarlarına da öyle iner. L1 kiracının ikinci lisansıdır; yeniden yazımı kiracının ilk lisansının
    /// kayıtlarına daraltan bir akış L1'in kaydını görmezdi. Ters yön burada yakalanmaz: kaydı en yeni lisans (L1) tuttuğu
    /// için en yeni lisansa ya da düzeltmeyi yapan lisansa daraltma bu testten geçer; iki lisansın kayıtlarını aynı akışta
    /// iddia eden <see cref="UsernameFixFormsRelationalTests.Akis_ve_alinis_sorgulari_SQLe_cevrilir_sayfa_basina_sabit_sorgu"/>
    /// yakalar (gerçek SQL). Uç anahtar kapalıyken 404 olduğundan düzeltme anahtarı açık bir kopya host'tan (aynı veritabanı)
    /// gider; akış anahtar kapalıyken okunur.
    /// </summary>
    [Fact]
    public async Task Cok_lisansli_kiracida_L1_duzeltmesi_akista_kiraci_genelinde_uygulanir()
    {
        var l2 = await CreateAsync(_factory);
        var l1 = await l2.SecondLicenseAsync();
        var licenses = new[] { l1.LicenseId, l2.LicenseId };
        var issuedAt = await l1.Sales.ReadDbAsync(db => db.Licenses.AsNoTracking()
            .Where(l => licenses.Contains(l.Id)).ToDictionaryAsync(l => l.Id, l => l.IssuedAt));
        issuedAt[l2.LicenseId].Should().BeBefore(issuedAt[l1.LicenseId],
            "ön koşul: düzeltme kiracının ikinci lisansında");
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var wrong = await l1.RowAsync(wrongName, phone);
        var real = await l1.RowAsync(realName);
        var unfixed = await l2.RowAsync(wrongName, phone);
        var form = await SettledFormAsync(l1, phone, f =>
        {
            f.InstagramUsername = wrongName;
            f.Username = wrongName;
        });

        await using (var on = _factory.WithWebHostBuilder(builder => builder.UseSetting(EnabledKey, "true")))
        {
            using var client = on.CreateClient();
            client.DefaultRequestHeaders.Authorization = l1.Sales.Client.DefaultRequestHeaders.Authorization;
            using var fix = await l1.PostFixAsync(wrong.Id, await l1.FixBodyAsync(wrong, real), client);
            fix.StatusCode.Should().Be(HttpStatusCode.OK, await fix.Content.ReadAsStringAsync());
        }

        var written = await l1.Sales.ReadDbAsync(async db => new
        {
            Records = await db.CustomerUsernameFixRecords.AsNoTracking().Where(r => licenses.Contains(r.LicenseId))
                .Select(r => new { r.Id, r.LicenseId, r.WrongCustomerId, r.RealCustomerId }).ToListAsync(),
            AliasLicenses = await db.CustomerUsernameAliases.AsNoTracking().Where(a => licenses.Contains(a.LicenseId))
                .Select(a => a.LicenseId).ToListAsync(),
        });
        var record = written.Records.Should().ContainSingle("düzeltme kaydı lisans başınadır: L2'de yok").Subject;
        (record.LicenseId, record.WrongCustomerId, record.RealCustomerId)
            .Should().Be((l1.LicenseId, wrong.Id, real.Id));
        written.AliasLicenses.Should().Equal(new[] { l1.LicenseId }, "takma ad da yalnız L1'de");
        (await ListedAsync(l1, record.Id)).Should().Equal(new[] { form.Id }, "T'nin formu L1'in kaydının listesinde");
        var untouched = await l2.ReloadAsync(unfixed);
        (untouched.MergedIntoId, untouched.Username).Should().Be(((Guid?)null, wrongName),
            "L2 kişiyi düzeltmedi: eski yazımlı satırı asıl kayıt olarak kalır");

        var flow = await FlowAsync(l2);
        flow.Single(i => i.Id == form.Id).Should().BeEquivalentTo(new FlowItem(
                form.Id, realName, form.FullName, form.Phone, YouTubeUsername: null, InstagramUsername: realName,
                FacebookUsername: null, TikTokUsername: null, YouTubeChannelId: null),
            "akış kiracı başınadır: L1'in kaydı kiracının bütün bilgisayarlarının çektiği akışta uygulanır");
    }
}

/// <summary>
/// Yazım düzeltmesinin form testlerinin ortak tohumu ve okumaları (<see cref="UsernameFixFormsTests"/> ve
/// <see cref="UsernameFixFormsRelationalTests"/>). Düzeltmeden sonraki hâl elle kurulur (kopya T, takma ad, düzeltme kaydı,
/// gönderim listesi): testlerin çoğu bu tohumla kurar, spec §21 testi
/// (<see cref="UsernameFixFormsTests.Cok_lisansli_kiracida_L1_duzeltmesi_akista_kiraci_genelinde_uygulanir"/>) düzeltmeyi
/// uçtan yapar. Form akışı uçtan okunur (kiracının istemcisiyle); uç son saniyelerde
/// yazılan gönderimleri bilerek vermez (<c>ReverseSyncCursor</c>), bu yüzden akışa girmesi gereken gönderim geriye alınır.
/// </summary>
internal static class UsernameFixFormsSeed
{
    /// <summary>Akışın bir satırı (uç sözleşmesinden yalnız okunanlar).</summary>
    public sealed record FlowItem(
        Guid Id, string Username, string FullName, string? Phone, string? YouTubeUsername, string? InstagramUsername,
        string? FacebookUsername, string? TikTokUsername, string? YouTubeChannelId);

    /// <summary>Düzeltmeden sonraki çift: T R'nin kopyası (kişisel alanları boş, adı yerinde), takma ad T'nin yazımını
    /// R'ye bağlar, düzeltme kaydı (T → R) listesi boş.</summary>
    public sealed record FixedPair(
        WpfCustomerProjection Wrong, WpfCustomerProjection Real, CustomerUsernameAlias Alias, Guid RecordId);

    /// <summary>Bir yazım çifti için düzeltmeden sonraki hâl; R'nin telefonu <paramref name="realPhone"/>.</summary>
    public static async Task<FixedPair> FixedAsync(
        UsernameFixTestKit kit, string? realPhone, string platform = UsernameFixTestKit.Instagram)
    {
        var (wrongName, realName) = NewSpellings();
        var real = await kit.RowAsync(realName, realPhone, platform: platform);
        var wrong = await kit.RowAsync(wrongName, platform: platform, shape: r => r.MergedIntoId = real.Id);
        var alias = await kit.AliasAsync(wrong, real.Id);
        var recordId = Guid.NewGuid();
        await kit.Sales.WithDbAsync(db =>
        {
            db.CustomerUsernameFixRecords.Add(new CustomerUsernameFixRecord
            {
                Id = recordId, LicenseId = kit.LicenseId, WrongCustomerId = wrong.Id, RealCustomerId = real.Id,
                ActorCustomerId = kit.TenantId, At = alias.CreatedAt,
            });
            return Task.CompletedTask;
        });
        return new FixedPair(wrong, real, alias, recordId);
    }

    /// <summary>Gönderimleri düzeltme kaydının listesine ekler (düzeltme anında T'nin formları gibi).</summary>
    public static Task ListAsync(UsernameFixTestKit kit, Guid recordId, params Guid[] submissionIds) =>
        kit.Sales.WithDbAsync(db =>
        {
            foreach (var id in submissionIds)
                db.CustomerUsernameFixSubmissions.Add(new CustomerUsernameFixSubmission
                {
                    FixRecordId = recordId, IntakeFormSubmissionId = id,
                });
            return Task.CompletedTask;
        });

    /// <summary>Doğrudan yazılmış, akışın kararlılık ufkunun gerisinde bir gönderim (alınış yolundan geçmez).</summary>
    public static Task<IntakeFormSubmission> SettledFormAsync(
        UsernameFixTestKit kit, string? phone, Action<IntakeFormSubmission> fields) =>
        kit.FormAsync(phone, f =>
        {
            f.SubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
            fields(f);
        });

    /// <summary>Alınış yolu: formun sayfasının çağırdığı <see cref="IntakeFormService.SaveSubmissionAsync"/>, SMS onayı
    /// olmadan; eski <c>Username</c> ilk dolu platform adıdır. Ad ve e-posta üretilir.</summary>
    public static async Task<IntakeFormSubmission> SubmitAsync(
        ApiFactory factory, UsernameFixTestKit kit, string? phone, string? instagram = null, string? tiktok = null)
    {
        var configId = await ConfigIdAsync(kit);
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IntakeFormService>().SaveSubmissionAsync(
            configId,
            youTubeUsername: null, instagramUsername: instagram, facebookUsername: null, tikTokUsername: tiktok,
            legacyUsername: instagram ?? tiktok ?? "", fullName: $"ad-{Guid.NewGuid():N}", address: "-", phone: phone,
            email: $"e{Guid.NewGuid():N}@example.com", tckn: null, whatsAppConsent: false, smsConsent: false,
            ipAddress: null, userAgent: null);
    }

    /// <summary>Gönderimleri akışın kararlılık ufkunun gerisine alır (yalnız gönderim anı değişir).</summary>
    public static Task SettleAsync(UsernameFixTestKit kit, params Guid[] submissionIds) =>
        kit.Sales.WithDbAsync(async db =>
        {
            foreach (var submission in await db.IntakeFormSubmissions.Where(s => submissionIds.Contains(s.Id)).ToListAsync())
                submission.SubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        });

    /// <summary>Masaüstünün çektiği form akışı, kiracının istemcisiyle, tek sayfa.</summary>
    public static async Task<List<FlowItem>> FlowAsync(UsernameFixTestKit kit)
    {
        var response = await kit.Sales.Client.GetAsync("/api/v1/me/form-submissions?limit=200");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<List<FlowItem>>())!;
    }

    /// <summary>Düzeltme kaydının listesindeki gönderimler.</summary>
    public static Task<List<Guid>> ListedAsync(UsernameFixTestKit kit, Guid recordId) =>
        kit.Sales.ReadDbAsync(db => db.CustomerUsernameFixSubmissions.AsNoTracking()
            .Where(s => s.FixRecordId == recordId).Select(s => s.IntakeFormSubmissionId).ToListAsync());

    public static Task<CustomerUsernameAlias> AliasRowAsync(UsernameFixTestKit kit, Guid aliasId) =>
        kit.Sales.ReadDbAsync(db => db.CustomerUsernameAliases.AsNoTracking().SingleAsync(a => a.Id == aliasId));

    /// <summary>Lisansın takma adlarının çakışma alanları, düzeltme kayıtları, listeleri ve kiracının gönderimleri: akış
    /// okumasının hiçbir şey yazmadığının kanıtı.</summary>
    public static Task<object> SnapshotAsync(UsernameFixTestKit kit) =>
        kit.Sales.ReadDbAsync<object>(async db => new
        {
            Aliases = await db.CustomerUsernameAliases.AsNoTracking().Where(a => a.LicenseId == kit.LicenseId)
                .OrderBy(a => a.Id).Select(a => new { a.Id, a.ConflictSeenAt, a.ConflictSubmissionId, a.RemovedAt })
                .ToListAsync(),
            Records = await db.CustomerUsernameFixRecords.AsNoTracking().CountAsync(r => r.LicenseId == kit.LicenseId),
            Listed = await (
                    from listed in db.CustomerUsernameFixSubmissions.AsNoTracking()
                    join record in db.CustomerUsernameFixRecords.AsNoTracking() on listed.FixRecordId equals record.Id
                    where record.LicenseId == kit.LicenseId
                    orderby listed.IntakeFormSubmissionId
                    select listed.IntakeFormSubmissionId)
                .ToListAsync(),
            Submissions = await db.IntakeFormSubmissions.AsNoTracking().Where(s => s.Config.CustomerId == kit.TenantId)
                .OrderBy(s => s.Id)
                .Select(s => new { s.Id, s.Username, s.InstagramUsername, s.TikTokUsername, s.Phone, s.SubmittedAt })
                .ToListAsync(),
        });

    /// <summary>Gönderimin takma ada bırakacağı çakışma işareti: alınış anı ve Id'si (takma adın alanlarıyla aynı tipte).</summary>
    public static (DateTimeOffset? SeenAt, Guid? SubmissionId) Mark(IntakeFormSubmission submission) =>
        (submission.SubmittedAt, submission.Id);

    /// <summary>İşaretsiz takma adın çakışma alanları.</summary>
    public static (DateTimeOffset? SeenAt, Guid? SubmissionId) NoMark => (null, null);

    /// <summary>Bir YouTube kanal kimliği biçiminde üretilmiş değer (<c>UC</c> + 22 karakter).</summary>
    public static string NewChannelId() => "UC" + Guid.NewGuid().ToString("N")[..22];

    /// <summary>Kiracının form ayarı; yoksa açılır (kiracı başına tek ayar, kitin <c>FormAsync</c>'iyle aynı kural).</summary>
    private static async Task<Guid> ConfigIdAsync(UsernameFixTestKit kit)
    {
        var existing = await kit.Sales.ReadDbAsync(db => db.IntakeFormConfigs.AsNoTracking()
            .Where(c => c.CustomerId == kit.TenantId).Select(c => (Guid?)c.Id).FirstOrDefaultAsync());
        if (existing is { } id) return id;

        var now = DateTimeOffset.UtcNow;
        var config = new IntakeFormConfig
        {
            Id = Guid.NewGuid(), CustomerId = kit.TenantId, Slug = $"f-{Guid.NewGuid():N}"[..12],
            WhatsAppPhone = TestPhone.NewE164(), IsActive = true, CreatedAt = now, UpdatedAt = now,
        };
        await kit.Sales.WithDbAsync(db =>
        {
            db.IntakeFormConfigs.Add(config);
            return Task.CompletedTask;
        });
        return config.Id;
    }
}
