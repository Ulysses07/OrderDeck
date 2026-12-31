using System.Reflection;
using FluentAssertions;
using OrderDeck.Licensing.Api.Models;
using ServerIntakeFormController = OrderDeck.LicenseServer.Controllers.IntakeFormController;

namespace OrderDeck.Tests.Licensing;

/// <summary>
/// Kayıt akışının sunucu gövdesi (<see cref="ServerIntakeFormController.SubmissionBody"/>) ile masaüstünün okuduğu tip
/// (<see cref="IntakeFormSubmissionDto"/>) aynı alanları aynı sırayla taşır (spec 2026-12-23 §7). Biri eklenir ya da adı
/// değişirse öbürü de değişmeli: masaüstü bilmediği alanı sessizce atar, adı tutmayan alan hiç gelmemiş sayılır (şirket
/// adına fatura bilgisi böyle kaybolurdu). Tipler nullable sarmalı dışında aynı: istemcide sonradan eklenen alanlar
/// varsayılanlıdır.
/// </summary>
public sealed class IntakeFormSubmissionDtoParityTests
{
    [Fact]
    public void Sunucu_govdesi_ve_istemci_tipi_ayni_alanlari_ayni_sirayla_tasir()
    {
        var server = Parameters(typeof(ServerIntakeFormController.SubmissionBody));
        var client = Parameters(typeof(IntakeFormSubmissionDto));

        client.Select(p => p.Name).Should().Equal(
            server.Select(p => p.Name), (a, b) => string.Equals(a, b, StringComparison.Ordinal),
            "istemci kaydı sunucu gövdesinin alanlarını aynı adla ve aynı sırayla taşır");
        client.Select(p => $"{p.Name}: {Underlying(p.ParameterType).FullName}").Should().Equal(
            server.Select(p => $"{p.Name}: {Underlying(p.ParameterType).FullName}"),
            "alan tipleri nullable sarmalı dışında aynı");
    }

    private static ParameterInfo[] Parameters(Type record) => record.GetConstructors().Single().GetParameters();

    private static Type Underlying(Type type) => Nullable.GetUnderlyingType(type) ?? type;
}
