using FluentAssertions;
using OrderDeck.LicenseServer.Services.CustomerSync;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync;

/// <summary>
/// Satır tanıtıcısı (<see cref="CustomerIdentity"/>, spec 2026-12-21 §5): silinmiş (KVKK) üyede kimlik alanları hiç
/// okunmaz, sabit "(silinmiş hesap)" döner; canlı üyede panelin tanıtıcı kuralı (<c>CustomerHandle.For</c>).
/// </summary>
public sealed class CustomerIdentityTests
{
    [Fact]
    public void Silinmis_uyede_kimlik_alanlari_tasinmaz()
    {
        var username = $"u{Guid.NewGuid():N}"[..12];

        CustomerIdentity.HandleOrPurged(true, "instagram", username, $"Ad {Guid.NewGuid():N}", null, $"Soyad {Guid.NewGuid():N}")
            .Should().Be(CustomerIdentity.PurgedText);
        CustomerIdentity.PurgedText.Should().Be("(silinmiş hesap)");
    }

    [Fact]
    public void Canli_uyede_panelin_tanitici_kurali()
    {
        var username = $"u{Guid.NewGuid():N}"[..12];

        CustomerIdentity.HandleOrPurged(false, "instagram", username, null, null, null)
            .Should().Be(CustomerIdentity.HandleOf("instagram", username, null, null, null));
        CustomerIdentity.HandleOf("instagram", "", null, null, null).Should().BeNull("kullanıcı adı okunamayan satır");
    }
}
