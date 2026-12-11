using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Services.ShopperLinking;
using OrderDeck.PdfParsing;

namespace OrderDeck.LicenseServer.Services.ShopperPayments;

public sealed record SubmitInput(
    Guid ShopperId,
    Guid LicenseId,
    byte[] PdfBytes,
    decimal? OverrideAmount,
    string? OverridePayerName,
    DateTimeOffset? OverridePaidAt,
    string? OverrideReferansNo,
    string IpAddress,
    string UserAgent);

public sealed record SubmitResult(
    Guid PaymentId,
    string[] FraudFlags,
    string ParserConfidence,
    PdfDekontParser.ParseResult ParserResult);

public sealed class SubmitFailureException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }

    public SubmitFailureException(int statusCode, string errorCode, string? detail = null)
        : base(detail ?? errorCode)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }
}

public sealed class ShopperPaymentSubmissionService
{
    // ── DB sınırlarının aynası ────────────────────────────────────────────────
    // Kaynak: LicenseDbContext, Payment ve PaymentSubmissionAudit eşlemeleri.
    // Bu sabitler oradaki HasMaxLength/HasPrecision değerleriyle AYNI kalmalı;
    // biri değişip diğeri kalırsa aradaki fark yine SaveChanges'te patlar.
    private const int MaxPayerNameLength = 200;
    private const int MaxReferansNoLength = 64;
    private const int MaxRecipientNameLength = 200;
    private const int MaxIbanLength = 34;
    private const int MaxUserAgentLength = 512;
    private const int MaxOutcomeLength = 40;

    /// <summary>decimal(18,2)'nin taşıdığı en büyük değer.</summary>
    private const decimal MaxAmount = 9_999_999_999_999_999.99m;

    /// <summary>
    /// Dekont tarihi için ileri yön toleransı. İstemci saati sunucudan biraz
    /// ileri olabilir; ama bir ödeme "yarın" yapılmış olamaz.
    /// </summary>
    private static readonly TimeSpan PaidAtFutureSkew = TimeSpan.FromDays(1);

    private readonly LicenseDbContext _db;
    private readonly IShopperPaymentRateLimiter _rateLimiter;
    private readonly IShopperPaymentStorage _storage;
    private readonly IPdfDekontParser _parser;
    private readonly INotificationSender _notificationSender;
    private readonly ILogger<ShopperPaymentSubmissionService> _log;

    public ShopperPaymentSubmissionService(
        LicenseDbContext db,
        IShopperPaymentRateLimiter rateLimiter,
        IShopperPaymentStorage storage,
        IPdfDekontParser parser,
        INotificationSender notificationSender,
        ILogger<ShopperPaymentSubmissionService> log)
    {
        _db = db;
        _rateLimiter = rateLimiter;
        _storage = storage;
        _parser = parser;
        _notificationSender = notificationSender;
        _log = log;
    }

    /// <summary>
    /// Dekont gönderimi. Sonuç ne olursa olsun <b>bir deneme kaydı</b> bırakır
    /// (bkz. <see cref="PaymentSubmissionAudit"/>): oran sınırının saydığı
    /// defter o tablo, ve yalnız başarılar yazılırken sınır hiç bağlamıyordu.
    ///
    /// <para>Sınırın kendisi en başta, ayrıştırmadan da yüklemeden de önce
    /// sorgulanıyor — engellenmiş bir alıcıya PDF ayrıştırmak, sınırın önlemeye
    /// çalıştığı işi yapmak olurdu. Sınıra takılan istek kayıt BIRAKMIYOR:
    /// bıraksaydı, ısrarla deneyen istemci kendi penceresini durmadan tazeler
    /// ve saatlik sınır kayan pencere olmaktan çıkıp süresiz yasağa
    /// dönüşürdü.</para>
    /// </summary>
    public async Task<SubmitResult> SubmitAsync(SubmitInput input, CancellationToken ct)
    {
        var rlReason = await _rateLimiter.CheckAsync(input.ShopperId, input.LicenseId, ct);
        if (rlReason is not null)
            throw new SubmitFailureException(429, rlReason);

        try
        {
            return await SubmitCoreAsync(input, ct);
        }
        catch (SubmitFailureException ex)
        {
            await RecordRejectedAttemptAsync(input, ex.ErrorCode);
            throw;
        }
    }

