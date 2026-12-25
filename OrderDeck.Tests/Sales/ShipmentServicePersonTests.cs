using System;
using System.Linq;
using Dapper;
using FluentAssertions;
using OrderDeck.App.Formatting;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Payments;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Sales;

/// <summary>
/// Yerel kargo bağlama, eşik ve karar kişi kapsamında (spec 2026-12-21 §7.1, plan Görev 11, mod Off): her etiket kendi
/// satırının dosyasına bağlanır, boş dosya yalnız kişide hiç etiket ve açık dosya yokken açılan satıra açılır; havuz ve
/// karar kişinin eylem üyelerinin (gruplu kişide silinmişler dahil, A3) bütün açık dosyalarıdır.
/// </summary>
public sealed class ShipmentServicePersonTests : IDisposable
{
    private const string Sid = "s1";

    private readonly InMemorySqlite _db = new();
    private readonly CustomerRepository _customers;
    private readonly LabelRepository _labels;
    private readonly ShipmentRepository _shipments;
    private readonly AppSettings _settings = new();
    private readonly ShipmentService _svc;
    private long _now = 1_000L;

    public ShipmentServicePersonTests()
    {
        new MigrationRunner(_db).Run();
        new SessionRepository(_db).Insert(new StreamSession(Sid, null, 100, null, new[] { "instagram" }, null));
        _customers = new CustomerRepository(_db);
        _labels = new LabelRepository(_db);
        _shipments = new ShipmentRepository(_db);
        _settings.Shipping.FreeShippingThreshold = 5000m;
        _settings.Shipping.ShippingFee = 150m;
        _svc = new ShipmentService(_shipments, _labels, _customers,
            new ShippingSettingsProvider(new SalesSyncStateRepository(_db), _settings), () => _now);
    }

    public void Dispose() => _db.Dispose();

    private static string NewId() => Guid.NewGuid().ToString("N");

    private string AddCustomer(string platform = "instagram", string? username = null, string? displayName = null)
    {
        var id = NewId();
        _customers.Insert(new Customer(id, platform, username ?? $"u{NewId()[..10]}", displayName, null, 100, 100,
            false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));
        return id;
    }

    private string Group(params string[] ids)
    {
        var groupId = NewId();
        foreach (var id in ids) _customers.SetGroupId(id, groupId);
        return groupId;
    }

    private void Purge(string id)
    {
        using var conn = _db.Open();
        conn.Execute("UPDATE Customer SET PurgedAt = 1 WHERE Id = @id", new { id });
    }

    private string[] AddLabels(string customerId, int count, decimal price = 100m)
        => Enumerable.Range(0, count).Select(i =>
        {
            var id = NewId();
            _labels.Insert(new Label(id, Sid, customerId, "instagram", "@x", "Mavi XL aldım", "MAVI", price,
                AddedAt: 200 + i, PrintedAt: null));
            return id;
        }).ToArray();

    private string AddShipment(string customerId, long createdAt = 500, ShipmentStatus status = ShipmentStatus.Pending)
    {
        var id = NewId();
        _shipments.Insert(new Shipment(id, customerId, status, createdAt, HeldAt: null, ShippedAt: null,
            CumulativeAmount: 0m));
        return id;
    }

    private Shipment? OpenOf(string customerId) => _shipments.GetOpenByCustomerForRow(customerId);

    [Fact]
    public void A_dan_kargo_B_nin_etiketlerini_B_nin_dosyasina_baglar()
    {
        var a = AddCustomer();
        var b = AddCustomer();
        Group(a, b);
        var bLabels = AddLabels(b, 3);

        _svc.AttachAfterPayment(a, ShipmentDirective.Normal);

        OpenOf(a).Should().BeNull("A'nın bağlanacak etiketi yok, boş dosya açılmaz");
        var bFile = OpenOf(b);
        bFile.Should().NotBeNull();
        bLabels.Select(id => _labels.GetById(id)!.ShipmentId).Should().AllBe(bFile!.Id);
        bFile.CumulativeAmount.Should().Be(300m);
        _shipments.CountOpenByPerson(_customers.GetPerson(a)).Should().Be(1);
    }

