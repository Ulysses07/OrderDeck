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
///
/// İSTİSNA: ham kullanıcı adını bağlamak gerçekten gerekiyorsa (ör. kimliği bilerek gösteren bir tanılama ekranı)
/// bağlama <see cref="Allowed"/> listesine dosyası, metni ve GEREKÇESİYLE yazılır. Liste bugün boş.
/// </summary>
public class RawUsernameBindingGuardTests
{
    /// <summary>Sonu tam <c>Username</c> olan bağlama yolları, üç yazımda:
    /// <list type="bullet">
    ///   <item>konumsal: <c>{Binding Username}</c>, <c>{Binding Customer.Username, …}</c>;</item>
    ///   <item>adlı, herhangi bir sırada: <c>{Binding Path=Username}</c>, <c>{Binding Mode=OneWay, Path=Label.Username}</c>;</item>
    ///   <item>öğe sözdizimi (MultiBinding çocukları dahil): <c>&lt;Binding Path="Customer.Username"/&gt;</c>.</item>
    /// </list></summary>
    private static readonly Regex RawUsernameBinding = new(
        @"\{Binding\s+(?:[\w.]+\.)?Username\s*[,}]"
        + @"|\{Binding\b[^""]*?\bPath\s*=\s*(?:[\w.]+\.)?Username\s*[,}]"
        + @"|<(?:\w+:)?Binding\b[^>]*?\bPath\s*=\s*""(?:[\w.]+\.)?Username""",
        RegexOptions.Compiled);

    /// <summary>Bilerek izin verilen ham kullanıcı adı bağlamaları: depo köküne göre dosya ("/" ile), bağlamanın
    /// yakalanan metni (birebir) ve gerekçe. Bugün boş: hiçbir görünüm ham kullanıcı adı bağlamıyor.</summary>
    private static readonly (string File, string Binding, string Reason)[] Allowed = [];

    [Fact]
    public void No_view_binds_a_raw_username()
    {
        var offenders = new List<string>();
        var unused = Allowed.ToList();
        var root = RepoRoot();

        foreach (var file in Directory
                     .EnumerateFiles(Path.Combine(root, "OrderDeck.App"), "*.xaml", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                                 && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            var xaml = File.ReadAllText(file);
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach (Match m in RawUsernameBinding.Matches(xaml))
            {
                if (IsAllowed(Allowed, relative, m.Value, out var entry))
                {
                    unused.Remove(entry);
                    continue;
                }
                var line = xaml[..m.Index].Count(c => c == '\n') + 1;
                offenders.Add($"{relative}:{line} — {m.Value}");
            }
        }

        Assert.True(offenders.Count == 0,
            "Ham Username bağlaması (YouTube'da kanal kimliği ekrana çıkar; Display/Handle kullan, ya da gerekçesiyle " +
            "izin listesine yaz):" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
        Assert.True(unused.Count == 0,
            "İzin listesinde karşılığı kalmamış öğe (bağlama silinmiş ya da değişmiş; listeden çıkar):" +
            Environment.NewLine + string.Join(Environment.NewLine, unused.Select(u => $"{u.File} — {u.Binding}")));
    }

    [Fact]
    public void Every_allowed_binding_states_its_reason()
        => Assert.All(Allowed, a => Assert.False(string.IsNullOrWhiteSpace(a.Reason), $"{a.File} — {a.Binding}: gerekçe yok"));

    private static bool IsAllowed((string File, string Binding, string Reason)[] allowed, string file, string binding,
        out (string File, string Binding, string Reason) entry)
    {
        entry = allowed.FirstOrDefault(a =>
            string.Equals(a.File, file, StringComparison.Ordinal) && string.Equals(a.Binding, binding, StringComparison.Ordinal));
        return entry.File is not null;
    }

    // ── Bekçinin kendisi: kalıp ve izin listesi beklendiği gibi çalışıyor mu ──

    [Theory]
    // Yakalar: konumsal
    [InlineData("ToolTip=\"{Binding Username}\"", true)]
    [InlineData("Text=\"{Binding Customer.Username}\"", true)]
    [InlineData("Text=\"{Binding Label.Username, StringFormat='{}{0}'}\"", true)]
    // Yakalar: Path=…, başta ya da sonda
    [InlineData("Text=\"{Binding Path=Username, Mode=OneWay}\"", true)]
    [InlineData("Text=\"{Binding Mode=OneWay, Path=Customer.Username}\"", true)]
    [InlineData("Text=\"{Binding ElementName=Row, Path=DataContext.Username}\"", true)]
    // Yakalar: öğe sözdizimi
    [InlineData("<Binding Path=\"Username\"/>", true)]
    [InlineData("<Binding Path=\"Customer.Username\" Mode=\"OneWay\"/>", true)]
    [InlineData("<Binding Mode=\"OneWay\"\n         Path=\"Label.Username\" />", true)]
    // Yakalamaz: operatörün yazdığı kutu, kuraldan geçen özellikler, benzer adlar
    [InlineData("Text=\"{Binding CustomerUsername, UpdateSourceTrigger=PropertyChanged}\"", false)]
    [InlineData("<Binding Path=\"CustomerUsername\"/>", false)]
    [InlineData("Text=\"{Binding Display}\"", false)]
    [InlineData("ToolTip=\"{Binding Handle}\"", false)]
    [InlineData("<Binding Path=\"CustomerDisplay\"/>", false)]
    [InlineData("Text=\"{Binding UsernameHint}\"", false)]
    [InlineData("Text=\"{Binding Path=UsernameHint}\"", false)]
    [InlineData("<TextBox x:Name=\"UsernameBox\" Tag=\"Username\"/>", false)]
    public void The_pattern_catches_raw_username_paths_only(string xaml, bool expected)
        => Assert.Equal(expected, RawUsernameBinding.IsMatch(xaml));

    [Fact]
    public void The_allow_list_matches_only_the_exact_file_and_binding()
    {
        var allowed = new[] { ("OrderDeck.App/Views/Ornek.xaml", "{Binding Username}", "örnek gerekçe") };

        Assert.True(IsAllowed(allowed, "OrderDeck.App/Views/Ornek.xaml", "{Binding Username}", out _));
        Assert.False(IsAllowed(allowed, "OrderDeck.App/Views/Baska.xaml", "{Binding Username}", out _));
        Assert.False(IsAllowed(allowed, "OrderDeck.App/Views/Ornek.xaml", "{Binding Customer.Username}", out _));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OrderDeck.sln")))
            dir = dir.Parent;

        Assert.True(dir is not null, "OrderDeck.sln bulunamadı — depo kökü tespit edilemedi.");
        return dir!.FullName;
    }
}
