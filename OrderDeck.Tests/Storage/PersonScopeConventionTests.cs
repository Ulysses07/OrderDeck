using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage.Repositories;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// KALICI BEKÇİ — birleşik müşteri kişi kapsamı (spec 2026-12-21 §10, WPF katmanı).
///
/// NEDEN VAR: <c>GroupId</c> ile bağlı hesaplar etiket, kargo ve çekiliş okuyan her yolda tek kişidir. Bir okuma yolu
/// açılan satırın tek <c>CustomerId</c>'siyle okumaya geri dönerse derleme de çalışma anı da hata vermez: kişinin öbür
/// hesaplarının etiketleri ve dosyaları sessizce kaybolur (olayın kendisi, Review Focus 6). Dört kural:
/// <list type="bullet">
///   <item>(a) Yansıma: <see cref="LabelRepository"/>, <see cref="ShipmentRepository"/>, <see cref="GiveawayRepository"/>'nin
///     <c>Get</c>/<c>Count</c>/<c>Find</c>/<c>Sum</c>/<c>Has</c> ile başlayan genel metotları ham müşteri kimliği
///     (<c>string customerId</c>) ya da ham üye listesi (<c>memberIds</c>/<c>customerIds</c>) almaz; kişi metotları
///     <see cref="PaymentPerson"/> alır. İstisna: adı <c>ForRow</c> ile bitenler ve <see cref="ReflectionAllowed"/>.</item>
///   <item>(b) <c>new PaymentPerson(</c> (hedef türlü <c>PaymentPerson x = new(</c> dahil) üretimde yalnız
///     <c>CustomerRepository.cs</c>'te; tek satırlık kurucu <c>PaymentPerson.Single(</c> yalnız
///     <see cref="SingleFactoryAllowed"/>'daki dosyalarda.</item>
///   <item>(c) <c>Label</c>/<c>Shipment</c>/<c>GiveawayParticipant</c> SQL'inde <c>CustomerId = @…</c> ya da
///     <c>CustomerId = " + CustomerIdSql.Resolve</c>, ve <c>Label</c>/<c>Shipment</c> koleksiyonu üzerinde LINQ
///     <c>.CustomerId ==</c> (iki yön) ya da <c>string.Equals(….CustomerId, …)</c> (iki yön) yalnız adı <c>ForRow</c> ile biten ya da <see cref="SingleRowAllowed"/>'daki metotlarda.</item>
///   <item>(d) <c>…ForRow(</c> çağrıları yalnız <see cref="ForRowCallAllowed"/>'daki dosyalarda.</item>
/// </list>
/// İSTİSNA eklemek gerekirse girdi gerekçesiyle yazılır; kalıp testi kaçırıyorsa kalıp düzeltilir, liste genişletilmez.
/// </summary>
public sealed class PersonScopeConventionTests
{
    private static readonly string[] ReadPrefixes = ["Get", "Count", "Find", "Sum", "Has"];
    private static readonly string[] MemberListParameterNames = ["memberIds", "customerIds"];

    /// <summary>(a) Ham müşteri kimliği/listesi alması bilerek izinli depo okumaları: "Depo.Metot" → gerekçe.</summary>
    private static readonly Dictionary<string, string> ReflectionAllowed = new(StringComparer.Ordinal)
    {
        ["LabelRepository.GetPrintedTotal"] =
            "ödeme isteği yolu; bugün de person.MemberIds ile çağrılır, ham liste alır (spec §6)",
        ["LabelRepository.HasRemoteLabels"] =
            "ödeme isteği yolu; bugün de person.MemberIds ile çağrılır, ham liste alır (spec §6)",
    };

    /// <summary>(b) <c>PaymentPerson.Single(</c> çağrısının izinli olduğu dosya → gerekçe.</summary>
    private static readonly Dictionary<string, string> SingleFactoryAllowed = new(StringComparer.Ordinal)
    {
        ["PaymentRequestService.cs"] =
            "grup okunamadığında tek satır yedeği, ödeme isteği yolu, bugünkü davranış",
    };