    [Fact]
    public void Kiside_etiket_ve_dosya_yoksa_acilan_satira_bos_dosya_acilir()
    {
        var a = AddCustomer();
        var b = AddCustomer();
        Group(a, b);

        _svc.AttachAfterPayment(a, ShipmentDirective.Normal);

        OpenOf(a).Should().NotBeNull("bugünkü davranış: kişide etiket ve açık dosya yoksa açılan satıra dosya açılır");
        OpenOf(b).Should().BeNull();

        // Kişide açık dosya varsa (B'de) A'ya ikinci boş dosya açılmaz.
        var c = AddCustomer();
        var d = AddCustomer();
        Group(c, d);
        AddShipment(d);
        _svc.AttachAfterPayment(c, ShipmentDirective.Normal);
        OpenOf(c).Should().BeNull();
    }

    [Fact]
    public void A_dan_Beklet_yonergesi_B_nin_dosyasina_uygulanir()
    {
        var a = AddCustomer();
        var b = AddCustomer();
        Group(a, b);
        AddLabels(b, 3);

        _svc.AttachAfterPayment(a, ShipmentDirective.Hold);

        OpenOf(a).Should().BeNull();
        var bFile = OpenOf(b);
        bFile.Should().NotBeNull();
        bFile!.Status.Should().Be(ShipmentStatus.Held);
    }

    [Fact]
    public void PreviewAccounts_bagsiz_ve_dosyadaki_etiketleri_hesaba_gore_sayar()
    {
        var a = AddCustomer();
        var b = AddCustomer();
        var other = AddCustomer();
        Group(a, b);
        AddLabels(a, 2);
        var bFile = AddShipment(b);
        foreach (var id in AddLabels(b, 3)) _shipments.AttachLabel(bFile, id);
        AddLabels(b, 1);
        var cancelled = AddLabels(a, 1);
        _labels.MarkCancelled(cancelled, cancelledAt: 600, reason: "iptal");
        _labels.Insert(new Label(NewId(), Sid, a, "instagram", "@x", "Kargo", null, 150m, AddedAt: 300, PrintedAt: null)
            with { IsShippingFee = true });
        AddLabels(other, 4);

        var before = _shipments.GetAllOpenByPerson(_customers.GetPerson(a)).Count;
        var accounts = _svc.PreviewAccounts(a);

        accounts.Select(x => (x.CustomerId, x.LabelCount)).Should().Equal((b, 4), (a, 2));
        _shipments.GetAllOpenByPerson(_customers.GetPerson(a)).Should().HaveCount(before, "salt okuma");
        _labels.GetUnattachedByPerson(_customers.GetPerson(a), PersonSet.Action).Should().HaveCount(4);
    }

    [Fact]
    public void Esik_kisinin_butun_acik_dosyalarinin_toplamindan()
    {
        _settings.Shipping.FreeShippingThreshold = 350m;
        var a = AddCustomer();
        var b = AddCustomer();
        Group(a, b);
        AddLabels(a, 1);
        AddLabels(b, 3);

        var ctx = _svc.AttachAfterPayment(a, ShipmentDirective.Normal);

        ctx.Should().NotBeNull("havuz A + B = 400 eşiği (350) geçer; A tek başına 100");
        ctx!.PooledAmount.Should().Be(400m);
        ctx.ThresholdReached.Should().BeTrue();
        ctx.Shipment!.CustomerId.Should().Be(a, "dönen dosya açılan satırın açık dosyası");
    }

    [Fact]
    public void Karar_kisinin_butun_acik_dosyalarina_uygulanir()
    {
        var a = AddCustomer();
        var b = AddCustomer();
        Group(a, b);
        AddLabels(a, 1);
        AddLabels(b, 3);
        _svc.AttachAfterPayment(a, ShipmentDirective.Normal);
        var aFile = OpenOf(a)!;
        var bFile = OpenOf(b)!;

        _svc.ApplyDecision(aFile.Id, ShipmentDecision.ShipNow, out var pooled);

        pooled.Should().Be(400m);
        _shipments.GetById(aFile.Id)!.Status.Should().Be(ShipmentStatus.Shipped);
        _shipments.GetById(bFile.Id)!.Status.Should().Be(ShipmentStatus.Shipped);
    }

