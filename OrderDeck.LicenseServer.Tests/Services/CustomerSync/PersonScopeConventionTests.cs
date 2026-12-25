using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync;

/// <summary>
/// Birleşik müşteri spec'i 2026-12-21 §10, sunucu katmanı: kişi kapsamlı yollarda (panel uçları, iade, satış komutları,
/// masaüstü satış ucu) sipariş, kargo dosyası, iade paketi ve değişim notu tek müşteri satırıyla okunmaz; kişinin
/// kümesi <c>PersonScope</c> üzerinden gelir. Tarama DEYİM düzeyindedir: <c>_db.Orders</c>/<c>db.Orders</c>,
/// <c>.Shipments</c>, <c>.ReturnBatches</c>, <c>.PendingExchanges</c>, <c>UnattachedOrders(</c> ya da
/// <c>ordersQuery</c> ile başlayan metin (ve bu tablolardan kurulan bir değişkenin <c>q = q…</c> deyimleri) ilk üst
/// düzey <c>;</c>'e kadar okunur ve o metinde <c>CustomerId</c> /
/// <c>WpfCustomerId</c> eşitliği (iki yön, <c>.Equals</c> dahil) ya da tek elemanlı <c>Contains</c> aranır.
/// <c>CustomerBalances</c> bilerek dışarıda: bakiye defteri satır kalır (§6), anahtarla tek satır okuması tasarımdır.
/// Kiracı süzgeçleri (<c>Licenses</c> deyimleri, <c>License.CustomerId</c>) ve istek doğrulaması işaretlenmez.
/// </summary>
public sealed class PersonScopeConventionTests
{
    /// <summary>Taranan kökler (sunucu projesine göre). <c>Services/Bank/**</c> ve <c>PersonScope.cs</c> bilerek dışarıda.</summary>
    private static readonly string[] ScanRoots =
    [
        "Controllers/Panel",
        "Services/Returns",
        "Services/Sync/Commands",
        "Controllers/Licenses/LicensesSalesController.cs",
    ];

    /// <summary>
    /// İzin listesi METOT düzeyinde: dosya + metot adı + bildirimin parametre listesinde geçmesi gereken parça (aynı adlı
    /// aşırı yüklemeyi ayırır; boşsa adın her aşırı yüklemesi). Her girdinin gerekçesi yanında.
    /// </summary>
    private static readonly (string File, string Method, string Parameters, string Reason)[] Allowed =
    [
        ("Controllers/Panel/PanelShipmentsController.cs", "List", "",
            "customerId süzgeci panelce kullanılmıyor (yalnız status geçiyor); satır kalır (spec §10)"),
        ("Services/Sync/Commands/SalesCommandScope.cs", "AttachCandidates", "string customerId",
            "sürüm kapısının / kapalı anahtarın satır kapsamı; yalnız PersonScope aşırı yüklemesinden çağrılır"),
    ];

    private static readonly Regex StatementStart = new(
        @"\b(?:_db|db)\.(?:Orders|Shipments|ReturnBatches|PendingExchanges)\b|\bUnattachedOrders\(|\bordersQuery\b",
        RegexOptions.Compiled);

    /// <summary>
    /// Sorgusu <see cref="StatementStart"/>'ın tablolarından kurulan değişken (<c>var query = _db.Shipments…</c>):
    /// sonraki <c>query = query.Where(…)</c> deyimleri de taranır, yoksa adım adım kurulan sorgunun tek satır süzgeci
    /// görünmezdi (<c>PanelShipmentsController.List</c>'in <c>customerId</c> süzgeci gibi).
    /// </summary>
    private static readonly Regex TrackedQueryVariable = new(
        @"\b(?<v>\w+)\s*=\s*(?:await\s+)?(?:_db|db)\.(?:Orders|Shipments|ReturnBatches|PendingExchanges)\b",
        RegexOptions.Compiled);

