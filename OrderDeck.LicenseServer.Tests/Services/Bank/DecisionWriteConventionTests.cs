using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Tasarım §2.4: "<c>Decision</c> yazan her yol <c>PaymentMatch.UpdatedAt</c>'i ilerletir" (S3a planı Karar 2, Görev 12). Prod'da
/// RCSI açık: kilidin açık <c>Decision</c> denetimi uçuştaki karar yazımını beklemez, onu yalnız jeton yakalar
/// (<see cref="BankDecisionTokenRcsiRelationalTests"/>). İzlenen satırda bağlam jetonu kendiliğinden ilerletir; küme tabanlı yazım
/// (<c>ExecuteUpdate</c>'in <c>SetProperty</c>'si ya da ham SQL <c>UPDATE … SET</c>) onu atlayabilir ve arka plan yazısının bayat
/// okumayla verdiği kararı kaydettirirdi. Sunucu kodunda <c>Decision</c> ve <c>DecisionRevision</c>'a böyle yazım yoktur; kaynak
/// taranır (göçler hariç; <c>GroupIdWriteConventionTests</c> deseni). Küme tabanlı yazım gerekirse (S3b) <c>UpdatedAt</c>'le
/// birlikte yazılır ve bu test o yazımı açıkça tanıyacak biçimde güncellenir. Test kodundaki ham UPDATE taranmaz.
/// </summary>
public sealed class DecisionWriteConventionTests
{
    private static readonly Regex ExecuteUpdateOnDecision =
        new(@"SetProperty\s*\(\s*\w+\s*=>\s*\w+\.Decision(?:Revision)?\s*,", RegexOptions.Compiled);

    // SQL anahtar sözcükleri bu kod tabanında büyük harfle yazılıyor. Sütun SET ile WHERE arasında aranır: WHERE'deki okuma
    // (ör. "WHERE [Decision] = N'None'") yazım değildir. DecidedAt ve DecidedVia eşleşmez (\b, "Decision" öneki).
    private static readonly Regex RawSqlOnDecision =
        new(@"\bUPDATE\b[^;]{0,400}?\bSET\b(?:(?!\bWHERE\b)[^;]){0,400}?\[?\bDecision(?:Revision)?\b\]?\s*=(?!=)",
            RegexOptions.Compiled | RegexOptions.Singleline);

    [Theory]
    [InlineData("db.PaymentMatches.ExecuteUpdateAsync(s => s.SetProperty(m => m.Decision, PaymentMatchDecision.Unmatched));")]
    [InlineData("db.PaymentMatches.ExecuteUpdateAsync(s => s.SetProperty(m => m.DecisionRevision, m => m.DecisionRevision + 1));")]
    [InlineData("\"UPDATE PaymentMatches SET Decision = @d WHERE Id = @id\"")]
    [InlineData("\"UPDATE [PaymentMatches] SET [UpdatedAt] = @u, [DecisionRevision] = [DecisionRevision] + 1 WHERE [Id] = @id\"")]
    [InlineData("$\"UPDATE [PaymentMatches] SET [Decision] = N'Awaiting', [UpdatedAt] = {at} WHERE [BankTransactionId] = {id}\"")]
    public void Kaliplar_yasak_yazimi_yakalar(string sample) =>
        (ExecuteUpdateOnDecision.IsMatch(sample) || RawSqlOnDecision.IsMatch(sample)).Should().BeTrue();

    [Theory]
    [InlineData("row.Decision = PaymentMatchDecision.Awaiting; row.DecisionRevision++;")]
    [InlineData("s.SetProperty(m => m.DecidedAt, now)")]
    [InlineData("s.SetProperty(m => m.DecidedVia, surface)")]
    [InlineData("\"UPDATE [PaymentMatches] SET [Evidence] = NULL WHERE [Decision] = N'None'\"")]
    [InlineData("\"UPDATE [Licenses] SET [BankQuestionsEnabled] = 0\"; var none = PaymentMatchDecision.None;")]
    public void Kaliplar_izinli_yazimi_yakalamaz(string sample) =>
        (ExecuteUpdateOnDecision.IsMatch(sample) || RawSqlOnDecision.IsMatch(sample)).Should().BeFalse();

    [Fact]
    public void Sunucu_kodunda_Decisiona_ExecuteUpdate_ya_da_ham_SQL_ile_yazim_yok()
    {
        var root = ServerSourceRoot();
        var files = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(file => !Excluded(root, file))
            .ToList();
        files.Should().Contain(file => file.EndsWith("BankPaymentDecisionService.cs", StringComparison.Ordinal),
            "tarama karar yazıcısını kapsamalı");

        var offenders = files
            .Where(file =>
            {
                var text = File.ReadAllText(file);
                return ExecuteUpdateOnDecision.IsMatch(text) || RawSqlOnDecision.IsMatch(text);
            })
            .Select(file => Path.GetRelativePath(root, file))
            .ToList();

        offenders.Should().BeEmpty(
            "Decision ve DecisionRevision yalnız izlenen satır üzerinden yazılır; jeton (UpdatedAt) ilerlemeli (tasarım §2.4)");
    }

    private static bool Excluded(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
        return relative.StartsWith("Data/Migrations/", StringComparison.Ordinal)
            || relative.StartsWith("bin/", StringComparison.Ordinal)
            || relative.StartsWith("obj/", StringComparison.Ordinal);
    }

    /// <summary>
    /// Sunucu projesinin kaynak kökü, test çıktısından yukarı aranarak (<c>GroupIdWriteConventionTests</c> deseni). Bulunamazsa
    /// sessizce geçmek yerine patlar: hiçbir dosyayı taramayan yeşil bir test, testin hiç olmamasından beterdir.
    /// </summary>
    private static string ServerSourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "OrderDeck.LicenseServer");
            if (File.Exists(Path.Combine(candidate, "OrderDeck.LicenseServer.csproj"))) return candidate;
        }
        throw new InvalidOperationException("OrderDeck.LicenseServer kaynak dizini bulunamadı (test kaynak ağacından koşmalı).");
    }
}
