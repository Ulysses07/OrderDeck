using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Privacy;

namespace OrderDeck.LicenseServer.Services.Sms;

/// <summary>Panelde gösterilen gönderici kimliği.</summary>
/// <param name="Status">"no-account" (lisansın Netgsm hesabı yok) | "none" (kimlik beyan edilmemiş) | "ok" |
/// "brand-changed" (beyandan sonra hesabın markası değişti; alanlar ve satır formu doldurmak için yine döner). "none" saklanan TCKN çözülemediğinde de döner; o durumda Kind,
/// FullName ve ContactPhone dolu, TaxNumber ile SmsLine null'dur.</param>
/// <param name="Kind">"tacir" | "esnaf".</param>
/// <param name="TaxNumber">VKN ya da çözülmüş TCKN.</param>
/// <param name="ContactPhone">E.164.</param>
/// <param name="SmsLine">SMS'e eklenecek kimlik + iletişim satırı.</param>
public sealed record SenderIdentityView(string Status, string? Kind, string? MersisNo, string? FullName,
    string? TaxNumber, string? ContactPhone, string? SmsLine);

/// <summary>
/// Gönderici kimliği kaydı (spec 2026-12-25 §6.3): beyanı yazar, panel için okur, kampanya açılışına SMS'e eklenecek
/// satırı verir.
///
/// <para><b>Hesap satırına dokunmaz.</b> <see cref="NetgsmAccount.UpdatedAt"/> eşzamanlılık jetonu; Netgsm kaydı
/// (<c>PanelNetgsmAccountController.SaveAsync</c>) ve gönderim işi ona dayanıyor. Hesap yalnız izlenmeden okunur,
/// kimlik satırı ona yalnız yabancı anahtarla bağlanır.</para>
/// </summary>
public sealed class SmsSenderIdentityService(LicenseDbContext db, TcknProtector tckn)
{
    private sealed record AccountRef(Guid Id, string BrandCode);

    public async Task<SenderIdentityView> GetViewAsync(Guid licenseId, CancellationToken ct)
    {
        var account = await FindAccountAsync(licenseId, ct);
        if (account is null) return StatusOnly("no-account");

        var row = await db.SmsSenderIdentities.AsNoTracking()
            .FirstOrDefaultAsync(i => i.NetgsmAccountId == account.Id, ct);
        return row is null ? StatusOnly("none") : ToView(row, account.BrandCode);
    }

    /// <summary>Kampanyaya kopyalanacak kimlik satırı. Null: satır yok, beyan <paramref name="brandCode"/>'a ait
    /// değil ya da satır SMS satırını kuramıyor (çözülemeyen TCKN).</summary>
    public async Task<string?> ResolveLineAsync(Guid licenseId, string brandCode, CancellationToken ct)
    {
        var row = await db.SmsSenderIdentities.AsNoTracking()
            .FirstOrDefaultAsync(i => i.NetgsmAccount.LicenseId == licenseId, ct);
        if (row is null || !string.Equals(row.BrandCode, brandCode, StringComparison.Ordinal)) return null;
        return ValuesOf(row) is { } values ? SmsSenderIdentityRules.SmsLine(values) : null;
    }

    /// <summary>Beyanı yazar (ilk kayıt ya da üstüne) ve hesabın bugünkü markasıyla damgalar. Null: lisansın Netgsm
    /// hesabı yok. <paramref name="values"/> doğrulanmış gelir
    /// (<see cref="SmsSenderIdentityRules.Validate"/>).</summary>
    public async Task<SenderIdentityView?> UpsertAsync(Guid licenseId, SenderIdentityValues values, CancellationToken ct)
    {
        var account = await FindAccountAsync(licenseId, ct);
        if (account is null) return null;

        var row = await db.SmsSenderIdentities.FirstOrDefaultAsync(i => i.NetgsmAccountId == account.Id, ct);
        if (row is null)
        {
            // Yalnız yabancı anahtar: gezinme özelliği atanırsa hesap da bağlama girer.
            row = new SmsSenderIdentity { NetgsmAccountId = account.Id };
            db.SmsSenderIdentities.Add(row);
        }

        // Her alan yazılır: tür değişince eski türün alanı satırda kalmasın.
        row.Kind = values.Kind;
        row.MersisNo = values.MersisNo;
        row.FullName = values.FullName;
        row.Vkn = values.Vkn;
        row.TcknProtected = tckn.Protect(values.Tckn);
        row.ContactPhone = values.ContactPhoneE164;
        row.BrandCode = account.BrandCode;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        return ToView(row, account.BrandCode);
    }

    private Task<AccountRef?> FindAccountAsync(Guid licenseId, CancellationToken ct)
        => db.NetgsmAccounts.AsNoTracking()
            .Where(a => a.LicenseId == licenseId)
            .Select(a => new AccountRef(a.Id, a.BrandCode))
            .FirstOrDefaultAsync(ct);

    private SenderIdentityView ToView(SmsSenderIdentity row, string accountBrandCode)
    {
        var values = ValuesOf(row);
        // Çözülemeyen TCKN (anahtar kaybı): satır SMS satırını kuramaz, beyan yok sayılır ve panel yeniden ister.
        // Okunabilen alanlar formu doldurmak için döner.
        var status = values is null ? "none"
            : string.Equals(row.BrandCode, accountBrandCode, StringComparison.Ordinal) ? "ok"
            : "brand-changed";
        return new SenderIdentityView(
            status,
            row.Kind == SmsSenderKind.Tacir ? "tacir" : "esnaf",
            row.MersisNo,
            row.FullName,
            values is null ? null : values.Vkn ?? values.Tckn,
            row.ContactPhone,
            values is null ? null : SmsSenderIdentityRules.SmsLine(values));
    }

    /// <summary>Satırdan SMS satırının girdisi. Null: esnafın şifreli TCKN'si çözülemedi; "TCKN:" sonrası boş bir satır
    /// SMS'e girmemeli.</summary>
    private SenderIdentityValues? ValuesOf(SmsSenderIdentity row)
    {
        string? plainTckn = null;
        if (row.Kind == SmsSenderKind.Esnaf && row.Vkn is null)
        {
            plainTckn = tckn.Unprotect(row.TcknProtected);
            if (plainTckn is null) return null;
        }
        return new SenderIdentityValues(row.Kind, row.MersisNo, row.FullName, row.Vkn, plainTckn, row.ContactPhone);
    }

    private static SenderIdentityView StatusOnly(string status) => new(status, null, null, null, null, null, null);
}