    private static readonly Regex[] StatementForbidden =
    [
        // o.CustomerId == x (kiracı süzgeci s.License.CustomerId hariç).
        new(@"(?<!\bLicense\.)\b(?:Wpf)?CustomerId\s*==\s*\w+", RegexOptions.Compiled),
        // x == o.CustomerId
        new(@"\w+\s*==\s*(?!License\.)\w+\.(?:Wpf)?CustomerId\b", RegexOptions.Compiled),
        // o.CustomerId.Equals(x)
        new(@"\.(?:Wpf)?CustomerId\.Equals\(", RegexOptions.Compiled),
        // [x].Contains(o.CustomerId) ve new[] { x }.Contains(o.CustomerId); x üye erişimi de olabilir (person.CanonicalKey)
        new(@"(?:\[\s*\w+(?:\.\w+)*\s*\]|\bnew\s*\w*\s*\[\s*\]\s*\{\s*\w+(?:\.\w+)*\s*\})\.Contains\(\s*\w+\.(?:Wpf)?CustomerId\b",
            RegexOptions.Compiled),
    ];

    /// <summary>Dosya genelinde yasak: tek elemanlı kopya okuması ve kapsamın elle kurulması.</summary>
    private static readonly (Regex Pattern, string Reason)[] FileForbidden =
    [
        (new(@"CopiesOfAsync\([^,]+,\s*\[\s*\w+(?:\.\w+)*\s*\]", RegexOptions.Compiled),
            "tek elemanlı kopya okuması: kişinin kopyaları PersonScope.OrderKeys'ten gelir"),
        (new(@"\bnew\s+PersonScope\(", RegexOptions.Compiled),
            "PersonScope yalnız PersonScope.cs'te kurulur"),
        (new(@"\bPoolScope\.Rows\(", RegexOptions.Compiled),
            "PoolScope.Rows yalnız Services/Bank altındaki banka satır yolundadır"),
    ];

    private static readonly Regex MemberDeclaration = new(
        @"^[ \t]*(?:public|private|protected|internal)\b[^;{=\r\n]*?\b(?<name>\w+)\s*(?:<[^<>()]*>)?\s*\(",
        RegexOptions.Compiled | RegexOptions.Multiline);

    [Theory]
    [InlineData("var orders = await _db.Orders.Where(o => o.CustomerId == customerId).ToListAsync(ct);")]
    [InlineData("var files = await _db.Shipments.Where(s => customerId == s.CustomerId).ToListAsync(ct);")]
    [InlineData("var orders = _db.Orders.Where(o => o.CustomerId.Equals(id));")]
    [InlineData("var orders = _db.Orders.Where(o => new[] { id }.Contains(o.CustomerId));")]
    [InlineData("var orders = _db.Orders.Where(o => [id].Contains(o.CustomerId));")]
    [InlineData("var batches = await _db.ReturnBatches.Where(b => b.WpfCustomerId == canonical).ToListAsync(ct);")]
    [InlineData("var copies = await _customerIds.CopiesOfAsync(licenseId, [owner], ct);")]
    [InlineData("ordersQuery = ordersQuery.Where(o => o.CustomerId == key);")]
    [InlineData("var c = UnattachedOrders(db, licenseId).Where(o => o.CustomerId == customerId);")]
    [InlineData("var orders = _db.Orders.Where(o => [person.CanonicalKey].Contains(o.CustomerId));")]
    [InlineData("var orders = _db.Orders.Where(o => new[] { scope.MemberKey }.Contains(o.CustomerId));")]
    [InlineData("var copies = await _ids.CopiesOfAsync(licenseId, [person.CanonicalKey], ct);")]
    [InlineData("var query = _db.Shipments.Where(s => s.License.CustomerId == owner);\nquery = query.Where(s => s.CustomerId == cid);")]
    [InlineData("IQueryable<Order> q = db.Orders.Where(o => o.LicenseId == id);\nq = q.Where(o => o.WpfCustomerId == key);")]
    public void Kaliplar_tek_satir_okumayi_yakalar(string sample) =>
        Findings(sample).Should().NotBeEmpty();

