namespace OrderDeck.Tests.TestHelpers;

/// <summary>
/// Testler için rastgele ama kontrol haneli (geçerli) 10 haneli vergi kimlik numarası (VKN) üretir. Repo
/// public; sabit numara şekilli dizeler test koduna yazılmaz, VKN her çağrıda üretilir (<see cref="TestTckn"/>
/// ile aynı gerekçe).
///
/// Sunucu test projesindeki <c>TestVkn</c>'nin aynası; kontrol hanesi formülü sunucudaki <c>VknValidator</c>'ınki
/// (plan 2026-12-23 Görev 1; spec §6 "yaygın kullanılan algoritma").
/// </summary>
public static class TestVkn
{
    /// <summary>10 haneli, kontrol hanesi tutan rastgele bir VKN. İlk hane 0-9 arası (VKN 0 ile başlayabilir).</summary>
    public static string NewValid() => WithFirstDigit(Random.Shared.Next(0, 10));

    /// <summary>0 ile başlayan geçerli VKN: baştaki sıfırın korunması (metin hücre, sayıya çevrilmez) için.</summary>
    public static string StartingWithZero() => WithFirstDigit(0);

    /// <summary>Verilen ilk dokuz haneden kontrol hanesini hesaplayıp 10 haneli VKN döner (sunucudaki
    /// <c>TestVkn.FromFirstNine</c>'ın aynası): belirli bir hane desenini zorlayan testler için.</summary>
    public static string FromFirstNine(int[] firstNine)
    {
        if (firstNine.Length != 9)
            throw new ArgumentException("İlk 9 hane tam olarak 9 eleman olmalı.", nameof(firstNine));
        if (firstNine.Any(digit => digit is < 0 or > 9))
            throw new ArgumentException("Her hane 0-9 arası olmalı.", nameof(firstNine));

        var d = new int[10];
        firstNine.CopyTo(d, 0);
        d[9] = CheckDigit(d);
        return string.Concat(d);
    }

    private static string WithFirstDigit(int first)
    {
        var d = new int[10];
        d[0] = first;
        for (var i = 1; i < 9; i++) d[i] = Random.Shared.Next(0, 10);
        d[9] = CheckDigit(d);
        return string.Concat(d);
    }

    /// <summary>Soldan i = 0..8 hanelerden kontrol hanesi.</summary>
    private static int CheckDigit(int[] d)
    {
        var sum = 0;
        for (var i = 0; i < 9; i++)
        {
            var t = (d[i] + 9 - i) % 10;
            var x = t * (1 << (9 - i)) % 9;
            if (t != 0 && x == 0) x = 9;
            sum += x;
        }
        return (10 - sum % 10) % 10;
    }
}