    [Fact]
    public void Accounts_iki_hesabi_etiket_sayisiyla_doner()
    {
        var channelId = "UC" + NewId()[..22];
        var a = AddCustomer(platform: "youtube", username: channelId, displayName: "@kanal_a");
        var b = AddCustomer(username: "b_hesap");
        Group(a, b);
        AddLabels(a, 1);
        AddLabels(b, 3);
        _svc.AttachAfterPayment(a, ShipmentDirective.Normal);

        var ctx = _svc.EvaluateAfterPayment(a, allLabelsPaid: true);

        ctx.Accounts.Select(x => (x.CustomerId, x.LabelCount)).Should().Equal((b, 3), (a, 1));
        var aText = CustomerIdentityText.AccountText(ctx.Accounts.Single(x => x.CustomerId == a));
        aText.Should().Be("YouTube @kanal_a").And.NotContain(channelId);
        CustomerIdentityText.AccountText(ctx.Accounts.Single(x => x.CustomerId == b)).Should().Be("Instagram @b_hesap");
        AccountBreakdownText.Of(ctx.Accounts).Should()
            .Be("Bu kolide 2 hesabın etiketi var: Instagram @b_hesap 3 · YouTube @kanal_a 1.");
    }

    [Fact]
    public void Accounts_bos_dosyanin_hesabini_listelemez()
    {
        var a = AddCustomer();
        var b = AddCustomer();
        Group(a, b);
        AddShipment(a, createdAt: 100);
        AddLabels(b, 3);
        _svc.AttachAfterPayment(a, ShipmentDirective.Normal);

        var ctx = _svc.EvaluateAfterPayment(a, allLabelsPaid: true);

        ctx.Accounts.Select(x => (x.CustomerId, x.LabelCount)).Should().Equal((b, 3));
        AccountBreakdownText.Of(ctx.Accounts).Should().BeNull("tek hesap: döküm yok");
    }

    [Fact]
    public void Ayir_sonrasi_dosyalar_kendi_satirinda_ve_karar_bolunur()
    {
        var a = AddCustomer();
        var b = AddCustomer();
        var groupId = Group(a, b);
        AddLabels(a, 1);
        AddLabels(b, 3);
        _svc.AttachAfterPayment(a, ShipmentDirective.Hold);
        var aFile = OpenOf(a)!;
        var bFile = OpenOf(b)!;
        aFile.Status.Should().Be(ShipmentStatus.Held);
        bFile.Status.Should().Be(ShipmentStatus.Held);

        _customers.UnmergeGroup(groupId);
        _svc.ApplyDecision(aFile.Id, ShipmentDecision.ShipNow);

        _shipments.GetById(aFile.Id)!.Status.Should().Be(ShipmentStatus.Shipped);
        _shipments.GetById(bFile.Id)!.Status.Should().Be(ShipmentStatus.Held, "Ayır'dan sonra A'nın kararı B'ye dokunmaz");
    }

    [Fact]
    public void Gruplu_kiside_silinmis_uyenin_etiketi_kendi_dosyasina_baglanir_ve_kargolanir()
    {
        _settings.Shipping.FreeShippingThreshold = 250m;
        var a = AddCustomer();
        var b = AddCustomer();
        Group(a, b);
        AddLabels(a, 1);
        var bLabels = AddLabels(b, 2);
        Purge(b);

        var ctx = _svc.AttachAfterPayment(a, ShipmentDirective.Normal);

        var bFile = OpenOf(b);
        bFile.Should().NotBeNull("A3: silinmiş üyenin etiketi kendi satırının dosyasına bağlanır");
        bLabels.Select(id => _labels.GetById(id)!.ShipmentId).Should().AllBe(bFile!.Id);
        ctx.Should().NotBeNull();
        ctx!.PooledAmount.Should().Be(300m, "havuz B'nin etiketlerini sayar");
        var purged = ctx.Accounts.Single(x => x.CustomerId == b);
        purged.Purged.Should().BeTrue();
        purged.LabelCount.Should().Be(2);
        purged.Username.Should().BeNull();
        CustomerIdentityText.AccountText(purged).Should().Be("(silinmiş hesap)");

        _svc.ApplyDecision(ctx.Shipment!.Id, ShipmentDecision.ShipNow);

        _shipments.GetById(bFile.Id)!.Status.Should().Be(ShipmentStatus.Shipped);
    }

