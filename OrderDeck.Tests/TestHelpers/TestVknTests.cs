using FluentAssertions;

namespace OrderDeck.Tests.TestHelpers;

/// <summary>
/// Masaüstü <see cref="TestVkn"/>'nin kontrol hanesi: sunucudaki <c>TestVkn</c> ve <c>VknValidator</c>'ın algoritmasıyla aynı
/// olmalı (plan 2026-12-23 Görev 6). Sunucunun "x = 9" ve "t = 0" dal vektörleri ağırlıklara bakmaz (her konum aynı x'i
/// verir); bu vektörde her konumun t'si ve ağırlığı ayrı, biri yanlışsa kontrol hanesi tutmaz.
/// </summary>
public sealed class TestVknTests
{
    // İlk dokuz hane sıfır: t = 9..1. Elle hesap: x = 9 (t = 9, 9·2⁹ mod 9 = 0 → 9), 5, 5, 6, 7, 1, 6, 8, 2; toplam 49;
    // (10 − 9) mod 10 = 1. Beklenen değer çalışma anında kurulur: on haneli rakam dizisi koda düz yazılmaz.
    [Fact]
    public void Ilk_dokuz_hanesi_sifir_olan_VKN_nin_kontrol_hanesi_bir()
        => TestVkn.FromFirstNine(new int[9]).Should().Be(new string('0', 9) + "1");
}
