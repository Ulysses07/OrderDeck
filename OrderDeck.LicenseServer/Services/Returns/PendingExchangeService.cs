using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Returns;

/// <summary>
/// Bekleyen değişim notu (iade planı 2026-12-16 G25; değişim v1 = iade + not). Not yalnız istenen varyantın kaydıdır:
/// stok hareketi, satış engeli ya da sayım girdisi üretmez. Sahip yeni bedeni olağan satış olarak yazar ve notu elle
/// "Gönderildi" (<see cref="PendingExchangeStatus.Dispatched"/>) ya da "İptal" (<see cref="PendingExchangeStatus.Cancelled"/>)
/// ile kapatır. Satış yazımı notu aramaz, not kapatma satış aramaz; ikisi de defteri, paketin alacağını ve mesajını
/// değiştirmez. Bu sınıf satış sorgusu, defter yazıcısı, bakiye ya da mesaj çağrısı içermez.
/// </summary>
public sealed class PendingExchangeService(LicenseDbContext db)
{
    /// <summary>Kapatmada istenen durum iki son karardan biri değil (uçta 400). Not yeniden açılmaz.</summary>
    public const string CodeInvalidStatus = "invalid-exchange-status";

    /// <summary>
    /// Paketin bir değişim satırı için açık notu hazırlar ve çağıranın işlemine ekler; kaydetmez. Paketin tek SQL işlemi
    /// (G28) siparişler, stok, alacak ve mesajla birlikte kaydeder ya da hepsini geri alır. Hedef, G28'in S10 kilidi
    /// altında G23'e göre doğruladığı varyanttır; burada yeniden doğrulanmaz, yalnız notun yapısı korunur: paket, kaynak
    /// ve hedef aynı lisansta, hedef kaynakla aynı üründe ve ondan farklı bir varyanttır. Hedefin kimliği, beden ve
    /// rengi kayıt anındaki değerleriyle saklanır (beden izleyici ekseni, renk satıcı ekseni; iade listesinin
    /// seçenekleriyle aynı kural); katalog sonradan değişse de not değişmez.
    /// </summary>
    /// <param name="batch">Kaydedilen paket: lisans, kimlik, asıl müşteri ve kayıt anı nota geçer.</param>
    /// <param name="source">Dönen sipariş; sipariş başına tek not (tekil indeks).</param>
    /// <param name="target">İstenen varyant, ürünüyle birlikte yüklenmiş (<see cref="ProductVariant.Product"/>).</param>
    /// <exception cref="InvalidOperationException">Paketin açık SQL işlemi yok.</exception>
    /// <exception cref="ArgumentException">Lisans sınırı aşılıyor, ürün yüklenmemiş ya da hedef kaynakla aynı üründe
    /// farklı bir varyant değil; hiçbir şey eklenmedi.</exception>
    public PendingExchange Create(ReturnBatch batch, Order source, ProductVariant target)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        if (db.Database.IsRelational() && db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Değişim notu yalnız paketin açık SQL işleminde hazırlanır.");
        if (batch.CreatedAt == default)
            throw new ArgumentException("Paketin kayıt anı boş.", nameof(batch));
        if (source.LicenseId != batch.LicenseId || target.LicenseId != batch.LicenseId)
            throw new ArgumentException("Paket, kaynak sipariş ve hedef aynı lisansta olmalı.", nameof(target));

        // Navigasyon yüklenmemişse çalışma anında boştur (bildirim null! ile).
        var product = (Product?)target.Product
            ?? throw new ArgumentException("Hedefin ürünü yüklenmedi; beden ve renk eksen rolünden okunur.", nameof(target));
        if (product.Id != target.ProductId || product.LicenseId != batch.LicenseId)
            throw new ArgumentException("Hedefin ürünü tutarsız.", nameof(target));
        if (source.ProductId != target.ProductId || source.ProductVariantId == target.Id)
            throw new ArgumentException("Değişim hedefi kaynakla aynı üründe farklı bir varyant olmalı.", nameof(target));

        var (size, color) = SizeAndColorOf(product, target);
        var note = new PendingExchange
        {
            LicenseId = batch.LicenseId,
            Id = Guid.NewGuid(),
            BatchId = batch.Id,
            SourceOrderId = source.Id,
            WpfCustomerId = batch.WpfCustomerId,
            ProductId = target.ProductId,
            ProductVariantId = target.Id,
            Size = size,
            Color = color,
            CreatedAt = batch.CreatedAt,
            Status = PendingExchangeStatus.Open,
        };
        db.PendingExchanges.Add(note);
        return note;
    }

