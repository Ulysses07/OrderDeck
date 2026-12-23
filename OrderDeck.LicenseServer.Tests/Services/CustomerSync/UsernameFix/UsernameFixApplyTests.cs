using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin uygulaması (<c>POST api/panel/customers/{wrongId}/username-fixes</c>; spec 2026-12-22 §7, §8, §10, §12,
/// §16-3; plan Görev 7 dilim A ve B), InMemory, uçtan: tekrar, kilit altındaki yeniden okuma, sürüm, ön koşullar, seçimler,
/// alan ve grup kuralları, birleştirme, Shopper bağlarının R'ye karşı yeniden kanıtı ve bekleyen bağlar. Kilitlerin,
/// rowversion'ın ve kayıttan sonraki küme UPDATE'inin kendisi gerçek SQL'de
/// (<see cref="UsernameFixApplyRelationalTests"/>); uçun hata eşlemesi ve yetki <c>PanelUsernameFixControllerTests</c>'te.
/// Gövde panelin akışıyla kurulur: önce önizleme (sürüm belirteçleri), sonra gönderim. Kapatma anahtarı açıktır. Kişisel
/// veri yoktur: adlar ve metinler kimliklerden üretilir, telefonlar <see cref="TestPhone"/>'dan, TCKN
/// <see cref="TestTckn"/>'den.
/// </summary>
public sealed class UsernameFixApplyTests : IClassFixture<UsernameFixApplyTests.EnabledFactory>
{
    /// <summary>Kapatma anahtarının yapılandırma anahtarı (ortamda <c>CustomerUsernameFix__Enabled</c>).</summary>
    private const string EnabledKey = $"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.Enabled)}";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly EnabledFactory _factory;

    public UsernameFixApplyTests(EnabledFactory factory) => _factory = factory;

    /// <summary>Kapatma anahtarı açık <see cref="ApiFactory"/>.</summary>
    public sealed class EnabledFactory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [EnabledKey] = "true" };
    }

    /// <summary>
    /// Formdan gelen T sohbetten gelen R'nin kopyası olur (spec §7): T'nin kişisel alanları boşalır, kullanıcı adı ve anahtarı
    /// kalır; telefon, ad soyad, e-posta, adres, TCKN ve izinler R'ye geçer, R'nin görünen adı ve kullanıcı adı kalır. Yanıt
    /// panelin sözleşmesidir: istekteki <c>requestId</c>, R'nin "N" hex Id'si ve <c>aliasId</c> alanı.
    /// </summary>
    [Fact]
    public async Task Duzeltme_T_yi_kopya_yapar_form_verisi_R_ye_gecer()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var phone = NewPhone();
        var tcknCipher = kit.Protect(TestTckn.NewValid());
        var wrong = await kit.RowAsync(wrongName, phone, $"{Guid.NewGuid():N}", shape: r =>
        {
            r.PhoneChangedAt = at;
            (r.FullName, r.FullNameChangedAt) = ($"ad-{Guid.NewGuid():N}", at);
            (r.Email, r.EmailChangedAt) = ($"e{Guid.NewGuid():N}@example.com", at);
            (r.Address, r.District, r.City, r.AddressChangedAt) = ($"satir-{Guid.NewGuid():N}", "ilce", "il", at);
            (r.TcknProtected, r.TcknChangedAt) = (tcknCipher, at);
            (r.WhatsAppConsent, r.WhatsAppConsentChangedAt) = (true, at);
            (r.SmsConsent, r.SmsConsentChangedAt) = (true, at);
            r.GroupIdChangedAt = at;
        });
        var displayName = $"takma-{Guid.NewGuid():N}";
        var real = await kit.RowAsync(realName, shape: r =>
            (r.DisplayName, r.DisplayNameChangedAt) = (displayName, at.AddDays(-1)));
        var body = await kit.FixBodyAsync(wrong, real);

        var result = await OkAsync(await kit.PostFixAsync(wrong.Id, body));

        result.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("requestId", "canonicalId", "aliasId");
        result.GetProperty("requestId").GetGuid().Should().Be(body.RequestId!.Value, "istekteki kimlik aynen döner");
        result.GetProperty("canonicalId").GetString().Should().Be(Hex(real));

        var copy = await kit.ReloadAsync(wrong);
        copy.MergedIntoId.Should().Be(real.Id);
        copy.Should().BeEquivalentTo(new
        {
            FullName = (string?)null, DisplayName = (string?)null, Phone = (string?)null, Email = (string?)null,
            TcknProtected = (string?)null, Address = (string?)null, District = (string?)null, City = (string?)null,
            WhatsAppConsent = false, SmsConsent = false, PurgedAt = (DateTimeOffset?)null,
            Username = wrongName, IdentityKey = WpfCustomerProjection.IdentityKeyOf(wrongName),
        }, "T'nin kişisel alanları boşalır; kullanıcı adı ve anahtarı yeniden yazılmaz");

        var after = await kit.ReloadAsync(real);
        after.Should().BeEquivalentTo(new
        {
            Phone = phone, wrong.FullName, wrong.Email, wrong.Address, wrong.District, wrong.City,
            TcknProtected = tcknCipher, WhatsAppConsent = true, SmsConsent = true,
            DisplayName = displayName, Username = realName, MergedIntoId = (Guid?)null,
        }, "form verisi R'ye geçer; R'nin görünen adı ve kullanıcı adı kalır");
    }

    /// <summary>
    /// T'nin siparişleri, kargo dosyası, bakiyesi ve bağları R'ye geçer (S6, spec §7): siparişin kendi kullanıcı adı yanlış
    /// yazımda kalır (tarihî kayıt), <c>SyncVersion</c> artmaz; bakiye R'ninkine eklenir, T'ninki 0 kalır. Uygulama bağının
    /// Shopper'ı T'nin telefonunu doğrulamıştır: o telefon R'ye geçer, bağ R'yi kanıtlar.
    /// </summary>
    [Fact]
    public async Task Siparis_dosya_bakiye_baglar_R_de_siparis_Username_i_ayni_kalir()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName);
        var wrongOrders = new[] { await kit.OrderAsync(wrong), await kit.OrderAsync(wrong) };
        var realOrder = await kit.OrderAsync(real);
        var file = await kit.FileAsync(wrong, ShipmentStatus.Pending, wrongOrders[0]);
        await kit.BalanceAsync(wrong, 120.50m);
        await kit.BalanceAsync(real, 30m);
        await kit.BalanceTransactionAsync(wrong, 20m);
        var link = await ProvenLinkAsync(kit, wrong, phone);
        await kit.IbanMemoryAsync(wrong);
        await kit.PaymentAsync(wrong);
        await kit.WaConversationAsync(wrong);

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));

        var orderIds = wrongOrders.Select(o => o.Id).Append(realOrder.Id).ToList();
        var orders = await kit.Sales.ReadDbAsync(db =>
            db.Orders.AsNoTracking().Where(o => orderIds.Contains(o.Id)).ToListAsync());
        orders.Should().HaveCount(3).And.OnlyContain(o => o.CustomerId == Hex(real), "siparişler R'de");
        orders.Where(o => o.Id != realOrder.Id).Should().OnlyContain(o => o.Username == wrongName && o.SyncVersion == 1,
            "siparişin kullanıcı adı yeniden yazılmaz, SyncVersion artmaz");
        var state = await kit.Sales.ReadDbAsync(async db => new
        {
            File = await db.Shipments.AsNoTracking().SingleAsync(s => s.Id == file.Id),
            Balances = await db.CustomerBalances.AsNoTracking()
                .Where(b => b.LicenseId == kit.LicenseId && (b.WpfCustomerId == wrong.Id || b.WpfCustomerId == real.Id))
                .ToDictionaryAsync(b => b.WpfCustomerId, b => b.Balance),
            Transactions = await db.CustomerBalanceTransactions.AsNoTracking()
                .Where(t => t.LicenseId == kit.LicenseId).Select(t => t.WpfCustomerId).ToListAsync(),
            Link = await db.ShopperBroadcasterLinks.AsNoTracking().SingleAsync(l => l.Id == link),
            Ibans = await db.CustomerIbanMemories.AsNoTracking()
                .Where(m => m.LicenseId == kit.LicenseId).Select(m => m.WpfCustomerId).ToListAsync(),
            Payments = await db.Payments.AsNoTracking()
                .Where(p => p.LicenseId == kit.LicenseId).Select(p => p.WpfCustomerId).ToListAsync(),
            Conversations = await db.WaConversations.AsNoTracking()
                .Where(c => c.LicenseId == kit.LicenseId).Select(c => c.WpfCustomerId).ToListAsync(),
        });
        state.File.CustomerId.Should().Be(Hex(real));
        state.Balances.Should().BeEquivalentTo(new Dictionary<Guid, decimal> { [real.Id] = 150.50m, [wrong.Id] = 0m });
        state.Transactions.Should().Equal(real.Id);
        state.Link.WpfCustomerId.Should().Be(real.Id);
        state.Ibans.Should().Equal(real.Id);
        state.Payments.Should().Equal(real.Id);
        state.Conversations.Should().Equal(real.Id);
    }

    /// <summary>Yön uyarısı (S6) ret değildir: T'nin canlı siparişi R'ninkinden çok olsa da düzeltme uygulanır.</summary>
    [Fact]
    public async Task Ters_yon_uyarisi_uygulamayi_engellemez()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        for (var i = 0; i < 3; i++) await kit.OrderAsync(wrong);
        await kit.OrderAsync(real);

        var preview = await kit.PreviewAsync(wrong, real);
        (preview.DirectionWarning, preview.Eligible).Should().Be((true, true), "ön koşul: uyarı var, ret yok");

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));

        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().Be(real.Id);
        (await kit.Sales.ReadDbAsync(db => db.Orders.CountAsync(o => o.LicenseId == kit.LicenseId && o.CustomerId == Hex(real))))
            .Should().Be(4);
    }

    /// <summary>
    /// 400 <c>invalid-request</c> (spec §16-3): çakışan birimin seçimi eksik ya da geçersiz, <c>requestId</c> yok ya da boş
    /// GUID, sürüm belirteci yok, base64 değil ya da 8 bayt değil. Hiçbiri bir şey yazmaz; aynı gövde geçerli seçimle 200 alır.
    /// </summary>
    [Fact]
    public async Task Eksik_secim_bos_requestId_ve_bozuk_surum_400_invalid_request()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r => r.FullName = $"ad-{Guid.NewGuid():N}");
        var realFullName = $"ad-{Guid.NewGuid():N}";
        var real = await kit.RowAsync(realName, shape: r => r.FullName = realFullName);
        var body = await kit.FixBodyAsync(wrong, real);

        var cases = new (UsernameFixBody Body, string Because)[]
        {
            (body, "ad soyad çakışıyor, seçimi yok"),
            (body with { Choices = null }, "seçim nesnesi yok"),
            (body with { Choices = new { fullName = "ikisi" } }, "seçim wrong ya da real değil"),
            (body with { RequestId = null }, "requestId yok"),
            (body with { RequestId = Guid.Empty }, "requestId boş GUID"),
            (body with { WrongVersion = null }, "T'nin sürüm belirteci yok"),
            (body with { WrongVersion = "surum-degil" }, "T'nin sürüm belirteci base64 değil"),
            (body with { RealVersion = Convert.ToBase64String(new byte[4]) }, "R'nin sürüm belirteci 8 bayttan kısa"),
            (body with { RealVersion = Convert.ToBase64String(new byte[9]) }, "R'nin sürüm belirteci 8 bayttan uzun"),
        };
        foreach (var (request, because) in cases)
        {
            using var resp = await kit.PostFixAsync(wrong.Id, request);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{because}: {raw}");
            Parse(raw).GetProperty("title").GetString().Should().Be("invalid-request", because);
        }
        (await kit.ReloadAsync(wrong)).MergedIntoId.Should().BeNull("400 hiçbir şey yazmaz");
        (await kit.ReloadAsync(real)).FullName.Should().Be(realFullName);

        await OkAsync(await kit.PostFixAsync(wrong.Id, body with { Choices = new { fullName = "wrong" } }));
        (await kit.ReloadAsync(real)).FullName.Should().Be(wrong.FullName, "seçilen ad yazılır");
    }

    /// <summary>
    /// Telefon kuralı kilit altında yeniden denetlenir (S3): iki kişinin telefon kümeleri ayrıksa (R telefonsuz, grubunda farklı
    /// telefonlu üye var) ya da iki satırın telefonu dolu ve farklıysa (kişiler ortak telefon paylaşsa da, S3 c2) 409
    /// <c>not-eligible</c>, <c>reasons</c> yalnız <c>phones-differ</c>; hiçbir şey yazılmaz.
    /// </summary>
    [Theory]
    [InlineData("ayrik-kisiler")]
    [InlineData("c2")]
    public async Task Reddedilen_istek_409_not_eligible_reasons_phones_differ(string scenario)
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var group = NewGroup();
        var wrongPhone = NewPhone();
        var otherPhone = NewPhone(wrongPhone);
        var wrong = await kit.RowAsync(wrongName, wrongPhone);
        WpfCustomerProjection real;
        if (scenario == "ayrik-kisiler")
        {
            real = await kit.RowAsync(realName, group: group);
            await kit.RowAsync(phone: otherPhone, group: group, platform: "youtube");
        }
        else
        {
            real = await kit.RowAsync(realName, otherPhone, group);
            await kit.RowAsync(phone: wrongPhone, group: group, platform: "youtube");
        }

        using var resp = await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real));
        var raw = await resp.Content.ReadAsStringAsync();

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, raw);
        var problem = Parse(raw);
        problem.GetProperty("title").GetString().Should().Be("not-eligible");
        problem.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Equal("phones-differ");
        var (wrongAfter, realAfter) = (await kit.ReloadAsync(wrong), await kit.ReloadAsync(real));
        (wrongAfter.MergedIntoId, wrongAfter.Phone).Should().Be(((Guid?)null, wrongPhone), "ret hiçbir şey yazmaz");
        realAfter.Phone.Should().Be(real.Phone);
    }

    /// <summary>
    /// İstek tekrarı (spec §10, Review Focus 4): aynı gövdenin ikinci gönderimi aynı 200 gövdesini alır, bakiye iki kez
    /// eklenmez. T zaten R'nin kopyasıysa başka <c>requestId</c>'li istek de 200 alır, kendi kimliğiyle; <c>canonicalId</c>
    /// zincirin güncel ucudur (R sonradan S'ye birleşse de). Zincir düzleşip T doğrudan S'ye yönlenince T'nin hedefi artık R
    /// değildir: tekrarı yalnız (T, R) düzeltme kaydı tanır, kayıt yokken 409 <c>already-merged-elsewhere</c>.
    /// </summary>
    [Fact]
    public async Task Ayni_istek_ikinci_kez_ayni_sonucu_doner_bakiye_iki_kez_eklenmez()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        await kit.BalanceAsync(wrong, 100m);
        await kit.BalanceAsync(real, 50m);
        var body = await kit.FixBodyAsync(wrong, real);

        var first = await RawOkAsync(await kit.PostFixAsync(wrong.Id, body));
        var second = await RawOkAsync(await kit.PostFixAsync(wrong.Id, body));

        second.Should().Be(first, "aynı istek ilk sonucu alır");
        (await BalancesAsync(kit, wrong, real)).Should().Be((0m, 150m), "bakiye bir kez eklenir");

        var retried = body with { RequestId = Guid.NewGuid() };
        var third = await OkAsync(await kit.PostFixAsync(wrong.Id, retried));
        third.GetProperty("requestId").GetGuid().Should().Be(retried.RequestId!.Value);
        third.GetProperty("canonicalId").GetString().Should().Be(Hex(real));

        var survivor = await kit.RowAsync();
        await kit.UpdateAsync(real, r => r.MergedIntoId = survivor.Id);
        (await OkAsync(await kit.PostFixAsync(wrong.Id, body))).GetProperty("canonicalId").GetString()
            .Should().Be(Hex(survivor), "canonicalId zincirin güncel ucu");

        await kit.UpdateAsync(wrong, r => r.MergedIntoId = survivor.Id);
        using (var elsewhere = await kit.PostFixAsync(wrong.Id, body))
        {
            var raw = await elsewhere.Content.ReadAsStringAsync();
            elsewhere.StatusCode.Should().Be(HttpStatusCode.Conflict, raw);
            Parse(raw).GetProperty("title").GetString().Should().Be("already-merged-elsewhere", "kayıt yokken tekrar sayılmaz");
        }
        await kit.Sales.WithDbAsync(db =>
        {
            db.CustomerUsernameFixRecords.Add(new CustomerUsernameFixRecord
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, WrongCustomerId = wrong.Id, RealCustomerId = real.Id,
                ActorCustomerId = kit.TenantId, At = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });
        (await OkAsync(await kit.PostFixAsync(wrong.Id, body))).GetProperty("canonicalId").GetString()
            .Should().Be(Hex(survivor), "(T, R) düzeltme kaydı tekrar sayılır");
        (await BalancesAsync(kit, wrong, real)).Should().Be((0m, 150m), "tekrarlar hiçbir şey taşımaz");
    }

    /// <summary>
    /// Review Focus 2 (spec §8): R'nin kendi grubu var, T'nin numarası (formun <c>formId</c>'si ya da damgalı boş) R'ninkinden
    /// yeni damgalı. Düzeltme R'nin damgasını tazeler: bilgisayar yönlendirmeyi işleyip T'nin grup birimini R'ye katsa ve R'yi
    /// kendi Id'siyle yeniden gönderse de R grubunda kalır. Kontrol: düzeltmeye girmeyen ve aynı eski damgalı bir satır aynı
    /// itişle numarasını değiştirir (itiş damga kuralıyla yazar).
    /// </summary>
    [Theory]
    [InlineData("formId")]
    [InlineData("null")]
    public async Task R_T_nin_grup_birimiyle_kendi_Idsinden_yeniden_itilince_grubunda_kalir(string wrongGroup)
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var now = DateTimeOffset.UtcNow;
        var (realStamp, wrongStamp) = (now.AddDays(-2), now.AddDays(-1));
        var realGroup = NewGroup();
        var wrongGroupId = wrongGroup == "formId" ? $"{Guid.NewGuid():N}" : null;
        var real = await kit.RowAsync(realName, group: realGroup, shape: r => r.GroupIdChangedAt = realStamp);
        var wrong = await kit.RowAsync(wrongName, NewPhone(), wrongGroupId, shape: r => r.GroupIdChangedAt = wrongStamp);
        var control = await kit.RowAsync(group: NewGroup(), shape: r => r.GroupIdChangedAt = realStamp);

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));

        var fixedReal = await kit.ReloadAsync(real);
        fixedReal.GroupId.Should().Be(realGroup);
        fixedReal.GroupIdChangedAt.Should().BeAfter(wrongStamp, "R'nin damgası T'ninkinden yeni olur");

        await PushGroupAsync(kit, real, wrongGroupId, wrongStamp);
        await PushGroupAsync(kit, control, wrongGroupId, wrongStamp);

        (await kit.ReloadAsync(real)).GroupId.Should().Be(realGroup, "R'nin kendi Id'siyle gelen itiş grubu ezmez");
        (await kit.ReloadAsync(control)).GroupId.Should().Be(wrongGroupId, "kontrol: itiş daha yeni damgalı numarayı yazar");
    }

    /// <summary>
    /// Önizlemenin otomatik sonuçları uygulamanın sonucudur (spec §7): iki yer birleştirme çekirdeğinin aynı alan seçenekleriyle
    /// (<see cref="UsernameFixFieldRules.ExcludedUnits"/> dışarıda) hesaplar. WhatsApp ve SMS'te T'nin damgası, alıcı öder'de
    /// R'ninki yeni; kara liste iki tarafın VEYA'sı.
    /// </summary>
    [Fact]
    public async Task Onizlemenin_otomatik_sonuclari_uygulamadan_sonra_R_dedir()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var now = DateTimeOffset.UtcNow;
        var (oldest, older, newer) = (now.AddDays(-3), now.AddDays(-2), now.AddDays(-1));
        var wrong = await kit.RowAsync(wrongName, NewPhone(), shape: r =>
        {
            (r.WhatsAppConsent, r.WhatsAppConsentChangedAt) = (true, newer);
            (r.SmsConsent, r.SmsConsentChangedAt) = (false, newer);
            (r.RecipientPaysActive, r.RecipientPaysChangedAt) = (true, oldest);
            (r.IsBlacklisted, r.BlacklistReason, r.BlacklistedAt, r.BlacklistChangedAt) = (true, "sebep", newer, newer);
        });
        var real = await kit.RowAsync(realName, shape: r =>
        {
            (r.WhatsAppConsent, r.WhatsAppConsentChangedAt) = (false, older);
            (r.SmsConsent, r.SmsConsentChangedAt) = (true, older);
            (r.RecipientPaysActive, r.RecipientPaysChangedAt) = (false, older);
        });
        var preview = await kit.PreviewAsync(wrong, real);
        preview.Automatic.Should().BeEquivalentTo(new[]
        {
            new UsernameFixAutomaticDto(UsernameFixAutomaticDto.WhatsAppConsent, UsernameFixAutomaticDto.Yes),
            new UsernameFixAutomaticDto(UsernameFixAutomaticDto.SmsConsent, UsernameFixAutomaticDto.No),
            new UsernameFixAutomaticDto(UsernameFixAutomaticDto.RecipientPays, UsernameFixAutomaticDto.No),
            new UsernameFixAutomaticDto(UsernameFixAutomaticDto.Blacklist, UsernameFixAutomaticDto.Yes),
        }, "ön koşul: dört birimin hepsi iki tarafta farklı");

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));

        var after = await kit.ReloadAsync(real);
        var actual = new Dictionary<string, bool>
        {
            [UsernameFixAutomaticDto.WhatsAppConsent] = after.WhatsAppConsent,
            [UsernameFixAutomaticDto.SmsConsent] = after.SmsConsent,
            [UsernameFixAutomaticDto.RecipientPays] = after.RecipientPaysActive,
            [UsernameFixAutomaticDto.Blacklist] = after.IsBlacklisted,
        };
        foreach (var item in preview.Automatic)
            actual[item.Unit].Should().Be(item.Result == UsernameFixAutomaticDto.Yes, "{0}: önizleme uygulamanın sonucudur", item.Unit);
    }

    /// <summary>
    /// Kilitli yeniden okumanın ön koşulu (spec §10 adım 3): izleyici temiz olmalı. EF kimlik çözümü izlenen bayat örneği
    /// döndürürdü ve sürüm denetimi hiç <c>stale</c> vermezdi; okuma bu yüzden atar. İzleyici temizlenince taze değer okunur.
    /// </summary>
    [Fact]
    public async Task Kilitli_yeniden_okuma_izlenen_bayat_satirla_atar_temizlenince_tazeyi_okur()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var reader = scope.ServiceProvider.GetRequiredService<UsernameFixSubjectReader>();
        var stale = await db.WpfCustomerProjections.IgnoreQueryFilters().SingleAsync(p => p.Id == wrong.Id);
        var fresh = $"ad-{Guid.NewGuid():N}";
        await kit.UpdateAsync(wrong, r => r.FullName = fresh);

        var held = () => reader.ReadAsync(kit.TenantId, wrong.Id, real.Id, hold: true, CancellationToken.None);

        await held.Should().ThrowAsync<InvalidOperationException>("izlenen bayat satırla kilitli okuma yapılmaz");
        stale.FullName.Should().NotBe(fresh, "ön koşul: izlenen örnek bayat");
        db.ChangeTracker.Clear();
        var subject = (await held()).Should().BeOfType<UsernameFixSubjectResult.Found>().Which.Subject;
        subject.Wrong.FullName.Should().Be(fresh);
    }

    /// <summary>
    /// Kopya T'nin ret kodları sorulmaz: kopya sessizce yeniden birleştirilmesin. Çağıran (önizleme ve uygulama ucu)
    /// <c>already-merged-elsewhere</c>'i önce verir; okuyucu kopya T'yle çağrılırsa atar.
    /// </summary>
    [Fact]
    public async Task Kopya_T_nin_ret_kodlari_sorulmaz()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var real = await kit.RowAsync(realName);
        var wrong = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = real.Id);

        var reasons = () => kit.ReasonsAsync(wrong, real);

        await reasons.Should().ThrowAsync<InvalidOperationException>();
    }

    // ── Shopper bağları (plan Görev 7 dilim B; spec §12) ──────────────────────

    /// <summary>
    /// T'den taşınan her bağ, ayrılmışlar dahil, R'nin düzeltmeden sonraki telefonuna karşı yeniden kanıtlanır (spec §12,
    /// B11): form satırı geçici kopya olmasa da. Kanıtlamayan bağ beklemeye düşer ve müşterisini o bağdan almış dekont
    /// müşterisiz kalır; banka satırının müşterisi insan kararıdır, R'ye geçer. Kanıtlayan bağ ve dekontu R'de kalır. T'nin
    /// telefonu R'ye geçer; kanıtlamayan iki Shopper'ın doğrulanmış telefonu başkadır (bağ, T'nin telefonu sonradan
    /// değişmiş gibi).
    /// </summary>
    [Fact]
    public async Task Tasinan_bag_R_yi_kanitlamazsa_beklemeye_duser_dekontu_kesilir()
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName);
        var otherPhone = NewPhone(phone);
        var unproven = await kit.ShopperAsync(otherPhone);
        var unprovenLink = await kit.LinkAsync(unproven, wrong.Platform, wrongName, wrong.Id);
        var unprovenReceipt = await kit.ShopperPaymentAsync(unproven, wrong.Id);
        var unprovenBank = await kit.ShopperPaymentAsync(unproven, wrong.Id, PaymentSource.Bank);
        var leftLink = await kit.LinkAsync(await kit.ShopperAsync(NewPhone(phone, otherPhone)), wrong.Platform, wrongName,
            wrong.Id, leftAt: DateTimeOffset.UtcNow.AddDays(-3));
        var proven = await kit.ShopperAsync(phone);
        var provenLink = await kit.LinkAsync(proven, wrong.Platform, wrongName, wrong.Id);
        var provenReceipt = await kit.ShopperPaymentAsync(proven, wrong.Id);

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));

        (await kit.ReloadAsync(real)).Phone.Should().Be(phone, "ön koşul: R'nin yeni telefonu T'ninki");
        (await kit.LinkTargetsAsync(unprovenLink, leftLink, provenLink)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid?> { [unprovenLink] = null, [leftLink] = null, [provenLink] = real.Id },
            "R'yi kanıtlamayan bağ, ayrılmış da olsa, beklemeye düşer; kanıtlayan R'de kalır");
        (await kit.PaymentCustomersAsync(unprovenReceipt, unprovenBank, provenReceipt)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid?> { [unprovenReceipt] = null, [unprovenBank] = real.Id, [provenReceipt] = real.Id },
            "kesilen bağın dekontu müşterisiz kalır; banka satırı ve kanıtlayan bağın dekontu R'de");
    }

    /// <summary>
    /// R'nin adıyla ya da eski yazımla bekleyen, ayrılmamış bağ R'nin düzeltmeden sonraki telefonunu kanıtlıyorsa R'ye bağlanır
    /// ve Shopper'ın bağ beklerken gönderdiği dekont türetme kuralıyla R'yi alır (spec §12, S5 kural 5); yoksa doğru adla
    /// kayıtlı Shopper beklemede kalırdı (geriye dönük eşleştirme yalnız itişteki Id'ler için koşar). Aynı Shopper'ın eski,
    /// ayrılmış bağı ve telefonu R'yi kanıtlamayan başka bir Shopper'ın aynı adlı bağı beklemede kalır, dekontu müşterisiz.
    /// </summary>
    [Theory]
    [InlineData("gercek-ad")]
    [InlineData("eski-yazim")]
    public async Task Bekleyen_dogrulanmis_shopper_R_ye_baglanir_ve_odemesi_turetilir(string pendingAs)
    {
        var kit = await CreateAsync(_factory);
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName);
        var name = pendingAs == "gercek-ad" ? realName : wrongName;
        var shopper = await kit.ShopperAsync(phone);
        var pendingLink = await kit.LinkAsync(shopper, real.Platform, name, boundTo: null);
        var oldVisit = await kit.LinkAsync(shopper, real.Platform, name, boundTo: null,
            leftAt: DateTimeOffset.UtcNow.AddDays(-3));
        var receipt = await kit.ShopperPaymentAsync(shopper, customerId: null);
        var stranger = await kit.ShopperAsync(NewPhone(phone));
        var strangerLink = await kit.LinkAsync(stranger, real.Platform, name, boundTo: null);
        var strangerReceipt = await kit.ShopperPaymentAsync(stranger, customerId: null);

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));

        (await kit.LinkTargetsAsync(pendingLink, oldVisit, strangerLink)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid?> { [pendingLink] = real.Id, [oldVisit] = null, [strangerLink] = null },
            "yalnız ayrılmamış ve R'yi kanıtlayan bekleyen bağ R'ye bağlanır");
        (await kit.PaymentCustomersAsync(receipt, strangerReceipt)).Should().BeEquivalentTo(
            new Dictionary<Guid, Guid?> { [receipt] = real.Id, [strangerReceipt] = null },
            "bağlanan Shopper'ın dekontu yeniden türetilir; bağlanmayanınki müşterisiz kalır");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private static string NewGroup() => $"g-{Guid.NewGuid():N}";

    private static JsonElement Parse(string raw) => JsonSerializer.Deserialize<JsonElement>(raw, Web);

    private static async Task<string> RawOkAsync(HttpResponseMessage resp)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            return raw;
        }
    }

    private static async Task<JsonElement> OkAsync(HttpResponseMessage resp) => Parse(await RawOkAsync(resp));

    /// <summary>T'nin ve R'nin bakiye tutarları.</summary>
    private static Task<(decimal Wrong, decimal Real)> BalancesAsync(
        UsernameFixTestKit kit, WpfCustomerProjection wrong, WpfCustomerProjection real) =>
        kit.Sales.ReadDbAsync(async db =>
        {
            var balances = await db.CustomerBalances.AsNoTracking()
                .Where(b => b.LicenseId == kit.LicenseId && (b.WpfCustomerId == wrong.Id || b.WpfCustomerId == real.Id))
                .ToDictionaryAsync(b => b.WpfCustomerId, b => b.Balance);
            return (balances.GetValueOrDefault(wrong.Id), balances.GetValueOrDefault(real.Id));
        });

    /// <summary>Satıra bağlı, telefonu (OTP ile doğrulanmış) verilen telefon olan bir uygulama bağı; bağın Id'si.</summary>
    private static async Task<Guid> ProvenLinkAsync(UsernameFixTestKit kit, WpfCustomerProjection row, string phone) =>
        await kit.LinkAsync(await kit.ShopperAsync(phone), row.Platform, row.Username, row.Id);

    /// <summary>Yayıncı bilgisayarının satırı kendi Id'siyle itmesi (format 2), yalnız grup birimi damgalı.</summary>
    private static async Task PushGroupAsync(
        UsernameFixTestKit kit, WpfCustomerProjection row, string? groupId, DateTimeOffset groupIdChangedAt)
    {
        using var resp = await kit.Sales.Client.PostAsJsonAsync($"/api/v1/licenses/{kit.LicenseId}/wpf-customers/sync", new
        {
            customers = new[]
            {
                new
                {
                    id = row.Id, platform = row.Platform, username = row.Username, groupId, groupIdChangedAt,
                    updatedAt = DateTimeOffset.UtcNow, format = 2,
                },
            },
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }
}
