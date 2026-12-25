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
/// farklı telefon S3 satır kuralıyla reddedilir). Birleştirme çekirdeğinin damga kuralından çıkarılan birimlerin de tek
/// tanımı buradadır (<see cref="ExcludedUnits"/>).
/// </summary>
public static class UsernameFixFieldRules
{
    /// <summary>
    /// Düzeltmenin birleştirme çekirdeğinin alan kuralından (<see cref="CustomerFieldMerge.Apply"/>) çıkardığı birimler
    /// (spec §7): <see cref="CustomerFieldUnits"/>'in dokuz biriminin hepsi. Damga kuralına yalnız WhatsApp ve SMS izni ile
    /// alıcı öder kalır; çıkarılanları düzeltme kendisi yazar: grubu <see cref="UsernameFixGroupRule.WriteAsync"/>, öbür
    /// sekizini <see cref="Write"/>. Önizlemenin otomatik sonuçları da bu kümeyle hesaplanır: iki yerde ayrı tanım olsaydı
    /// önizleme ile uygulamanın sonucu ayrışabilirdi.
    /// </summary>
    public const CustomerFieldUnits ExcludedUnits =
        CustomerFieldUnits.DisplayName | CustomerFieldUnits.FullName | CustomerFieldUnits.GroupId | CustomerFieldUnits.Address
        | CustomerFieldUnits.Phone | CustomerFieldUnits.Email | CustomerFieldUnits.Tckn | CustomerFieldUnits.Blacklist
        | CustomerFieldUnits.Notes;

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
    /// Düzeltmenin R'ye yazdığı alan birimleri (spec §7 tablosu): <see cref="ExcludedUnits"/>'in grup dışındaki sekiz birimi.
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

    private static bool IsBlank(string? s) => string.IsNullOrWhiteSpace(s);
}
