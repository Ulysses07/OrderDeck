namespace OrderDeck.Core.Storage.Repositories;

/// <summary>
/// U12 — yerel yeniden anahtarlamanın ve miras satırı dönüştürmesinin sildiği Id'yi güncel
/// Id'ye çözen SQL parçası (göç 045 <c>CustomerRedirect</c>). Id ile yazan her yol çözümü
/// YAZIMLA AYNI İFADEDE yapar: yazma ifadesi yazma kilidini ifadenin başında alır, yani
/// taşıma çözüm ile yazım arasına giremez. Zincir izlenir (yazımda kısaltıldığı için
/// pratikte tek adım); derinlik sınırı olası bir döngüye karşı. İç sorgu dış satıra
/// bağlı değil: SQLite bir kez hesaplar, Customer'da birincil anahtar araması kalır
/// (Python sqlite3 3.50 ile EXPLAIN QUERY PLAN'da doğrulandı).
/// </summary>
internal static class CustomerIdSql
{
    /// <summary>Zincirin derinlik sınırı (olası bir döngüye karşı). <see cref="Resolve"/>, <see cref="ResolveMany"/> ve ters yönü
    /// <see cref="ResolvingTo"/> aynı sınırı kullanır: ters yön ileri çözümün bulduğu her Id'yi bulmalı.</summary>
    private const int MaxDepth = 8;

    /// <param name="parameter">Dapper parametresi, ör. <c>"@id"</c>.</param>
    public static string Resolve(string parameter) => $@"COALESCE((
            WITH RECURSIVE hop(Id, Depth) AS (
                SELECT ToId, 1 FROM CustomerRedirect WHERE FromId = {parameter}
                UNION ALL
                SELECT r.ToId, hop.Depth + 1
                  FROM CustomerRedirect r JOIN hop ON r.FromId = hop.Id
                 WHERE hop.Depth < {MaxDepth})
            SELECT Id FROM hop ORDER BY Depth DESC LIMIT 1), {parameter})";

    /// <summary>
    /// <see cref="Resolve"/>'un ters yönü: <paramref name="parameter"/>'nin kendisi ve yönlendirme zinciriyle ona varan Id'ler,
    /// zincir <c>IX_CustomerRedirect_ToId</c> üzerinden geriye, aynı derinlik sınırıyla. <c>Resolve(x) = @p</c> olan her x bu
    /// kümededir. Küme bir üst kümedir (ör. @p'nin kendisi bir yönlendirme kaynağıysa ileri çözüm onu başka Id'ye götürür): kesin
    /// eşleşmeyi çağıran ileri çözümle süzer. Bir <c>IN (…)</c> alt sorgusu olarak kullanılır.
    /// </summary>
    /// <param name="parameter">Dapper parametresi, ör. <c>"@id"</c>.</param>
    public static string ResolvingTo(string parameter) => $@"
            WITH RECURSIVE src(Id, Depth) AS (
                SELECT {parameter}, 0
                UNION ALL
                SELECT r.FromId, src.Depth + 1
                  FROM CustomerRedirect r JOIN src ON r.ToId = src.Id
                 WHERE src.Depth < {MaxDepth})
            SELECT Id FROM src";

    /// <summary>
    /// Göç 055 (W7I inceleme K1): hedefi <paramref name="parameter"/>'ye çözülebilen bekleyen yönlendirmeler — bekleyen tablo
    /// taranmaz, <see cref="ResolvingTo"/> ve <c>IX_CustomerPendingRedirect_ToId</c> ile okunur. Üst küme: çağıran her satırın
    /// hedefini ileri çözümle süzer. Tablo büyüse de (ör. lisansa katılan bilgisayarın ilk tam gönderiminde binlerce kopya
    /// bekletilir) iş yalnız o hedefe varan satırlar kadardır.
    /// </summary>
    /// <param name="parameter">Dapper parametresi, ör. <c>"@id"</c>.</param>
    public static string PendingResolvingTo(string parameter)
        => $"SELECT FromId, ToId FROM CustomerPendingRedirect WHERE ToId IN ({ResolvingTo(parameter)})";

    /// <summary>
    /// Birden çok Id'yi TEK ifadede çözer (<see cref="Resolve"/> ile aynı zincir ve derinlik
    /// kuralı): yalnız yönlendirilmiş Id'ler için birer <c>(FromId, ToId)</c> satırı döner;
    /// dönmeyen Id kendisidir. Çekilişin kişi başına tekilleştirmesi gibi satır başına
    /// gidiş-dönüşün pahalı olduğu yerler için.
    /// </summary>
    /// <param name="listParameter">Dapper liste parametresi, ör. <c>"@ids"</c> (IN açılımı).</param>
    public static string ResolveMany(string listParameter) => $@"
        WITH RECURSIVE hop(StartId, Id, Depth) AS (
            SELECT FromId, ToId, 1 FROM CustomerRedirect WHERE FromId IN {listParameter}
            UNION ALL
            SELECT hop.StartId, r.ToId, hop.Depth + 1
              FROM CustomerRedirect r JOIN hop ON r.FromId = hop.Id
             WHERE hop.Depth < {MaxDepth})
        SELECT h.StartId AS FromId, h.Id AS ToId FROM hop h
         WHERE h.Depth = (SELECT MAX(m.Depth) FROM hop m WHERE m.StartId = h.StartId)";
}