    [Theory]
    [InlineData("var license = await _db.Licenses.Where(l => l.Id == id && l.CustomerId == customerId).FirstAsync(ct);")]
    [InlineData("if (request.CustomerId == Guid.Empty) return BadRequest();")]
    [InlineData("var files = _db.Shipments.Where(s => s.License.CustomerId == ownerCustomerId);")]
    [InlineData("var row = await _db.CustomerBalances.FirstOrDefaultAsync(b => b.WpfCustomerId == key, ct);")]
    public void Kaliplar_kiraci_suzgecini_yakalamaz(string sample) =>
        Findings(sample).Should().BeEmpty();

    [Theory]
    [InlineData("var orders = await _db.Orders.Where(o => person.ActionOrderKeys.Contains(o.CustomerId)).ToListAsync(ct);")]
    [InlineData("var files = _db.Shipments.Where(s => keys.Contains(s.CustomerId) && s.Status == status);")]
    [InlineData("var copies = await _customerIds.CopiesOfAsync(licenseId, frontier, ct);")]
    [InlineData("var query = _db.Shipments.Where(s => s.License.CustomerId == owner);\nquery = query.Where(s => s.Status == parsed);")]
    [InlineData("var query = _db.Shipments.Where(s => s.License.CustomerId == owner);\nquery = query.Where(s => keys.Contains(s.CustomerId));")]
    [InlineData("var other = _db.Licenses.Where(l => l.Id == id);\nother = other.Where(l => l.CustomerId == owner);")]
    public void Kaliplar_kisi_okumasini_yakalamaz(string sample) =>
        Findings(sample).Should().BeEmpty();

    [Fact]
    public void Deyim_ilk_ust_duzey_noktali_virgulde_biter()
    {
        // Blok gövdeli lambdanın içindeki ';' deyimi bitirmez; sonraki deyimdeki eşitlik bu deyime yazılmaz.
        const string sample =
            "var q = _db.Orders.Where(o => { var k = o.Id; return k > 0; });\nvar same = row.CustomerId == other;";
        Findings(sample).Should().BeEmpty();
    }

    [Fact]
    public void Kisi_kapsamli_yollarda_tek_satir_okuma_yok()
    {
        var root = ServerSourceRoot();
        var files = ScanRoots
            .SelectMany(scanRoot =>
            {
                var path = Path.Combine(root, scanRoot);
                if (File.Exists(path)) return [path];
                if (Directory.Exists(path)) return Directory.EnumerateFiles(path, "*.cs", SearchOption.AllDirectories);
                throw new InvalidOperationException($"Tarama kökü bulunamadı: {scanRoot}");
            })
            .ToList();
        files.Should().NotBeEmpty();

        var offenders = new List<string>();
        var usedAllowed = new HashSet<int>();
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (Path.GetFileName(relative) == "PersonScope.cs") continue;
            var text = StripCommentLines(File.ReadAllText(file));
            foreach (var finding in Findings(text))
            {
                if (finding.Method is { } method && AllowedIndex(relative, method) is { } index)
                {
                    usedAllowed.Add(index);
                    continue;
                }
                offenders.Add($"{relative}:{finding.Line} [{finding.Method?.Name ?? "?"}] {finding.Reason}: {finding.Text}");
            }
        }

        // Ölü izin girdisi (hiçbir bulguyu örtmeyen) testi geçirir ama hiçbir şeyi korumaz: ya tarama onu görmüyordur
        // ya da yol artık kişi kapsamlıdır. İkisinde de girdi düzeltilmeli.
        var dead = Allowed.Where((_, i) => !usedAllowed.Contains(i)).Select(a => $"{a.File} {a.Method}({a.Parameters})");
        dead.Should().BeEmpty("izin listesindeki her girdi en az bir bulguyu örtmeli");

