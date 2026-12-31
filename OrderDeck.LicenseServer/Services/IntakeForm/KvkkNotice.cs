namespace OrderDeck.LicenseServer.Services.IntakeForm;

/// <summary>
/// Kayıt formundaki KVKK aydınlatma metninin sürümü. Her gönderimle birlikte
/// <see cref="Domain.IntakeFormSubmission.KvkkTextVersion"/> olarak saklanır:
/// "bu kişi HANGİ metni okuduğunu onayladı" sorusunun cevabı bu değer.
/// Metnin kendisi kodda (<c>Pages/Public/IntakeForm.cshtml</c>, <c>p.kvkk</c>
/// paragrafı + altındaki onay kutusu etiketi + etiketin "okudum" dediği,
/// formun içinde açılan Gizlilik Politikası kutusu
/// <c>Pages/Public/_GizlilikPolitikasi.cshtml</c>; o da
/// <c>web/app/(tr)/gizlilik-politikasi/page.tsx</c>'in kopyası, ikisi aynı
/// tutuluyor); o sürümün tam metni git geçmişinde bu sabitin değiştiği
/// commit'te durur.
///
/// <para><b>Kayda giden değer müşterinin GÖRDÜĞÜ sürüm.</b> Sayfa bu sabiti
/// gizli alana basıyor; sunucu onayı yalnız gelen değer o anki sabite eşitse
/// kabul ediyor (<c>IntakeFormModel.RequireKvkkAcknowledgement</c>). Sürüm
/// artarken açık kalmış bir sekmeden gelen onay reddedilir ve müşteri yeni
/// metni görüp yeniden onaylar; böylece hiçbir satır, müşterinin görmediği
/// bir sürümü taşımaz.</para>
///
/// <para><b>Artırma kuralı.</b> Aydınlatma paragrafının, onay kutusu
/// etiketinin ya da formdaki Gizlilik Politikası kutusunun (bağlantı
/// adresleri dahil) ANLAMINI değiştiren her düzenlemede yeni değer ver —
/// biçim <c>kvkk-YYYY-AA-GG</c>, tarih yeni metnin yayına girdiği gün.
/// Politikanın web sayfası ile form kopyası birlikte değişir: birini
/// değiştiren diğerini de günceller ve bu değeri artırır. Yazım/boşluk
/// düzeltmesi gibi anlamı değiştirmeyen dokunuşlar artırma gerektirmez.
/// Eski değeri yeniden KULLANMA: eski satırlar onu taşıyor, aynı ada iki
/// farklı metin bağlanırsa ispat değeri kalmaz.</para>
///
/// <para><c>IntakeFormKvkkTests.Metin_degisirse_surum_de_degismeli</c> form
/// metninin, formda gösterilen politika metninin ve web politika kaynağının
/// özetini bu değere bağlıyor; biri değişince kırmızı yanar ve artırma
/// kararını bilinçli verdirir.</para>
///
/// <para>Sürüm geçmişi: <c>kvkk-2026-10-13</c> politika orderdeckapp.com'a
/// yeni sekmede giden bağlantıydı; <c>kvkk-2026-10-14</c> politika metni
/// formun içinde açılan kutuda; <c>kvkk-2026-10-19</c> banka hesap
/// hareketleri (politika Bölüm 1.4, saklama ve haklar) ve form paragrafında
/// havale cümlesi; <c>kvkk-2026-10-21</c> v2 taslağının (#535) yanlışlıkla
/// yayına girdiği değerdi, #540 geri aldı: yeniden KULLANMA;
/// <c>kvkk-2026-12-31</c> fatura bilgileri (Bölüm 1.3) ve form paragrafında
/// fatura cümlesi; <c>kvkk-2027-01-01</c> <c>kvkk-2026-12-31</c> metninin
/// üstüne gelir (fatura bilgileri ve fatura cümlesi aynen kalır): veri
/// sorumlusu şahıs yerine şirket olarak yazıldı ("OrderDeck" ve "biz" bu
/// şirket), posta adresi, KEP adresi ve yeni
/// iletişim e-postası eklendi; 1.1'deki "ödeme bilgisini yalnız ödeme
/// sağlayıcıları tutar" ifadesi çıktı; banka bölümü (1.4) sistemin bugünkü
/// davranışına göre düzeltildi (havale soruları, bildirimler, saklama
/// süreleri, çalışan kayıtları), Bölüm 1.5 (sunucu, sağlayıcılar ve yurt
/// dışına aktarım; Meta akışları, YouTube profil resmi ve R2'den doğrudan
/// açılan dosyalar dahil) ve Bölüm 1.6 (müşteri kayıtlarının sunucudaki
/// kopyası) eklendi, haklar ve başvuru yolları (Bölüm 6) yeniden yazıldı;
/// 1.2 yorumların sunucudan geçmediğini, siparişe dönüşen yorumların ve
/// çekiliş katılımcılarının kayıtlarının sunucuya gittiğini söylüyor; 2.1
/// ve 2.2 sunucuya giden ve yönetim sayfalarında görünen bilgileri
/// yazıyor; 1.3 ve form paragrafı yayıncı adına işlemeyi ve OrderDeck'in
/// kendi adına yaptığı doğruluk ölçümünü iki ayrı amaç olarak yazıyor,
/// Google ve Facebook ile bağlanmada alınan ve kayda giren alanları
/// sayıyor; Bölüm 5'e fatura kayıtları, form kaydı, müşteri kayıtlarının
/// kopyası, SMS izin kayıtları (İYS), yayıncının kendi IBAN'ı, başvuru
/// kayıtları, yedekler (silinen bilginin eski yedeklerde kalması dahil),
/// dekontlar, ürün fotoğrafları, yayın paylaşımları ve silme talebinde
/// siparişler eklendi; 1.2 sohbetten kara listeye alınan izleyicileri,
/// Bölüm 3 eklentinin sunucudan indirdiği ayarları, Bölüm 6 KVKK m. 11'deki
/// hakları tek tek yazıyor; buton adları formdakiyle aynı; formdaki ispat
/// cümlesi kaydın içeriğini sayıyor, süreleri kodun saydığı gibi ayrılıştan
/// yazıyor ve Yönetmeliği dayanak göstermiyor; 1.1 ve Bölüm 5 güvenlik ve
/// denetim kayıtlarının 24 ay kaldığını, IP adresinin 90 günde silindiğini;
/// 1.3 elle yazılan YouTube kullanıcı adında bulunan kanal kimliğini; 1.6 İYS
/// sorgusunun hesap doğrulanınca ve sonra her gün yapıldığını; yeni 1.7 ile
/// 1.5 WhatsApp hattının verilerini (yalnız hat bağlanırsa); Bölüm 5 dekont
/// gönderim kaydında kalan alanları ve WhatsApp mesajlarını yazıyor; 1.1'den
/// "güncelleme paketi durumu" veri türü çıktı (böyle bir paket yok); 1.6
/// müşteri kayıtlarının kopyasındaki fatura bilgilerini (vergi kimlik
/// numarası şifreli), Bölüm 5 silme talebinde bunların da silindiğini
/// yazıyor.</para>
/// </summary>
public static class KvkkNotice
{
    public const string TextVersion = "kvkk-2027-01-01";
}