    /// <summary>(c) Tek satır SQL'i bilerek izinli metotlar: "Sınıf.Metot" (ya da "Sınıf.*") → gerekçe.</summary>
    private static readonly Dictionary<string, string> SingleRowAllowed = new(StringComparer.Ordinal)
    {
        ["CustomerSyncRepository.MoveReferences"] = "yazma; kopyanın satırları asıl kayda taşınır, satır kalır (spec §6)",
        ["PaymentJobRepository.*"] = "ödeme işinin CustomerId'si; satır kalır (spec §6)",
        ["ShipmentService.DirectiveTarget"] =
            "kişinin açık dosyaları (GetAllOpenByPerson) içinde açılan satırın dosyasını öne alır, yoksa kişinin en yenisi; " +
            "okuma kişi kapsamında kalır, tek satıra daralmaz (spec §7.1)",
    };

    /// <summary>(d) <c>…ForRow(</c> çağrısının izinli olduğu dosya + çağrılan metot → gerekçe.</summary>
    private static readonly Dictionary<(string File, string Method), string> ForRowCallAllowed = new()
    {
        [("ShipmentService.cs", "GetOpenByCustomerForRow")] =
            "üye başına bağlama: her üyenin etiketi kendi satırının açık dosyasına bağlanır (spec §7.1)",
        [("PaymentMatcherService.cs", "GetCustomerSessionLabelTotalForRow")] =
            "dekont eşleştiricisi kapsam dışı; satır kalır (spec §10)",
    };

    // ── Kalıplar ──

    private static readonly Regex PersonConstruction = new(
        @"\bnew\s+PaymentPerson\s*\(|\bPaymentPerson\??\s+\w+\s*=\s*new\s*\(", RegexOptions.Compiled);

    private static readonly Regex PersonSingleFactory = new(@"\bPaymentPerson\s*\.\s*Single\s*\(", RegexOptions.Compiled);

    private static readonly Regex SqlSingleRow = new(
        @"CustomerId\s*=\s*@|CustomerId\s*=\s*""\s*\+\s*CustomerIdSql\.Resolve", RegexOptions.Compiled);

    private static readonly Regex SqlTable = new(@"\b(Label|Shipment|GiveawayParticipant)\b", RegexOptions.Compiled);

    /// <summary><c>x.CustomerId ==</c> ya da <c>== x.CustomerId</c>; <c>chain</c> <c>.CustomerId</c>'nin önündeki erişim
    /// zinciri (<c>l</c>, <c>c.Label</c>).</summary>
    private static readonly Regex LinqEquality = new(
        @"(?<chain>\b\w+(?:\.\w+)*)\.CustomerId\s*==(?!=)|==\s*(?<chain>\w+(?:\.\w+)*)\.CustomerId\b",
        RegexOptions.Compiled);

    /// <summary>Deponun alışılmış eşitlik yazımı: <c>string.Equals(x.CustomerId, …)</c> ve ters sıralısı
    /// <c>string.Equals(…, x.CustomerId)</c>. <c>!string.Equals</c> dışlamadır, kapsam okuması sayılmaz.</summary>
    private static readonly Regex[] LinqEqualsCall =
    [
        new(@"(?<![!\w])[Ss]tring\.Equals\(\s*(?<chain>\w+(?:\.\w+)*)\.CustomerId\s*,", RegexOptions.Compiled),
        new(@"(?<![!\w])[Ss]tring\.Equals\([^,]*,\s*(?<chain>\w+(?:\.\w+)*)\.CustomerId\s*[,)]", RegexOptions.Compiled),
    ];

