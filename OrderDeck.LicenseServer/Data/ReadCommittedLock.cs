using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace OrderDeck.LicenseServer.Data;

/// <summary>
/// RCSI açık veritabanında kilitli okuma (<c>WITH (READCOMMITTEDLOCK)</c>).
///
/// <para>Prod veritabanında <c>READ_COMMITTED_SNAPSHOT</c> açık (27.11.2026'da sorguyla doğrulandı; veritabanı
/// <c>EnsureCreated()</c> ile kuruldu ve EF onu RCSI açık oluşturur). Satır sürümlü okuma commit olmamış bir yazımı
/// beklemez, ifadenin başındaki son commit'i okur. Uçuştaki bir işlemin sonucunu görmesi gereken okuma o tabloyu kilitli
/// okumalıdır: okuma yazarın X kilidinde bekler, commit'ten sonra yeni değeri görür. Örnekler: <c>sales-sync
/// disable</c>/<c>enable</c>'ın koşullu UPDATE'inden sonra modu okuyan istek, devrin oturuma yazıp siparişleri
/// damgaladığı işlemle yarışan ekleme (DM3). RCSI kapalı veritabanında ipucu varsayılan okumayla aynıdır.</para>
///
/// <para>Sorgu bu kaynağın üstüne kurulur (<c>Where</c>, <c>Select</c>, izleme); EF onu türetilmiş tablo olarak sarar,
/// ipucu tablo başvurusunda kalır. InMemory sağlayıcıda ham SQL yok: kaynak tablonun kendisidir (orada eşzamanlılık da
/// yok).</para>
///
/// <para>Kilitli okuma okuduğu her satırın kilidinde bekler: süzgeç okunan satırları bir indeksle daraltmalı, yoksa sorgu
/// ilgisiz satırların uçuştaki yazımlarını da bekler. Dekont onayının Aynı/Ayrı araması bu yüzden yalnız harekete bağlı
/// ödemeleri okur (<c>BankTransactionId</c> dolu, filtreli <c>(LicenseId, BankTransactionId)</c> indeksi): lisansın banka dışı
/// onaylı dekontlarının kilitlerinde (WPF <c>payments/sync</c>'in yazımları) beklemez, uçuştaki "Evet"in yeni satırında
/// bekler.</para>
///
/// <para>Bekleyen okuma, beklediği işlemin de bekleyebileceği bir kilit tutmamalı: işlemin içinde, kendi yazımlarından sonra
/// yapılan kilitli okuma kilitlenmeye (1205) açılır. Satış senkronunun çağıranları (oturum ve lisans modu okumaları) okumayı
/// ilk yazımdan önce yapar; işlemleri açıksa (iade planı G17) yalnız lisansın paylaşımlı iade kaynağını tutarlar, onu
/// özel alan açılış komutu satır yazmadan önce alır. Kalp atışının mod okuması ayrı bağlamdadır. Dekont onayının Aynı/Ayrı araması
/// (<see cref="Services.Bank.BankPaymentTraces.BankApprovedLikeAsync"/>; S3b planı Karar 11 c) bayrak açıkken ya da aday varken
/// karar işleminin içinde okur: paylaşımlı banka karar kilidinden (<see cref="Services.Bank.BankDecisionAppLock"/>) sonra,
/// kendi yazımlarından önce; beklerken yalnız o kilidi tutar. Döngü kurulmaz: bu kaynağı alan her yol (karar yazarları
/// paylaşımlı, gölge sıfırlaması özel) onu işleminin başında, hiçbir şey yazmadan alır. Kilitlenme yine de olursa karar servisi
/// 1205'i, varsayılan yürütme stratejisinin <see cref="InvalidOperationException"/>'a sardığı biçimde de, yeniden denenebilir sayar
/// ve bir kez daha dener (<see cref="Services.Bank.BankPaymentDecisionService.IsRetryable"/>).</para>
/// </summary>
public static class ReadCommittedLock
{
    /// <summary><paramref name="set"/>'in tablosu; ilişkisel sağlayıcıda <c>WITH (READCOMMITTEDLOCK)</c> ile okunur.</summary>
    public static IQueryable<T> WithReadCommittedLock<T>(this DbSet<T> set) where T : class =>
        WithTableHint(set, "READCOMMITTEDLOCK");

    /// <summary>
    /// <paramref name="set"/>'in tablosu; ilişkisel sağlayıcıda <c>WITH (REPEATABLEREAD)</c> ile okunur: okunan satırın
    /// paylaşımlı kilidi işlemin sonuna kadar tutulur. Yalnız açık bir işlemin içinde anlamlıdır. Okuma yazarın X kilidini
    /// bekler (RCSI'da da); tutulan kilit de o satırı bundan sonra yazmak isteyeni bu işlemin commit'ine kadar bekletir
    /// (ör. yayın dışı satışın lisans modu okuması ile <c>sales-sync disable</c>'ın mod yazımı). Kilitlenme kuralı
    /// <see cref="WithReadCommittedLock{T}"/>'unkiyle aynı: kilit, işlemin kendi yazımlarından önce alınır.
    /// </summary>
    public static IQueryable<T> WithRepeatableRead<T>(this DbSet<T> set) where T : class =>
        WithTableHint(set, "REPEATABLEREAD");

    /// <summary>Son doğrulamada okunan satırları ve aralığa yeni girişleri işlem sonuna kadar korur.</summary>
    internal static IQueryable<T> WithHoldLock<T>(this DbSet<T> set, bool hold = true) where T : class =>
        hold ? WithTableHint(set, "HOLDLOCK") : set;

    private static IQueryable<T> WithTableHint<T>(DbSet<T> set, string hint) where T : class
    {
        var db = set.GetService<ICurrentDbContext>().Context;
        if (!db.Database.IsRelational()) return set;

        var entity = db.Model.FindEntityType(typeof(T))
            ?? throw new InvalidOperationException($"{typeof(T).Name} modelde yok.");
        var table = entity.GetTableName()
            ?? throw new InvalidOperationException($"{typeof(T).Name} bir tabloya eşlenmemiş.");
        var schema = entity.GetSchema();
        // Ad modelden, ipucu bu sınıftan gelir; dışarıdan veri almaz.
        var sql = "SELECT * FROM " + (schema is null ? $"[{table}]" : $"[{schema}].[{table}]") + $" WITH ({hint})";
        return set.FromSqlRaw(sql);
    }
}