        offenders.Should().BeEmpty(
            "kişi kapsamlı yollar müşteriyi PersonScope kümesiyle okur; tek satır okuması birleşik kişiyi böler "
            + "(birleşik müşteri spec'i §10). Satır kalması gereken bir yol varsa METOT düzeyinde izin listesine gerekçesiyle girer. "
            + "Bulunanların tamamı:{0}{1}", Environment.NewLine, string.Join(Environment.NewLine, offenders));
    }

    private sealed record MethodInfo(string Name, string Parameters);

    private sealed record Finding(int Line, MethodInfo? Method, string Reason, string Text);

    private static int? AllowedIndex(string relative, MethodInfo method)
    {
        for (var i = 0; i < Allowed.Length; i++)
        {
            var a = Allowed[i];
            if (a.File == relative && a.Method == method.Name
                && (a.Parameters.Length == 0 || method.Parameters.Contains(a.Parameters, StringComparison.Ordinal)))
                return i;
        }
        return null;
    }

    private static IReadOnlyList<Finding> Findings(string text)
    {
        var findings = new List<Finding>();
        var declarations = MemberDeclaration.Matches(text)
            .Select(m => (m.Index, Method: new MethodInfo(m.Groups["name"].Value, ParameterList(text, m.Index + m.Length - 1))))
            .ToList();

        var starts = StatementStart.Matches(text).Select(m => m.Index).ToList();
        foreach (var variable in TrackedQueryVariable.Matches(text).Select(m => m.Groups["v"].Value).Distinct())
        {
            var name = Regex.Escape(variable);
            starts.AddRange(Regex.Matches(text, $@"\b{name}\s*=\s*{name}\b").Select(m => m.Index));
        }

        foreach (var start in starts.Distinct().Order())
        {
            var statement = ReadStatement(text, start);
            foreach (var pattern in StatementForbidden)
            {
                var hit = pattern.Match(statement);
                if (!hit.Success) continue;
                findings.Add(new Finding(LineOf(text, start), Enclosing(declarations, start),
                    "tek satır okuması", OneLine(statement)));
                break;
            }
        }

        foreach (var (pattern, reason) in FileForbidden)
            foreach (Match hit in pattern.Matches(text))
                findings.Add(new Finding(LineOf(text, hit.Index), Enclosing(declarations, hit.Index), reason, hit.Value));

        return findings;
    }

    private static MethodInfo? Enclosing(List<(int Index, MethodInfo Method)> declarations, int position) =>
        declarations.LastOrDefault(d => d.Index <= position).Method;

    /// <summary>Bildirimdeki açılış parantezinden eşleşen kapanışa kadar parametre metni.</summary>
    private static string ParameterList(string text, int openParen)
    {
        var depth = 0;
        for (var i = openParen; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return text[(openParen + 1)..i];
        }
        return text[(openParen + 1)..];
    }

    /// <summary>
    /// Başlangıçtan ilk üst düzey <c>;</c>'e kadar (parantez, köşeli parantez, süslü parantez dışı). Başlangıcı saran bir
    /// ifade kapanırsa (derinlik eksiye düşerse) deyim orada biter. Dize ve karakter sabitlerinin içi atlanır.
    /// </summary>
    private static string ReadStatement(string text, int start)
    {
        var depth = 0;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"' || c == '\'')
            {
                i = SkipLiteral(text, i);
                continue;
            }
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}')
            {
                if (--depth < 0) return text[start..i];
            }
            else if (c == ';' && depth == 0) return text[start..(i + 1)];
        }
        return text[start..];
    }

    private static int SkipLiteral(string text, int open)
    {
        var quote = text[open];
        var verbatim = open > 0 && text[open - 1] == '@' || open > 1 && text[open - 2] == '@' && text[open - 1] == '$';
        for (var i = open + 1; i < text.Length; i++)
        {
            if (!verbatim && text[i] == '\\') { i++; continue; }
            if (text[i] != quote) continue;
            if (verbatim && i + 1 < text.Length && text[i + 1] == quote) { i++; continue; }
            return i;
        }
        return text.Length - 1;
    }

    /// <summary>Yalnız yorumdan oluşan satırlar (<c>//</c>, <c>///</c>) boşaltılır; satır numaraları korunur.</summary>
    private static string StripCommentLines(string text) =>
        string.Join('\n', text.Split('\n').Select(line => line.TrimStart().StartsWith("//", StringComparison.Ordinal) ? "" : line));

    private static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    private static string OneLine(string statement) => Regex.Replace(statement, @"\s+", " ").Trim();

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
