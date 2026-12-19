using System.Text.RegularExpressions;

namespace OrderDeck.Tests.App;

/// <summary>
/// KALICI BEKÇİ — YouTube handle gösterimi (ortak sözleşme 2026-12-19).
///
/// NEDEN VAR: müşterinin <c>Username</c>'i kimliktir; YouTube'da kanal kimliğidir (<c>UC…</c>, 24 karakter) ve
/// sahibe hiçbir yerde gösterilmez. Bir görünüm onu doğrudan bağlarsa (metin, ipucu, erişilebilirlik adı) derleme
/// de çalışma anı da hata vermez: kanal kimliği sessizce ekrana çıkar. Gösterim <c>Display</c> / <c>Handle</c>
/// gibi kuraldan geçen (<c>CustomerIdentity.NameOf</c> / <c>HandleOf</c>) bir özellik üzerinden yapılır.
///
/// KAPSAM DIŞI: operatörün YAZDIĞI kutular (<c>CustomerUsername</c>, <c>x:Name="UsernameBox"</c>) — onlar giriştir,
/// bir müşterinin saklanan kimliğinin gösterimi değil.
/// </summary>
public class RawUsernameBindingGuardTests
{
    /// <summary>"{Binding Username}", "{Binding Path=Username, …}", "{Binding Customer.Username}",
    /// "{Binding Label.Username, …}" — sonu tam <c>Username</c> olan her bağlama yolu.</summary>
    private static readonly Regex RawUsernameBinding =
        new(@"\{Binding\s+(?:Path\s*=\s*)?(?:[\w.]+\.)?Username\s*[,}]", RegexOptions.Compiled);

    [Fact]
    public void No_view_binds_a_raw_username()
    {
        var offenders = new List<string>();
        var root = RepoRoot();

        foreach (var file in Directory
                     .EnumerateFiles(Path.Combine(root, "OrderDeck.App"), "*.xaml", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                                 && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            var xaml = File.ReadAllText(file);
            foreach (Match m in RawUsernameBinding.Matches(xaml))
            {
                var line = xaml[..m.Index].Count(c => c == '\n') + 1;
                offenders.Add($"{Path.GetRelativePath(root, file)}:{line} — {m.Value}");
            }
        }

        Assert.True(offenders.Count == 0,
            "Ham Username bağlaması (YouTube'da kanal kimliği ekrana çıkar; Display/Handle kullan):" +
            Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    [Theory]
    [InlineData("ToolTip=\"{Binding Username}\"", true)]
    [InlineData("Text=\"{Binding Path=Username, Mode=OneWay}\"", true)]
    [InlineData("Text=\"{Binding Customer.Username}\"", true)]
    [InlineData("Text=\"{Binding Label.Username, StringFormat='{}{0}'}\"", true)]
    [InlineData("Text=\"{Binding CustomerUsername, UpdateSourceTrigger=PropertyChanged}\"", false)] // operatörün yazdığı kutu
    [InlineData("Text=\"{Binding Display}\"", false)]
    [InlineData("Text=\"{Binding UsernameHint}\"", false)]
    public void The_pattern_catches_raw_username_paths_only(string xaml, bool expected)
        => Assert.Equal(expected, RawUsernameBinding.IsMatch(xaml));

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OrderDeck.sln")))
            dir = dir.Parent;

        Assert.True(dir is not null, "OrderDeck.sln bulunamadı — depo kökü tespit edilemedi.");
        return dir!.FullName;
    }
}
