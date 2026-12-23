using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync;

/// <summary>
/// Birleştirme çekirdeğinin giriş korumaları (<see cref="CustomerMergeCore.ApplyMergeAsync"/>; yazım düzeltme spec
/// 2026-12-22 §10 adım 5): yanlış çağrı hiçbir satırı değiştirmeden ve veritabanına gitmeden atar. Saf: uygulama host'u yok,
/// bağlam bellekte (InMemory) ya da hiç bağlanmayan bir SQL Server bağlamıdır (ilişkisel sağlayıcı kuralı için); satırlar
/// bağlama eklenmez.
/// </summary>
public sealed class CustomerMergeCoreGuardTests
{
    private static readonly CustomerMergeOptions CanonicalFirst = new(SaveCanonicalFirst: true);

    /// <summary>
    /// <see cref="CustomerMergeOptions.SaveCanonicalFirst"/>'in güvencesi tek kopyalıdır: birden çok kopyada sonraki kopyanın
    /// kaydı öncekinin yönlendirmesini asıl kayıtla birlikte yazardı (kopyanın ChangeSeq'i asıl kaydınkinden büyük olmazdı).
    /// </summary>
    [Fact]
    public async Task SaveCanonicalFirst_birden_cok_kopyayla_ArgumentException()
    {
        var licenseId = Guid.NewGuid();
        var (canonical, first, second) = (Row(licenseId), Row(licenseId), Row(licenseId));

        var merge = () => MergeAsync(InMemory(), licenseId, canonical, [first, second], CanonicalFirst);

        await merge.Should().ThrowAsync<ArgumentException>().WithParameterName("options");
        Untouched(canonical, first, second);
    }

    /// <summary>
    /// İlişkisel sağlayıcıda <see cref="CustomerMergeOptions.SaveCanonicalFirst"/> çağıranın açık işlemini ister: işlemsiz ilk
    /// kayıt (asıl kayıt) hemen commit olur, kopyanın kaydı düşerse birleştirme yarım kalırdı. Bağlam hiç bağlanmaz.
    /// </summary>
    [Fact]
    public async Task SaveCanonicalFirst_iliskiselde_acik_islem_yoksa_InvalidOperationException()
    {
        var licenseId = Guid.NewGuid();
        var (canonical, copy) = (Row(licenseId), Row(licenseId));
        var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer("Server=koruma-testi;Database=yok;Connect Timeout=1").Options);

        var merge = () => MergeAsync(db, licenseId, canonical, [copy], CanonicalFirst);

        await merge.Should().ThrowAsync<InvalidOperationException>().WithMessage("*açık işlem*");
        Untouched(canonical, copy);
    }

    /// <summary>Asıl kayıt kopya diye verilemez: kendisine yönlenir, kişisel alanları boşalırdı.</summary>
    [Fact]
    public async Task Kopya_asil_kaydin_kendisiyse_ArgumentException()
    {
        var licenseId = Guid.NewGuid();
        var canonical = Row(licenseId);

        var merge = () => MergeAsync(InMemory(), licenseId, canonical, [canonical], new CustomerMergeOptions());

        await merge.Should().ThrowAsync<ArgumentException>().WithParameterName("copies");
        Untouched(canonical);
    }

    /// <summary>Kopya da asıl kayıt da verilen lisanstadır: zincir düzleştirme ve başvuru taşıma lisansla süzülür, başka
    /// lisansın satırı yönlendirilmez.</summary>
    [Theory]
    [InlineData("kopya", "copies")]
    [InlineData("asil", "canonical")]
    public async Task Lisans_uyusmazliginda_ArgumentException(string outside, string parameter)
    {
        var licenseId = Guid.NewGuid();
        var canonical = Row(outside == "asil" ? Guid.NewGuid() : licenseId);
        var copy = Row(outside == "kopya" ? Guid.NewGuid() : licenseId);

        var merge = () => MergeAsync(InMemory(), licenseId, canonical, [copy], new CustomerMergeOptions());

        await merge.Should().ThrowAsync<ArgumentException>().WithParameterName(parameter);
        Untouched(canonical, copy);
    }

    /// <summary>Kişisel alanı dolu, kopya olmayan bir satır; değerler üretilir.</summary>
    private static WpfCustomerProjection Row(Guid licenseId) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, Platform = "instagram", Username = $"ornek_{Guid.NewGuid():N}",
        FullName = $"ad-{Guid.NewGuid():N}", UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1),
    };

    private static LicenseDbContext InMemory() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase($"cmc-koruma-{Guid.NewGuid():N}").Options);

    /// <summary>Çekirdeği verilen bağlamla kurar ve çağırır; bağlamı kapatır.</summary>
    private static async Task MergeAsync(
        LicenseDbContext db, Guid licenseId, WpfCustomerProjection canonical, IReadOnlyList<WpfCustomerProjection> copies,
        CustomerMergeOptions options)
    {
        await using (db)
            await new CustomerMergeCore(db, new CustomerIdentityMerger(db))
                .ApplyMergeAsync(licenseId, canonical, copies, options, CancellationToken.None);
    }

    /// <summary>Koruma hiçbir şeyi değiştirmeden atar: yönlendirme yok, kişisel alan yerinde.</summary>
    private static void Untouched(params WpfCustomerProjection[] rows)
    {
        foreach (var row in rows)
        {
            row.MergedIntoId.Should().BeNull("koruma yönlendirmeden önce atar");
            row.FullName.Should().NotBeNull("koruma kişisel alanları boşaltmadan önce atar");
        }
    }
}
