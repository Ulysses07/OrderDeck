using System.Globalization;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.WhatsApp;

namespace OrderDeck.LicenseServer.Services.Returns;

/// <summary>
/// Kesinleşmiş iade bildirimini lisansın kayıttaki hattından gönderen Hangfire işi (iade planı 2026-12-16 G30).
///
/// <para><b>Ne gönderir:</b> yalnız paketin kayıt anında sabitlediği şablonu ve parametreleri (G09, G28). Not durumu,
/// bakiye ya da güncel satırlar okunmaz, metin yeniden üretilmez; notun son kararı (Gönderildi/İptal) işi tetiklemez.
/// Kopya ile giden metin aynıdır: saklı metin, sahip onaylı gövdenin saklı parametrelerle doldurulmuş hâli değilse
/// gönderilmez.</para>
///
/// <para><b>Durumlar</b> (<see cref="ReturnBatch.MessageStatus"/>): <c>Pending → Claimed → Sending → Sent</c>; eksikte
/// ya da kesin rette <c>CopyOnly</c>, sonucu bilinmeyen çağrıda <c>Unknown</c>. Her geçiş satırı yeniden okur ve
/// <see cref="ReturnBatch.MessageVersion"/> jetonuyla koşullu yazar: iki çalışan aynı kaydı okusa da yalnız biri
/// sahiplenir. Sahiplenme <see cref="ClaimDuration"/> sürelidir; yalnız süresi dolmuş <c>Claimed</c> yeni sahiplik
/// kimliğiyle yeniden alınır. <c>Sending</c>'e yalnız geçerli sahip (aynı kimlik, süresi dolmamış) geçer ve bu geçiş dış
/// çağrıdan hemen önce kalıcılaşır. <c>Sending</c>'den sonra hiçbir yol yeniden göndermez: çalışan sonucu yazamadan
/// düşerse kayıt <see cref="SendTimeout"/> sonra <c>Unknown</c> olur, sahip metni kopyalar.</para>
///
/// <para><b>Ne zaman gönderir:</b> gönderen gerçek sağlayıcıdır (günlük göndericisi değil), lisansın etkin hesabı
/// kayıttaki <see cref="ReturnSender"/> üçlüsünün aynısıdır, alıcı (paketin çapası, telefonu yoksa kişinin canlı bir
/// üyesi) silinmemiş, WhatsApp izni açık ve telefonu geçerli bir TR cep numarasıdır, şablon Meta'da sahip onaylı gövdeyle (ad, dil, gövde, parametre sayısı) onaylıdır.
/// Biri eksikse HTTP çağrısı yapılmadan <c>CopyOnly</c>. Meta'nın şablon listesi alınamazsa (geçici Graph hatası dahil)
/// onay eksik sayılır: kayıt <c>CopyOnly</c> olur ve kendiliğinden yeniden denenmez; sahip metni kopyalar, iş ikinci
/// kez göndermez. Saklı parametre dizisi yoksa (<c>null</c>) içerik eksiktir; parametresiz şablon boş dizi saklar.
/// Üçlü dış çağrıdan hemen önce
/// <see cref="WhatsAppMessagingService.SendTemplateAsync(Guid, string, WhatsAppTemplate, string, ReturnSender, CancellationToken)"/>
/// içinde yeniden doğrulanır; genel (yapılandırma) hesaba düşülmez.</para>
///
/// <para>Gönderim hatası satışı, iadeyi, notu ya da bakiyeyi değiştirmez: iş yalnız paketin gönderim alanlarını yazar.
/// Günlüğe alıcı, telefon, mesaj ya da hata metni yazılmaz; yalnız lisans, paket ve hata türü.</para>
/// </summary>
public sealed class ReturnNotificationJob
{
    public const string JobId = "return-notifications";

    /// <summary>Dakikada bir: kayıt dış çağrı yapmaz, kesinleşmiş mesajı yalnız bu süpürme gönderir.</summary>
    public const string Cron = "* * * * *";

    /// <summary>Sahiplenmenin süresi: doğrulama ve Meta'nın şablon listesi bu sürede biter. Dolunca başka çalışan alır.</summary>
    public static readonly TimeSpan ClaimDuration = TimeSpan.FromMinutes(5);

    /// <summary>
    /// <c>Sending</c>'in en uzun süresi; aşılırsa sonuç bilinmiyor sayılır. Gönderimin kendi bütçesinin (30 sn) ve kayıt
    /// yazımının çok üstünde: süre dolduğunda dış çağrı ya bitmiş ya da çalışan ölmüştür.
    /// </summary>
    public static readonly TimeSpan SendTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Bir koşuda işlenen en çok paket; kalanı sonraki dakikaya kalır.</summary>
    public const int BatchSize = 50;

