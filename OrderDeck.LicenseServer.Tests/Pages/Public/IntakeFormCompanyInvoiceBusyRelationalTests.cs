using System.Net;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Pages.Public;
using OrderDeck.LicenseServer.Services.IntakeForm;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Pages.Public;

/// <summary>
/// Şirket adına fatura ile yazım düzeltmesinin anahtar kilidi (W7A; spec 2026-12-22 §9 #7) gerçek SQL Server'da, anahtar
/// açık. Form alınışı kullanıcı adının anahtar kilidini (<see cref="SalesCommandLock.UsernameKeyResource"/>) süresinde
/// alamazsa (<see cref="SalesCommandRejection"/>) hiçbir şey yazılmaz, sayfa girdiyle yeniden çizilir, ileti gönder
/// düğmesinin üstündeki satırda (<c>#formErr</c>). Kurumsal gönderim Kurumsal seçili ve girilen fatura değerleriyle geri
/// gelir, kilit bırakılınca aynı gönderim fatura bloğuyla kaydedilir; Bireysel gönderimde Kurumsal taraftan postalanan
/// değerler geri basılmaz.
/// <para>Tetik <c>UsernameFixKeyLockRelationalTests</c>'in meşgul yoluyla aynı: rakip kilit testin kendi işleminde, üretimdeki
/// yardımcıyla özel kipte, gönderimin bekleme sınırından (<see cref="SalesCommandLock.DefaultTimeout"/>) uzun tutulur;
/// isteğin kilitte beklediği SQL Server'dan okunur (<see cref="AppLockWaiterProbe"/>; sabit süre yok). Testcontainers
/// kullandığı için canlı yayın sırasında ÇALIŞTIRILMAZ. Kimlikler ve metinler üretilir, telefonlar <see cref="TestPhone"/>'dan,
/// vergi no <see cref="TestVkn"/>'den.</para>
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class IntakeFormCompanyInvoiceBusyRelationalTests : IAsyncLifetime
{
    /// <summary>Form sayfasının iletisi: kayıt şu an alınamadı (bağlayıcı metin, W7A).</summary>
    private const string BusyMessage = "Kaydınız şu an alınamadı, birkaç saniye sonra tekrar gönderin.";

    private const string Instagram = "instagram";
    private const string Title = "Örnek Tekstil Ltd. Şti.";
    private const string TaxOffice = "Kozyatağı";
    private const string InvoiceAddress = "Fatura Sk. No:3";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private readonly SqlServerContainerFixture _sql;
    private string _cs = null!;
    private KeyOnFactory _factory = null!;

    public IntakeFormCompanyInvoiceBusyRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _cs = await _sql.CreateDatabaseAsync();
        _factory = new KeyOnFactory(_cs);
        _factory.Services.GetRequiredService<IOptionsMonitor<IntakeFormOptions>>().CurrentValue.CompanyInvoiceEnabled
            .Should().BeTrue("Kurumsal gönderim yalnız anahtar açıkken kabul edilir");
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary><see cref="RelationalApiFactory"/>, şirket adına fatura anahtarı açık (<see cref="CompanyInvoiceFactory"/>'nin
    /// ayarı).</summary>
    private sealed class KeyOnFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [IntakeFormOptions.CompanyInvoiceEnabledKey] = "true" };
    }

    /// <summary>
    /// Aynı yazımda bir düzeltme sürüyor, gönderim Kurumsal ve ayrı fatura adresli. Sayfa 500 vermez: 200 ile yeniden
    /// çizilir, ileti <c>#formErr</c>'de; Kurumsal seçili, fatura değerlerinin hepsi girildiği gibi. Hiçbir şey yazılmaz.
    /// Kontrol: kilit bırakılınca aynı gönderim fatura bloğuyla kaydedilir (yazılmayışın sebebi kilitti).
    /// </summary>
    [Fact]
    public async Task Kurumsal_gonderimde_anahtar_kilidi_dolunca_hicbir_sey_yazilmaz_secim_ve_fatura_degerleri_korunur()
    {
        var (slug, licenseId, tenantId) = await SeedAsync();
        var handle = NewHandle();
        var vkn = TestVkn.NewValid();
        using var client = NewClient();
        var fields = await FormFieldsAsync(client, slug, handle);
        fields.AddRange(Pairs(
            ("Input.InvoiceKind", IntakeFormModel.InvoiceKindCompany),
            ("Input.InvoiceTaxNumber", vkn),
            ("Input.InvoiceTaxOffice", TaxOffice),
            ("Input.InvoiceTitle", Title),
            ("Input.InvoiceEInvoiceDeclared", "true"), ("Input.InvoiceEInvoiceDeclared", "false"),
            ("Input.InvoiceAddressSameAsShipping", "false"),
            ("Input.InvoiceCity", "Ankara"),
            ("Input.InvoiceDistrict", "Çankaya"),
            ("Input.InvoiceAddress", InvoiceAddress)));

        var page = await SubmitWhileKeyHeldAsync(client, slug, licenseId, handle, fields);

        page.GetElementById("formErr")!.TextContent.Trim().Should().Be(BusyMessage);
        Input(page, "kindCompany").IsChecked.Should().BeTrue("Kurumsal seçili geri gelir");
        Input(page, "kindPersonal").IsChecked.Should().BeFalse();
        Input(page, "Input_InvoiceTaxNumber").Value.Should().Be(vkn, "girilen fatura değerleri korunur");
        Input(page, "Input_InvoiceTaxOffice").Value.Should().Be(TaxOffice);
        Input(page, "Input_InvoiceTitle").Value.Should().Be(Title);
        Input(page, "Input_InvoiceEInvoiceDeclared").IsChecked.Should().BeTrue();
        Input(page, "Input_InvoiceAddressSameAsShipping").IsChecked.Should().BeFalse();
        Select(page, "invCitySel").Value.Should().Be("Ankara");
        Select(page, "invDistrictSel").Value.Should().Be("Çankaya");
        TextArea(page, "Input_InvoiceAddress").Value.Should().Be(InvoiceAddress);
        Input(page, "Input_InstagramUsername").Value.Should().Be(handle, "öbür girdi de korunur");
        (await SubmissionsAsync(tenantId)).Should().BeEmpty("hiçbir şey yazılmaz");

        using (var again = await client.PostAsync(SubmitPath(slug), new FormUrlEncodedContent(fields)))
            again.StatusCode.Should().Be(HttpStatusCode.Redirect, "kilit bırakılınca aynı gönderim kaydedilir");
        var row = (await SubmissionsAsync(tenantId)).Should().ContainSingle().Subject;
        row.InstagramUsername.Should().Be(handle);
        row.InvoiceTitle.Should().Be(Title);
        row.InvoiceTaxOffice.Should().Be(TaxOffice);
        _factory.Services.GetRequiredService<TcknProtector>().Unprotect(row.InvoiceTaxNumberProtected).Should().Be(vkn);
        row.InvoiceEInvoiceDeclared.Should().BeTrue();
        row.InvoiceAddressSameAsShipping.Should().BeFalse();
        row.InvoiceCity.Should().Be("Ankara");
        row.InvoiceDistrict.Should().Be("Çankaya");
        row.InvoiceAddress.Should().Be(InvoiceAddress);
    }

    /// <summary>
    /// Aynı yol, Bireysel seçiliyken Kurumsal taraftan da değer postalanmış (JS kapalı ya da elle istek). Sayfa iletiyle
    /// yeniden çizilir; Bireysel seçili, Kurumsal tarafı varsayılanında: değerler geri basılmaz, "kargo adresiyle aynı"
    /// işaretli. Hiçbir şey yazılmaz.
    /// </summary>
    [Fact]
    public async Task Bireysel_gonderimde_anahtar_kilidi_dolunca_kurumsal_taraftan_gelen_degerler_geri_basilmaz()
    {
        var (slug, licenseId, tenantId) = await SeedAsync();
        var handle = NewHandle();
        using var client = NewClient();
        var fields = await FormFieldsAsync(client, slug, handle);
        fields.AddRange(Pairs(
            ("Input.InvoiceKind", IntakeFormModel.InvoiceKindPersonal),
            ("Input.InvoiceTaxNumber", TestVkn.NewValid()),
            ("Input.InvoiceTaxOffice", TaxOffice),
            ("Input.InvoiceTitle", Title),
            ("Input.InvoiceEInvoiceDeclared", "true"), ("Input.InvoiceEInvoiceDeclared", "false"),
            ("Input.InvoiceAddressSameAsShipping", "false"),
            ("Input.InvoiceCity", "Ankara"),
            ("Input.InvoiceDistrict", "Çankaya"),
            ("Input.InvoiceAddress", InvoiceAddress)));

        var page = await SubmitWhileKeyHeldAsync(client, slug, licenseId, handle, fields);

        page.GetElementById("formErr")!.TextContent.Trim().Should().Be(BusyMessage);
        Input(page, "kindPersonal").IsChecked.Should().BeTrue("Bireysel seçili geri gelir");
        Input(page, "kindCompany").IsChecked.Should().BeFalse();
        foreach (var id in new[] { "Input_InvoiceTaxNumber", "Input_InvoiceTaxOffice", "Input_InvoiceTitle" })
            Input(page, id).Value.Should().BeEmpty($"{id}: Bireysel'de Kurumsal taraftan gelen değer geri basılmaz");
        Input(page, "Input_InvoiceEInvoiceDeclared").IsChecked.Should().BeFalse();
        Input(page, "Input_InvoiceAddressSameAsShipping").IsChecked.Should().BeTrue("varsayılanına döner");
        Select(page, "invCitySel").Value.Should().BeNullOrEmpty();
        Select(page, "invDistrictSel").Value.Should().BeNullOrEmpty();
        TextArea(page, "Input_InvoiceAddress").Value.Should().BeEmpty();
        Input(page, "Input_InstagramUsername").Value.Should().Be(handle, "öbür girdi korunur");
        (await SubmissionsAsync(tenantId)).Should().BeEmpty("hiçbir şey yazılmaz");
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private static string SubmitPath(string slug) => $"/r/{slug}?handler=Submit";

    /// <summary>Üretilmiş bir Instagram kullanıcı adı (örnek yazım + sonek).</summary>
    private static string NewHandle() => $"ornekhesap{Guid.NewGuid():N}"[..20];

    private HttpClient NewClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = true,
    });

    /// <summary>Etkin lisanslı bir kiracı ve açık formu: formun adresindeki ad, lisans ve kiracı.</summary>
    private async Task<(string Slug, Guid LicenseId, Guid TenantId)> SeedAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var tenant = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"cb-{Guid.NewGuid():N}@example.test",
            Name = "Cb",
            PasswordHash = $"h-{Guid.NewGuid():N}",
            CreatedAt = now,
            EmailConfirmedAt = now,
        };
        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = $"LDK-CB-{Guid.NewGuid():N}",
            CustomerId = tenant.Id,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = now,
            ExpiresAt = now.AddDays(30),
        };
        var slug = $"cb-{Guid.NewGuid():N}"[..10];
        db.Customers.Add(tenant);
        db.Licenses.Add(license);
        db.IntakeFormConfigs.Add(new IntakeFormConfig
        {
            Id = Guid.NewGuid(), CustomerId = tenant.Id, Slug = slug, WhatsAppPhone = TestPhone.NewE164(),
            IsActive = true, CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return (slug, license.Id, tenant.Id);
    }

    /// <summary>
    /// Formu açar (sahtecilik jetonu sayfadan) ve geçerli bir Bireysel gönderimin alanlarını kurar: Instagram kullanıcı adı,
    /// aydınlatma onayı ve sürümü; ad, adres, e-posta ve telefon üretilir. Liste, sözlük değil: işaretli kutu aynı ada iki
    /// değer gönderir ("true" + tag helper'ın gizli "false"u; bağlayıcı ilkini alır).
    /// </summary>
    private static async Task<List<KeyValuePair<string, string>>> FormFieldsAsync(
        HttpClient client, string slug, string instagram)
    {
        using var form = await client.GetAsync($"/r/{slug}");
        form.StatusCode.Should().Be(HttpStatusCode.OK, "form açılır");
        var html = await form.Content.ReadAsStringAsync();
        return Pairs(
            ("__RequestVerificationToken", AdminLoginHelper.ExtractAntiForgeryToken(html)),
            ("Slug", slug),
            ("Input.KvkkAcknowledged", "true"), ("Input.KvkkAcknowledged", "false"),
            ("Input.KvkkTextVersion", KvkkNotice.TextVersion),
            ("Input.InstagramUsername", instagram),
            ("Input.FullName", $"ad {Guid.NewGuid():N}"[..15]),
            ("Input.Email", $"m-{Guid.NewGuid():N}@example.com"),
            ("Input.Address", $"adres {Guid.NewGuid():N}"),
            ("Input.City", "İstanbul"),
            ("Input.District", "Kadıköy"),
            ("Input.Phone", TestPhone.NewNational()));
    }

    private static List<KeyValuePair<string, string>> Pairs(params (string Key, string Value)[] pairs)
        => pairs.Select(p => new KeyValuePair<string, string>(p.Key, p.Value)).ToList();

    /// <summary>
    /// Gönderimi, testin kendi işleminde kullanıcı adının anahtar kilidi özel kipte tutulurken yapar (sürmekte olan bir yazım
    /// düzeltmesi gibi): istek kilitte bekler (SQL Server'dan okunur), bekleme sınırı dolunca sayfa yeniden çizilir. Yanıt 200
    /// olmalı; çizilen sayfa döner. Kilit sonra bırakılır.
    /// </summary>
    private async Task<IDocument> SubmitWhileKeyHeldAsync(
        HttpClient client, string slug, Guid licenseId, string handle, List<KeyValuePair<string, string>> fields)
    {
        HttpResponseMessage resp;
        await using (await LockHolder.KeyAsync(
                         _cs, licenseId, Instagram, WpfCustomerProjection.IdentityKeyOf(handle), SalesCommandLock.ExclusiveMode))
        {
            var post = client.PostAsync(SubmitPath(slug), new FormUrlEncodedContent(fields));
            (await WaitsOnLockAsync(post)).Should().BeTrue("alınış yazımın anahtar kilidinde bekler");
            resp = await post.WaitAsync(WaitLimit);
        }

        string raw;
        using (resp)
        {
            raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, "sayfa yeniden çizilir, 500 değil");
        }
        return await BrowsingContext.New(AngleSharp.Configuration.Default).OpenAsync(r => r.Content(raw));
    }

    /// <summary>Kiracının kaydedilmiş form gönderimleri.</summary>
    private async Task<List<IntakeFormSubmission>> SubmissionsAsync(Guid tenantId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.IntakeFormSubmissions.AsNoTracking()
            .Where(s => s.Config.CustomerId == tenantId)
            .ToListAsync();
    }

    /// <summary>
    /// İsteğin bir uygulama kilidinde beklediğini SQL Server'dan okur (<see cref="AppLockWaiterProbe"/>); istek beklemeden
    /// biterse false. Sabit süre varsayılmaz.
    /// </summary>
    private async Task<bool> WaitsOnLockAsync(Task request)
    {
        using var stop = new CancellationTokenSource();
        var probe = AppLockWaiterProbe.WaitForWaiterAsync(_cs, WaitLimit, stop.Token);
        if (await Task.WhenAny(probe, request) == probe) return await probe;
        stop.Cancel();
        try
        {
            await probe;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SqlException)
        {
            // Yoklama durduruldu; sonuç zaten belli.
        }
        return false;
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

    /// <summary>
    /// Testin kendi işleminde tuttuğu yazımın anahtar kilidi (sürmekte olan bir düzeltme gibi), üretimdeki yardımcıyla. Çıkış
    /// işlemi geri alır, kilit bırakılır.
    /// </summary>
    private sealed class LockHolder : IAsyncDisposable
    {
        private readonly LicenseDbContext _db;
        private readonly IDbContextTransaction _transaction;

        private LockHolder(LicenseDbContext db, IDbContextTransaction transaction)
        {
            _db = db;
            _transaction = transaction;
        }

        public static async Task<LockHolder> KeyAsync(
            string connectionString, Guid licenseId, string platform, string identityKey, string mode)
        {
            var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connectionString).Options);
            var holder = new LockHolder(db, await db.Database.BeginTransactionAsync());
            try
            {
                await SalesCommandLock.AcquireAsync(db, SalesCommandLock.UsernameKeyResource(licenseId, platform, identityKey),
                    SalesCommandLock.DefaultTimeout, CancellationToken.None, mode);
                return holder;
            }
            catch
            {
                await holder.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _transaction.RollbackAsync();
            await _transaction.DisposeAsync();
            await _db.DisposeAsync();
        }
    }
}
