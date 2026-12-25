using Microsoft.Extensions.Configuration;

namespace OrderDeck.LicenseServer.Services.Sms;

/// <summary>
/// Ticari kampanya SMS'inin sonuna eklenen ret satırının TEK kurucusu.
/// İSKELET: gövdeler Task 2'de yazılır (spec
/// docs/superpowers/specs/2026-12-25-sms-ret-baglantisi-design.md §6.1).
/// </summary>
public sealed class SmsOptOutLinks
{
    public const int CodeLength = 8;

    public SmsOptOutLinks(IConfiguration config) => throw new NotImplementedException();

    public string Host => throw new NotImplementedException();

    public static string NewCode() => throw new NotImplementedException();

    public static bool TryParseCode(string? pathSegment, out string code)
        => throw new NotImplementedException();

    public string Line(string code) => throw new NotImplementedException();

    public string Compose(string body, string code) => throw new NotImplementedException();

    public int SegmentsFor(string body) => throw new NotImplementedException();
}