    /// <summary><see cref="WaMessage.Origin"/> değeri.</summary>
    public const string Origin = "return";

    /// <summary>Taşıma katmanı hatası: istek gitti mi bilinmez (<see cref="CloudApiWhatsAppSender"/>).</summary>
    private const string NetworkError = "network";

    /// <summary>G09'un sahip onaylı gövdeleri (16.12); Meta'daki şablonun gövdesi bunlarla birebir aynı olmalı.</summary>
    private static readonly IReadOnlyDictionary<string, string> ApprovedBodies =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ReturnMessage.ExchangeTemplate] = ReturnMessage.ExchangeBody,
            [ReturnMessage.RefundTemplate] = ReturnMessage.RefundBody,
            [ReturnMessage.DamagedTemplate] = ReturnMessage.DamagedBody,
        };

    private readonly LicenseDbContext _db;
    private readonly WhatsAppAccountService _accounts;
    private readonly IWhatsAppTemplateCatalog _catalog;
    private readonly WhatsAppMessagingService _messaging;
    private readonly CustomerIdResolver _customers;
    private readonly PersonScopeReader _people;
    private readonly ILogger<ReturnNotificationJob> _log;
    private readonly TimeProvider _clock;

    /// <param name="clock">Sahiplenme ve gönderim sürelerinin saati. Varsayılan <see cref="TimeProvider.System"/>;
    /// testler ilerletilen saat verir.</param>
    public ReturnNotificationJob(
        LicenseDbContext db,
        WhatsAppAccountService accounts,
        IWhatsAppTemplateCatalog catalog,
        WhatsAppMessagingService messaging,
        CustomerIdResolver customers,
        PersonScopeReader people,
        ILogger<ReturnNotificationJob> log,
        TimeProvider? clock = null)
    {
        _db = db;
        _accounts = accounts;
        _catalog = catalog;
        _messaging = messaging;
        _customers = customers;
        _people = people;
        _log = log;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Süresi aşılmış gönderimleri <c>Unknown</c> yapar, sonra bekleyen ve süresi dolmuş sahiplenmeleri işler.</summary>
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    public async Task RunAsync(CancellationToken ct)
    {
        await ExpireStaleSendsAsync(ct);

        var now = _clock.GetUtcNow();
        var due = await _db.ReturnBatches.AsNoTracking()
            .Where(b => b.MessageStatus == ReturnMessageStatus.Pending
                        || (b.MessageStatus == ReturnMessageStatus.Claimed && b.MessageClaimExpiresAt <= now))
            .OrderBy(b => b.CreatedAt).ThenBy(b => b.Id)
            .Select(b => new { b.LicenseId, b.Id })
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var key in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await DeliverAsync(key.LicenseId, key.Id, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // İstisna metni yazılmaz: SQL tekillik hatası anahtar değerini (telefon) taşıyabilir.
                _log.LogWarning(
                    "İade bildirimi işlenemedi ({Error}); paket sonraki koşuya ya da gönderim süresine kalır " +
                    "(license={License}, batch={Batch})", ex.GetType().Name, key.LicenseId, key.Id);
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>
    /// Gönderim süresi aşılmış <c>Sending</c> kayıtlarını <c>Unknown</c> yapar. Dış çağrı gitmiş olabilir: kendiliğinden
    /// yeniden gönderilmez, sahip ekrandaki metni görür.
    /// </summary>
    private async Task ExpireStaleSendsAsync(CancellationToken ct)
    {
        var cutoff = _clock.GetUtcNow() - SendTimeout;
        var stale = await _db.ReturnBatches.AsNoTracking()
            .Where(b => b.MessageStatus == ReturnMessageStatus.Sending
                        && (b.MessageSendStartedAt == null || b.MessageSendStartedAt <= cutoff))
            .OrderBy(b => b.MessageSendStartedAt).ThenBy(b => b.Id)
            .Select(b => new { b.LicenseId, b.Id })
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var key in stale)
        {
            var expired = await TransitionAsync(
                key.LicenseId, key.Id,
                (b, now) => b.MessageStatus == ReturnMessageStatus.Sending
                            && (b.MessageSendStartedAt is null || b.MessageSendStartedAt <= now - SendTimeout),
                (b, _) => b.MessageStatus = ReturnMessageStatus.Unknown,
                ct);
            if (expired is not null)
                _log.LogWarning(
                    "İade bildiriminin gönderim sonucu bilinmiyor, yeniden gönderilmez (license={License}, batch={Batch})",
                    key.LicenseId, key.Id);
        }
    }

    /// <summary>Tek paketi sahiplenir, doğrular, dış çağrıdan hemen önce <c>Sending</c> yazar, gönderir ve sonucu yazar.</summary>
    private async Task DeliverAsync(Guid licenseId, Guid id, CancellationToken ct)
    {
        var claimId = Guid.NewGuid();
        var batch = await TransitionAsync(
            licenseId, id,
            (b, now) => b.MessageStatus == ReturnMessageStatus.Pending
                        || (b.MessageStatus == ReturnMessageStatus.Claimed && b.MessageClaimExpiresAt <= now),
            (b, now) =>
            {
                b.MessageStatus = ReturnMessageStatus.Claimed;
                b.MessageClaimId = claimId;
                b.MessageClaimExpiresAt = now + ClaimDuration;
            },
            ct);
        if (batch is null)
            return; // Başka çalışan aldı ya da kayıt artık beklemede değil.

        var (delivery, skipped) = await PlanAsync(batch, ct);
        if (delivery is null)
        {
            var copyOnly = await TransitionAsync(
                licenseId, id,
                (b, _) => b.MessageStatus == ReturnMessageStatus.Claimed && b.MessageClaimId == claimId,
                (b, _) => b.MessageStatus = ReturnMessageStatus.CopyOnly,
                ct);
            if (copyOnly is not null)
                _log.LogInformation(
                    "İade bildirimi gönderilmedi, metin kopyaya bırakıldı ({Reason}) (license={License}, batch={Batch})",
                    skipped, licenseId, id);
            return;
        }

        // Dış çağrıdan hemen önce, yalnız geçerli sahip: süresi dolan sahip burada durur, kaydı yenisi alır.
        var started = await TransitionAsync(
            licenseId, id,
            (b, now) => b.MessageStatus == ReturnMessageStatus.Claimed && b.MessageClaimId == claimId
                        && b.MessageClaimExpiresAt > now,
            (b, now) =>
            {
                b.MessageStatus = ReturnMessageStatus.Sending;
                b.MessageSendStartedAt = now;
            },
            ct);
        if (started is null)
            return;

        // Sending kalıcı: bundan sonra iptal jetonu geçirilmez. Gönderim kendi bütçesiyle biter, sonuç her durumda
        // yazılmaya çalışılır; yazılamazsa kayıt Sending'de kalır ve süre dolunca Unknown olur.
        WhatsAppMessagingService.SendOutcome outcome;
        try
        {
            // Katalog çağrısı ve sahiplik geçişi sırasında izin, asıl kayıt veya telefon değişebilir.
            outcome = await _messaging.SendTemplateAsync(
                licenseId, delivery.Recipient.Phone, delivery.Template, Origin, delivery.Sender, CancellationToken.None,
                async () => await RecipientAsync(started, CancellationToken.None) == delivery.Recipient);
        }
        catch (Exception ex)
        {
            _log.LogWarning(
                "İade bildiriminin gönderimi yarıda kaldı ({Error}); sonuç bilinmiyor (license={License}, batch={Batch})",
                ex.GetType().Name, licenseId, id);
            await FinishAsync(licenseId, id, claimId, ReturnMessageStatus.Unknown, providerMessageId: null);
            return;
        }

        var status = outcome.Ok ? ReturnMessageStatus.Sent
            : IsUncertain(outcome) ? ReturnMessageStatus.Unknown
            : ReturnMessageStatus.CopyOnly;
        string? providerMessageId = null;
        if (outcome.Ok && outcome.MessageId is { } rowId)
            providerMessageId = await _db.WaMessages.AsNoTracking()
                .Where(m => m.Id == rowId)
                .Select(m => m.WamId)
                .SingleOrDefaultAsync(CancellationToken.None);
        await FinishAsync(licenseId, id, claimId, status, providerMessageId);
    }

    /// <summary>
    /// Gönderim planı: alıcının wa_id biçimli telefonu, paketin saklı şablonu ve kayıttaki hat. Koşullardan biri eksikse
    /// plan boş ve <c>Reason</c> eksik koşulun kişisel veri taşımayan adıdır; çağıran HTTP çağrısı yapmadan
    /// <c>CopyOnly</c> yazar.
    /// </summary>
    private async Task<(Delivery? Delivery, string Reason)> PlanAsync(ReturnBatch batch, CancellationToken ct)
    {
        if (batch.MessageText is not { } text
            || batch.TemplateName is not { } name
            || batch.TemplateLanguageCode is not { } language
            || batch.TemplateParams is not { } parameters)
            return (null, "content");
        if (batch.SenderAccountId is not { } accountId
            || batch.SenderWabaId is not { } wabaId
            || batch.SenderPhoneNumberId is not { } phoneNumberId)
            return (null, "no-line");

        // Saklı içerik G09'un sahip onaylı metnine karşılık gelmeli: kopya ile giden aynı metin.
        if (!ApprovedBodies.TryGetValue(name, out var body) || language != ReturnMessage.LanguageCode)
            return (null, "content");
        var (count, unsupported) = WhatsAppTemplateShape.CountBodyParams(body);
        if (unsupported is not null || count != parameters.Length || Render(body, parameters) != text)
            return (null, "content");

        if (!_messaging.HasRealProvider)
            return (null, "provider");

        // Hat: aynı lisansın etkin hesabı, kayıttaki üçlü. Genel hesaba düşülmez.
        var account = await _accounts.GetActiveByLicenseAsync(batch.LicenseId, ct);
        if (account is null || account.Id != accountId || account.WabaId != wabaId
            || account.PhoneNumberId != phoneNumberId)
            return (null, "line-changed");
        var waba = await _accounts.ResolveWabaContextAsync(batch.LicenseId, ct);
        if (waba is null || waba.WabaId != wabaId)
            return (null, "line-changed");

        var recipient = await RecipientAsync(batch, ct);
        if (recipient is null)
            return (null, "customer");

        // Meta'da onaylı: ad, dil, gövde ve parametre sayısı sahip onaylı metinle aynı.
        var listed = await _catalog.ListApprovedAsync(waba.WabaId, waba.AccessToken, ct);
        if (!listed.Ok || listed.Value is null)
            return (null, "template-list");
        var approved = listed.Value.Any(t =>
            string.Equals(t.Status, "APPROVED", StringComparison.OrdinalIgnoreCase)
            && t.UnsupportedReason is null
            && string.Equals(t.Name, name, StringComparison.Ordinal)
            && string.Equals(t.Language, language, StringComparison.Ordinal)
            && string.Equals(t.BodyText, body, StringComparison.Ordinal)
            && t.ParameterCount == parameters.Length);
        if (!approved)
            return (null, "template");

        return (new Delivery(
            recipient, new WhatsAppTemplate(name, language, parameters), new ReturnSender(accountId, wabaId, phoneNumberId)),
            "");
    }

    /// <summary>
    /// Paketin çapası (temsil satırı) asıl kayda çözülür (sonradan birleşmiş olabilir); önce onun telefonu. Çapada geçerli
    /// ve izinli telefon yoksa kişinin canlı üyelerinden temsil sırasıyla (<see cref="PersonRepresentativeRule.Order"/>)
    /// ilk geçerli ve izinli telefon (birleşik müşteri spec'i 2026-12-21 §7.3; masaüstü <c>PaymentPerson.ContactPhone</c>
    /// ilkesi). Silinmiş (KVKK) ya da WhatsApp izni kapalı üyeye ve geçerli TR cep numarası olmayan telefona gönderilmez.
    /// Alıcının müşterisi telefonun alındığı üyedir; dönen telefon wa_id biçimindedir.
    /// </summary>
    private async Task<Recipient?> RecipientAsync(ReturnBatch batch, CancellationToken ct)
    {
        var canonical = await _customers.CanonicalOfAsync(batch.LicenseId, batch.WpfCustomerId, ct);
        if (await ContactAsync(batch.LicenseId, [canonical], ct) is { } own)
            return own;

        var person = await _people.ReadAsync(batch.LicenseId, canonical.ToString("N"), ct);
        var others = person.Members.Where(m => !m.Purged && m.Id != canonical).Select(m => m.Id).ToList();
        return others.Count == 0 ? null : await ContactAsync(batch.LicenseId, others, ct);
    }

    /// <summary>Verilen asıl kayıtlardan, verilen sırayla, silinmemiş, WhatsApp izinli ve geçerli telefonlu ilki.</summary>
    private async Task<Recipient?> ContactAsync(Guid licenseId, IReadOnlyList<Guid> ordered, CancellationToken ct)
    {
        var rows = new Dictionary<Guid, (string? Phone, bool Consent, bool Purged)>();
        foreach (var chunk in ordered.Chunk(1000).Select(c => c.ToList()))
            foreach (var p in await _db.WpfCustomerProjections.AsNoTracking()
                         .Where(p => p.LicenseId == licenseId && chunk.Contains(p.Id) && p.MergedIntoId == null)
                         .Select(p => new { p.Id, p.Phone, p.WhatsAppConsent, p.PurgedAt })
                         .ToListAsync(ct))
                rows[p.Id] = (p.Phone, p.WhatsAppConsent, p.PurgedAt is not null);

        foreach (var id in ordered)
            if (rows.TryGetValue(id, out var row) && row is { Purged: false, Consent: true }
                && LabelRuleApplier.ToConversationPhone(row.Phone) is { Length: > 0 } phone)
                return new Recipient(id, phone);
        return null;
    }

    /// <summary>Dış çağrının sonucunu yazar; yalnız aynı sahip ve hâlâ <c>Sending</c> ise (geç kalan sonuç ezmez).</summary>
    private Task<ReturnBatch?> FinishAsync(
        Guid licenseId, Guid id, Guid claimId, ReturnMessageStatus status, string? providerMessageId) =>
        TransitionAsync(
            licenseId, id,
            (b, _) => b.MessageStatus == ReturnMessageStatus.Sending && b.MessageClaimId == claimId,
            (b, _) =>
            {
                b.MessageStatus = status;
                b.ProviderMessageId = providerMessageId;
            },
            CancellationToken.None);

    /// <summary>
    /// Tek geçiş: satırı yeniden okur, koşul tutarsa değiştirir, <see cref="ReturnBatch.MessageVersion"/>'ı artırır ve
    /// jetonla kaydeder (UPDATE … WHERE MessageVersion = okunan). Rakip önce yazdıysa ya da koşul tutmuyorsa boş döner.
    /// Bağlam her geçişten önce ve sonra temizlenir: gönderimin yazamadığı satırlar ya da izlenen eski hesap değerleri
    /// sonraki yazıma karışmaz. Dönen kayıt izlenmeyen bir görüntüdür.
    /// </summary>
    private async Task<ReturnBatch?> TransitionAsync(
        Guid licenseId, Guid id,
        Func<ReturnBatch, DateTimeOffset, bool> allowed,
        Action<ReturnBatch, DateTimeOffset> apply,
        CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        try
        {
            var batch = await _db.ReturnBatches.AsTracking()
                .SingleOrDefaultAsync(b => b.LicenseId == licenseId && b.Id == id, ct);
            var now = _clock.GetUtcNow();
            if (batch is null || !allowed(batch, now))
                return null;

            apply(batch, now);
            batch.MessageVersion++;
            await _db.SaveChangesAsync(ct);
            return batch;
        }
        catch (DbUpdateConcurrencyException)
        {
            return null;
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Mesaj kimliği eksik başarı, taşıma hatası ve gövdesiz 5xx yanıtında sonuç belirsizdir. Meta'nın hata
    /// gövdesi taşıyan yanıtı kesin rettir; 5xx durumla gelen geçici Meta hatası da (ör. hizmet kullanılamıyor) böyle
    /// sayılır, çünkü <see cref="WhatsAppMessagingService.SendOutcome"/> HTTP durumunu taşımaz. İki hâlde de kendiliğinden
    /// yeniden gönderim yoktur; yalnız gösterilen durum (<c>CopyOnly</c> ya da <c>Unknown</c>) farklıdır.
    /// </summary>
    private static bool IsUncertain(WhatsAppMessagingService.SendOutcome outcome) =>
        outcome.ErrorCode is NetworkError or WhatsAppSendResult.Unconfirmed
        || (int.TryParse(outcome.ErrorCode, NumberStyles.None, CultureInfo.InvariantCulture, out var http)
            && http is >= 500 and <= 599);

    /// <summary>Gövdenin <c>{{n}}</c> yer tutucularını sıralı parametrelerle doldurur (G09'un metin kuralı).</summary>
    private static string Render(string body, IReadOnlyList<string> parameters)
    {
        var text = body;
        for (var i = 0; i < parameters.Count; i++)
            text = text.Replace(
                "{{" + (i + 1).ToString(CultureInfo.InvariantCulture) + "}}", parameters[i], StringComparison.Ordinal);
        return text;
    }

    private sealed record Recipient(Guid Customer, string Phone);
    private sealed record Delivery(Recipient Recipient, WhatsAppTemplate Template, ReturnSender Sender);
}