    private async Task<SubmitResult> SubmitCoreAsync(SubmitInput input, CancellationToken ct)
    {
        // 1. Magic byte check
        if (input.PdfBytes.Length < 5
            || input.PdfBytes[0] != (byte)'%'
            || input.PdfBytes[1] != (byte)'P'
            || input.PdfBytes[2] != (byte)'D'
            || input.PdfBytes[3] != (byte)'F'
            || input.PdfBytes[4] != (byte)'-')
            throw new SubmitFailureException(400, "invalid-pdf", "PDF magic byte mismatch");

        // 1b. İstemcinin gönderdiği override alanları — parse ve YÜKLEMEDEN önce.
        //
        // Buradaki her kontrol bir DB kısıtının aynası. Kontrol yokken fazladan
        // uzun bir değer ta SaveChanges'e kadar gidiyordu: o noktada PDF çoktan
        // R2'ye yazılmış oluyor, hata sınıflandırılamadığı için kullanıcı 500
        // görüyor, nesne de en iyi ihtimalle geri siliniyordu. Yani her kötü
        // istek bir yazma + bir silme maliyeti üretiyordu.
        //
        // Override'lar İSTEMCİNİN beyanı olduğu için burada reddediliyor (400):
        // sınırı aşan değeri sessizce kırpmak, kullanıcının yazdığından farklı
        // bir ödeme kaydı oluşturmak olurdu. Parser çıktısı ise (adım 6b)
        // kırpılıyor — orası beyan değil, tahmin.
        ValidateOverrides(input);

        // 2. Oran sınırı SubmitAsync'te, bu metoda girmeden önce sorgulandı.

        // 3. Parser
        PdfDekontParser.ParseResult parseResult;
        try
        {
            parseResult = _parser.Parse(input.PdfBytes);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "PDF parse failed for shopper={Shopper}", input.ShopperId);
            throw new SubmitFailureException(400, "invalid-pdf", "PDF parse failed");
        }

        // 4. Confidence
        var confidence = ParserConfidenceCalculator.Compute(parseResult);

        // 5. PdfHash duplicate (cross-tenant + same-tenant)
        var existingByHash = await _db.Payments
            .Where(p => p.PdfHash == parseResult.PdfHash)
            .Select(p => new { p.Id, p.LicenseId, p.ShopperId })
            .FirstOrDefaultAsync(ct);
        if (existingByHash is not null)
        {
            if (existingByHash.LicenseId == input.LicenseId && existingByHash.ShopperId == input.ShopperId)
                throw new SubmitFailureException(409, "duplicate-dekont");
            throw new SubmitFailureException(409, "cross-tenant-duplicate");
        }

        // 6. Effective fields (client override priority)
        var effPayer = input.OverridePayerName ?? parseResult.PayerName;
        var effAmount = input.OverrideAmount ?? parseResult.Amount;
        var effPaidAt = input.OverridePaidAt
            ?? (parseResult.PaidAt.HasValue
                ? new DateTimeOffset(parseResult.PaidAt.Value, TimeSpan.Zero)
                : (DateTimeOffset?)null);
        var effRef = input.OverrideReferansNo ?? parseResult.ReferansNo;

        // 6b. Parser çıktısını DB sınırlarına indir.
        //
        // Override doğrulanmış durumda, dolayısıyla buradaki düzeltmeler yalnız
        // PARSER'dan gelen değerlere dokunuyor. Parser'ın isim yakalayan
        // regex'leri açık uçlu (`(...)+?` + sonlandırıcı olarak `$`), yani
        // biçimsiz ya da kasten hazırlanmış bir PDF 200 karakteri aşan bir
        // "isim" üretebiliyor. Bu bir beyan değil, kötü bir çıkarım: dekontun
        // tamamını reddetmek yerine kırpılıyor — zaten yayıncı kaydı elle
        // gözden geçiriyor ve PDF'in kendisi de kayıtta duruyor.
        effPayer = Clamp(effPayer, MaxPayerNameLength);
        effRef = Clamp(effRef, MaxReferansNoLength);
        var recipientIban = Clamp(parseResult.RecipientIban, MaxIbanLength);
        var recipientName = Clamp(parseResult.RecipientName, MaxRecipientNameLength);

