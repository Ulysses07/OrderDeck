using FluentAssertions;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Banka havalesi onayının deploy yüzeyi (spec 2026-10-10 §14, §15 S2a; saf, fikstürsüz; desen
/// <c>PersonBalanceDeployTests</c>). Prod'da license-server'ın <c>env_file</c>'ı yok: <c>.env</c>'deki anahtar
/// container'a yalnız compose'un <c>environment:</c> eşlemesindeki satırla geçer. README'nin <c>.env</c> şablonu da
/// burada sabitlenir.
/// </summary>
public sealed class BankQuestionsDeployTests
{
    /// <summary>Varsayılan SAYI: int binder'ı boş dizeyi ayrıştıramaz ve <c>BankOptions</c> açılışta okunur, boş
    /// varsayılan sunucuyu düşürürdü. <c>:?</c> eksik <c>.env</c> satırında CI'ın <c>docker compose config -q</c>
    /// kapısını düşürüp her deploy'u kilitlerdi.</summary>
    [Fact]
    public void Compose_iki_ayari_sayisal_varsayilanla_gecirir()
    {
        var compose = ReadRepoFile("deploy/docker-compose.yml");

        compose.Should().Contain("      OrderDeck__Bank__ExpectationTtlDays: \"${OrderDeck__Bank__ExpectationTtlDays:-14}\"")
            .And.Contain("      OrderDeck__Bank__StaleFeedAfterMinutes: \"${OrderDeck__Bank__StaleFeedAfterMinutes:-120}\"")
            .And.NotContain("${OrderDeck__Bank__ExpectationTtlDays:?").And.NotContain("${OrderDeck__Bank__StaleFeedAfterMinutes:?");
    }

    /// <summary>Şablonda iki satır da kapalı (<c># </c>): değer compose varsayılanından gelir, yalnız değiştirmek için
    /// açılır.</summary>
    [Fact]
    public void README_env_sablonunda_iki_satir_var()
    {
        var readme = ReadRepoFile("deploy/README.md");

        readme.Should().Contain("# OrderDeck__Bank__ExpectationTtlDays=14")
            .And.Contain("# OrderDeck__Bank__StaleFeedAfterMinutes=120");
    }

    /// <summary>S3d: banka kapısının alt sınırı (B-W1 sürümü) metindir, boş varsayılan güvenlidir: boş değeri kapı ve
    /// <c>bank-questions enable</c> "tanımsız" okur (enable reddeder, sorular açılmış lisansta "Elle gir" 409). <c>:?</c>
    /// eksik <c>.env</c> satırında CI'ın <c>docker compose config -q</c> kapısını düşürüp her deploy'u kilitlerdi.</summary>
    [Fact]
    public void Compose_MinClientVersion_bos_varsayilanla_gecirir()
    {
        var compose = ReadRepoFile("deploy/docker-compose.yml");

        compose.Should().Contain("      OrderDeck__Bank__MinClientVersion: \"${OrderDeck__Bank__MinClientVersion:-}\"")
            .And.NotContain("${OrderDeck__Bank__MinClientVersion:?");
    }

    /// <summary>Şablonda satır kapalı (<c># </c>): B-W1 yayımlanıp üç PC güncellenince yazılır (pilotun işletim adımı).</summary>
    [Fact]
    public void README_env_sablonunda_MinClientVersion_satiri_var()
    {
        var readme = ReadRepoFile("deploy/README.md");

        readme.Should().Contain("# OrderDeck__Bank__MinClientVersion=");
    }

    /// <summary>Havale sorularını yalnız CLI açar ve kapatır; açılışın ve kill switch'in komutu ile S2a'nın geri alma
    /// uyarısı (eski imajda komut ikinci bir sunucu süreci başlatır, pencerenin iki kalıntısı) README'de bulunmalı. Deploy
    /// geri alması veritabanını geri yüklemez: pencerede silinen shopper'ların listesi imha kaydından çıkar (özet
    /// e-postaları yedekten dönüşün dayanağıdır, satır atlamaya açık). S2b, S3a, S3b ve S3d'nin geri alma blokları da
    /// bulunmalı (S3a: pencerede açılan kiranın istekteki değerleri boş kalır; S3b: göç dar IBAN tekilini düşürür, geri dönülen
    /// S3a imajı çok bağa hazırdır; S3d: önceki imajın koşucusu yok, adımlar ve kargo kararının geri çevrilmesi bekler) ve
    /// <c>enable</c>'ın üçüncü koşulu (<c>Bank:MinClientVersion</c>; kuru koşunun "Koşul 3" satırı). S3c'nin bloğu (göç yalnız
    /// <c>BankFeedAlerts</c>'ı ekler; pencerede "Yeni dekont" yeniden ad ve tutar taşır) ve pilot kapılarında bekçinin
    /// <c>Admin__AlertEmail</c> satırı da bulunmalı. S4'ün bloğu (göç yok; S3c imajında silme kilidi ve kilit altı kapı yok) açık
    /// lisansı geri almadan önce <c>disable --apply</c> ile kapattırmalı.</summary>
    [Fact]
    public void README_komutlari_ve_geri_alma_uyarisi_var()
    {
        var readme = ReadRepoFile("deploy/README.md");

        readme.Should().Contain("bank-questions enable --license", "açılışın komutu yazılı olmalı")
            .And.Contain("bank-questions disable --license", "kill switch komutu yazılı olmalı")
            .And.Contain("Banka Faz 2 S2a tabanı", "geri alma bölümünde S2a bloğu olmalı")
            .And.Contain("Banka Faz 2 S2b tabanı", "geri alma bölümünde S2b bloğu olmalı")
            .And.Contain("Banka Faz 2 S3a tabanı", "geri alma bölümünde S3a bloğu olmalı")
            .And.Contain("Banka Faz 2 S3b tabanı", "geri alma bölümünde S3b bloğu olmalı")
            .And.Contain("Banka Faz 2 S3d tabanı", "geri alma bölümünde S3d bloğu olmalı")
            .And.Contain("Koşul 3", "enable'ın üçüncü koşulu (Bank:MinClientVersion) ve kuru koşunun satırı yazılı olmalı")
            .And.Contain(
                "`SELECT DISTINCT SubjectId FROM DataDestructionRecords WHERE [Trigger] = 'shopper-purge' AND OccurredAt >= '<geri alma anı>'`",
                "pencerede silinenler imha kaydından listelenmeli")
            .And.Contain("Banka Faz 2 S3c tabanı", "geri alma bölümünde S3c bloğu olmalı")
            .And.Contain("bekçinin pilot kapısı", "pilot kapılarında Admin__AlertEmail satırı olmalı")
            .And.Contain("Banka Faz 2 S4 tabanı", "geri alma bölümünde S4 bloğu olmalı");

        // Yalnız S4 bloğunun metni sınanır (S4 planı Görev 14 Step 1): bloğun başından sonraki ilk "Havale soruları" başlığına
        // dek; başlık yoksa düşer, dosya sonuna uzanılmaz. "bank-questions disable --license <id>" README'de zaten var (kill
        // switch), bütün dosyada aranan iddia S4 bloğunun talimatını hiç sınamazdı.
        var start = readme.IndexOf("Banka Faz 2 S4 tabanı", StringComparison.Ordinal);
        var end = readme.IndexOf("> **Havale soruları", start, StringComparison.Ordinal);
        end.Should().BePositive("S4 bloğu S3c bloğunun altında, 'Havale soruları' başlığının hemen önünde olmalı");
        readme[start..end].Should().Contain("Geri almadan önce", "S4 bloğu geri almadan önceki adımı yazmalı")
            .And.Contain("bank-questions disable --license <id> --apply",
                "S4 bloğu açık lisansın geri almadan önce kapatılmasını söylemeli");
    }

    private static string ReadRepoFile(string relativePath) => File.ReadAllText(FindRepoFile(relativePath));

    /// <summary>Testler bin klasöründen koşuyor; repo kökünü yukarı yürüyerek buluyoruz (PersonBalanceDeployTests gibi).</summary>
    private static string FindRepoFile(string relativePath)
    {
        var parts = relativePath.Split('/');
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, Path.Combine(parts));
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException(
            $"{relativePath} bulunamadı ({AppContext.BaseDirectory} klasöründen yukarı arandı). " +
            "Dosya taşındıysa bu testi güncelle; testi silme.");
    }
}
