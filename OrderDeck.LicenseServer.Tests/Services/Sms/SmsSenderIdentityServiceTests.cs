using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sms;

/// <summary>
/// Gönderici kimliği kaydı (spec 2026-12-25 §6.3): Netgsm hesabı başına bir satır, beyanın yapıldığı markayı taşır.
/// Kimlik yazımı hesap satırına dokunmaz: o satırın <c>UpdatedAt</c>'i eşzamanlılık jetonu, Netgsm kaydı ve gönderim
/// işi ona dayanıyor.
///
/// <para>Her servis çağrısı kendi kapsamında koşar (<see cref="CallAsync{T}"/>): panel ucundaki gibi bir istek, bir
/// DbContext. Tohumlamanın izlediği nesneler sonucu etkilemesin.</para>
/// </summary>
public sealed class SmsSenderIdentityServiceTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public SmsSenderIdentityServiceTests(ApiFactory factory) => _factory = factory;

    private async Task<T> CallAsync<T>(Func<SmsSenderIdentityService, Task<T>> call)
    {
        using var scope = _factory.Services.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<SmsSenderIdentityService>());
    }

    private static LicenseDbContext Db(IServiceScope scope)
        => scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

    private static Task<SmsOptOutSeed.SeededLicense> SeedLicenseAsync(IServiceScope scope, bool withAccount = true)
        => SmsOptOutSeed.LicenseAsync(Db(scope), scope.ServiceProvider.GetRequiredService<NetgsmAccountService>(),
            verifiedAccount: withAccount);

    private static Task<NetgsmAccount> AccountAsync(LicenseDbContext db, Guid licenseId)
        => db.NetgsmAccounts.AsNoTracking().SingleAsync(a => a.LicenseId == licenseId);

    private static SenderIdentityValues NewTacir()
        => new(SmsSenderKind.Tacir, TestTaxIds.NewMersis(), null, null, null, TestPhone.NewE164());

    private static SenderIdentityValues NewEsnafVkn()
        => new(SmsSenderKind.Esnaf, null, NewName(), TestTaxIds.NewVkn(), null, TestPhone.NewE164());

    private static string NewName() => TestTaxIds.NewLetters(5) + " " + TestTaxIds.NewLetters(7);

    private static string OtherBrand(string brand)
    {
        string other;
        do other = Random.Shared.Next(100000, 999999).ToString();
        while (other == brand);
        return other;
    }

    private static SenderIdentityView StatusOnly(string status) => new(status, null, null, null, null, null, null);

    [Fact]
    public async Task Kayit_ve_okuma_tacir()
    {
        using var scope = _factory.Services.CreateScope();
        var license = await SeedLicenseAsync(scope);
        var values = NewTacir();
        var line = SmsSenderIdentityRules.SmsLine(values);

        (await CallAsync(s => s.GetViewAsync(license.LicenseId, default))).Should().Be(StatusOnly("none"));
        (await CallAsync(s => s.ResolveLineAsync(license.LicenseId, license.BrandCode, default))).Should().BeNull();

        var expected = new SenderIdentityView("ok", "tacir", values.MersisNo, null, null, values.ContactPhoneE164, line);
        (await CallAsync(s => s.UpsertAsync(license.LicenseId, values, default))).Should().Be(expected);
        (await CallAsync(s => s.GetViewAsync(license.LicenseId, default))).Should().Be(expected);
        (await CallAsync(s => s.ResolveLineAsync(license.LicenseId, license.BrandCode, default))).Should().Be(line);
    }

    [Fact]
    public async Task Tckn_sifreli_saklanir()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);
        var license = await SeedLicenseAsync(scope);
        var tckn = TestTaxIds.NewTckn();
        var values = new SenderIdentityValues(SmsSenderKind.Esnaf, null, NewName(), null, tckn, TestPhone.NewE164());

        await CallAsync(s => s.UpsertAsync(license.LicenseId, values, default));

        var accountId = (await AccountAsync(db, license.LicenseId)).Id;
        var row = await db.SmsSenderIdentities.AsNoTracking().SingleAsync(i => i.NetgsmAccountId == accountId);
        row.TcknProtected.Should().NotBeNullOrEmpty()
            .And.NotContain(tckn, "yayıncının TCKN'si müşteri TCKN'leri gibi şifreli saklanır");
        row.Vkn.Should().BeNull();
        (await CallAsync(s => s.GetViewAsync(license.LicenseId, default))).Should().Be(new SenderIdentityView(
            "ok", "esnaf", null, values.FullName, tckn, values.ContactPhoneE164, SmsSenderIdentityRules.SmsLine(values)));
    }

    /// <summary>Anahtar kaybı: çözülemeyen TCKN'den "TCKN:" sonrası boş bir satır SMS'e girmesin. Panel yeniden beyan
    /// ister ("none"), okunabilen alanlarla doldurur.</summary>
    [Fact]
    public async Task Cozulemeyen_tckn_satir_vermez()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);
        var license = await SeedLicenseAsync(scope);
        var accountId = (await AccountAsync(db, license.LicenseId)).Id;
        var name = NewName();
        var phone = TestPhone.NewE164();
        db.SmsSenderIdentities.Add(new SmsSenderIdentity
        {
            NetgsmAccountId = accountId,
            Kind = SmsSenderKind.Esnaf,
            FullName = name,
            // Başka bir anahtar halkasıyla şifrelenmiş: sunucunun anahtarı bunu çözemez.
            TcknProtected = new EphemeralDataProtectionProvider().CreateProtector("OrderDeck.Tckn.v1")
                .Protect(TestTaxIds.NewTckn()),
            ContactPhone = phone,
            BrandCode = license.BrandCode,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        (await CallAsync(s => s.ResolveLineAsync(license.LicenseId, license.BrandCode, default))).Should().BeNull();
        (await CallAsync(s => s.GetViewAsync(license.LicenseId, default)))
            .Should().Be(new SenderIdentityView("none", "esnaf", null, name, null, phone, null));
    }

    [Fact]
    public async Task Marka_degisince_yok_sayilir()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);
        var license = await SeedLicenseAsync(scope);
        var values = NewTacir();
        await CallAsync(s => s.UpsertAsync(license.LicenseId, values, default));

        var newBrand = OtherBrand(license.BrandCode);
        var account = await db.NetgsmAccounts.SingleAsync(a => a.LicenseId == license.LicenseId);
        account.BrandCode = newBrand;
        await db.SaveChangesAsync();

        (await CallAsync(s => s.ResolveLineAsync(license.LicenseId, newBrand, default)))
            .Should().BeNull("yeni marka başka bir hizmet sağlayıcının olabilir; beyan yeniden onaylanmalı");
        (await CallAsync(s => s.GetViewAsync(license.LicenseId, default))).Should().Be(
            new SenderIdentityView("brand-changed", "tacir", values.MersisNo, null, null, values.ContactPhoneE164,
                SmsSenderIdentityRules.SmsLine(values)),
            "panel formu eski beyanla doldurur");
    }

    [Fact]
    public async Task Hesap_yoksa_null()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);
        var license = await SeedLicenseAsync(scope, withAccount: false);
        var rowsBefore = await db.SmsSenderIdentities.CountAsync();

        (await CallAsync(s => s.UpsertAsync(license.LicenseId, NewTacir(), default))).Should().BeNull();

        (await db.SmsSenderIdentities.CountAsync()).Should().Be(rowsBefore, "Netgsm hesabı yoksa kimlik kaydedilmez");
        (await CallAsync(s => s.GetViewAsync(license.LicenseId, default))).Should().Be(StatusOnly("no-account"));
    }

    [Fact]
    public async Task Hesap_satiri_degismez()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);
        var license = await SeedLicenseAsync(scope);
        var before = await AccountAsync(db, license.LicenseId);

        await CallAsync(s => s.UpsertAsync(license.LicenseId, NewTacir(), default)); // ilk kayıt: ekleme
        await CallAsync(s => s.UpsertAsync(license.LicenseId, NewEsnafVkn(), default)); // ikinci kayıt: güncelleme

        var after = await AccountAsync(db, license.LicenseId);
        after.UpdatedAt.Should().Be(before.UpdatedAt,
            "hesabın UpdatedAt'i eşzamanlılık jetonu; kimlik yazımı onu ilerletirse Netgsm kaydı ve gönderim işi düşer");
        after.Status.Should().Be(before.Status, "kimliği düzeltmek gönderimi kapatmamalı");
    }

    [Fact]
    public async Task Ikinci_kayit_ustune_yazar()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);
        var license = await SeedLicenseAsync(scope);
        await CallAsync(s => s.UpsertAsync(license.LicenseId, NewTacir(), default));
        var last = NewEsnafVkn();

        var saved = await CallAsync(s => s.UpsertAsync(license.LicenseId, last, default));

        var accountId = (await AccountAsync(db, license.LicenseId)).Id;
        var row = (await db.SmsSenderIdentities.AsNoTracking().Where(i => i.NetgsmAccountId == accountId).ToListAsync())
            .Should().ContainSingle().Subject;
        (row.Kind, row.MersisNo, row.FullName, row.Vkn, row.TcknProtected, row.ContactPhone, row.BrandCode).Should().Be(
            (SmsSenderKind.Esnaf, (string?)null, last.FullName, last.Vkn, (string?)null, last.ContactPhoneE164,
                license.BrandCode),
            "tacirden esnafa geçince MERSİS kalmaz");
        saved.Should().Be(new SenderIdentityView(
            "ok", "esnaf", null, last.FullName, last.Vkn, last.ContactPhoneE164, SmsSenderIdentityRules.SmsLine(last)));
    }

    /// <summary>Kampanya testleri kimliği bu yardımcıyla tohumluyor; satırı servisin okuduğu biçimde yazmalı.</summary>
    [Fact]
    public async Task Tohum_satiri_servisle_okunur()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);
        var license = await SeedLicenseAsync(scope);
        var accountId = (await AccountAsync(db, license.LicenseId)).Id;

        var values = await SmsSenderIdentitySeed.AddAsync(db, accountId, license.BrandCode);

        (await CallAsync(s => s.ResolveLineAsync(license.LicenseId, license.BrandCode, default)))
            .Should().Be(SmsSenderIdentityRules.SmsLine(values));
    }
}
