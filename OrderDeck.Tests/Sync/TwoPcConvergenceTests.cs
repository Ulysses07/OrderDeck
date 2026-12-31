using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.Services.IntakeForm;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Chat;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Sync;

/// <summary>
/// İki bilgisayar, tek (sahte) sunucu: Bölüm C protokolünün uçtan uca yakınsaması (C11, inceleme M2).
/// Her bilgisayar gerçek yığınını koşturur — kendi SQLite'ı, gerçek
/// <see cref="WpfCustomerProjectionSyncService"/> + <see cref="CustomerChangesPullService"/> +
/// <see cref="CustomerSyncRepository"/> (+ taze bilgisayar senaryosunda <see cref="IntakeFormSyncService"/>);
/// sunucu <see cref="FakeCustomerServer"/> (sunucu kurallarının bağımsız kopyası). Bir tur = akış
/// servisinin bir turu (bakım → gönderim → akış → gerekirse yankı gönderimi); her turdan sonra sahte
/// sunucunun işleyemediği istek olmadığı doğrulanır (istemci gönderim hatasını yalnız günlüğe yazar).
/// Form yolu çoğu senaryoda <see cref="CustomerRepository.UpsertPersonFromIntake"/>'i doğrudan damgalı
/// kipte çağırır; oynatma işareti ve akış beklemesi yalnız taze bilgisayar senaryosunda gerçek servisle.
/// </summary>
public sealed class TwoPcConvergenceTests
{
    private sealed class License(string key) : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey => key;
    }

    private sealed class Clock : IClock
    {
        public long UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    /// <summary>Yerel satırın sınanan kolonları (ham — GetById yönlendirmeyi izler).</summary>
    private sealed class LocalRow
    {
        public string Id { get; set; } = "";
        public string? Notes { get; set; }
        public string? Phone { get; set; }
        public long? PhoneChangedAt { get; set; }
        public string? DisplayName { get; set; }
        public string? FullName { get; set; }
        public string? Address { get; set; }
        public string? GroupId { get; set; }
        public string? Tckn { get; set; }
    }

    /// <summary>Etiketin sınanan kolonları (ham).</summary>
    private sealed record LabelSnapshot
    {
        public string Id { get; init; } = "";
        public string CustomerId { get; init; } = "";
        public string Username { get; init; } = "";
        public string? DisplayName { get; init; }
        public string MessageText { get; init; } = "";
        public string? Code { get; init; }
        public double Price { get; init; }
        public long Revision { get; init; }
        public long? SyncedAt { get; init; }
        public long? StockSyncedAt { get; init; }
    }

    /// <summary>Bir bilgisayarın gerçek yığını: kendi SQLite'ı, gerçek gönderim, akış ve form servisleri.</summary>
    private sealed class Pc : IDisposable
    {
        private readonly FakeCustomerServer _server;
        private readonly WpfCustomerProjectionSyncService _push;

        public InMemorySqlite Db { get; } = new();
        public CustomerRepository Customers { get; }
        public CustomerService CustomerService { get; }
        public LabelService Labels { get; }
        public CustomerChangesPullService Pull { get; }
        public IntakeFormSyncService Forms { get; }
        public SyncStatusTracker Tracker { get; } = new();

        public Pc(FakeCustomerServer server)
        {
            _server = server;
            new MigrationRunner(Db).Run();
            var clock = new Clock();
            new SessionRepository(Db).Insert(new StreamSession("s1", null, 1, null, new[] { "tiktok" }, null));
            Customers = new CustomerRepository(Db);
            var labelRepo = new LabelRepository(Db);
            CustomerService = new CustomerService(Customers, new SessionRepository(Db), labelRepo, clock);
            Labels = new LabelService(labelRepo, CustomerService, Db, clock);
            var sync = new CustomerSyncRepository(Db, new CustomerBusySet());
            var cursors = new SyncCursorRepository(Db);
            var api = new LicenseApiClient(
                new HttpClient(server, disposeHandler: false) { BaseAddress = new Uri("https://test.local") },
                new LicenseTokenStore());
            var license = new License(server.Lisans);
            _push = new WpfCustomerProjectionSyncService(api, sync, cursors, license, clock,
                NullLogger<WpfCustomerProjectionSyncService>.Instance);
            Pull = new CustomerChangesPullService(api, Customers, sync, cursors, _push, license, clock,
                Tracker, NullLogger<CustomerChangesPullService>.Instance);
            Forms = new IntakeFormSyncService(api, Customers, cursors, license, clock,
                NullLogger<IntakeFormSyncService>.Instance, Tracker);
        }

        /// <summary>Akış servisinin bir turu; küçük veride her tur boş sayfaya kadar yetişir.</summary>
        public async Task TourAsync()
        {
            (await Pull.PullOnceAsync(CancellationToken.None)).Should().Be(CustomerPullOutcome.CaughtUp);
            _server.Faults.Should().BeEmpty("sahte sunucu her isteği işleyebilmeli");
            Tracker.IsInitialCatchUpDoneFor(_server.Lisans).Should().BeTrue();
        }

        /// <summary>Yalnız gönderim (akış yok): yanıttaki yönlendirmeler tek yerel taşıma yolu.</summary>
        public async Task PushAsync()
        {
            await _push.SyncOnceAsync(CancellationToken.None);
            _server.Faults.Should().BeEmpty("sahte sunucu her isteği işleyebilmeli");
        }

        /// <summary>Form senkronunun bir turu (gerçek servis; işlenen form sayısı).</summary>
        public async Task<int> FormsAsync()
        {
            var processed = await Forms.SyncOnceAsync(CancellationToken.None);
            _server.Faults.Should().BeEmpty("sahte sunucu her isteği işleyebilmeli");
            return processed;
        }

        public string Chat(string username) => CustomerService.GetOrCreate("tiktok", username, username, null).Id;

        public Label Sell(string username) => Labels.Add("s1",
            new ChatMessage(Guid.NewGuid().ToString("N"), "tiktok", null, username, username, null, "A1", 1, Array.Empty<string>()),
            10m, null);

        /// <summary>Kimlik anahtarı aynı olan bütün yerel satırlar.</summary>
        public List<LocalRow> Identity(string username)
        {
            using var c = Db.Open();
            return c.Query<LocalRow>(
                @"SELECT Id, Notes, Phone, PhoneChangedAt, DisplayName, FullName, Address, GroupId, Tckn
                  FROM Customer WHERE IdentityKey = @key",
                new { key = CustomerIdentity.KeyOrNull(username) }).ToList();
        }

        /// <summary>Eski sürümden kalma, göç öncesi (damgasız) tiktok satırı — eski <c>since</c> ingest'inin
        /// geçici Id'yle açtığı satır (beyan adı takma ada, telefon ve adres düz yazılmıştı) ya da eski
        /// ingest'in harf duyarlı eşlemesinin bıraktığı harf kopyası.</summary>
        public void LegacyRow(Guid id, string username, string? displayName = null, string? phone = null,
            string? address = null, string? notes = null, string? fullName = null, string? groupId = null)
        {
            using var scope = SyncApplyScope.Begin(Db);
            scope.Execute(@"INSERT INTO Customer (Id, Platform, Username, IdentityKey, DisplayName, FirstSeenAt, LastSeenAt,
                                                  Phone, Address, Notes, FullName, GroupId)
                            VALUES (@id, 'tiktok', @username, @key, @displayName, 1, 1, @phone, @address, @notes, @fullName, @groupId)",
                new
                {
                    id = id.ToString("N"), username, key = CustomerIdentity.KeyOrNull(username), displayName,
                    phone, address, notes, fullName, groupId,
                });
            scope.Commit();
        }

        /// <summary>Eski sürümden kalma, damgasız bir gruba bağlı satır (C2 kalite incelemesi senaryosu).</summary>
        public void LegacyGroupedRow(string platform, string username, string groupId)
        {
            using var scope = SyncApplyScope.Begin(Db);
            scope.Execute(@"INSERT INTO Customer (Id, Platform, Username, IdentityKey, DisplayName, FirstSeenAt, LastSeenAt, GroupId)
                            VALUES (@id, @platform, @username, @key, @username, 1, 1, @groupId)",
                new { id = Guid.NewGuid().ToString("N"), platform, username, key = CustomerIdentity.KeyOrNull(username), groupId });
            scope.Commit();
        }

        /// <summary>Aynı formu (aynı form Id'si ve SubmittedAt) bu bilgisayarda damgalı kipte uygular —
        /// form senkronunun çağırdığı gerçek imza (form Id'si ve gönderim anı zorunlu).</summary>
        public void Form(Guid formId, long submittedAtMs, params (string Platform, string Username)[] identities)
            => FormWithInvoice(formId, submittedAtMs, invoice: null, identities);

        /// <summary><see cref="Form"/>, şirket adına fatura bloğuyla (Kurumsal form; null = Bireysel): blok formdaki her
        /// kimlik satırına formun damgasıyla bütün yazılır (plan 2026-12-23 Görev 7).</summary>
        public void FormWithInvoice(Guid formId, long submittedAtMs, InvoiceBlock? invoice,
            params (string Platform, string Username)[] identities)
            => Customers.UpsertPersonFromIntake(
                identities.Select(i => (i.Platform, i.Username, (string?)null)).ToArray(),
                "Örnek Müşteri", "Örnek Sk. No 1", phone: null, email: null, tckn: null,
                whatsAppConsent: false, smsConsent: false, nowUnix: submittedAtMs / 1000,
                formId: formId, submittedAtMs: submittedAtMs, invoice: invoice);

        /// <summary>"Şirket faturasını kaldır"ın bıraktığı hâl, düz SQL'le: kimliklerin satırlarında bloğun sekiz kolonu
        /// NULL ve açık, daha yeni damga. Açık damgayı göç 056'nın damga tetikleyicisi ezmez; SyncSeq ilerler, satırlar
        /// gönderilir.</summary>
        public void RemoveInvoice(long removedAtMs, params (string Platform, string Username)[] identities)
        {
            using var c = Db.Open();
            foreach (var (platform, username) in identities)
                c.Execute(@"UPDATE Customer SET InvoiceTitle = NULL, InvoiceTaxNumber = NULL, InvoiceTaxOffice = NULL,
                                InvoiceEInvoiceDeclared = NULL, InvoiceAddressSameAsShipping = NULL,
                                InvoiceCity = NULL, InvoiceDistrict = NULL, InvoiceAddress = NULL,
                                InvoiceChangedAt = @removedAtMs
                            WHERE Platform = @platform AND IdentityKey = @key",
                    new { removedAtMs, platform, key = CustomerIdentity.KeyOrNull(username) });
        }

        /// <summary>"Şirket faturasını kaldır"ın üretim yolu: kartın çağırdığı depo yöntemi
        /// (<see cref="CustomerRepository.TryClearInvoiceForPerson"/>), beklenen küme kartın okumasıyla (kişinin silinmemiş
        /// üyelerinin Id ve blok damgası, <see cref="CustomerRepository.GetPaymentPersonForCard"/>). Dönen: yazıldı mı.</summary>
        public bool ClearInvoiceForPerson(string platform, string username, long nowMs)
        {
            var id = RowOf(platform, username).Id;
            var (person, members) = Customers.GetPaymentPersonForCard(id);
            var purged = person.Members.Where(m => m.Purged).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            var expected = members.Where(m => !purged.Contains(m.Id)).Select(m => (m.Id, m.InvoiceChangedAt)).ToList();
            return Customers.TryClearInvoiceForPerson(id, expected, nowMs);
        }

        /// <summary>Kimliğin yerel satırı (bloğu ve damgasıyla).</summary>
        public Customer RowOf(string platform, string username) => Customers.FindByPlatformAndUsername(platform, username)!;

        /// <summary>Kartın kuralıyla kişinin fatura bloğu: kişinin silinmemiş üyelerinden
        /// <see cref="InvoiceBlockRule.PickForPerson"/> (null: blok yok ya da kaldırılmış).</summary>
        public InvoiceBlock? PersonInvoice(string platform, string username)
        {
            var (person, members) = Customers.GetPaymentPersonForCard(RowOf(platform, username).Id);
            var purged = person.Members.Where(m => m.Purged).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            return InvoiceBlockRule.PickForPerson(members.Where(m => !purged.Contains(m.Id))
                .Select(m => new InvoiceBlockCandidate(m.Id, m.GroupId, m.Invoice, m.InvoiceChangedAt)));
        }

        public string? GroupOf(string platform, string username)
        {
            using var c = Db.Open();
            return c.ExecuteScalar<string?>(
                "SELECT GroupId FROM Customer WHERE Platform = @platform AND IdentityKey = @key",
                new { platform, key = CustomerIdentity.KeyOrNull(username) });
        }

        public string? LabelOwner(string labelId)
        {
            using var c = Db.Open();
            return c.ExecuteScalar<string?>("SELECT CustomerId FROM Label WHERE Id = @labelId", new { labelId });
        }

        /// <summary>Etiketin sınanan kolonları (ham).</summary>
        public LabelSnapshot LabelRow(string labelId)
        {
            using var c = Db.Open();
            return c.QuerySingle<LabelSnapshot>(
                @"SELECT Id, CustomerId, Username, DisplayName, MessageText, Code, Price, Revision, SyncedAt, StockSyncedAt
                  FROM Label WHERE Id = @labelId", new { labelId });
        }

        /// <summary>Başka bilgisayarın etiketinin satış akışından inmiş kopyası: devredilmiş uzak oturumda
        /// (<c>Origin = 'remote'</c>, <c>Authority = 'server'</c>), onaylı, kilit altında (akışın eklemesi gibi).</summary>
        public void RemoteLabelCopy(Label label, string customerId)
        {
            var sessionId = Guid.NewGuid().ToString("N");
            using var scope = SyncApplyScope.Begin(Db);
            scope.Execute(
                @"INSERT INTO StreamSession (Id, Title, StartedAt, EndedAt, Platforms, SyncedAt, Origin, Authority,
                                             OwnerMachineName, ReleasedAt)
                  VALUES (@sessionId, 'Uzak yayın', 1, 2, '[""tiktok""]', 3, 'remote', 'server', 'PC-A', 2)",
                new { sessionId });
            scope.Execute(
                @"INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, DisplayName, MessageText, Code, Price,
                                     AddedAt, SyncedAt, StockSyncedAt, ServerVersion)
                  VALUES (@Id, @sessionId, @customerId, @Platform, @Username, @DisplayName, @MessageText, @Code, @price,
                          @AddedAt, 3, 3, 1)",
                new
                {
                    label.Id, sessionId, customerId, label.Platform, label.Username, label.DisplayName,
                    label.MessageText, label.Code, price = (double)label.Price, label.AddedAt,
                });
            scope.Commit();
        }

        public void ScrubOrderText(bool on)
        {
            using var c = Db.Open();
            c.Execute("UPDATE SalesSyncState SET ScrubOrderText = @v WHERE Id = 1", new { v = on ? 1 : 0 });
        }

        public void Dispose() => Db.Dispose();
    }

    private static FakeCustomerServer Server(string order)
        => new() { Order = Enum.Parse<FakeCustomerServer.CommitOrder>(order) };

    [Theory]
    [InlineData(nameof(FakeCustomerServer.CommitOrder.ModifiedFirst))]
    [InlineData(nameof(FakeCustomerServer.CommitOrder.InsertedFirst))]
    [InlineData(nameof(FakeCustomerServer.CommitOrder.Reversed))]
    public async Task Iki_bilgisayar_ayni_kisiyi_ayri_acar_tek_asil_kayitta_bulusur_birimler_bagimsiz(string order)
    {
        using var server = Server(order);
        using var a = new Pc(server);
        using var b = new Pc(server);
        var idA = a.Chat("ornek_kisi");
        var idB = b.Chat("Ornek_Kisi");
        var labelB = b.Sell("Ornek_Kisi");

        await a.TourAsync();
        await b.TourAsync();             // B'nin satırı kopya olur; asıl kayıt akışla iner, sahip taşınır
        await a.TourAsync();

        a.Identity("ornek_kisi").Should().ContainSingle().Which.Id.Should().Be(idA);
        b.Identity("ornek_kisi").Should().ContainSingle().Which.Id.Should().Be(idA, "B yerelde asıl kaydın Id'sine geçti");
        b.LabelOwner(labelB.Id).Should().Be(idA);
        server.Get(Guid.Parse(idB)).MergedIntoId.Should().Be(Guid.Parse(idA), "sunucuda B'nin Id'si kopya (S6)");
        b.Customers.ResolveId(idB).Should().Be(idA, "uçuştaki eski Id yazımları asıl kayda iner (U12)");

        var phone = TestPhone.NewE164();
        a.Customers.UpdateNotes(idA, "A notu");
        b.Customers.UpdatePhone(idA, phone);
        await a.TourAsync();
        await b.TourAsync();
        await a.TourAsync();

        foreach (var pc in new[] { a, b })
        {
            var row = pc.Identity("ornek_kisi").Single();
            row.Notes.Should().Be("A notu");
            row.Phone.Should().Be(phone, "farklı birimler iki bilgisayarda da kalır");
        }
        var canonical = server.CanonicalOf("tiktok", "ornek_kisi")!;
        canonical.Notes.Should().Be("A notu");
        canonical.Phone.Should().Be(phone);
    }

    /// <summary>
    /// I-1(a): eski (harf duyarlı) ingest'in bıraktığı YEREL harf kopyaları — PR-3'ün sahadaki ilk
    /// turunda her bilgisayarda. İlk gönderim ikisini de götürür; sunucu ikinciyi kopya yapıp yanıtta
    /// yönlendirir. Yerel birleşmenin karar veren yolu bu yanıt: yalnız gönderim koşulur (akış yok).
    /// </summary>
    [Fact]
    public async Task Yerel_harf_kopyalari_gonderim_yanitindaki_yonlendirmeyle_tek_satira_iner()
    {
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        a.LegacyRow(first, "ornek_kisi", "ornek_kisi", notes: "birinci");
        a.LegacyRow(second, "Ornek_Kisi", "Ornek_Kisi", phone: TestPhone.NewE164());
        var label = a.Sell("Ornek_Kisi");
        label.CustomerId.Should().Be(second.ToString("N"), "ön koşul: yorum ikinci (harf farklı) satıra yazıldı");

        await a.PushAsync();

        server.RedirectsReturned.Should().Be(1);
        a.Identity("ornek_kisi").Should().ContainSingle().Which.Id.Should().Be(first.ToString("N"),
            "gönderim yanıtındaki yönlendirme kopyayı yerelde asıl kayda taşıdı");
        a.LabelOwner(label.Id).Should().Be(first.ToString("N"));

        await a.TourAsync();

        var canonical = server.CanonicalOf("tiktok", "ornek_kisi")!;
        canonical.Id.Should().Be(first);
        var local = a.Identity("ornek_kisi").Should().ContainSingle().Subject;
        local.Notes.Should().Be(canonical.Notes).And.Be("birinci");
        local.Phone.Should().NotBeNull().And.Be(canonical.Phone, "kopyanın telefonu sunucuda asıl kayda birleşti, akışla indi");
        local.DisplayName.Should().Be(canonical.DisplayName);
    }

    /// <summary>
    /// I-1(b): yerel harf kopyaları sunucuda B1 öncesinden İKİ asıl kayıt olarak durur; sunucunun kimlik
    /// birleştirme işi birini kopya yapar — hiçbir gönderim olmadan. Bilgisayar bunu yalnız akıştaki
    /// kopya satırından öğrenir: karar veren yol akış yönlendirmesi (asıl kayıt zaten yerelde aynı Id'de,
    /// kopya gönderilmiş). Her rowversion sırasında (U4).
    /// </summary>
    [Theory]
    [InlineData(nameof(FakeCustomerServer.CommitOrder.ModifiedFirst))]
    [InlineData(nameof(FakeCustomerServer.CommitOrder.InsertedFirst))]
    [InlineData(nameof(FakeCustomerServer.CommitOrder.Reversed))]
    public async Task Sunucunun_birlestirme_isi_yerel_kopyayi_akistaki_yonlendirmeyle_birlestirir(string order)
    {
        using var server = Server(order);
        using var a = new Pc(server);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        a.LegacyRow(first, "ornek_kisi", "ornek_kisi", notes: "birinci");
        a.LegacyRow(second, "Ornek_Kisi", "Ornek_Kisi", phone: TestPhone.NewE164());
        var label = a.Sell("Ornek_Kisi");

        server.IdentityLookup = false;                         // B1 öncesi: aynı kimliğin iki asıl kaydı
        await a.TourAsync();
        server.IdentityLookup = true;
        server.Get(first).MergedIntoId.Should().BeNull();
        server.Get(second).MergedIntoId.Should().BeNull();
        a.Identity("ornek_kisi").Should().HaveCount(2, "ön koşul: yerelde iki satır, ikisi de gönderildi");

        server.MergeInto(loser: second, winner: first);
        await a.TourAsync();

        server.RedirectsReturned.Should().Be(0, "yönlendirme gönderim yanıtından gelmedi");
        var local = a.Identity("ornek_kisi").Should().ContainSingle().Subject;
        local.Id.Should().Be(first.ToString("N"));
        a.LabelOwner(label.Id).Should().Be(first.ToString("N"));
        a.Customers.ResolveId(second.ToString("N")).Should().Be(first.ToString("N"));
        var canonical = server.CanonicalOf("tiktok", "ornek_kisi")!;
        canonical.Id.Should().Be(first);
        local.Notes.Should().Be(canonical.Notes);
        local.Phone.Should().NotBeNull().And.Be(canonical.Phone, "birleştirme işi kopyanın telefonunu asıl kayda taşıdı");
    }

    [Fact]
    public async Task Gonderim_ile_akis_arasinda_acilan_kopya_akisi_durdurur_ayni_turda_yakinsar()
    {
        // U5: asıl kayıt indiğinde yerelde aynı kimliğin HENÜZ gönderilmemiş satırı var (turun gönderimi
        // ile akışı arasında okunan yorum) → akış durur, gönderim kopyayı sunucuya bağlar (siparişleri
        // asıl kayda çözülür), akış aynı turda sürer ve satırı taşır.
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        using var b = new Pc(server);
        var idA = a.Chat("ornek_kisi");
        await a.TourAsync();

        Label? sold = null;
        server.BeforeNextChanges = () => sold = b.Sell("Ornek_Kisi");
        await b.TourAsync();

        sold.Should().NotBeNull();
        sold!.CustomerId.Should().NotBe(idA, "ön koşul: yorum B'de yeni bir yerel satır açtı");
        server.Get(Guid.Parse(sold.CustomerId)).MergedIntoId.Should().Be(Guid.Parse(idA),
            "durma, satırı taşımadan önce sunucuya götürdü (S6) — o Id'yle giden siparişler sahipsiz kalmaz");
        b.Identity("ornek_kisi").Should().ContainSingle().Which.Id.Should().Be(idA);
        b.LabelOwner(sold.Id).Should().Be(idA);
    }

    /// <summary>
    /// C2 kalite incelemesi: aynı formu iki bilgisayar birbirinin gönderimini görmeden işler; yerel
    /// durumları farklı olduğundan (B'de formun ikinci kimliği eski bir grupta) türettikleri grup FARKLI,
    /// damga AYNI (SubmittedAt). Sunucu eşit damgada ilk geleni tutar; istemci akışta eşit damgalı
    /// farklı değeri alır (C3/C4 incomingWinsTie) → her satırın grubu üç yerde aynı değere yakınsar —
    /// hangi bilgisayar önce gönderirse göndersin. Kalan bilinçli sınır: iki kimlik farklı gruplarda
    /// kalabilir — ama her bilgisayarda AYNI biçimde.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ayni_formu_iki_bilgisayar_haberlesmeden_isler_grup_her_yerde_tek_degere_yakinsar(bool aFirst)
    {
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        using var b = new Pc(server);
        a.Chat("ornek_kisi");
        await a.TourAsync();
        await b.TourAsync();                                   // iki bilgisayarda aynı sohbet satırı (aynı Id)
        b.LegacyGroupedRow("instagram", "ornek.kisi", groupId: "g-eski");

        var form = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        a.Form(form, at, ("tiktok", "ornek_kisi"), ("instagram", "ornek.kisi"));
        b.Form(form, at, ("tiktok", "ornek_kisi"), ("instagram", "ornek.kisi"));   // A'nın gönderimini görmeden
        a.GroupOf("tiktok", "ornek_kisi").Should().NotBe(b.GroupOf("tiktok", "ornek_kisi"),
            "ön koşul: iki bilgisayar aynı formdan farklı grup türetti (B eski gruba katıldı)");

        var (first, second) = aFirst ? (a, b) : (b, a);
        var firstGroup = first.GroupOf("tiktok", "ornek_kisi");
        for (var i = 0; i < 3; i++)
        {
            await first.TourAsync();
            await second.TourAsync();
        }

        foreach (var (platform, user) in new[] { ("tiktok", "ornek_kisi"), ("instagram", "ornek.kisi") })
        {
            var serverGroup = server.CanonicalOf(platform, user)!.GroupId;
            serverGroup.Should().Be(firstGroup, "sunucu eşit damgada ilk geleni tutar");
            a.GroupOf(platform, user).Should().Be(serverGroup);
            b.GroupOf(platform, user).Should().Be(serverGroup, "eşit damgada sunucunun değeri kazanır (incomingWinsTie)");
        }
    }

    /// <summary>
    /// U14/C10: A eski bir bilgisayar — formu PR-3'ten önce işlemiş, sonra telefonu ve adresi elle
    /// düzeltmiş (göç öncesi, damgasız). Taze B formları ancak bu süreçteki ilk tam akıştan SONRA ve
    /// oynatmanın başlangıcından (T0) önceki formları DOLDURMA kipinde oynatır: göç öncesi düzeltmeler
    /// ezilmez, damga yazılmaz. T0'dan sonra gelen form damgalı uygulanır ve her yere yayılır.
    /// </summary>
    [Fact]
    public async Task Taze_bilgisayar_formlari_ilk_akistan_sonra_doldurma_kipinde_oynatir_duzeltmeler_ezilmez()
    {
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        using var b = new Pc(server);
        var fixedPhone = TestPhone.NewE164();
        var oldForm = new IntakeFormSubmissionDto(Guid.NewGuid(), "ornek_kisi", "Örnek Müşteri", "Örnek Sk. No 1",
            TestPhone.NewE164(), DateTimeOffset.UtcNow.AddDays(-1), TikTokUsername: "ornek_kisi");
        server.AddForm(oldForm);
        a.LegacyRow(Guid.NewGuid(), "ornek_kisi", "ornek_kisi", phone: fixedPhone, address: "Örnek Sk. No 2",
            fullName: "Örnek Müşteri", groupId: "g-eski");
        await a.TourAsync();

        (await b.FormsAsync()).Should().Be(0, "taze bilgisayar formları ilk tam akıştan önce işlemez");
        await b.TourAsync();
        (await b.FormsAsync()).Should().Be(1, "oynatma eski formu işledi");
        await b.TourAsync();
        await a.TourAsync();

        foreach (var pc in new[] { a, b })
        {
            var row = pc.Identity("ornek_kisi").Should().ContainSingle().Subject;
            row.Phone.Should().Be(fixedPhone, "eski formun telefonu göç öncesi düzeltmeyi ezmez");
            row.Address.Should().Be("Örnek Sk. No 2");
            row.GroupId.Should().Be("g-eski");
        }
        b.Identity("ornek_kisi").Single().PhoneChangedAt.Should().BeNull("doldurma kipi damga yazmaz");
        server.CanonicalOf("tiktok", "ornek_kisi")!.Phone.Should().Be(fixedPhone);

        var newPhone = TestPhone.NewE164();
        server.AddForm(oldForm with
        {
            Id = Guid.NewGuid(), Phone = newPhone, Address = "Örnek Sk. No 3", SubmittedAt = DateTimeOffset.UtcNow.AddSeconds(5),
        });
        (await b.FormsAsync()).Should().Be(1);
        await b.TourAsync();
        await a.TourAsync();

        foreach (var pc in new[] { a, b })
        {
            var row = pc.Identity("ornek_kisi").Single();
            row.Phone.Should().Be(newPhone, "oynatmadan sonra gelen form damgalı uygulanır ve yayılır");
            row.Address.Should().Be("Örnek Sk. No 3");
        }
        server.CanonicalOf("tiktok", "ornek_kisi")!.Phone.Should().Be(newPhone);
    }

    [Fact]
    public async Task Sunucu_TCKN_cozemezse_esit_damgali_bos_deger_yerel_TCKNyi_silmez()
    {
        // S13: anahtar kaybında akış TCKN'yi null verir, damga değişmez — eşit damgalı boş "silme"
        // değildir; yerel düz metin (tek kurtarılabilir kopya) kalır ve geri gönderilip sunucuyu da silmez.
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        using var b = new Pc(server);
        var id = a.Chat("ornek_kisi");
        var tckn = TestTckn.NewValid();
        a.Customers.UpsertPersonFromIntake(new[] { ("tiktok", "ornek_kisi", (string?)null) },
            "Örnek Müşteri", "Örnek Sk. No 1", phone: null, email: null, tckn: tckn,
            whatsAppConsent: false, smsConsent: false, nowUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            formId: Guid.NewGuid(), submittedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await a.TourAsync();
        await b.TourAsync();
        b.Identity("ornek_kisi").Single().Tckn.Should().Be(tckn);

        server.TcknUnreadable = true;
        a.Customers.UpdateNotes(id, "anahtar kaybından sonra");    // satır akışa yeniden girsin
        await a.TourAsync();
        await b.TourAsync();
        await a.TourAsync();

        foreach (var pc in new[] { a, b })
        {
            var row = pc.Identity("ornek_kisi").Single();
            row.Tckn.Should().Be(tckn);
            row.Notes.Should().Be("anahtar kaybından sonra");
        }
        server.CanonicalOf("tiktok", "ornek_kisi")!.Tckn.Should().Be(tckn);
    }

    [Fact]
    public async Task Shopper_gecici_kaydi_yerelde_acilmaz_bilgisayarin_satiri_devralir()
    {
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        var claimPhone = TestPhone.NewE164();
        var provisional = server.RegisterShopper("tiktok", "beyanci_bir", "Örnek Beyan", claimPhone, "Beyan Adres");

        await a.TourAsync();
        a.Identity("beyanci_bir").Should().BeEmpty("kural 7: geçici satır yerelde ASLA açılmaz");

        var own = a.Chat("beyanci_bir");
        await a.TourAsync();             // kendi Id'siyle gönderim → sunucu devralır (S8)
        await a.TourAsync();

        server.TakenOver.Should().Be(1);
        server.Get(provisional).MergedIntoId.Should().Be(Guid.Parse(own));
        var canonical = server.CanonicalOf("tiktok", "beyanci_bir")!;
        canonical.Id.Should().Be(Guid.Parse(own));
        canonical.CreatedByShopper.Should().BeFalse("yayıncının satırı asıl kayıt");
        canonical.Phone.Should().BeNull("beyan telefonu asıl kayda taşınmaz — sahiplenenin bağlantısı yeniden kanıt ister");
        a.Identity("beyanci_bir").Should().ContainSingle().Which.Phone.Should().BeNull();
    }

    [Fact]
    public async Task Eski_ingestin_miras_satiri_donusur_beyan_duser_yayinci_notu_kalir_sunucu_devralir()
    {
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        var claimPhone = TestPhone.NewE164();
        var provisional = server.RegisterShopper("tiktok", "beyanci_iki", "Örnek Beyan", claimPhone, "Beyan Adres");
        a.LegacyRow(provisional, "beyanci_iki", "Örnek Beyan", claimPhone, "Beyan Adres", notes: "kapıda");
        var label = a.Sell("beyanci_iki");    // sohbet miras satırını adla bulur → etiket geçici Id'de

        await a.TourAsync();             // gönderim → akış: geçici → dönüştürme (U9) → gönderim: devralma
        await a.TourAsync();

        var local = a.Identity("beyanci_iki").Should().ContainSingle().Subject;
        local.Id.Should().NotBe(provisional.ToString("N"));
        local.Notes.Should().Be("kapıda", "göç öncesi yayıncı notu beyan değil — kalır");
        local.Phone.Should().BeNull("beyana eşit damgasız telefon düştü");
        local.DisplayName.Should().BeNull("eski ingest beyan adını takma ada yazmıştı — düştü");
        a.LabelOwner(label.Id).Should().Be(local.Id);
        a.Customers.ResolveId(provisional.ToString("N")).Should().Be(local.Id, "uçuştaki eski Id yazımları yeni Id'ye iner (U12)");
        server.TakenOver.Should().Be(1);
        server.Get(provisional).MergedIntoId.Should().Be(Guid.Parse(local.Id));
        var canonical = server.CanonicalOf("tiktok", "beyanci_iki")!;
        canonical.Id.Should().Be(Guid.Parse(local.Id));
        canonical.Phone.Should().BeNull();
        canonical.Notes.Should().Be("kapıda");
    }

    [Fact]
    public async Task Miras_satirinda_telefon_duzeltilirse_sunucu_gecici_kaydi_benimser_donusturme_olmaz()
    {
        // S17: geçici satır yalnız DAMGALI telefonla (biçim 2) benimsenir — yayıncının düzelttiği
        // telefon kişiyi kanıtlar, satır asıl kayıt olarak kalır; akış onu artık geçici bildirmez,
        // miras satırı dönüştürülmez (U9 yalnız hâlâ geçici satır için) ve devralma olmaz.
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        var claimPhone = TestPhone.NewE164();
        var provisional = server.RegisterShopper("tiktok", "beyanci_dort", "Örnek Beyan", claimPhone, "Beyan Adres");
        a.LegacyRow(provisional, "beyanci_dort", "Örnek Beyan", claimPhone, "Beyan Adres", notes: "kapıda");
        var fixedPhone = TestPhone.NewE164();
        a.Customers.UpdatePhone(provisional.ToString("N"), fixedPhone).Should().Be(1);

        await a.TourAsync();
        await a.TourAsync();

        server.TakenOver.Should().Be(0);
        var canonical = server.CanonicalOf("tiktok", "beyanci_dort")!;
        canonical.Id.Should().Be(provisional);
        canonical.CreatedByShopper.Should().BeFalse("damgalı telefon geçici kaydı benimsetti");
        canonical.Phone.Should().Be(fixedPhone);
        var local = a.Identity("beyanci_dort").Should().ContainSingle().Subject;
        local.Id.Should().Be(provisional.ToString("N"), "benimsenen kayıt geçici değil — dönüştürülmez");
        local.Phone.Should().Be(fixedPhone);
        local.Notes.Should().Be("kapıda");
    }

    [Theory]
    [InlineData(nameof(FakeCustomerServer.CommitOrder.ModifiedFirst))]
    [InlineData(nameof(FakeCustomerServer.CommitOrder.InsertedFirst))]
    [InlineData(nameof(FakeCustomerServer.CommitOrder.Reversed))]
    public async Task Baska_bilgisayar_devraldiktan_sonra_miras_satiri_notunu_tasir_beyan_birimlerini_tasimaz(string order)
    {
        // U3(a) kalan kaybın sınırı: devralma başka bilgisayarda olduysa beyan bilinmez — beyan
        // olabilen damgasız birimler taşınmaz, beyan olamayanlar (not) taşınır.
        using var server = Server(order);
        using var a = new Pc(server);
        using var b = new Pc(server);
        var claimPhone = TestPhone.NewE164();
        var provisional = server.RegisterShopper("tiktok", "beyanci_uc", "Örnek Beyan", claimPhone, "Beyan Adres");
        a.LegacyRow(provisional, "beyanci_uc", "Örnek Beyan", claimPhone, "Beyan Adres", notes: "kapıda");
        var own = b.Chat("Beyanci_Uc");
        await b.TourAsync();             // B devraldı: geçici satır kopya, beyan boşaltıldı

        await a.TourAsync();             // A'nın miras gönderimi güvenilmez (S7); asıl kayıt inince sahip taşınır
        await a.TourAsync();

        server.UntrustedAliasPushes.Should().BeGreaterThan(0);
        var local = a.Identity("beyanci_uc").Should().ContainSingle().Subject;
        local.Id.Should().Be(own);
        local.Notes.Should().Be("kapıda");
        local.Phone.Should().BeNull();
        server.CanonicalOf("tiktok", "beyanci_uc")!.Notes.Should().Be("kapıda", "taşınan not gönderildi");
    }

    [Fact]
    public async Task Silme_iki_bilgisayara_iner_mali_kayit_kalir()
    {
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        using var b = new Pc(server);
        var id = a.Chat("ornek_kisi");
        a.Customers.UpdatePhone(id, TestPhone.NewE164());
        var label = a.Sell("ornek_kisi");
        await a.TourAsync();
        await b.TourAsync();
        b.Identity("ornek_kisi").Should().ContainSingle();

        server.Purge(Guid.Parse(id));
        await a.TourAsync();
        await b.TourAsync();

        foreach (var pc in new[] { a, b })
        {
            var row = pc.Identity("ornek_kisi").Single();
            row.Id.Should().Be(id);
            row.DisplayName.Should().Be("[Silindi]");
            row.Phone.Should().BeNull();
            using var c = pc.Db.Open();
            c.ExecuteScalar<int>("SELECT COUNT(*) FROM CustomerPurgeTombstone WHERE Username NOT LIKE '@%'").Should().Be(1);
        }
        a.LabelOwner(label.Id).Should().Be(id, "satış kaydı silmeden etkilenmez");
    }

    [Fact]
    public async Task Silme_ayar_acikken_iki_bilgisayarda_etiket_metnini_bosaltir_satis_kaydi_kalir()
    {
        // §9 "Ayar açıkken yerelde" (W2-02): ScrubOrderText = 1 iken akıştan inen silme kişinin bütün yerel
        // etiketlerinde takma adı ve yorumu boşaltır — A'nın kendi (canlı) oturumunda da, B'ye akıştan inmiş
        // Authority='server' kopyasında da. Satış kaydı (sahip, kod, fiyat, onay ve Revision) kalır.
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        using var b = new Pc(server);
        var id = a.Chat("ornek_kisi");
        var label = a.Sell("ornek_kisi");
        await a.TourAsync();
        await b.TourAsync();
        b.RemoteLabelCopy(label, id);
        var before = new[] { a.LabelRow(label.Id), b.LabelRow(label.Id) };
        a.ScrubOrderText(true);
        b.ScrubOrderText(true);

        server.Purge(Guid.Parse(id));
        await a.TourAsync();
        await b.TourAsync();

        new[] { a.LabelRow(label.Id), b.LabelRow(label.Id) }.Should().Equal(
            before.Select(r => r with { DisplayName = null, MessageText = "" }),
            "yalnız takma ad ve yorum boşalır; satış kaydı silmeden etkilenmez");
        a.LabelOwner(label.Id).Should().Be(id);
    }

    [Fact]
    public async Task Sunucu_yedekten_donunce_imlec_sifirlanir_veri_yeniden_gonderilir()
    {
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        var id = a.Chat("ornek_kisi");
        await a.TourAsync();
        var snapshot = server.Snapshot();
        a.Customers.UpdateNotes(id, "yedekten sonra");
        await a.TourAsync();
        server.CanonicalOf("tiktok", "ornek_kisi")!.Notes.Should().Be("yedekten sonra");

        server.Restore(snapshot);        // sunucu notu ve sayacı kaybetti
        await a.TourAsync();             // CursorReset → akış baştan, gönderim imleci geri sarılır
        await a.TourAsync();             // turun başındaki gönderim her şeyi yeniden götürür

        server.CanonicalOf("tiktok", "ornek_kisi")!.Notes.Should().Be("yedekten sonra");
        a.Identity("ornek_kisi").Single().Notes.Should().Be("yedekten sonra", "sunucunun eski hâli yerel damgalı notu ezmez");
    }

    // ── fatura bloğu (şirket adına fatura, plan 2026-12-23 Görev 8) ─────

    /// <summary>Ayrı fatura adresli, e-fatura beyanlı şirket bloğu (vergi no üretilir).</summary>
    private static InvoiceBlock SeparateAddressBlock(string title = "Örnek Tekstil Ltd. Şti.") => new(
        title, TestVkn.NewValid(), "Kadıköy", EInvoiceDeclared: true, AddressSameAsShipping: false,
        City: "İzmir", District: "Bornova", Address: "Fatura Cd. 1");

    [Fact]
    public async Task Bir_bilgisayarin_formdan_yazdigi_blok_otekine_iner_kaldirma_da_yayilir()
    {
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        using var b = new Pc(server);
        var identities = new[] { ("instagram", "ornek_hesap"), ("tiktok", "ornek_kisi") };
        var block = SeparateAddressBlock();
        var formAt = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds();

        a.FormWithInvoice(Guid.NewGuid(), formAt, block, identities);
        await a.TourAsync();
        await b.TourAsync();

        foreach (var (platform, user) in identities)
        {
            var row = b.RowOf(platform, user);
            row.Invoice.Should().Be(block, $"{platform}: blok sekiz parçasıyla öbür bilgisayara iner");
            row.InvoiceChangedAt.Should().Be(formAt, "formun damgasıyla");
            server.CanonicalOf(platform, user)!.InvoiceTaxNumber.Should().Be(block.TaxNumber);
        }
        b.PersonInvoice("tiktok", "ornek_kisi").Should().Be(block);

        // "Şirket faturasını kaldır" (Görev 10'u beklemeden düz SQL'le): sekiz kolon NULL, açık ve daha yeni damga.
        var removedAt = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();
        a.RemoveInvoice(removedAt, identities);
        await a.TourAsync();
        await b.TourAsync();

        foreach (var pc in new[] { a, b })
        {
            foreach (var (platform, user) in identities)
            {
                var row = pc.RowOf(platform, user);
                row.Invoice.Should().BeNull($"{platform}: kaldırma yayılır");
                row.InvoiceChangedAt.Should().Be(removedAt, "damgalı boş blok bir değerdir (kaldırılmış)");
            }
            pc.PersonInvoice("instagram", "ornek_hesap").Should().BeNull();
        }
        var canonical = server.CanonicalOf("tiktok", "ornek_kisi")!;
        canonical.InvoiceTaxNumber.Should().BeNull();
        canonical.InvoiceChangedAt.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(removedAt));
    }

    /// <summary>
    /// Review Focus 4: kaldırılan şirket faturası geri gelmez. A, Kurumsal formu işler ve bloğu kartın kaldırma yoluyla
    /// (<see cref="Pc.ClearInvoiceForPerson"/>) kaldırır; geç işleyen B
    /// aynı (kaldırmadan önce gönderilmiş) formu A'nın kaldırmasını çekmeden önce ya da çektikten sonra uygular. Turlardan
    /// sonra iki bilgisayarda da kişinin bloğu yok (kartın kuralı, <see cref="InvoiceBlockRule.PickForPerson"/>);
    /// kaldırmadan sonra gönderilmiş yeni Kurumsal form bloğu iki bilgisayara da getirir.
    /// </summary>
    [Theory]
    [InlineData("kaldirmayi_cekmeden_once")]
    [InlineData("kaldirmayi_cektikten_sonra")]
    public async Task Kaldirma_eski_formu_iki_bilgisayarda_da_yener_yeni_form_geri_getirir(string order)
    {
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        using var b = new Pc(server);
        var identity = ("tiktok", "ornek_kisi");
        var now = DateTimeOffset.UtcNow;
        var oldAt = now.AddMinutes(-30).ToUnixTimeMilliseconds();
        var removedAt = now.AddMinutes(-20).ToUnixTimeMilliseconds();
        var newAt = now.AddMinutes(-10).ToUnixTimeMilliseconds();
        var oldForm = Guid.NewGuid();
        var oldBlock = SeparateAddressBlock();

        a.FormWithInvoice(oldForm, oldAt, oldBlock, identity);
        await a.TourAsync();
        a.ClearInvoiceForPerson("tiktok", "ornek_kisi", removedAt).Should().BeTrue("ön koşul: kart kişinin bloğunu kaldırdı");
        await a.TourAsync();

        if (order == "kaldirmayi_cekmeden_once")
        {
            b.FormWithInvoice(oldForm, oldAt, oldBlock, identity);   // B henüz hiç çekmedi
            b.RowOf("tiktok", "ornek_kisi").Invoice.Should().Be(oldBlock, "ön koşul: B'de eski form bloğu yazdı");
            await b.TourAsync();
        }
        else
        {
            await b.TourAsync();                                     // kaldırma B'ye indi
            b.FormWithInvoice(oldForm, oldAt, oldBlock, identity);
            await b.TourAsync();
        }
        await a.TourAsync();

        foreach (var pc in new[] { a, b })
        {
            pc.PersonInvoice("tiktok", "ornek_kisi").Should().BeNull($"{order}: kaldırma eski formu yener");
            pc.RowOf("tiktok", "ornek_kisi").InvoiceChangedAt.Should().Be(removedAt);
        }
        server.CanonicalOf("tiktok", "ornek_kisi")!.InvoiceTaxNumber.Should().BeNull("eski form sunucuda da kaldırmayı yenmez");

        var newBlock = SeparateAddressBlock("Örnek Tekstil 2 Ltd. Şti.") with
        {
            AddressSameAsShipping = true, City = null, District = null, Address = null,
        };
        b.FormWithInvoice(Guid.NewGuid(), newAt, newBlock, identity);
        await b.TourAsync();
        await a.TourAsync();

        foreach (var pc in new[] { a, b })
        {
            pc.PersonInvoice("tiktok", "ornek_kisi").Should().Be(newBlock, $"{order}: kaldırmadan sonra gönderilmiş form bloğu getirir");
            pc.RowOf("tiktok", "ornek_kisi").InvoiceChangedAt.Should().Be(newAt);
        }
    }

    /// <summary>
    /// Review Focus 5: sunucu vergi nosunu çözemez (anahtar kaybı) — akış o satırın bloğunu hiç göndermez, dokuz alan null,
    /// damga dahil. Damgası sunucununkine eşit (A) ya da daha eski (B) bilgisayar bloğunu ve damgasını korur; bloğu hiç
    /// olmayan satır damgalı boş (kaldırılmış) olmaz; kart yerel bloğu göstermeye devam eder, sunucunun bloğu bozulmaz.
    /// </summary>
    [Fact]
    public async Task Vergi_nosu_cozulemeyince_iki_bilgisayar_da_blogu_korur()
    {
        using var server = new FakeCustomerServer();
        using var a = new Pc(server);
        using var b = new Pc(server);
        var kisi = a.Chat("ornek_kisi");
        var bloksuz = a.Chat("ornek_iki");
        await a.TourAsync();
        await b.TourAsync();                                   // iki satır iki bilgisayarda, bloksuz

        var now = DateTimeOffset.UtcNow;
        var olderAt = now.AddMinutes(-30).ToUnixTimeMilliseconds();
        var newerAt = now.AddMinutes(-20).ToUnixTimeMilliseconds();
        var otherAt = now.AddMinutes(-10).ToUnixTimeMilliseconds();
        var older = SeparateAddressBlock();
        var newer = SeparateAddressBlock("Örnek Tekstil 2 Ltd. Şti.");
        var other = SeparateAddressBlock("Örnek Tekstil 3 Ltd. Şti.");
        a.FormWithInvoice(Guid.NewGuid(), olderAt, older, ("tiktok", "ornek_kisi"));
        await a.TourAsync();
        await b.TourAsync();                                   // B'de eski blok
        a.FormWithInvoice(Guid.NewGuid(), newerAt, newer, ("tiktok", "ornek_kisi"));
        a.FormWithInvoice(Guid.NewGuid(), otherAt, other, ("tiktok", "ornek_iki"));
        await a.TourAsync();                                   // sunucuda yeni bloklar; B onları henüz çekmedi
        b.RowOf("tiktok", "ornek_kisi").InvoiceChangedAt.Should().Be(olderAt, "ön koşul: B'nin bloğu daha eski");
        b.RowOf("tiktok", "ornek_iki").InvoiceChangedAt.Should().BeNull("ön koşul: B'de bu satırın bloğu yok");

        server.InvoiceTaxNumberUnreadable = true;
        a.Customers.UpdateNotes(kisi, "anahtar kaybından sonra");      // satırlar akışa yeniden girsin
        a.Customers.UpdateNotes(bloksuz, "anahtar kaybından sonra");
        await a.TourAsync();
        await b.TourAsync();
        await a.TourAsync();

        var aKisi = a.RowOf("tiktok", "ornek_kisi");
        aKisi.Invoice.Should().Be(newer, "damgası sunucununkine eşit bilgisayar bloğunu korur");
        aKisi.InvoiceChangedAt.Should().Be(newerAt);
        var bKisi = b.RowOf("tiktok", "ornek_kisi");
        bKisi.Notes.Should().Be("anahtar kaybından sonra", "ön koşul: B satırı akıştan yeniden aldı");
        bKisi.Invoice.Should().Be(older, "daha eski damgalı bilgisayar bloğunu silmez");
        bKisi.InvoiceChangedAt.Should().Be(olderAt);
        var bIki = b.RowOf("tiktok", "ornek_iki");
        bIki.Notes.Should().Be("anahtar kaybından sonra", "ön koşul: B satırı akıştan yeniden aldı");
        bIki.Invoice.Should().BeNull();
        bIki.InvoiceChangedAt.Should().BeNull("bloğu olmayan satır damgalı boş (kaldırılmış) olmaz");
        a.RowOf("tiktok", "ornek_iki").Invoice.Should().Be(other);
        b.PersonInvoice("tiktok", "ornek_kisi").Should().Be(older, "kart yerel bloğu göstermeye devam eder");
        server.CanonicalOf("tiktok", "ornek_kisi")!.InvoiceTaxNumber.Should().Be(newer.TaxNumber, "sunucunun bloğu bozulmaz");
        server.CanonicalOf("tiktok", "ornek_iki")!.InvoiceTaxNumber.Should().Be(other.TaxNumber);
    }
}
