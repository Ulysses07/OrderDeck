using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Takma ada bakan yerler yalnız spec 2026-12-22 §9 tablosundakilerdir (S5): takma ad yalnız elle yazılan kaynaklarda
/// (form, Shopper) ve onların izinde uygulanır. Sohbet yolları ve Instagram yorum işi takma ada hiç bakmaz: eski yazıma
/// eşit bir sohbet adı gerçekten başka bir hesaptır. Banka eşleştiricisi de bakmaz. Kaynak taranır: takma ad tablosunun
/// (<c>CustomerUsernameAliases</c>), varlık tipinin (<c>CustomerUsernameAlias</c>; <c>Set&lt;…&gt;()</c> tablo adını
/// anmadan okur) ya da okuyucusunun (<c>UsernameAliasReader</c>) adı geçen her sunucu dosyası izin listesindedir. Yasak
/// dosyalar yazım düzeltmesinin ad alanına da hiç atıf yapmaz: oradaki bir servis takma ada dolaylı bakabilir. Yalnız
/// yorumdan oluşan satırlar sayılmaz; yorum okuma değildir.
/// </summary>
public sealed class UsernameAliasConventionTests
{
    /// <summary>Takma ada bakışı ele veren adlar: tablo (DbSet) ve okuyucu.</summary>
    private static readonly string[] AliasNames = ["CustomerUsernameAliases", "UsernameAliasReader"];

    /// <summary>Varlık tipinin adı, sözcük sınırıyla: <c>CustomerUsernameAliases</c> ve <c>CustomerUsernameAliasIndex</c>
    /// buna takılmaz.</summary>
    private static readonly Regex AliasEntity = new(@"\bCustomerUsernameAlias\b", RegexOptions.CultureInvariant);

    /// <summary>Yazım düzeltmesinin ad alanına atıf: <c>using</c> ya da nitelikli ad. Ad alanındaki tipler (ör.
    /// <c>UsernameFixPhone</c>) ona atıf yapmadan derlenmez; tip adları bu sözcüğe takılmaz.</summary>
    private static readonly Regex UsernameFixNamespace = new(@"\bUsernameFix\b", RegexOptions.CultureInvariant);

    /// <summary>İzinli klasörler (sunucu projesine göre önek): yazım düzeltmesinin kendi klasörü ve göçler.</summary>
    private static readonly string[] AllowedFolders = ["Services/CustomerSync/UsernameFix/", "Data/Migrations/"];

    /// <summary>İzinli dosyalar: varlığın kendisi, bağlam ve DI kaydı ile §9 tablosunun bakan yerleri (itiş, Shopper
    /// kaydı ve katılması, form alınışı, anahtar onarımı, panel kartı ve kimlik kuralı).</summary>
    private static readonly string[] AllowedFiles =
    [
        "Domain/CustomerUsernameAlias.cs",
        "Data/LicenseDbContext.cs",
        "Program.cs",
        "Controllers/Licenses/LicensesWpfCustomersSyncController.cs",
        "Controllers/Shopper/ShopperAuthController.cs",
        "Controllers/Shopper/ShopperBroadcastersController.cs",
        "Services/IntakeForm/IntakeFormService.cs",
        "Services/CustomerSync/IdentityKeyRepairJob.cs",
        "Controllers/Panel/PanelCustomersController.cs",
        "Controllers/Panel/PanelSearchController.cs",
    ];

    /// <summary>Takma ada hiç bakmaması gerekenlerin adıyla anılanları: Instagram yorum işi (S5 kural 1) ve banka
    /// eşleştiricisi. İzin listesine girmezler.</summary>
    private static readonly string[] NeverFiles =
    [
        "Services/Instagram/InstagramLiveCommentJob.cs",
        "Services/Bank/PaymentMatcher.cs",
    ];

    [Fact]
    public void Takma_adi_yalniz_izinli_dosyalar_okur()
    {
        var root = ServerSourceRoot();

        // Listeler gerçek dosyaları gösterir: taşınan ya da yeniden adlandırılan dosya listeyi sessizce eskitmesin.
        AllowedFiles.Concat(NeverFiles).Where(file => !File.Exists(Path.Combine(root, file)))
            .Should().BeEmpty("izin ve yasak listesindeki her dosya sunucu projesinde bulunmalı");
        NeverFiles.Should().NotContain(file => IsAllowed(file), "yorum işi ve banka eşleştiricisi izin listesine girmez");

        var mentioning = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .Where(relative => !relative.StartsWith("bin/", StringComparison.Ordinal)
                               && !relative.StartsWith("obj/", StringComparison.Ordinal))
            .Where(relative => MentionsAlias(File.ReadAllText(Path.Combine(root, relative))))
            .ToList();

        // Taramanın gerçekten koştuğunun kanıtı: okuyucunun kendi dosyası ve yalnız tip adıyla anılan varlık dosyası
        // bulunur.
        mentioning.Should().Contain("Services/CustomerSync/UsernameFix/UsernameAliasReader.cs");
        mentioning.Should().Contain("Domain/CustomerUsernameAlias.cs");
        mentioning.Where(relative => !IsAllowed(relative)).Should().BeEmpty(
            "takma ada yalnız spec §9 tablosundaki yerler bakar; sohbet yolları ve Instagram yorum işi bakmaz (S5). "
            + "Yeni bir bakan yer gerekiyorsa önce spec'teki tablo, sonra bu liste değişir");
        mentioning.Should().NotContain(NeverFiles);

        // Yasak dosyalar takma ada dolaylı da bakmaz: yazım düzeltmesinin klasörü bütünüyle izinli olduğu için oradaki bir
        // servisi (form kuralları, kimlik kuralı) çağırmaları yukarıdaki taramadan geçerdi. Ad alanı taraması gerçekten
        // eşleşir: DI kaydı onu anar.
        ReferencesUsernameFix(File.ReadAllText(Path.Combine(root, "Program.cs"))).Should().BeTrue();
        NeverFiles.Where(file => ReferencesUsernameFix(File.ReadAllText(Path.Combine(root, file)))).Should().BeEmpty(
            "yorum işi ve banka eşleştiricisi yazım düzeltmesinin ad alanını kullanmaz (S5)");
    }

    private static bool IsAllowed(string relative) =>
        AllowedFiles.Contains(relative, StringComparer.Ordinal)
        || AllowedFolders.Any(folder => relative.StartsWith(folder, StringComparison.Ordinal));

    private static bool MentionsAlias(string text) =>
        CodeLines(text).Any(line => AliasNames.Any(name => line.Contains(name, StringComparison.Ordinal))
                                    || AliasEntity.IsMatch(line));

    private static bool ReferencesUsernameFix(string text) => CodeLines(text).Any(UsernameFixNamespace.IsMatch);

    /// <summary>Yalnız yorumdan oluşan satırlar (<c>//</c>, <c>///</c>) atlanır; kod ve dize sabitleri taranır.</summary>
    private static IEnumerable<string> CodeLines(string text) =>
        text.Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal));

    /// <summary>
    /// Sunucu projesinin kaynak kökü, test çıktısından yukarı aranarak (<c>GroupIdWriteConventionTests</c> deseni).
    /// Bulunamazsa patlar: hiçbir dosyayı taramayan yeşil bir test, testin hiç olmamasından beterdir.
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