        // Sayı ve tarihte kırpmanın karşılığı yok: yarısı kesilmiş bir tutar
        // uydurma bir tutardır. Sütuna sığmayan parser çıktısı "okunamadı"
        // sayılıp düşürülüyor — aşağıdaki `?? 0m` / `?? now` yedeği zaten bu
        // durum için var ve güven puanı da eksik alanı hesaba katıyor.
        if (effAmount is { } amt && (amt < 0m || amt > MaxAmount)) effAmount = null;
        if (effPaidAt is { } pd && pd > DateTimeOffset.UtcNow + PaidAtFutureSkew) effPaidAt = null;

        // 7. MetadataHash (soft duplicate)
        var metadataHash = ComputeMetadataHash(effAmount, effPayer, effPaidAt, effRef, recipientIban);
        var flags = new List<string>();
        var metadataDup = await _db.Payments
            .AnyAsync(p => p.LicenseId == input.LicenseId
                && p.MetadataHash == metadataHash, ct);
        if (metadataDup) flags.Add("metadata-duplicate");

        // 8. TC > 9990 check
        if (effAmount.HasValue && effAmount.Value > 9990m)
        {
            var shopper = await _db.Shoppers
                .Where(s => s.Id == input.ShopperId)
                .Select(s => new { s.TcProtected })
                .FirstOrDefaultAsync(ct);
            if (shopper?.TcProtected is null)
                throw new SubmitFailureException(400, "tc-required",
                    "Amount > 9990 TL requires TC kimlik no in profile");
        }

        // 9. IBAN match
        var license = await _db.Licenses
            .Where(l => l.Id == input.LicenseId)
            .Select(l => new { l.PaymentIban, l.CustomerId })
            .FirstOrDefaultAsync(ct);
        if (license?.PaymentIban is null)
        {
            flags.Add("no-iban-baseline");
        }
        else
        {
            var ibanA = NormalizeIban(license.PaymentIban);
            var ibanB = NormalizeIban(recipientIban ?? "");
            if (ibanA != ibanB) flags.Add("iban-mismatch");
        }

        // 10. Low confidence flag
        if (confidence == "Low") flags.Add("low-confidence");

        // 11. Upload to R2
        var objectKey = $"{ShopperPaymentKeys.LicensePrefix(input.LicenseId)}{Guid.NewGuid():N}.pdf";
        await _storage.UploadAsync(objectKey, input.PdfBytes, "application/pdf", ct);

        // 12. Persist Payment + Audit
        //
        // Dekontun müşterisi (Payment.WpfCustomerId; spec 2026-10-10 §2.3, S2b planı Karar 11) türetme kuralıyla, yüklemeden
        // SONRA ve kayıttan hemen önce çözülür: yükleme saniyeler sürebilir, çözümle kayıt arasındaki pencere dar kalsın.
        // Kayıttan sonra koşul yeniden sınanır (12b). Okuma düşerse nesne kayıt hatasındaki gibi geri silinir (aşağıdaki
        // gerekçe: hiçbir satırın göstermediği dekont KVKK silmesinden kaçar).
        DerivedCustomer? derived;
        try
        {
            derived = await ShopperCustomerResolver.DeriveAsync(_db, input.LicenseId, input.ShopperId, ct);
        }
        catch
        {
            await TryDeleteOrphanAsync(objectKey, ct);
            throw;
        }

        var paymentId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var fraudFlagsString = string.Join(",", flags);

