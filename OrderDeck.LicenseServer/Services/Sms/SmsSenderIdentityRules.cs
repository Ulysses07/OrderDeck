using System.Text;
using System.Text.RegularExpressions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.IntakeForm;

namespace OrderDeck.LicenseServer.Services.Sms;

/// <summary>Yayıncının gönderici kimliği beyanı (ham girdi). Kind: "tacir" ya da "esnaf".</summary>
public sealed record SenderIdentityInput(string? Kind, string? MersisNo, string? FullName, string? TaxNumber,
    string? ContactPhone);

/// <summary>Doğrulanmış kimlik. Tacirde yalnız <paramref name="MersisNo"/>; esnafta <paramref name="FullName"/> ile
/// <paramref name="Vkn"/> ya da <paramref name="Tckn"/> dolu.</summary>
public sealed record SenderIdentityValues(SmsSenderKind Kind, string? MersisNo, string? FullName, string? Vkn, string? Tckn,
    string ContactPhoneE164);

/// <summary>Toplu SMS'in zorunlu kimlik + iletişim satırının (m.8) kuralları: doğrulama ve biçimlendirme. Saf işlevler.</summary>
public static partial class SmsSenderIdentityRules
{
    public const int FullNameMax = 50;
    private const int FullNameMin = 2;

    /// <summary>Girdiyi doğrular. Geçerliyse null döner ve <paramref name="values"/> dolar; değilse Türkçe hata iletisi döner,
    /// <paramref name="values"/> null kalır.</summary>
    public static string? Validate(SenderIdentityInput input, out SenderIdentityValues? values)
    {
        values = null;

        SmsSenderKind kind;
        if (string.Equals(input.Kind, "tacir", StringComparison.OrdinalIgnoreCase)) kind = SmsSenderKind.Tacir;
        else if (string.Equals(input.Kind, "esnaf", StringComparison.OrdinalIgnoreCase)) kind = SmsSenderKind.Esnaf;
        else return "Gönderici türü seçilmeli: tacir ya da esnaf.";

        string? mersis = null, name = null, vkn = null, tckn = null;
        if (kind == SmsSenderKind.Tacir)
        {
            // MERSİS'in kontrol basamağı algoritması yayımlanmış değil; yalnız biçim denetlenir.
            mersis = StripSpaces(input.MersisNo);
            if (mersis.Length != 16 || !mersis.All(char.IsAsciiDigit))
                return "MERSİS numarası 16 rakam olmalı.";
        }
        else
        {
            name = CollapseSpaces(input.FullName);
            if (name.Length is < FullNameMin or > FullNameMax)
                return $"Ad soyad zorunlu, {FullNameMin}-{FullNameMax} karakter olmalı.";
            if (!name.All(c => char.IsLetter(c) || c is ' ' or '-'))
                return "Ad soyad yalnız harf, boşluk ve kısa çizgi içerebilir.";
            if (name.Count(char.IsLetter) < 2)
                return "Ad soyadda en az iki harf olmalı.";
            // Sadeleşmeyen bir harf bütün SMS'i UCS-2'ye düşürür.
            if (SmsSegmentCalculator.Calculate(FoldName(name)).Encoding != SmsSegmentCalculator.Encoding.Gsm7)
                return "Ad soyadda SMS'te kullanılamayan bir harf var.";

            var taxNumber = StripSpaces(input.TaxNumber);
            if (taxNumber.Length == 10)
            {
                if (!IsValidVkn(taxNumber)) return "Vergi Kimlik No geçersiz.";
                vkn = taxNumber;
            }
            else if (taxNumber.Length == 11)
            {
                if (TcknValidator.Validate(taxNumber) is { } tcknError) return tcknError;
                tckn = taxNumber;
            }
            else
            {
                return "Vergi Kimlik No (10 hane) ya da TC Kimlik No (11 hane) girilmeli.";
            }
        }

        var phone = PhoneNormalizer.NormalizeTr(input.ContactPhone);
        if (phone is null || !ContactPhonePattern().IsMatch(phone))
            return "Geçerli bir iletişim telefonu girilmeli.";

        values = new SenderIdentityValues(kind, mersis, name, vkn, tckn, phone);
        return null;
    }

    /// <summary>GİB'in Vergi Kimlik No kontrol basamağı algoritması.</summary>
    public static bool IsValidVkn(string vkn)
    {
        if (vkn.Length != 10 || !vkn.All(char.IsAsciiDigit)) return false;

        var sum = 0;
        for (var i = 0; i < 9; i++)
        {
            var t = (vkn[i] - '0' + (9 - i)) % 10;
            var v = t * (1 << (9 - i)) % 9;
            if (t != 0 && v == 0) v = 9;
            sum += v;
        }
        return vkn[9] - '0' == (10 - sum % 10) % 10;
    }

    /// <summary>GSM-7 temel alfabede olmayan Türkçe harfleri sadeleştirir; Ç, Ö, Ü, ö, ü alfabede olduğu için kalır.</summary>
    public static string FoldName(string name)
        => string.Create(name.Length, name, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = source[i] switch
                {
                    'ç' => 'c',
                    'ğ' => 'g',
                    'ı' => 'i',
                    'İ' => 'I',
                    'ş' => 's',
                    'Ğ' => 'G',
                    'Ş' => 'S',
                    'â' => 'a',
                    'î' => 'i',
                    'û' => 'u',
                    'Â' => 'A',
                    'Î' => 'I',
                    'Û' => 'U',
                    var c => c,
                };
            }
        });

    /// <summary>SMS'e eklenen kimlik + iletişim satırı.</summary>
    public static string SmsLine(SenderIdentityValues v)
    {
        var identity = v.Kind == SmsSenderKind.Tacir
            ? $"MERSIS:{v.MersisNo}"
            : v.Vkn is not null
                ? $"{FoldName(v.FullName!)} VKN:{v.Vkn}"
                : $"{FoldName(v.FullName!)} TCKN:{v.Tckn}";
        return $"{identity} Tel:{NationalPhone(v.ContactPhoneE164)}";
    }

    /// <summary>+90XXXXXXXXXX → 0XXXXXXXXXX.</summary>
    public static string NationalPhone(string e164) => "0" + e164[3..];

    private static string StripSpaces(string? value)
        => value is null ? "" : string.Concat(value.Where(c => !char.IsWhiteSpace(c)));

    /// <summary>Boşluk dizilerini tek boşluğa indirir, baştan ve sondan kırpar.</summary>
    private static string CollapseSpaces(string? value)
    {
        var sb = new StringBuilder();
        var pendingSpace = false;
        foreach (var c in value ?? "")
        {
            if (char.IsWhiteSpace(c)) { pendingSpace = sb.Length > 0; continue; }
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    // Sabit hat, 0850 ve cep; [0-9]: \d ASCII dışı rakamları da kabul ederdi.
    [GeneratedRegex(@"^\+90[2-58][0-9]{9}$")]
    private static partial Regex ContactPhonePattern();
}
