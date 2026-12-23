using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Privacy;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Operatörün çakışan birimlerdeki seçimleri (spec 2026-12-22 §7; uygulama isteğinin <c>choices</c>'ı, §16-3). Her değer
/// <see cref="UsernameFixFieldRules.WrongChoice"/> ya da <see cref="UsernameFixFieldRules.RealChoice"/>'dır. Yalnız
/// <see cref="UsernameFixFieldRules.ConflictsOf"/>'un döndürdüğü birimlerin seçimi okunur; öbürleri yok sayılır.
/// </summary>
/// <param name="FullName">Ad soyadın seçimi.</param>
/// <param name="Address">Adres bloğunun (adres satırı, ilçe, il) seçimi.</param>
/// <param name="Email">E-postanın seçimi.</param>
/// <param name="Tckn">TCKN'nin seçimi.</param>
public sealed record UsernameFixChoices(string? FullName, string? Address, string? Email, string? Tckn);

/// <summary>
/// Yazım düzeltmenin alan kuralları (spec 2026-12-22 §7). Çakışmanın TEK kuralı <see cref="ConflictsOf"/>'tur: önizleme,
/// eksik seçim denetimi (<see cref="MissingChoices"/>) ve yazım (<see cref="Write"/>) aynı kümeyi kullanır. Seçim birimleri ad
/// soyad, adres (adres + ilçe + il, tek birim), e-posta ve TCKN'dir; telefon hiçbir zaman seçim birimi değildir (iki dolu ve
/// farklı telefon S3 satır kuralıyla reddedilir), fatura bloğu da değildir (damga kuralıyla taşınır, spec 2026-12-23 §9).
/// Birleştirme çekirdeğinin damga kuralından çıkarılan birimlerin de tek tanımı buradadır (<see cref="ExcludedUnits"/>).
/// </summary>
public static class UsernameFixFieldRules
{
    /// <summary>
    /// Düzeltmenin birleştirme çekirdeğinin alan kuralından (<see cref="CustomerFieldMerge.Apply"/>) çıkardığı birimler
    /// (spec §7): <see cref="CustomerFieldUnits"/>'in on biriminin hepsi. Damga kuralına yalnız WhatsApp ve SMS izni ile
    /// alıcı öder kalır; çıkarılanları düzeltme kendisi yazar: grubu <see cref="UsernameFixGroupRule.WriteAsync"/>, öbür
    /// dokuzunu <see cref="Write"/>. Önizlemenin otomatik sonuçları da bu kümeyle hesaplanır: iki yerde ayrı tanım olsaydı
    /// önizleme ile uygulamanın sonucu ayrışabilirdi.
    /// </summary>
    public const CustomerFieldUnits ExcludedUnits =
        CustomerFieldUnits.DisplayName | CustomerFieldUnits.FullName | CustomerFieldUnits.GroupId | CustomerFieldUnits.Address
        | CustomerFieldUnits.Phone | CustomerFieldUnits.Email | CustomerFieldUnits.Tckn | CustomerFieldUnits.Blacklist
        | CustomerFieldUnits.Notes | CustomerFieldUnits.Invoice;

    /// <summary>Seçim birimi: ad soyad.</summary>
    public const string FullName = "fullName";

    /// <summary>Seçim birimi: adres bloğu (adres satırı, ilçe, il).</summary>
    public const string Address = "address";

    /// <summary>Seçim birimi: e-posta.</summary>
    public const string Email = "email";

    /// <summary>Seçim birimi: TCKN (çözülmüş değeriyle karşılaştırılır).</summary>
    public const string Tckn = "tckn";

    /// <summary>Seçim değeri: T'nin (yanlış yazımın, çoğunlukla formun) değeri.</summary>
    public const string WrongChoice = "wrong";

    /// <summary>Seçim değeri: R'nin (gerçek hesabın) değeri.</summary>
    public const string RealChoice = "real";

    /// <summary>
    /// İki tarafı dolu ve farklı birimler, <see cref="FullName"/>, <see cref="Address"/>, <see cref="Email"/>,
    /// <see cref="Tckn"/> sırasıyla. Ad soyad ve e-posta birleştirme işinin kuralıdır
    /// (<see cref="CustomerIdentityMergeJob.Conflicting"/>: iki dolu, kırpılmış ve harf farkı yok sayılmış metinler farklı),
    /// adres <see cref="CustomerIdentityMergeJob.AddressConflicting"/>. TCKN iki şifreli değer de dolu ve çözülmüş değerleri
    /// ordinal farklıysa çakışır: aynı değerin iki şifresi farklıdır, şifre karşılaştırılmaz.
    /// </summary>
    public static IReadOnlyList<string> ConflictsOf(WpfCustomerProjection wrong, WpfCustomerProjection real, TcknProtector tckn)
    {
        var units = new List<string>();
        if (CustomerIdentityMergeJob.Conflicting(real.FullName, wrong.FullName)) units.Add(FullName);
        if (CustomerIdentityMergeJob.AddressConflicting(real, wrong)) units.Add(Address);
        if (CustomerIdentityMergeJob.Conflicting(real.Email, wrong.Email)) units.Add(Email);
        if (!string.IsNullOrWhiteSpace(wrong.TcknProtected) && !string.IsNullOrWhiteSpace(real.TcknProtected)
            && !string.Equals(tckn.Unprotect(wrong.TcknProtected)?.Trim(), tckn.Unprotect(real.TcknProtected)?.Trim(),
                StringComparison.Ordinal))
            units.Add(Tckn);
        return units;
    }

    /// <summary>
    /// Çakışan birimlerden (<see cref="ConflictsOf"/>) seçimi olmayan ya da değeri <see cref="WrongChoice"/> veya
    /// <see cref="RealChoice"/> olmayanlar, <see cref="ConflictsOf"/>'un sırasıyla; boşsa seçimler tamdır. Çakışmayan birimin
    /// seçimi okunmaz. Uygulama ucu boş olmayan listeyi 400 <c>invalid-request</c> yapar.
    /// </summary>
    public static IReadOnlyList<string> MissingChoices(
        WpfCustomerProjection wrong, WpfCustomerProjection real, UsernameFixChoices choices, TcknProtector tckn) =>
        Missing(ConflictsOf(wrong, real, tckn), choices);

    /// <summary>
    /// Düzeltmenin R'ye yazdığı alan birimleri (spec §7 tablosu): <see cref="ExcludedUnits"/>'in grup dışındaki dokuz birimi.
    /// Grubu <see cref="UsernameFixGroupRule.WriteAsync"/> yazar; WhatsApp ve SMS izni ile alıcı öder'e dokunulmaz, onları
    /// birleştirme çekirdeğinin damga kuralı yazar (önizlemenin otomatik sonuçları da o kuralla hesaplanır). T'ye yazmaz,
    /// kaydetmez: R izlenen örnek olmalıdır ve T henüz boşaltılmamış olmalıdır (çekirdekten önce çağrılır).
    /// <list type="bullet">
    ///   <item>Görünen ad ve notlar: R'nin kalır. Kurala bırakılsaydı form adı sohbet adını silerdi; T'nin notu kaybolur
    ///   (önizleme söyler).</item>
    ///   <item>Ad soyad, telefon, e-posta, TCKN ve adres: biri boşsa dolu olan; çakışan birimde (<see cref="ConflictsOf"/>)
    ///   seçilen; iki dolu ve çakışmayan birimde R'ninki. Telefonun sonucu <see cref="PhoneAfter"/>'dır (dolu
    ///   <see cref="UsernameFixPhone.IsFilled"/>: rakamsız değer boştur, yoksa R'nin anlamsız değeri T'nin gerçek telefonunu
    ///   silerdi). Adres tek birimdir (adres satırı +
    ///   ilçe + il): seçilen tarafın bloğu bütün alınır; çakışmayan iki dolu blokta R'nin boş parçaları T'den tamamlanır
    ///   (<see cref="CustomerFieldMerge"/>'in doldurma kipiyle aynı sonuç; yoksa T'nin ilçesi ve adres satırı T boşaltılırken
    ///   kaybolurdu). TCKN şifreli değeriyle kopyalanır, çözülmüş değeriyle karşılaştırılır.</item>
    ///   <item>Kara liste: iki tarafın VEYA'sı; sebep ve tarih listede olan taraftan, ikisi de listedeyse R'ninki.</item>
    ///   <item>Fatura bloğu (spec 2026-12-23 §9): seçim birimi değil, damga kuralı; sekiz parça BÜTÜN alınır
    ///   (<see cref="InvoiceAfter"/>). Vergi no şifreli değeriyle kopyalanır, yeniden şifrelenmez; çözülmüş değeriyle
    ///   karşılaştırılır (çözülemeyen taraf farklı sayılabilir, ama yazılan hep seçilen tarafın şifreli değeridir).</item>
    /// </list>
    /// <para><b>Damga.</b> Birimin sonucu iki taraftan birinin değerinden ordinal farklıysa (TCKN'de çözülmüş değer) birim
    /// iki damganın yenisinden taze damgalanır (<see cref="FreshStamp"/>): saati ileri bir bilgisayarın damgası da geçilir.
    /// R'de kalan değer de damgalanır: damga tazelenmeseydi masaüstünün <c>RekeyCore</c>'u yerel T'nin daha yeni damgalı
    /// değerini birim kuralıyla R'ye yazıp geri gönderirdi. İki taraf aynıysa (ikisi de boşsa da) birim hiç değişmez.</para>
    /// </summary>
    /// <param name="wrong">T, okunduğu hâliyle.</param>
    /// <param name="real">R, izlenen örnek; yazılır.</param>
    /// <param name="choices">Operatörün seçimleri; çakışan her birimin seçimi geçerli olmalıdır.</param>
    /// <param name="tckn">TCKN'nin çözücüsü (karşılaştırma için).</param>
    /// <param name="now">Düzeltmenin anı.</param>
    /// <exception cref="ArgumentException">Çakışan bir birimin seçimi eksik ya da geçersiz (<see cref="MissingChoices"/>);
    /// hiçbir birim yazılmaz.</exception>
    public static void Write(
        WpfCustomerProjection wrong, WpfCustomerProjection real, UsernameFixChoices choices, TcknProtector tckn,
        DateTimeOffset now)
    {
        var conflicts = ConflictsOf(wrong, real, tckn);
        var missing = Missing(conflicts, choices);
        if (missing.Count > 0)
            throw new ArgumentException(
                $"Çakışan birimlerin seçimi eksik ya da geçersiz: {string.Join(", ", missing)}", nameof(choices));
        bool WrongChosen(string unit) => conflicts.Contains(unit) && ChoiceOf(choices, unit) == WrongChoice;
        DateTimeOffset Stamp(DateTimeOffset? realAt, DateTimeOffset? wrongAt) => FreshStamp(now, realAt, wrongAt);
        bool SameTckn(string? a, string? b) =>
            IsBlank(a) || IsBlank(b)
                ? IsBlank(a) && IsBlank(b)
                : string.Equals(tckn.Unprotect(a)?.Trim(), tckn.Unprotect(b)?.Trim(), StringComparison.Ordinal);

        // Görünen ad ve notlar: değer R'nin kalır, gerekiyorsa yalnız damga tazelenir.
        if (!SameValue(real.DisplayName, wrong.DisplayName))
            real.DisplayNameChangedAt = Stamp(real.DisplayNameChangedAt, wrong.DisplayNameChangedAt);
        if (!SameValue(real.Notes, wrong.Notes))
            real.NotesChangedAt = Stamp(real.NotesChangedAt, wrong.NotesChangedAt);

        var fullName = Pick(wrong.FullName, real.FullName, WrongChosen(FullName), CustomerFieldMerge.NameMax);
        if (Changes(fullName, real.FullName, wrong.FullName, SameValue))
            (real.FullName, real.FullNameChangedAt) = (fullName, Stamp(real.FullNameChangedAt, wrong.FullNameChangedAt));

        var phone = PhoneAfter(wrong, real);
        if (Changes(phone, real.Phone, wrong.Phone, SamePhone))
            (real.Phone, real.PhoneChangedAt) = (phone, Stamp(real.PhoneChangedAt, wrong.PhoneChangedAt));

        var email = Pick(wrong.Email, real.Email, WrongChosen(Email), CustomerFieldMerge.EmailMax);
        if (Changes(email, real.Email, wrong.Email, SameValue))
            (real.Email, real.EmailChangedAt) = (email, Stamp(real.EmailChangedAt, wrong.EmailChangedAt));

        // Şifreli metin asla kırpılmaz (CustomerFieldMerge'deki TCKN kuralı).
        var cipher = Pick(wrong.TcknProtected, real.TcknProtected, WrongChosen(Tckn), int.MaxValue);
        if (Changes(cipher, real.TcknProtected, wrong.TcknProtected, SameTckn))
            (real.TcknProtected, real.TcknChangedAt) = (cipher, Stamp(real.TcknChangedAt, wrong.TcknChangedAt));

        var block = AddressOf(wrong, real, conflicts.Contains(Address), WrongChosen(Address));
        if (!SameBlock(block, BlockOf(real)) || !SameBlock(block, BlockOf(wrong)))
            (real.Address, real.District, real.City, real.AddressChangedAt) =
                (block.Address, block.District, block.City, Stamp(real.AddressChangedAt, wrong.AddressChangedAt));

        if (real.IsBlacklisted || wrong.IsBlacklisted)
        {
            var source = real.IsBlacklisted ? real : wrong;
            var unchanged = real.IsBlacklisted && wrong.IsBlacklisted
                            && SameValue(real.BlacklistReason, wrong.BlacklistReason)
                            && real.BlacklistedAt == wrong.BlacklistedAt;
            if (!unchanged)
                (real.IsBlacklisted, real.BlacklistReason, real.BlacklistedAt, real.BlacklistChangedAt) =
                    (true, CustomerFieldMerge.Norm(source.BlacklistReason, CustomerFieldMerge.ReasonMax), source.BlacklistedAt,
                        Stamp(real.BlacklistChangedAt, wrong.BlacklistChangedAt));
        }

        var invoice = InvoiceAfter(wrong, real);
        if (!SameInvoice(invoice, InvoiceOf(real), tckn) || !SameInvoice(invoice, InvoiceOf(wrong), tckn))
        {
            (real.InvoiceTitle, real.InvoiceTaxNumberProtected, real.InvoiceTaxOffice) =
                (invoice.Title, invoice.TaxNumberProtected, invoice.TaxOffice);
            (real.InvoiceEInvoiceDeclared, real.InvoiceAddressSameAsShipping) =
                (invoice.EInvoiceDeclared, invoice.AddressSameAsShipping);
            (real.InvoiceCity, real.InvoiceDistrict, real.InvoiceAddress) = (invoice.City, invoice.District, invoice.Address);
            real.InvoiceChangedAt = Stamp(real.InvoiceChangedAt, wrong.InvoiceChangedAt);
        }
    }

    /// <summary>
    /// Düzeltmenin taze damgası (spec §7, §8): koşunun anı; iki damganın yenisi milisaniye düzeyinde ondan eski değilse (saati
    /// ileri bir bilgisayar) onun 1 ms sonrası (<see cref="CustomerGroupUnion.StampAt"/>). Damgasız taraf yok sayılır. Alan
    /// kuralı ve grup kuralı (<see cref="UsernameFixGroupRule.WriteAsync"/>) aynı damgayı kullanır.
    /// </summary>
    internal static DateTimeOffset FreshStamp(DateTimeOffset now, DateTimeOffset? real, DateTimeOffset? wrong) =>
        CustomerGroupUnion.StampAt(now, real is null || (wrong is not null && wrong > real) ? wrong : real);

    /// <summary>
    /// R'nin düzeltmeden sonraki telefonu, TEK tanım (spec §7 telefon satırı): T'nin telefonu dolu ve R'ninki boşsa T'ninki
    /// (kolon sınırına kırpılmış), değilse R'ninki. Dolu <see cref="UsernameFixPhone.IsFilled"/>'tir: rakamsız değer ("-")
    /// boştur. İki dolu ve farklı telefon S3 satır kuralıyla reddedilir, buraya gelmez. Alan yazımı (<see cref="Write"/>) ve
    /// önizlemenin düzeltme sonrası kartı aynı değeri kullanır: ayrı tanımlansaydı önizleme rakamsız telefonlu R'yi telefonsuz
    /// sayar, uygulamanın seçmeyeceği temsil satırını gösterirdi.
    /// </summary>
    internal static string? PhoneAfter(WpfCustomerProjection wrong, WpfCustomerProjection real) =>
        UsernameFixPhone.IsFilled(wrong.Phone) && !UsernameFixPhone.IsFilled(real.Phone)
            ? CustomerFieldMerge.Norm(wrong.Phone, CustomerFieldMerge.PhoneMax)
            : real.Phone;

    private static List<string> Missing(IReadOnlyList<string> conflicts, UsernameFixChoices choices) =>
        conflicts.Where(unit => ChoiceOf(choices, unit) is not (WrongChoice or RealChoice)).ToList();

    private static string? ChoiceOf(UsernameFixChoices choices, string unit) => unit switch
    {
        FullName => choices.FullName,
        Address => choices.Address,
        Email => choices.Email,
        Tckn => choices.Tckn,
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "Bilinmeyen seçim birimi."),
    };

    /// <summary>Metin biriminin sonucu: biri boşsa dolu olan (ikisi de boşsa R'ninki); ikisi de doluysa T'ninki yalnız çakışan
    /// birimde T seçildiyse, değilse R'ninki. T'den alınan değer kolon sınırına kırpılır.</summary>
    private static string? Pick(string? wrongValue, string? realValue, bool wrongChosen, int max) =>
        !IsBlank(wrongValue) && (IsBlank(realValue) || wrongChosen) ? CustomerFieldMerge.Norm(wrongValue, max) : realValue;

    /// <summary>Birimin sonucu iki taraftan birinin değerinden farklı mı: farklıysa birim yazılır ve taze damgalanır; iki
    /// taraf da sonuca eşitse birim hiç değişmez.</summary>
    private static bool Changes(string? result, string? realValue, string? wrongValue, Func<string?, string?, bool> same) =>
        !same(result, realValue) || !same(result, wrongValue);

    /// <summary>İki metin aynı mı: ikisi de boş (yalnız boşluk dahil) ya da ordinal eşit.</summary>
    private static bool SameValue(string? a, string? b) =>
        (IsBlank(a) && IsBlank(b)) || string.Equals(a, b, StringComparison.Ordinal);

    /// <summary>İki telefon aynı mı: ikisi de boş (<see cref="UsernameFixPhone.IsFilled"/>; rakamsız değer boştur) ya da
    /// ordinal eşit. Aynı numaranın başka yazımı aynı değildir: R'ninki kalır, damga tazelenir.</summary>
    private static bool SamePhone(string? a, string? b) =>
        (!UsernameFixPhone.IsFilled(a) && !UsernameFixPhone.IsFilled(b)) || string.Equals(a, b, StringComparison.Ordinal);

    /// <summary>Adres bloğu: adres satırı, ilçe, il.</summary>
    private readonly record struct AddressBlock(string? Address, string? District, string? City);

    private static AddressBlock BlockOf(WpfCustomerProjection p) => new(p.Address, p.District, p.City);

    private static bool BlockEmpty(AddressBlock b) => IsBlank(b.Address) && IsBlank(b.District) && IsBlank(b.City);

    private static bool SameBlock(AddressBlock a, AddressBlock b) =>
        SameValue(a.Address, b.Address) && SameValue(a.District, b.District) && SameValue(a.City, b.City);

    /// <summary>
    /// Adres bloğunun sonucu (tek birim): biri boşsa dolu olan; çakışan blokta seçilen tarafın bloğu bütün; çakışmayan iki
    /// dolu blokta R'nin bloğu, boş parçaları T'den tamamlanmış. Çakışmama (<see cref="CustomerIdentityMergeJob.AddressConflicting"/>
    /// değil) doldurma kipinin koşuludur: dolu parçalar uyumlu ve en az biri iki tarafta da aynı. T'den alınan parçalar kolon
    /// sınırına kırpılır.
    /// </summary>
    private static AddressBlock AddressOf(
        WpfCustomerProjection wrong, WpfCustomerProjection real, bool conflicting, bool wrongChosen)
    {
        var fromWrong = new AddressBlock(
            CustomerFieldMerge.Norm(wrong.Address, CustomerFieldMerge.AddressMax),
            CustomerFieldMerge.Norm(wrong.District, CustomerFieldMerge.CityMax),
            CustomerFieldMerge.Norm(wrong.City, CustomerFieldMerge.CityMax));
        var own = BlockOf(real);
        if (BlockEmpty(fromWrong)) return own;
        if (BlockEmpty(own) || wrongChosen) return fromWrong;
        if (conflicting) return own;
        return new AddressBlock(
            IsBlank(own.Address) ? fromWrong.Address : own.Address,
            IsBlank(own.District) ? fromWrong.District : own.District,
            IsBlank(own.City) ? fromWrong.City : own.City);
    }

    /// <summary>Fatura bloğu: sekiz parça; vergi no şifreli metin.</summary>
    private readonly record struct InvoiceBlock(
        string? Title, string? TaxNumberProtected, string? TaxOffice, bool? EInvoiceDeclared, bool? AddressSameAsShipping,
        string? City, string? District, string? Address);

    private static InvoiceBlock InvoiceOf(WpfCustomerProjection p) => new(
        p.InvoiceTitle, p.InvoiceTaxNumberProtected, p.InvoiceTaxOffice, p.InvoiceEInvoiceDeclared,
        p.InvoiceAddressSameAsShipping, p.InvoiceCity, p.InvoiceDistrict, p.InvoiceAddress);

    /// <summary>Vergi nosu boş blok boştur (sekiz parça boş, spec 2026-12-23 §9).</summary>
    private static bool InvoiceEmpty(InvoiceBlock b) => IsBlank(b.TaxNumberProtected);

    /// <summary>
    /// Fatura bloğunun sonucu (seçim birimi değil, damga kuralı; spec 2026-12-23 §9): T damgalı ve (R damgasız ya da T daha
    /// yeni) → T'nin bloğu (damgalı boş blok kaldırmadır); değilse R damgalıysa R'ninki; ikisi de damgasızsa R doluysa R'ninki,
    /// değilse T'ninki. Blok BÜTÜN alınır: seçilen tarafın vergi nosu boşsa sekiz parça boştur, değilse parçalar kolon sınırına
    /// kırpılır (<see cref="CustomerFieldMerge"/>'in sınırları); şifreli vergi no kırpılmaz, yeniden şifrelenmez.
    /// </summary>
    private static InvoiceBlock InvoiceAfter(WpfCustomerProjection wrong, WpfCustomerProjection real)
    {
        var wrongWins = wrong.InvoiceChangedAt is { } wrongAt
            ? real.InvoiceChangedAt is not { } realAt || wrongAt > realAt
            : real.InvoiceChangedAt is null && IsBlank(real.InvoiceTaxNumberProtected);
        var source = InvoiceOf(wrongWins ? wrong : real);
        return InvoiceEmpty(source)
            ? default
            : new InvoiceBlock(
                CustomerFieldMerge.Norm(source.Title, CustomerFieldMerge.InvoiceTitleMax),
                CustomerFieldMerge.Norm(source.TaxNumberProtected),
                CustomerFieldMerge.Norm(source.TaxOffice, CustomerFieldMerge.TaxOfficeMax),
                source.EInvoiceDeclared,
                source.AddressSameAsShipping,
                CustomerFieldMerge.Norm(source.City, CustomerFieldMerge.CityMax),
                CustomerFieldMerge.Norm(source.District, CustomerFieldMerge.CityMax),
                CustomerFieldMerge.Norm(source.Address, CustomerFieldMerge.AddressMax));
    }

    /// <summary>İki blok aynı mı: ikisi de boş (vergi nosu boş) ya da sekiz parça aynı — metinler <see cref="SameValue"/>,
    /// bayraklar eşit, vergi no çözülmüş değeriyle ordinal (aynı değerin iki şifresi farklıdır, şifre karşılaştırılmaz).</summary>
    private static bool SameInvoice(InvoiceBlock a, InvoiceBlock b, TcknProtector tckn)
    {
        if (InvoiceEmpty(a) || InvoiceEmpty(b)) return InvoiceEmpty(a) && InvoiceEmpty(b);
        return SameValue(a.Title, b.Title) && SameValue(a.TaxOffice, b.TaxOffice)
               && a.EInvoiceDeclared == b.EInvoiceDeclared && a.AddressSameAsShipping == b.AddressSameAsShipping
               && SameValue(a.City, b.City) && SameValue(a.District, b.District) && SameValue(a.Address, b.Address)
               && string.Equals(tckn.Unprotect(a.TaxNumberProtected)?.Trim(), tckn.Unprotect(b.TaxNumberProtected)?.Trim(),
                   StringComparison.Ordinal);
    }

    private static bool IsBlank(string? s) => string.IsNullOrWhiteSpace(s);
}