    /// <summary>
    /// Aynı lisansın notunu iki son karardan birine kapatır ve notun bundan sonraki durumunu döner. Yalnız açık not
    /// güncellenir: koşul <see cref="PendingExchange.Status"/> jetonudur (WHERE açık), kapanış anı ve varsa kapatan
    /// eleman yazılır. Not zaten kapalıysa ya da yarışta başka bir karar önce kesinleştiyse hiçbir şey yazılmaz, güncel
    /// karar okunur. Dönen durum istenenle aynıysa karar geçerlidir (tekrarda ilk zaman ve kapatan korunur), farklıysa
    /// çatışmadır. Not yeniden açılmaz. Hedefin sonradan pasif ya da silinmiş olması kapatmayı engellemez.
    /// </summary>
    /// <param name="licenseId">Çağıranın çözdüğü lisans; başka lisansın notu bulunmaz.</param>
    /// <param name="id">Notun kimliği.</param>
    /// <param name="status"><see cref="PendingExchangeStatus.Dispatched"/> ya da
    /// <see cref="PendingExchangeStatus.Cancelled"/>.</param>
    /// <param name="operatorId">Kapatan eleman; sahip kapatıyorsa boş.</param>
    /// <param name="ct">İptal jetonu.</param>
    /// <exception cref="InvalidReturnException"><see cref="CodeInvalidStatus"/>: istenen durum son karar değil.</exception>
    /// <exception cref="KeyNotFoundException">Bu lisansta böyle bir not yok.</exception>
    public async Task<PendingExchangeStatus> CloseAsync(
        Guid licenseId, Guid id, PendingExchangeStatus status, Guid? operatorId, CancellationToken ct)
    {
        if (status is not (PendingExchangeStatus.Dispatched or PendingExchangeStatus.Cancelled))
            throw new InvalidReturnException(CodeInvalidStatus);

        // AsTracking: bağlamın varsayılanı ne olursa olsun UPDATE özgün durumla koşullansın.
        var note = await db.PendingExchanges.AsTracking()
                       .SingleOrDefaultAsync(p => p.LicenseId == licenseId && p.Id == id, ct)
                   ?? throw new KeyNotFoundException("Bekleyen değişim notu bulunamadı.");
        if (note.Status != PendingExchangeStatus.Open)
            return note.Status;

        note.Status = status;
        note.ClosedAt = DateTimeOffset.UtcNow;
        note.ClosedByOperatorId = operatorId;
        try
        {
            await db.SaveChangesAsync(ct);
            return status;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Kaybeden: yazmadan bırak, bağlam sonraki kayıtlar için temiz kalsın; kazananın kararını oku.
            db.Entry(note).State = EntityState.Detached;
            return await db.PendingExchanges.AsNoTracking()
                .Where(p => p.LicenseId == licenseId && p.Id == id)
                .Select(p => p.Status)
                .SingleAsync(ct);
        }
    }

    /// <summary>Eksen rolüne göre beden (izleyici ekseni) ve renk (satıcı ekseni); boş değer boş kalır.</summary>
    private static (string? Size, string? Color) SizeAndColorOf(Product product, ProductVariant variant)
    {
        string? size = null, color = null;
        Place(product.Axis1Name, product.Axis1Role, variant.Axis1Value);
        Place(product.Axis2Name, product.Axis2Role, variant.Axis2Value);
        return (size, color);

        void Place(string? axis, AxisRole? role, string? value)
        {
            if (axis is null || string.IsNullOrWhiteSpace(value)) return;
            if (role == AxisRole.Viewer) size = value;
            else if (role == AxisRole.Seller) color = value;
        }
    }
}