    [Fact]
    public void Grupsuz_silinmis_musterinin_etiketi_bugunku_gibi_baglanir()
    {
        var c = AddCustomer();
        var label = AddLabels(c, 1).Single();
        Purge(c);

        _svc.AttachAfterPayment(c, ShipmentDirective.Normal);

        var file = OpenOf(c);
        file.Should().NotBeNull();
        _labels.GetById(label)!.ShipmentId.Should().Be(file!.Id);
    }

    /// <summary>Kırmızı adres satırının girdisi (spec §9.2, A5; plan Görev 20): havuz hesabı adres anahtarını taşır;
    /// silinmiş üyede anahtar yok (adres satırda kalmış olsa da okunmaz).</summary>
    [Fact]
    public void Accounts_adres_anahtarini_tasir_silinmis_uyede_yok()
    {
        var a = AddCustomer();
        var b = AddCustomer();
        var c = AddCustomer();
        Group(a, b, c);
        using (var conn = _db.Open())
        {
            conn.Execute("UPDATE Customer SET Address = 'Atatürk  Cad.', District = 'Kadıköy', City = 'İSTANBUL' WHERE Id = @a", new { a });
            conn.Execute("UPDATE Customer SET Address = 'İnönü Sok.', District = 'Çankaya', City = 'Ankara' WHERE Id IN (@b, @c)", new { b, c });
        }
        AddLabels(a, 1);
        AddLabels(b, 2);
        AddLabels(c, 3);
        Purge(c);
        _svc.AttachAfterPayment(a, ShipmentDirective.Normal);

        var ctx = _svc.EvaluateAfterPayment(a, allLabelsPaid: true);

        ctx.Accounts.Single(x => x.CustomerId == a).AddressKey.Should().Be(AddressKey.Of("atatürk cad.", "kadıköy", "istanbul"));
        ctx.Accounts.Single(x => x.CustomerId == b).AddressKey.Should().Be(AddressKey.Of("İnönü Sok.", "Çankaya", "Ankara"));
        ctx.Accounts.Single(x => x.CustomerId == c).AddressKey.Should().BeNull("silinmiş üyenin adresi okunmaz");
        AddressWarningText.Of(ctx.Accounts).Should().Be(AddressWarningText.Text);

        // Dekont Ekle önizlemesi (bağsız etiketler) aynı kuralla.
        var d = AddCustomer();
        var e = AddCustomer();
        Group(d, e);
        using (var conn = _db.Open())
            conn.Execute("UPDATE Customer SET Address = 'Atatürk Cad.', District = 'Kadıköy', City = 'İstanbul' WHERE Id = @d", new { d });
        AddLabels(d, 1);
        AddLabels(e, 1);
        var preview = _svc.PreviewAccounts(d);
        preview.Single(x => x.CustomerId == d).AddressKey.Should().Be(AddressKey.Of("Atatürk Cad.", "Kadıköy", "İstanbul"));
        preview.Single(x => x.CustomerId == e).AddressKey.Should().BeNull();
        AddressWarningText.Of(preview).Should().BeNull("adreslerden yalnız biri dolu");
    }

    [Fact]
    public void AccountText_musteri_satiri_yoksa_bilinmeyen_hesap()
    {
        var unknown = new PoolAccount(NewId(), null, null, null, null, Purged: false, LabelCount: 1);

        CustomerIdentityText.AccountText(unknown).Should().Be("(bilinmeyen hesap)");
    }
}