        _db.Payments.Add(new Payment
        {
            Id = paymentId,
            LicenseId = input.LicenseId,
            ShopperId = input.ShopperId,
            PayerName = effPayer ?? "",
            Amount = effAmount ?? 0m,
            PaidAt = effPaidAt ?? now,
            ReferansNo = effRef ?? "",
            Status = PaymentStatus.Pending,
            ShipmentDirective = ShipmentDirective.Normal,
            MediaObjectKey = objectKey,
            MediaContentType = "application/pdf",
            PdfHash = parseResult.PdfHash,
            MetadataHash = metadataHash,
            RecipientIban = recipientIban,
            RecipientName = recipientName,
            FraudFlags = fraudFlagsString,
            ParserConfidence = confidence,
            WpfCustomerId = derived?.CustomerId,
            CreatedAt = now,
            UpdatedAt = now,
        });

        _db.PaymentSubmissionAudits.Add(new PaymentSubmissionAudit
        {
            Id = Guid.NewGuid(),
            PaymentId = paymentId,
            ShopperId = input.ShopperId,
            LicenseId = input.LicenseId,
            IpAddress = input.IpAddress,
            // User-Agent tamamen istemcinin elinde ve sütun 512 NVARCHAR.
            // 600 karakterlik bir header göndermek, bu satıra kadar gelen her
            // isteği (PDF parse + R2 yazma dahil) 500'e çeviriyordu — dekont
            // yüklemeyi uzaktan bozmanın en ucuz yolu buydu. Kimlik değil iz
            // kaydı olduğu için isteği reddetmek yerine kırpılıyor.
            UserAgent = Clamp(input.UserAgent, MaxUserAgentLength) ?? "",
            FraudFlags = fraudFlagsString,
            ParserConfidence = confidence,
            ParserRawText = parseResult.RawText,
            Outcome = SubmissionOutcomes.Ok,
            CreatedAt = now,
        });