    private static readonly Regex LabelOrShipment = new("label|shipment|participant",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Declaration = new(@"(public|internal|private)[^;{=]*\s(\w+)\s*\(", RegexOptions.Compiled);

    private static readonly Regex ForRowCall = new(@"\b(\w+ForRow)\s*\(", RegexOptions.Compiled);

    /// <summary>Erişim belirteciyle başlayan satırda bildirilen metodun adı (<c>name</c>). <c>[^;{=]*</c> <c>=</c>'i
    /// geçmez: ifade gövdeli özellik (<c>Open =&gt; …</c>) ya da alan ilklendiricisi (<c>s = …</c>) bildirim adı vermez,
    /// sağ yanlarındaki çağrılar sayılır.</summary>
    private static readonly Regex DeclaredMethod = new(
        @"^\s*(?:public|internal|private|protected)\b[^;{=]*\s(?<name>\w+)\s*\(", RegexOptions.Compiled);

    private const int Window = 400;

    // ── Kalıp testleri ──

    [Theory]
    [InlineData("var rows = conn.Query<Label>(\"SELECT * FROM Label WHERE CustomerId=@customerId\", new { customerId });")]
    [InlineData("var s = conn.QueryFirstOrDefault<Shipment>(@\"SELECT * FROM Shipment WHERE CustomerId = \" + CustomerIdSql.Resolve(\"@customerId\") + \" AND Status = 'Pending'\");")]
    [InlineData("var mine = labels.Where(l => l.CustomerId == id).ToList();")]
    [InlineData("var mine = _labels.GetByPerson(person).Where(r => id == r.CustomerId).ToList();")]
    [InlineData("var open = candidates.Where(c => c.Label.CustomerId == id).ToList();")]
    [InlineData("var mine = labels.Where(l => string.Equals(l.CustomerId, _customerId, StringComparison.Ordinal)).ToList();")]
    [InlineData("var mine = labels.Where(l => string.Equals(_customerId, l.CustomerId, StringComparison.Ordinal)).ToList();")]
    public void Kaliplar_tek_satir_SQL_ini_yakalar(string sample) =>
        SingleRowHits(sample).Should().NotBeEmpty();

    [Theory]
    [InlineData("var rows = conn.Query<Label>(\"SELECT * FROM Label WHERE CustomerId IN @memberIds\", new { memberIds });")]
    [InlineData("var mine = labels.Where(l => memberIds.Contains(l.CustomerId)).ToList();")]
    [InlineData("var jobs = conn.Query<PaymentJob>(\"SELECT * FROM PaymentJob WHERE CustomerId=@customerId\", new { customerId });")]
    [InlineData("var stale = _staleSelection is { } previous && previous.CustomerId == person.LeasedId;")]
    [InlineData("var others = labels.Where(l => !string.Equals(l.CustomerId, openedId, StringComparison.Ordinal)).ToList();")]
    public void Kaliplar_kisi_SQL_ini_yakalamaz(string sample) =>
        SingleRowHits(sample).Should().BeEmpty();

    [Fact]
    public void Kaliplar_metodun_adini_bildirimden_bulur()
    {
        const string source = """
            public sealed class Ornek
            {
                public Shipment? GetOpenByCustomerForRow(string customerId, DbWrite? write = null)
                {
                    return conn.QueryFirstOrDefault<Shipment>("SELECT * FROM Shipment WHERE CustomerId = @customerId");
                }
            }
            """;

        var hit = SingleRowHits(source).Should().ContainSingle().Subject;
        MethodAt(source, hit).Should().Be("GetOpenByCustomerForRow");
    }

    [Theory]
    [InlineData("    public Shipment? GetOpenByCustomerForRow(string customerId, DbWrite? write = null)", 0)]
    [InlineData("    /// <see cref=\"ShipmentRepository.GetOpenByCustomerForRow(string, DbWrite?)\"/>", 0)]
    [InlineData("        var existing = _shipments.GetOpenByCustomerForRow(customerId, write);", 1)]
    [InlineData("    private Shipment? Open => _shipments.GetOpenByCustomerForRow(_customerId);", 1)]
    [InlineData("    private Shipment? Find(string id) => _shipments.GetOpenByCustomerForRow(id);", 1)]
    [InlineData("    private readonly Shipment? _open = _shipments.GetOpenByCustomerForRow(_customerId);", 1)]
    public void Bildirim_satiri_ForRow_cagrisi_sayilmaz(string line, int expected) =>
        ForRowCalls(line).Should().HaveCount(expected);

    // ── Tarama testleri ──

    [Fact]
    public void Depo_okuma_metotlari_ham_musteri_kimligi_almaz()
    {
        var offenders = new List<string>();
        foreach (var repository in new[] { typeof(LabelRepository), typeof(ShipmentRepository), typeof(GiveawayRepository) })
        {
            var methods = repository.GetMethods(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            foreach (var method in methods.Where(m => ReadPrefixes.Any(p => m.Name.StartsWith(p, StringComparison.Ordinal))))
            {
                if (method.Name.EndsWith("ForRow", StringComparison.Ordinal)) continue;
                if (ReflectionAllowed.ContainsKey($"{repository.Name}.{method.Name}")) continue;
                var raw = method.GetParameters().Where(IsRawCustomerParameter).Select(p => p.Name).ToList();
                if (raw.Count > 0) offenders.Add($"{repository.Name}.{method.Name}({string.Join(", ", raw)})");
            }
        }

        offenders.Should().BeEmpty(
            "kişi okumaları PaymentPerson alır (spec §8, §10); tek satır okuması gerçekten gerekiyorsa adı ForRow ile biter");
    }

    [Fact]
    public void PaymentPerson_yalniz_depoda_kurulur()
    {
        var offenders = ProductionSources()
            .Where(s => !string.Equals(Path.GetFileName(s.Path), "CustomerRepository.cs", StringComparison.Ordinal))
            .Where(s => PersonConstruction.IsMatch(s.Code))
            .Select(s => s.Relative)
            .ToList();

        offenders.Should().BeEmpty("kişi yalnız CustomerRepository.GetPerson'dan okunur (spec §8)");
    }

    [Fact]
    public void PaymentPerson_Single_yalniz_izinli_dosyalarda()
    {
        var offenders = ProductionSources()
            .Where(s => !SingleFactoryAllowed.ContainsKey(Path.GetFileName(s.Path)))
            .Where(s => PersonSingleFactory.IsMatch(s.Code))
            .Select(s => s.Relative)
            .ToList();

        offenders.Should().BeEmpty(
            "PaymentPerson.Single tek satırlık kişi kurar; GetByPerson(PaymentPerson.Single(c)) tek satır okumasına dönüş olur (spec §8)");
    }

    [Theory]
    [InlineData("var p = new PaymentPerson(id, members);", true)]
    [InlineData("PaymentPerson person = new(id, members);", true)]
    [InlineData("PaymentPerson? person = new (id, members);", true)]
    [InlineData("public static PaymentPerson Single(Customer customer)", false)]
    public void Kaliplar_PaymentPerson_kurulumunu_yakalar(string sample, bool expected) =>
        PersonConstruction.IsMatch(sample).Should().Be(expected);

    [Fact]
    public void Tek_satir_SQL_yalniz_ForRow_ya_da_izinli_metotlarda()
    {
        var offenders = new List<string>();
        foreach (var source in ProductionSources())
        {
            var type = Path.GetFileName(source.Path).Split('.')[0];
            foreach (var hit in SingleRowHits(source.Code))
            {
                var method = MethodAt(source.Code, hit);
                if (method is not null
                    && (method.EndsWith("ForRow", StringComparison.Ordinal)
                        || SingleRowAllowed.ContainsKey($"{type}.{method}")
                        || SingleRowAllowed.ContainsKey($"{type}.*")))
                    continue;
                var line = source.Code[..hit].Count(c => c == '\n') + 1;
                offenders.Add($"{source.Relative}:{line} ({type}.{method ?? "?"})");
            }
        }

        offenders.Should().BeEmpty(
            "etiket, kargo ve çekiliş okumaları kişinin üye kümesiyle yapılır (CustomerId IN @memberIds, spec §8, §10)");
    }

    [Fact]
    public void ForRow_cagrilari_yalniz_izinli_dosyalarda()
    {
        var offenders = new List<string>();
        foreach (var source in ProductionSources())
        {
            var file = Path.GetFileName(source.Path);
            var lines = source.Code.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (var method in ForRowCalls(lines[i]))
                {
                    if (!ForRowCallAllowed.ContainsKey((file, method)))
                        offenders.Add($"{source.Relative}:{i + 1} ({method})");
                }
            }
        }

        offenders.Should().BeEmpty("tek satır okumaları yalnız üye başına bağlamada ve kapsam dışı yollarda (spec §7.1, §10)");
    }

    [Fact]
    public void Her_izin_gerekcesini_yazar()
    {
        ReflectionAllowed.Values.Should().OnlyContain(r => !string.IsNullOrWhiteSpace(r));
        SingleRowAllowed.Values.Should().OnlyContain(r => !string.IsNullOrWhiteSpace(r));
        ForRowCallAllowed.Values.Should().OnlyContain(r => !string.IsNullOrWhiteSpace(r));
        SingleFactoryAllowed.Values.Should().OnlyContain(r => !string.IsNullOrWhiteSpace(r));
    }

    // ── Yardımcılar ──

    private static bool IsRawCustomerParameter(ParameterInfo parameter)
    {
        if (parameter.ParameterType == typeof(string))
            return string.Equals(parameter.Name, "customerId", StringComparison.Ordinal);
        return MemberListParameterNames.Contains(parameter.Name, StringComparer.Ordinal)
            && typeof(IEnumerable<string>).IsAssignableFrom(parameter.ParameterType);
    }

    /// <summary>Kaynakta (c) kuralına takılan konumlar: <c>Label</c>/<c>Shipment</c>/<c>GiveawayParticipant</c> geçen
    /// SQL'de tek satır eşitliği, ya da <c>Label</c>/<c>Shipment</c> koleksiyonu üzerinde LINQ eşitliği.</summary>
    private static IReadOnlyList<int> SingleRowHits(string code)
    {
        var hits = new List<int>();
        foreach (Match m in SqlSingleRow.Matches(code))
        {
            var start = Math.Max(0, m.Index - Window);
            if (SqlTable.IsMatch(code[start..m.Index])) hits.Add(m.Index);
        }
        foreach (var regex in LinqEqualsCall.Prepend(LinqEquality))
        {
            foreach (Match m in regex.Matches(code))
            {
                if (OnLabelOrShipmentCollection(code, m.Index, m.Groups["chain"].Value)) hits.Add(m.Index);
            }
        }
        return hits.Distinct().Order().ToList();
    }

    /// <summary>
    /// Eşitliğin bir etiket/kargo koleksiyonu üzerinde olup olmadığı: erişim zinciri etiketi ya da kargoyu adlandırıyorsa
    /// (<c>c.Label.CustomerId</c>, <c>shipment.CustomerId</c>) ya da zincirin kökü bir lambda parametresiyse ve o lambdanın
    /// çağrıldığı alıcı (deyimin başından lambdaya kadar) etiket/kargo koleksiyonuysa (<c>labels.Where(l =&gt;</c>,
    /// <c>_labels.GetByPerson(person).Where(r =&gt;</c>).
    /// </summary>
    private static bool OnLabelOrShipmentCollection(string code, int index, string chain)
    {
        if (LabelOrShipment.IsMatch(chain)) return true;
        var root = chain.Split('.')[0];
        var start = Math.Max(0, index - Window);
        var before = code[start..index];
        var lambda = new Regex(@"\(\s*\(?\s*" + Regex.Escape(root) + @"\s*\)?\s*=>").Matches(before);
        if (lambda.Count == 0) return false;
        var receiver = before[..lambda[^1].Index];
        var cut = Regex.Matches(receiver, @"[;{}]|(?<![=!<>])=(?![=>])");
        if (cut.Count > 0) receiver = receiver[(cut[^1].Index + 1)..];
        return LabelOrShipment.IsMatch(receiver);
    }

    /// <summary>Konumu içeren metodun adı: geriye doğru ilk erişim belirteçli bildirim.</summary>
    private static string? MethodAt(string code, int index)
    {
        string? name = null;
        foreach (Match m in Declaration.Matches(code[..index])) name = m.Groups[2].Value;
        return name;
    }

    /// <summary>Bir satırdaki <c>…ForRow(</c> çağrıları; erişim belirteçli satırda bildirilen metodun kendi adı ve yorum
    /// satırları sayılmaz. Bildirim satırının geri kalanı (<c>=&gt;</c> gövdesi, alan ilklendiricisi) taranır.</summary>
    private static IEnumerable<string> ForRowCalls(string line)
    {
        if (line.TrimStart().StartsWith("//", StringComparison.Ordinal)) return [];
        var declared = DeclaredMethod.Match(line);
        var declaredAt = declared.Success ? declared.Groups["name"].Index : -1;
        return ForRowCall.Matches(line)
            .Where(m => m.Groups[1].Index != declaredAt)
            .Select(m => m.Groups[1].Value)
            .ToList();
    }

    private sealed record Source(string Path, string Relative, string Code);

    /// <summary><c>OrderDeck.Core</c> ve <c>OrderDeck.App</c>'in <c>.cs</c> dosyaları (bin/obj ve
    /// <c>Storage/Migrations</c> hariç); yorum satırları boşlukla örtülür (konumlar korunur).</summary>
    private static IReadOnlyList<Source> ProductionSources()
    {
        var root = RepoRoot();
        var sources = new List<Source>();
        foreach (var project in new[] { "OrderDeck.Core", "OrderDeck.App" })
        {
            var projectRoot = Path.Combine(root, project);
            if (!Directory.Exists(projectRoot))
                throw new InvalidOperationException($"{project} kaynak dizini bulunamadı: {projectRoot}");
            foreach (var file in Directory.EnumerateFiles(projectRoot, "*.cs", SearchOption.AllDirectories)
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                var inProject = System.IO.Path.GetRelativePath(projectRoot, file).Replace('\\', '/');
                if (inProject.StartsWith("bin/", StringComparison.Ordinal)
                    || inProject.StartsWith("obj/", StringComparison.Ordinal)
                    || inProject.StartsWith("Storage/Migrations/", StringComparison.Ordinal))
                    continue;
                var relative = System.IO.Path.GetRelativePath(root, file).Replace('\\', '/');
                sources.Add(new Source(file, relative, MaskCommentLines(File.ReadAllText(file))));
            }
        }
        if (sources.Count == 0) throw new InvalidOperationException("Taranacak kaynak dosyası bulunamadı.");
        return sources;
    }

    private static string MaskCommentLines(string code) =>
        Regex.Replace(code, @"(?m)^[ \t]*//[^\r\n]*", m => new string(' ', m.Length));

    /// <summary>Depo kökü, test çıktısından yukarı aranarak. Bulunamazsa sessizce geçmek yerine patlar: hiçbir dosyayı
    /// taramayan yeşil bir test, testin hiç olmamasından beterdir.</summary>
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "OrderDeck.sln"))) return dir.FullName;
        }
        throw new InvalidOperationException("OrderDeck.sln bulunamadı — depo kökü tespit edilemedi (test kaynak ağacından koşmalı).");
    }
}