        // Adım 5'teki mükerrer kontrolü ile bu insert arasında pencere var:
        // aynı dekontu iki kez yollayan istemci (ya da timeout sonrası yeniden
        // deneyen uygulama) iki isteği paralel çalıştırırsa ikisi de kontrolü
        // geçer, hakem olarak yalnız unique index kalır. O da patladığında iki
        // şey oluyordu: (a) kullanıcı "bu dekont zaten yüklü" yerine 500
        // görüyordu, (b) R2'ye yüklenmiş PDF'e artık hiçbir satır işaret
        // etmediği için YETİM kalıyordu — ve yetim nesne KVKK silmesinden de
        // kaçıyor, çünkü ShopperPurgeService dekontları Payment.MediaObjectKey
        // üzerinden buluyor.
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            await TryDeleteOrphanAsync(objectKey, ct);
            throw await ClassifyWriteFailureAsync(input, parseResult.PdfHash, effRef ?? "", ex, ct);
        }

        // 12b. Çözümle kayıt arasında bağı kesen bir yol commit olduysa (silme, ReproveLinksAsync, birleştirme işi) dekont
        //      kesilen bağın müşterisinde kalmaz (S2b planı Karar 11). Dekont kaydedildi: düşerse yanıt değişmez (13'ün deseni);
        //      log yalnız Id, istisna türü ve yığın izi (ileti SQL parametresi taşıyabilir).
        if (derived is { CustomerId: not null } bond)
        {
            try
            {
                await ShopperCustomerResolver.ClearIfLinkChangedAsync(_db, paymentId, input.ShopperId, bond, ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(
                    "[PaymentSubmit] Dekont {PaymentId} kaydedildi ama bağlantı denetimi yapılamadı ({ErrorType}); çözümden "
                    + "sonra kesilen bağ dekontta kalmış olabilir. Yığın: {StackTrace}",
                    paymentId, ex.GetType().Name, ex.StackTrace);
            }
        }

        // 13. Push notification to broadcaster (best-effort, don't throw)
        //     Başlık "Yeni dekont", gövde "1 yeni dekont": ödeyen adı, tutar ve uyarı kodları FCM'ye ve kilit ekranına gitmez
        //     (KVKK planı karar 9; banka havalesi spec'i 2026-10-10 §6). Uyarının varlığı data'da (hasFraudFlags), kodları
        //     uygulamada. Metin WPF senkronunun bildirimiyle ortak (BroadcasterPushTexts).
        try
        {
            await _notificationSender.SendToCustomerAsync(
                license!.CustomerId,
                BroadcasterPushTexts.NewReceiptTitle,
                BroadcasterPushTexts.NewReceiptBody(1),
                new Dictionary<string, string>
                {
                    ["type"] = "payment",
                    ["paymentId"] = paymentId.ToString(),
                    ["licenseId"] = input.LicenseId.ToString(),
                    ["hasFraudFlags"] = (flags.Count > 0 ? "true" : "false"),
                },
                ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Push fan-out failed for payment={PaymentId}", paymentId);
        }

        return new SubmitResult(paymentId, flags.ToArray(), confidence, parseResult);
    }

    /// <summary>
    /// Reddedilen denemeyi deftere yazar; oran sınırı bu satırları sayıyor.
    ///
    /// <para><b>İptal jetonu bilerek taşınmıyor.</b> İstemci bağlantıyı yarıda
    /// keserse istek jetonu iptal olur; sayaç yazmasını ona bağlasaydık,
    /// gönderimi başlatıp hemen kesmek sınırı tamamen atlatmanın en ucuz yolu
    /// olurdu.</para>
    ///
    /// <para>Yazma başarısız olursa yalnız loglanır: kullanıcının göreceği hata
    /// asıl reddin kendisi olmalı, defter arızası onu gölgelememeli.</para>
    /// </summary>
    private async Task RecordRejectedAttemptAsync(SubmitInput input, string outcome)
    {
        // Yazma yolunda patlayan bir SaveChanges'ten geliyor olabiliriz; o
        // durumda izleyicide yazılamamış Payment/Audit satırları duruyor ve
        // temizlenmezse bu kaydetme onları da yeniden denerdi.
        _db.ChangeTracker.Clear();

        _db.PaymentSubmissionAudits.Add(new PaymentSubmissionAudit
        {
            Id = Guid.NewGuid(),
            PaymentId = null,
            ShopperId = input.ShopperId,
            LicenseId = input.LicenseId,
            IpAddress = input.IpAddress,
            UserAgent = Clamp(input.UserAgent, MaxUserAgentLength) ?? "",
            FraudFlags = "",
            ParserConfidence = "",
            Outcome = Clamp(outcome, MaxOutcomeLength) ?? "",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.LogError(ex,
                "[PaymentSubmit] Reddedilen deneme deftere yazılamadı (shopper={Shopper}, outcome={Outcome})",
                input.ShopperId, outcome);
        }
    }

    /// <summary>
    /// İstemcinin gönderdiği override alanlarını DB kısıtlarıyla karşılaştırır.
    /// Hiçbir I/O yapmaz; parse ve yüklemeden önce çalışması bunun için önemli.
    /// </summary>
    private static void ValidateOverrides(SubmitInput input)
    {
        if (input.OverridePayerName is { Length: > MaxPayerNameLength })
            throw new SubmitFailureException(400, "invalid-payer-name",
                $"Gönderen adı en fazla {MaxPayerNameLength} karakter olabilir.");

        if (input.OverrideReferansNo is { Length: > MaxReferansNoLength })
            throw new SubmitFailureException(400, "invalid-referans-no",
                $"Referans no en fazla {MaxReferansNoLength} karakter olabilir.");

        if (input.OverrideAmount is { } amount)
        {
            if (amount < 0m || amount > MaxAmount)
                throw new SubmitFailureException(400, "invalid-amount",
                    "Tutar negatif olamaz ve üst sınırı aşamaz.");

            // Kuruştan küçük basamak: sütun decimal(18,2) olduğu için SQL
            // Server bunu sessizce yuvarlardı — yani kullanıcı 100,999 yazıp
            // 101,00 kaydedilirdi ve bunu hiçbir yerde göremezdi. Para
            // alanında sessiz yuvarlama kabul edilmiyor, açıkça reddediliyor.
            if (decimal.Round(amount, 2) != amount)
                throw new SubmitFailureException(400, "invalid-amount",
                    "Tutar en fazla iki ondalık basamak içerebilir.");
        }

        if (input.OverridePaidAt is { } paidAt
            && paidAt > DateTimeOffset.UtcNow + PaidAtFutureSkew)
            throw new SubmitFailureException(400, "invalid-paid-at",
                "Ödeme tarihi gelecekte olamaz.");
    }

    /// <summary>
    /// Sütuna sığmayan metni kırpar. Alt sınır uydurulmuyor: burada sorulan tek
    /// soru "bu değer sütuna sığıyor mu".
    /// </summary>
    private static string? Clamp(string? value, int maxLength)
        => value is not null && value.Length > maxLength ? value[..maxLength] : value;

    /// <summary>
    /// Yazma başarısızsa R2'deki nesneyi geri al. Silme de başarısız olursa
    /// yalnız loglanır: asıl istisna kullanıcıya gitmeli, temizlik hatası onu
    /// gölgelememeli. Loglanan anahtar kovadan elle silinebilir.
    /// </summary>
    private async Task TryDeleteOrphanAsync(string objectKey, CancellationToken ct)
    {
        try
        {
            await _storage.DeleteAsync(objectKey, ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex,
                "[PaymentSubmit] Yazma başarısız oldu ama R2 nesnesi de silinemedi, yetim kaldı: {Key}",
                objectKey);
        }
    }

    /// <summary>
    /// Yazma hatasının sebebini veritabanına sorarak sınıflandırır.
    /// Sağlayıcıya özgü hata numarasına (SQL Server 2601/2627) bakmak yerine
    /// "şimdi bakınca çakışan satır var mı?" diye soruyoruz: aynı cevabı verir,
    /// InMemory ve SQL Server'da aynı şekilde çalışır, Postgres'e geçişte de
    /// kırılmaz.
    ///
    /// Çakışma bulunamazsa istisna olduğu gibi yukarı gider — bilinmeyen bir
    /// yazma hatasını "mükerrer dekont" diye göstermek, gerçek arızayı
    /// kullanıcı hatası gibi gizlerdi.
    /// </summary>
    private async Task<Exception> ClassifyWriteFailureAsync(
        SubmitInput input, string? pdfHash, string referansNo, DbUpdateException original, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(pdfHash))
        {
            var byHash = await _db.Payments
                .Where(p => p.PdfHash == pdfHash)
                .Select(p => new { p.LicenseId, p.ShopperId })
                .FirstOrDefaultAsync(ct);
            if (byHash is not null)
            {
                return byHash.LicenseId == input.LicenseId && byHash.ShopperId == input.ShopperId
                    ? new SubmitFailureException(409, "duplicate-dekont")
                    : new SubmitFailureException(409, "cross-tenant-duplicate");
            }
        }

        // Referans no'nun mükerrerliği adım 5'te hiç kontrol edilmiyor; tek
        // koruma (LicenseId, ReferansNo) unique index'i. Aynı yayıncıya aynı
        // referansla ikinci dekont geldiğinde kullanıcı bugüne kadar 500
        // görüyordu.
        if (!string.IsNullOrEmpty(referansNo))
        {
            var refExists = await _db.Payments
                .AnyAsync(p => p.LicenseId == input.LicenseId && p.ReferansNo == referansNo, ct);
            if (refExists)
                return new SubmitFailureException(409, "duplicate-referans");
        }

        _log.LogError(original,
            "[PaymentSubmit] Sınıflandırılamayan yazma hatası (shopper={Shopper}, license={License})",
            input.ShopperId, input.LicenseId);
        return original;
    }

    private static string ComputeMetadataHash(
        decimal? amount,
        string? payerName,
        DateTimeOffset? paidAt,
        string? referansNo,
        string? recipientIban)
    {
        var canonical =
            $"{amount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""}" +
            $"|{payerName ?? ""}" +
            $"|{paidAt?.ToString("O") ?? ""}" +
            $"|{referansNo ?? ""}" +
            $"|{recipientIban ?? ""}";
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string NormalizeIban(string raw)
        => new string(raw.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
}
