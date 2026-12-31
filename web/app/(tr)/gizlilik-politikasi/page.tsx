import type { Metadata } from 'next';
import { LegalLayout } from '@/components/LegalLayout';
import { CONTACT_EMAIL, LEGAL_NAME, BRAND } from '@/lib/i18n';

export const metadata: Metadata = {
  title: 'Gizlilik Politikası',
  description: `${BRAND} kişisel verileri nasıl işliyor — kapsam, saklama, paylaşım, kullanıcı hakları.`,
};

// Bu metnin bir kopyası kayıt formunda, onay kutusunun üstündeki açılır
// kutuda gösteriliyor: OrderDeck.LicenseServer/Pages/Public/_GizlilikPolitikasi.cshtml.
// İKİSİ AYNI TUTULMALI — birini değiştiren diğerini de aynı değişiklikle
// günceller ve KvkkNotice.TextVersion'ı artırır (kural
// OrderDeck.LicenseServer/Services/IntakeForm/KvkkNotice.cs'te). Müşteri formda
// bu metni okuduğunu onaylıyor; IntakeFormKvkkTests bu dosyanın özetini tutuyor
// ve metnini formdaki kopyayla blok blok karşılaştırıyor.
const EFFECTIVE_DATE = '2027-01-01';

export default function PrivacyTr() {
  return (
    <LegalLayout
      locale="tr"
      routeKey="privacy"
      title="Gizlilik Politikası"
      effectiveDate={EFFECTIVE_DATE}
    >
      <p>
        Bu gizlilik politikası, <strong>{BRAND}</strong> Windows masaüstü uygulamasının
        ve <strong>orderdeckapp.com</strong> web sitesinin kişisel verileri nasıl topladığını, işlediğini, sakladığını
        ve paylaştığını açıklar. Banka havalesiyle ilgili olarak yayıncı panelinde ve müşteri uygulamasında yapılan
        işlemler Bölüm 1.4'te; bu uygulamalara giden bildirimler, sunucuya yüklenen dosyalar ve sunucunun bulunduğu yer
        Bölüm 1.5'te anlatılır. Yayıncının müşteri kayıtlarının sunucudaki kopyası Bölüm 1.6'da, WhatsApp hattı bağlayan
        yayıncılardaki mesajlar Bölüm 1.7'de anlatılır.
      </p>
      <p>
        <strong>Veri sorumlusu:</strong> {LEGAL_NAME}. Posta adresi: Gazi Mah. Yeşilırmak Cad. No:172
        Kepez/ANTALYA. KEP adresi: emarglobal@hs01.kep.tr. İletişim:{' '}
        <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a>
      </p>
      <p>
        Bu metinde &quot;{BRAND}&quot;, &quot;biz&quot; ve &quot;bize&quot;, yukarıda unvanı yazılı şirketi ifade eder.
      </p>

      <h2>1. Toplanan veriler</h2>
      <p>
        {BRAND} aşağıdaki veri türleriyle çalışır:
      </p>

      <h3>1.1. Lisans ve hesap verileri</h3>
      <ul>
        <li>E-posta adresi (kayıt ve lisans yönetimi için)</li>
        <li>Lisans anahtarı, makine kimliği (parmak izi)</li>
        <li>Ödeme tutarı ve lisans durumu</li>
        <li>
          Giriş, oturum yenileme ve çıkış kayıtları (zaman, e-posta adresi ve IP adresi; güvenlik ve denetim için). IP
          adresi 90 gün sonra silinir. Denetim kaydı 24 ay, oturum kaydı hesap silinene kadar saklanır (Bölüm 5)
        </li>
        <li>
          Yayıncının, kayıt formunda ve müşteri uygulamasında gösterilen veri sorumlusu bilgileri (ad ya da unvan, posta
          adresi, KVKK başvuru e-postası, varsa KEP adresi) ve bunların önceki sürümleri
        </li>
      </ul>
      <p>
        Lisans bedeline ilişkin fatura ve ödeme kayıtları, vergi ve ticaret mevzuatının öngördüğü süre boyunca muhasebe
        kayıtlarında saklanır. Bu süreler Vergi Usul Kanunu m. 253'e göre 5 yıl, Türk Ticaret Kanunu m. 82'ye göre 10
        yıldır. Hesap silinse de bu kayıtlar silinmez.
      </p>

      <h3>1.2. Canlı yayın chat verileri</h3>
      <p>
        Uygulama, bağlanan platformların (Instagram, TikTok, Facebook, YouTube) canlı
        yayın chat'lerini okur. YouTube, Instagram ve Facebook yorumları platformların resmi API'lerinden, TikTok
        yorumları tarayıcı eklentisinden (Bölüm 3) doğrudan yayıncının bilgisayarına gelir; {BRAND} sunucusundan geçmez.
        Bu mesajlar:
      </p>
      <ul>
        <li><strong>Sadece kullanıcının kendi bilgisayarında</strong> bellek tamponunda tutulur (en fazla son 500 mesaj)</li>
        <li>Uygulama kapatıldığında <strong>tamamen silinir</strong></li>
        <li><strong>{BRAND} sunucularına gönderilmez</strong>, üçüncü kişilerle paylaşılmaz</li>
      </ul>
      <p>
        <strong>İstisnalar:</strong> yayıncının <strong>siparişe/etikete dönüştürdüğü</strong> yorumlar, çekilişe
        katılan izleyiciler ve yayıncının sohbetten kara listeye aldığı izleyiciler. Sipariş kaydına dönüşen yorumun
        metni, yayıncının işini yürütebilmesi (sipariş, kargo, itiraz takibi) için sipariş kaydının bir parçası olarak
        saklanır. Yorumu yazan, çekilişe katılan ya da kara listeye alınan izleyici için bir müşteri kaydı da açılır.
        Kayıtta platformu, kullanıcı adı ya da kimliği (YouTube'da kanal kimliği), varsa görünen adı ve profil resminin
        adresi bulunur. Kara listeye alınanın kaydına yayıncının yazdığı kara liste nedeni de girer. Çekilişe katılanın
        yorumu saklanmaz; katılımı (katılma zamanı ve kazanıp kazanmadığı) yayıncının bilgisayarında kaydedilir. Sipariş
        ve müşteri kayıtları yayıncının bilgisayarında tutulur ve {BRAND} sunucusuna da aktarılır (Bölüm 1.6); profil
        resminin adresi sunucudaki müşteri kopyasına girmez. Ham chat akışının kendisi hiçbir zaman toplu olarak
        sunucuya gönderilmez. Ayrıntı için <a href="/veri-silme">Veri Silme</a> sayfasına bakın.
      </p>
      <p>
        Instagram'da yorumuna &quot;!kayıt&quot; yazan izleyiciye, yayıncının kayıt formunun bağlantısını özel mesajla
        gönderen bir özellik de vardır. Bu özellik açılırsa yayıncının Instagram canlı yayınlarına yazılan bütün yorumlar
        Meta tarafından {BRAND} sunucusuna da iletilir. Özellik şu an hiçbir yayıncıda açık değildir; açılmadan önce bu
        metin güncellenir.
      </p>

      <h3>1.3. Kayıt formu ile toplanan alıcı bilgileri</h3>
      <p>
        Yayıncılar, izleyicilerinin sipariş, kargo ve fatura işlemleri için kişisel bir
        kayıt linki (web formu) oluşturabilir. Bu formu dolduran alıcılardan toplanan
        bilgiler:
      </p>
      <ul>
        <li>
          Platform kullanıcı adları (Instagram, YouTube, Facebook, TikTok — alıcının bildirdiği). YouTube için kullanıcı
          adı ya da kanal adresi yazılırsa sunucumuz kanalı YouTube'da arar (Bölüm 1.5). Kanal bulunur ve alıcı
          onaylarsa kanal kimliği de kayda girer; kanal adresi yazıldıysa kanalın kullanıcı adı da YouTube'dan alınıp
          kayda girer
        </li>
        <li>
          Alıcı formdaki opsiyonel &quot;YouTube ile bağlan&quot; (Google hesabıyla giriş) ya da
          &quot;Facebook ile devam et&quot; butonunu kullanırsa: kendi hesabının doğrulanmış kimliği. YouTube'da kanalın
          temel bilgileri gelir; bunlardan kanal adı, kullanıcı adı (handle) ve kanal kimliği kullanılır, gerisi
          (örneğin kanal açıklaması ve profil resminin adresi) hemen atılır. Kayda kullanıcı adı ve kanal kimliği girer,
          kanal adı yalnızca formda gösterilir. Facebook'ta kimlik ve görünen ad gelir; kayda yalnızca görünen ad girer.
          Ayrıntılar: YouTube için Bölüm 2.2, Facebook için Bölüm 1.5
        </li>
        <li>Ad soyad, e-posta, telefon (WhatsApp) numarası ve kargo adresi</li>
        <li>Fatura için opsiyonel T.C. Kimlik Numarası (yalnızca alıcı girmek isterse)</li>
        <li>
          Fatura türü olarak Kurumsal seçilirse fatura bilgileri: firma adı (unvan), vergi kimlik
          numarası ya da şahıs şirketinde T.C. Kimlik Numarası, vergi dairesi, alıcı işaretlerse
          e-fatura mükellefi olduğu beyanı ve kargo adresinden farklıysa fatura adresi
        </li>
        <li>WhatsApp ve/veya SMS ile bilgilendirme mesajı almaya dair açık rıza (onay kutuları)</li>
        <li>
          Formu gönderdiği andaki IP adresi ve tarayıcı bilgisi (güvenlik ve denetim için; form kaydındaki kopyası 90
          gün sonra silinir). Alıcı SMS izni verdiyse bu bilgiler, telefon numarası ve izin zamanıyla birlikte iznin
          ispatı olarak SMS izin kayıtlarında da saklanır (Bölüm 5)
        </li>
      </ul>
      <p>Bu veriler iki ayrı amaçla işlenir:</p>
      <ul>
        <li>
          Yayıncı adına: ilgili yayıncının sipariş, ödeme, kargo ve fatura süreçleri için (havaleyle yapılan ödemenin
          kime ait olduğunun tespiti dahil, bkz. Bölüm 1.4). Bu amaç bakımından veri sorumlusu, formu oluşturan
          yayıncıdır; {BRAND} verileri yayıncı adına barındırır ve yayıncının uygulamasına iletir.
        </li>
        <li>
          {BRAND}'in kendi adına: havale eşleştirmesinin ne kadar doğru çalıştığını ölçmek için (Bölüm 1.4). Bu amaç
          bakımından veri sorumlusu {BRAND}'tir.
        </li>
      </ul>
      <p>
        Veriler üçüncü kişilerle pazarlama amacıyla paylaşılmaz veya satılmaz. Fatura bilgileri, faturanın düzenlenmesi
        ve alıcıya iletilmesi amacıyla, Vergi Usul Kanunu'nun fatura hükümlerinden doğan hukuki yükümlülüğün yerine
        getirilmesi için işlenir ve yayıncının e-fatura entegratörüne ve Gelir İdaresi Başkanlığı'na aktarılır. Mesaj
        gönderimi yalnızca alıcının açıkça onay verdiği kanallardan yapılır; alıcı bu onayı dilediği an geri çekebilir.
      </p>

      <h3 id="banka">1.4. Yayıncının banka hesap hareketleri (havale/EFT eşleştirme)</h3>
      <p>
        Banka bağlantısı kurulan yayıncılarda {BRAND}, yayıncının banka hesabındaki hareketleri, banka hesap
        hareketlerini toplayan hizmet sağlayıcı Obifin aracılığıyla okur. Bu veriler ilgili kişilerden (örneğin havaleyi
        gönderen alıcıdan) değil, yayıncının bankasından gelir. Amaç, gelen bir havalenin yayıncının hangi müşterisinin
        ödemesi olduğunu tahmin etmek ve yayıncı onaylarsa ödemeyi o müşterinin ödemesi olarak kaydedip ödeme
        isteklerine ve siparişlerine işlemektir. Hiçbir ödeme kendiliğinden onaylanmaz: kararı yayıncı ya da yayıncının
        ödemeler bölümüne erişim verdiği çalışanı verir. Bu özellik şu an pilot aşamasındadır ve yalnızca {BRAND}'in
        açtığı yayıncılarda çalışır.
      </p>
      <p>
        Yalnızca hesaba gelen hareketler kaydedilir; hesaptan giden hareketler kaydedilmez, gönderen adı ayrı bir bilgi
        olarak saklanmaz. Karşı tarafın IBAN'ı açık hâliyle saklanmaz. Açıklamadaki TR IBAN'lar ve 11 haneli numaralar
        (örneğin T.C. kimlik numarası) kaydedilmeden önce maskelenir; başka biçimde yazılmış numaralar
        maskelenmeyebilir, yurt dışı IBAN'lar ve vergi kimlik numaraları maskelenmez. Kararlar, kararı kimin verdiğiyle
        birlikte kaydedilir. Banka hareketleri 180 gün, bir IBAN'ın müşteriyle bağı 12 ay, kararların kaydı 24 ay
        saklanır (ayrıntılar Bölüm 5'te). Onaylanan havale için oluşturulan ödeme kaydı, onayı kimin verdiğiyle birlikte
        yayıncının ödeme kayıtlarında kalır.
      </p>
      <p>
        Bu verilerin veri sorumlusu, banka hesabı kendisine ait olan yayıncıdır; {BRAND} verileri yayıncı adına ve
        yayıncının talimatıyla işler. Eşleştirmenin doğruluğunun ölçülmesi ve otomatik onayın açılıp açılmayacağına
        karar verilmesi bakımından ise veri sorumlusu {BRAND}'tir. Hukuki sebepler (bu işleme için açık rızaya
        dayanılmaz):
      </p>
      <ul>
        <li>
          Havaleyi gönderen alıcılar: ödemenin hangi siparişe ait olduğunun tespiti, onaylanan ödemenin kaydedilip ödeme
          isteklerine işlenmesi ve müşteriye onay bildirimi gönderilmesi için alıcı ile yayıncı arasındaki satış
          sözleşmesinin ifası (KVKK m. 5/2-c)
        </li>
        <li>
          Yayıncının kendi hesap bilgileri: yayıncı ile {BRAND} arasındaki hizmet sözleşmesinin ifası (KVKK m. 5/2-c)
        </li>
        <li>
          Alıcı olmayan karşı taraflar: yayıncının gelen ödemeleri doğru kişiye bağlama konusundaki meşru menfaati (KVKK
          m. 5/2-f)
        </li>
        <li>
          Karar ve liste görüntüleme kayıtları (yayıncının çalışanlarına ait olanlar dahil): olası bir uyuşmazlıkta
          ispat, yani bir hakkın tesisi, kullanılması veya korunması (KVKK m. 5/2-e). Ayrıca yayıncının ödeme
          onaylarının hesabını tutma ve güvenlik konusundaki meşru menfaati (KVKK m. 5/2-f)
        </li>
        <li>
          Eşleştirmenin doğruluğunun ölçülmesi: {BRAND}'in hizmeti doğru ve güvenli sunma konusundaki meşru menfaati
          (KVKK m. 5/2-f)
        </li>
      </ul>
      <p>
        Hareketler yayıncının bankasından Obifin aracılığıyla {BRAND}'e ulaşır; Obifin bu hizmette {BRAND}'in
        yararlandığı hizmet sağlayıcıdır (alt veri işleyen). Havale bildirimlerini iletmek için cihazın bildirim
        anahtarı ile bildirimin başlığı, metni ve uygulamanın kullandığı kayıt kimlikleri yurt dışındaki bildirim
        hizmeti sağlayıcısına (Google, Firebase Cloud Messaging) aktarılır. Amaç bildirimin cihaza ulaştırılmasıdır. Bu
        bildirimler tutar, IBAN, açıklama metni ve müşteri adı içermez; müşteriye giden bildirimin başlığında yayıncının
        adı yer alır. Veriler yurt dışındaki sunucumuzda tutulur ve sunucudaki diğer verilerle birlikte şifrelenmiş
        olarak Cloudflare R2'de saklanan gecelik yedeklere dahildir; yedekler 30 gün saklanır (Bölüm 1.5). {BRAND} bu
        verileri satmaz, pazarlama veya reklam amacıyla kullanmaz.
      </p>
      <p><strong>Ayrıntılar</strong></p>
      <p>
        Toplama otomatiktir: {BRAND} sunucusu Obifin'i yaklaşık 5 dakikada bir sorgular. Bağlantı ilk kurulduğunda
        geçmişten yalnızca kurulduğu günün ve ondan önceki iki günün hareketleri alınır, daha eski hareketler alınmaz.
        Yayıncının hesaplarından yalnızca {BRAND} yöneticisinin onayladığı hesapların hareketleri kaydedilir;
        onaylanmamış hesapların hareketleri kaydedilmeden atılır ve hesap sonradan onaylansa da geriye dönük alınmaz.
        Bağlantıyı yayıncının talebi üzerine {BRAND} yöneticisi kurar. Bankanın web servis şifresi {BRAND}'te saklanmaz;
        bağlantı kurulurken Obifin'e iletilir. {BRAND}'in Obifin'e erişim bilgileri sunucuda şifrelenmiş olarak tutulur.
      </p>
      <p>İşlenen bilgiler:</p>
      <ul>
        <li>
          Yayıncının hesapları: banka, para birimi ve IBAN'ın maskeli hâli. {BRAND} yöneticisinin onayladığı hesapta
          ayrıca IBAN'ın anahtarlı özeti ve Obifin'in o hesap için gönderdiği bildirim notu tutulur. Hesap numarası ve
          bakiye saklanmaz.
        </li>
        <li>Hesaba gelen her hareketin tutarı, para birimi ve işlem zamanı</li>
        <li>Bankanın açıklama metni: havaleyi gönderenin yazdığı açıklamayı ve çoğu bankada gönderenin adını içerir</li>
        <li>İşlem kodu, işlem tipi ve banka referans numarası</li>
        <li>
          Karşı tarafın IBAN'ı: IBAN'ın kendisi saklanmaz. Yalnızca aynı IBAN'ın yeniden tanınmasına yarayan anahtarlı
          özeti (HMAC) ve ilk 4 ile son 3 karakteri görünen maskeli hâli saklanır. Değer geçerli bir IBAN değilse özet
          üretilmez ve hiçbir karakteri saklanmaz.
        </li>
        <li>
          Bankanın hareket için gönderdiği kaydın, teknik arıza incelemesi için tutulan kopyası. Bu kopyada yalnızca
          açıklama, işlem açıklaması, gönderen banka, işlem kodu, referans numarası ve makbuz numarası alanları kalır.
          Açıklamalar aşağıda anlatıldığı gibi maskelenir; açıklamada geçen adlar kalır. Ad alanları, şube, hesap
          bakiyesi, IBAN, vergi kimlik ve T.C. kimlik numarası dahil diğer bütün alanlar saklanmadan atılır.
        </li>
      </ul>
      <p>
        IBAN ve kimlik numaraları açık hâliyle ayrı bir alanda saklanmaz; karşı tarafın vergi kimlik ve T.C. kimlik
        numarası okunmaz. Açıklama metnindeki TR IBAN'lar, boşluksuz ya da tek boşluklarla gruplanarak yazıldıysa
        kaydedilmeden önce maskelenir. Rakama ya da harfe bitişik yazılmamış 11 haneli numaralar da maskelenir. T.C.
        Kimlik Numaraları harfe bitişik yazılmış olsa da maskelenir. Başka biçimde yazılmış numaralar maskelenmeyebilir.
        Örneğin hatalı yazılmış ya da tire veya noktayla bölünmüş bir IBAN maskelenmeyebilir. 10 haneli, ülke koduyla,
        boşluklarla bölünerek ya da harfe bitişik yazılmış bir telefon numarası da maskelenmeyebilir. Yurt dışı IBAN'lar
        ve 10 haneli vergi kimlik numaraları da maskelenmez. Bunlar açıklama metniyle birlikte Bölüm 5'teki süre dolana
        kadar saklanır.
      </p>
      <p>
        Okunan hareketler yalnızca yayıncının alıcılarına ait değildir: yayıncının hesabına para gönderen herkesin
        (örneğin yayıncının kendi hesapları arasındaki aktarımlar, pazaryeri ödemeleri ve iadeler) hareketleri de aynı
        biçimde okunur ve saklanır. Hesaptan giden hareketler ve tutarı sıfır olan hareketler kaydedilmez.
      </p>
      <p>
        Tahmin için gelen havalenin açıklaması, yayıncının müşteri kayıtlarındaki kullanıcı adları ve ad soyadlarla
        karşılaştırılır; havalenin daha önce aynı müşteriye bağlanmış bir IBAN'dan gelip gelmediğine de bakılır. Bir
        havale bir müşteriye doğrulanmış biçimde bağlanırsa, o IBAN'ın (yalnızca özeti ve maskeli hâliyle) o müşteriye
        ait olduğu kaydedilir. Doğrulanmış bağ dekont onayıyla, yayıncının ya da yetkili çalışanının havaleyi bir
        müşterisine bağlamasıyla (öneriyi onaylaması ya da başka bir müşteri seçmesi) veya {BRAND} yöneticisinin elle
        eşlemesiyle kurulur. Aynı IBAN birden çok müşteriye bağlanırsa bu durum da IBAN özetiyle birlikte kaydedilir.
      </p>
      <p>
        Tahminin doğruluğu, yayıncının panelde dekont onaylarken verdiği kararla, yayıncının ya da yetkili çalışanının
        havale sorularına verdiği yanıtlarla ve {BRAND} yöneticisinin elle eşlemeleriyle karşılaştırılarak ölçülür. Bu
        ölçümü {BRAND} kendi adına yapar: amaç eşleştirmenin ne kadar doğru çalıştığını görmek ve otomatik onayın açılıp
        açılmayacağına karar vermektir. Ölçümün sonucu yalnızca sayılardan oluşur; {BRAND} yöneticisi bunun için
        tahminleri, açıklama metinlerini ve kararları bir yönetim sayfasında görür. Bu sayfada önerilen ve eşleşen
        müşterinin kullanıcı adı ya da görünen adı da görünür. Elle eşleme için müşteriler ad soyad, görünen ad ya da
        kullanıcı adıyla aranabilir; sonuçlarda bu adlar görünür. Otomatik onay şu an hiçbir yayıncıda açık değildir;
        açılmadan önce bu metin güncellenir.
      </p>
      <p>
        Yayıncının hesabında havale soruları açıksa, açıldıktan sonra yapılan havalelerin tahmini onay sorusu olarak
        gösterilir. Soruyu yayıncı ve ödemeler bölümüne erişim verdiği çalışanları, yayıncı panelinde ve masaüstü
        uygulamasında görür. Yeni soru oluştuğunda bu kişilerin cihazlarına bir bildirim gider; bildirim ad ve tutar
        içermez, yalnızca yeni soru sayısını bildirir.
      </p>
      <p>Soruda gösterilenler:</p>
      <ul>
        <li>Havalenin tutarı ve işlem zamanı</li>
        <li>Karşı tarafın IBAN'ının maskeli hâli</li>
        <li>Açıklama metni (yukarıda anlatıldığı gibi maskelenmiş olarak; açıklamada geçen adlar görünür)</li>
        <li>
          Önerilen müşterinin kullanıcı adı ya da görünen adı (bazı YouTube müşterilerinde ad soyadı) ve platformu; öneri
          yoksa olası müşteriler
        </li>
        <li>
          Sorunun neden sorulduğunu açıklayan kısa notlar (örneğin aynı IBAN'dan birden çok müşterinin ödeme yaptığı ya da
          tutarın başka bir müşterinin dekontuyla aynı olduğu)
        </li>
        <li>Önerilen müşterinin ödeme istekleri ve aynı tutardaki dekontlar</li>
      </ul>
      <p>
        IBAN özeti ve bankanın gönderdiği kaydın kopyası gösterilmez. Havale soruları açık değilse tahminler yayıncı
        panelinde ve masaüstü uygulamasında gösterilmez; müşteri uygulamasında hiçbir durumda gösterilmez.
      </p>
      <p>
        Yayıncı ya da yetkili çalışanı öneriyi onaylayabilir (&quot;Evet&quot;) ya da havaleyi başka bir müşterisine
        bağlayabilir. Bu durumda o müşteri adına bir ödeme kaydı oluşturulur (gönderen adı yazılmaz) ya da müşterinin bu
        havaleye ait bekleyen dekontu onaylanır. Ödeme seçilen ödeme isteklerine işlenir. Bu isteklerdeki siparişler
        müşterinin kargo dosyasına bağlanır; gerektiğinde önce yayıncıya sorulur. Havale müşterinin daha önce onaylanmış
        bir dekontuna bağlanırsa yeni bir ödeme kaydı oluşturulmaz.
      </p>
      <p>
        Müşterinin bu yayıncıya bağlı tek bir müşteri uygulaması hesabı varsa, ödeme kaydı o hesapta ödeyenin adı ve
        banka referansı olmadan görünür. Ödeme bildirimleri açıksa müşteriye tutar içermeyen bir onay bildirimi gider
        (&quot;Ödemen alındı.&quot; ya da onaylanan dekont için &quot;Dekontun onaylandı.&quot;). Yayıncı bir dekontu,
        havaleyle zaten onaylanmış aynı tutardaki bir ödemenin tekrarı olarak işaretleyebilir. Bu durumda dekont
        &quot;Bu ödeme banka havalesiyle zaten onaylandı&quot; gerekçesiyle reddedilir. Müşteri bu gerekçeyi müşteri
        uygulamasında görebilir; bildirim gönderilmez.
      </p>
      <p>
        &quot;Hayır&quot; denen havale kendiliğinden yeniden sorulmaz. Öneri IBAN bağına dayanıyorsa o IBAN için bir
        itiraz işareti kaydedilir ve sonraki sorularda gösterilir. Müşteri ödemesi olmayan bir havale gerekçesi
        seçilerek (gerekirse kısa bir notla) kapatılabilir ve sonradan yeniden açılabilir. Şu havaleler açıklama metni
        ve maskeli IBAN'ıyla birlikte eşleşmeyenler listesinde görünür: öneri, olası müşteri ya da aynı tutarda dekont
        çıkmayanlar; &quot;Hayır&quot; denenler; onayı geri alınanlar. Bu havaleler o listeden de bir müşteriye
        bağlanabilir.
      </p>
      <p>
        Verilen onay sonradan geri alınabilir. Geri almada ödeme kaydı &quot;Ödeme doğrulanamadı&quot; gerekçesiyle
        reddedilir ya da onaylanan dekont yeniden incelemeye döner. Bu ödemenin tekrarı sayılarak reddedilmiş dekontlar
        da yeniden incelemeye döner ve ödeme isteklerine işlenen tutar geri alınır. Dosya henüz kargoya verilmediyse,
        siparişlerin bu ödemeyle kargo dosyasına bağlanması da geri alınır. Bu havalenin kurduğu IBAN bağı silinir;
        havale daha önce kurulmuş bir bağı yalnızca tazelediyse bağ önceki doğrulamasına döner. O IBAN için itiraz
        işareti kaydedilir. Geri almada müşteriye bildirim gönderilmez. Reddedilen ödeme kaydı müşteri uygulamasında
        &quot;Ödeme doğrulanamadı&quot; gerekçesiyle görünür; onay yanlış müşteri gerekçesiyle geri alındıysa kayıt o
        müşterinin uygulamasından kalkar.
      </p>
      <p>
        Havale soruları açıkken, açıldıktan sonra yapılan her havale için sistemin yaptığı değerlendirme kaydedilir.
        Her kararı yayıncının mı yoksa hangi çalışanının verdiği, kararın ne zaman ve hangi uygulamadan verildiği de
        kaydedilir. Bu kayıtlarda önerilen ya da seçilen müşteri, ilgili ödeme ve ödeme isteği, onaylanan
        tutar ve seçilen gerekçe de yer alır. Havale listelerinin kim tarafından ve ne zaman görüntülendiği de
        kaydedilir. Bu kayıtlar ad, IBAN, açıklama metni ve not içermez.
      </p>
      <p>
        Yayıncının çalışanları: ödemeler bölümüne erişimi olan bir çalışanın hangi havale için hangi kararı, ne zaman ve
        hangi uygulamadan verdiği ve hangi havale listelerini görüntülediği yukarıdaki kayıtlarda tutulur. Bu verilerin
        veri sorumlusu yayıncıdır; {BRAND} kayıtları yayıncı adına tutar ve doğruluk ölçümünde yalnızca sayı olarak
        kullanır. Amaç ödeme onaylarının hesabını tutmak, olası bir uyuşmazlıkta ispat ve güvenliktir; hukuki sebep KVKK
        m. 5/2-e ve m. 5/2-f'dir, açık rızaya dayanılmaz. Karar kayıtları 24 ay saklanır; havaleyle onaylanıp onaylı kalan
        bir ödemenin onay kayıtları ise ödeme onaylı kaldıkça tutulur. Havaleyi onaylayan çalışan ve onayın zamanı,
        oluşturulan ya da onaylanan ödeme kaydında da yer alır; ödeme kaydı yayıncının hesabı silinene kadar saklanır
        (Bölüm 5). Çalışanlar KVKK m. 11 kapsamındaki haklarını yayıncıya ya da bize iletebilir (Bölüm 6).
      </p>

      <h3>1.5. Sunucu ve yurt dışına aktarım</h3>
      <p>
        {BRAND} sunucusu, Hostinger International Ltd.'in (Kıbrıs) sağladığı ve Almanya'daki (Frankfurt) veri merkezinde
        çalışan bir sanal sunucuda barındırılır. Bu politikada sunucuda tutulduğu belirtilen bütün veriler (örneğin
        hesap ve lisans bilgileri, kayıt formu bilgileri, yayıncının müşteri ve sipariş kayıtlarının kopyası ve banka
        hareketleri) bu nedenle yurt dışında saklanır. Ayrıca aşağıdaki hizmet sağlayıcılar aracılığıyla veriler yurt
        dışına aktarılır; parantez içinde sözleşme yapılan şirket ve ülkesi yazar:
      </p>
      <ul>
        <li>
          Cloudflare R2 (Cloudflare, Inc., ABD), bulut depolama. Burada sunucu veritabanının şifrelenmiş gecelik
          yedekleri, masaüstü uygulamasının sunucuya yüklediği şifreli yedekler ve yüklenen dosyalar saklanır. Yüklenen
          dosyalar ürün fotoğrafları, yayın paylaşımlarının fotoğraf ve videoları ve müşterilerin yüklediği
          dekontlardır. Yayıncı WhatsApp hattı bağladıysa sohbetlerdeki dosyalar da burada saklanır ve panelde doğrudan
          R2'den açılır (Bölüm 1.7). Saklama süreleri Bölüm 5'te yazar. Yedekler ve dosyalar Cloudflare'in Doğu Avrupa
          (EEUR) bölgesinde saklanır. Cloudflare'in veri işleme eki, verilerin ABD dahil Avrupa dışında da
          işlenebileceğini öngörür. Yayıncı paneli ürün fotoğraflarını ve yayın paylaşımlarını, müşteri uygulaması yayın
          paylaşımlarını doğrudan Cloudflare R2'den açar. Panel ürün fotoğraflarını ve yayın paylaşımlarının dosyalarını
          da doğrudan oraya yükler. Dekontları sunucu, müşteri uygulamasından alıp kaydeder; dekontlar yalnızca
          saklanır, hiçbir uygulamada açılmaz. Masaüstü uygulaması da katalogdaki ürünlerin kapak fotoğraflarını imzalı
          bir adresle doğrudan Cloudflare R2'den indirir. Bu sırada kullanıcının IP adresi Cloudflare'e gider; panelde
          ve müşteri uygulamasında tarayıcı bilgisi de gider. Amaç verilerin yedeklenmesi ve dosyaların saklanmasıdır.
        </li>
        <li>
          Firebase Cloud Messaging (Google LLC, ABD), yayıncı paneli ve müşteri uygulaması bildirimleri: bildirimin
          gideceği cihazın bildirim anahtarı, bildirimin başlığı ve metni ile uygulamanın kullandığı kayıt kimlikleri.
          Google bu hizmeti küresel altyapısında çalıştırır; veriler belirli bir ülkeyle sınırlı değildir. Veriler ABD
          dahil, Google'ın ya da alt veri işleyenlerinin tesisi bulunan ülkelerde işlenebilir. Amaç bildirimin cihaza
          ulaştırılmasıdır. Banka havalesi bildirimleri tutar, IBAN, açıklama metni ve müşteri adı içermez. Sipariş
          bildirimlerinde tutar yer alır. Müşterinin parola sıfırlama talebiyle ilgili yayıncıya giden bildirimde
          müşterinin adı yer alır. Yayın paylaşımı bildiriminde paylaşımın metni (ilk 140 karakteri), yayın başladı
          bildiriminde yayının başlığı bulunur. Müşteriye giden bildirimlerin başlığında yayıncının adı bulunur.
        </li>
        <li>
          Brevo (Brevo SAS, Fransa), e-posta iletimi: yayıncılara giden hesap, parola ve lisans e-postalarının alıcı
          adresi ve içeriği. Brevo verileri Fransa ve Belçika'daki veri merkezlerinde barındırır; alt veri işleyenleri
          arasında ABD'de bulunan şirketler de vardır. Amaç e-postanın iletilmesidir.
        </li>
        <li>
          YouTube Data API (YouTube LLC, ABD): kayıt formunda yazılan YouTube kullanıcı adı ya da kanal adresi, kanalın
          bulunması ve doğrulanması için sunucumuz tarafından YouTube'a sorulur. Kanal bulunur ve alıcı onaylarsa kanal
          kimliği kayda girer (Bölüm 1.3); &quot;YouTube ile bağlan&quot; akışı Bölüm 2.2'de anlatılır. Kanal bulunursa
          kanalın profil resmi alıcının tarayıcısına doğrudan Google'ın sunucusundan yüklenir. Bu sırada alıcının IP
          adresi ve tarayıcı bilgisi Google'a gider. Amaç alıcının doğru kanalı seçtiğini görmesi ve kaydın doğru kanala
          bağlanmasıdır.
        </li>
        <li>
          Instagram ve Facebook Graph API (Meta Platforms Ireland Limited, İrlanda, ve Meta Platforms, Inc., ABD).
          Yayıncı masaüstü uygulamasını Instagram ya da Facebook hesabına bağladığında, Meta'nın verdiği tek kullanımlık
          yetki kodu sunucumuz üzerinden Meta'ya gönderilir. Karşılığında alınan erişim anahtarı yayıncının
          bilgisayarına iletilir; sunucu bu anahtarı saklamaz. Kayıt formunda alıcı &quot;Facebook ile devam et&quot;
          butonunu kullanırsa, alıcının yetki kodu da sunucumuzdan Meta'ya gönderilir. Meta'dan alıcının Facebook
          kimliği ve görünen adı alınır; yalnızca ad kayda girer, erişim anahtarı hemen atılır. Veriler Meta'nın veri
          merkezlerinde, ABD dahil yurt dışında işlenir. Amaç hesabın bağlanması ve alıcının adının doğrulanmasıdır.
        </li>
        <li>
          WhatsApp Business Platform (Meta Platforms Ireland Limited, İrlanda), yalnızca WhatsApp hattı bağlayan
          yayıncılarda. O hatta gelen ve o hattan giden mesajlar, dosyalar ve karşı tarafın telefon numarası Meta
          üzerinden geçer (Bölüm 1.7). Veriler Meta'nın veri merkezlerinde, ABD dahil yurt dışında işlenir. Amaç
          yayıncının bu hattan yazışabilmesidir. Hat bağlanmadıkça bu aktarım olmaz.
        </li>
      </ul>

      <h3>1.6. Yayıncının müşteri kayıtları (sunucudaki kopya)</h3>
      <p>
        Yayıncının masaüstü uygulamasındaki müşteri kayıtlarının bir kopyası {BRAND} sunucusunda da tutulur. Amaç,
        kayıtların yayıncının bütün bilgisayarlarında ve yayıncı panelinde aynı olmasıdır (eşitleme). Kopya, müşteri
        uygulaması hesabının yayıncıdaki kayda bağlanmasında ve havale eşleştirmesinde (Bölüm 1.4) de kullanılır.
        Yayıncının SMS (Netgsm) hesabı doğrulandığında bir kez ve sonra her gün kendiliğinden, kopyadaki telefon
        numaralarından SMS izin kaydı olmayanların izin durumu Netgsm aracılığıyla İleti Yönetim Sistemi'nde (İYS)
        sorgulanır. İYS'de izni görünen numaralar SMS izin kayıtlarına eklenir (Bölüm 5); izni görünmeyenler kaydedilmez
        ve ertesi gün yeniden sorulur. Kayıtlar örneğin şu yollarla açılır: siparişe dönüşen bir yorum, çekiliş,
        sohbetten kara listeye alma, kayıt formu ya da müşteri uygulaması.
      </p>
      <p>Kopyada şunlar bulunur:</p>
      <ul>
        <li>Platform ve kullanıcı adı (YouTube'da kanal kimliği), görünen ad</li>
        <li>Ad soyad, telefon, e-posta ve adres (il ve ilçe dahil)</li>
        <li>T.C. kimlik numarası (sunucuda şifreli saklanır)</li>
        <li>
          Fatura türü olarak Kurumsal seçildiyse fatura bilgileri: firma adı (unvan), vergi kimlik numarası ya da
          şahıs şirketinde T.C. kimlik numarası (sunucuda şifreli saklanır), vergi dairesi, e-fatura mükellefi olduğu
          beyanı, fatura adresinin kargo adresiyle aynı olup olmadığı ve farklıysa fatura adresi (il ve ilçe dahil)
        </li>
        <li>WhatsApp ve SMS izni</li>
        <li>Kara liste bilgisi ve nedeni, yayıncının notları</li>
        <li>Aynı kişinin farklı platformlardaki kayıtlarını bağlayan grup bilgisi ve alıcı ödemeli gönderim işareti</li>
      </ul>
      <p>
        Bu verilerin veri sorumlusu yayıncıdır; {BRAND} kayıtları yayıncı adına tutar. Kayıtları yayıncı ve yetkili
        çalışanları görür. Banka bağlantısı olan yayıncılarda {BRAND} yöneticisi havale eşleştirme sayfasında
        müşterilerin kullanıcı adını ve adını görür (Bölüm 1.4). {BRAND} yöneticisi, masaüstü uygulamasının sunucuya
        yüklediği yedekleri de bir yönetim sayfasında açıp içindeki müşteri, sipariş, yayın ve çekiliş kayıtlarını
        görebilir; her açılış kaydedilir.
      </p>
      <p>
        Aynı kişi için birden çok kayıt oluşursa (örneğin iki bilgisayarda) kayıtlar tek kayıtta birleştirilir. Birleşen
        kaydın kişisel bilgileri silinir. Kullanıcı adı, eski kayda sonradan gelen bilgilerin doğru kayda
        yönlendirilmesi için kalır; yayıncının notu ve kara liste bilgisi de silinmez. Saklama süresi Bölüm 5'te yazar.
      </p>

      <h3>1.7. WhatsApp mesajları (hat bağlayan yayıncılarda)</h3>
      <p>
        Yayıncı kendi WhatsApp Business hattını panelden ya da {BRAND} yöneticisi aracılığıyla {BRAND}'e bağlayabilir;
        hat bağlanmadıkça bu bölümdeki veri akışlarının hiçbiri olmaz. Hat bağlıysa o hatta gelen ve o hattan giden
        mesajlar Meta'nın WhatsApp Business Platform'u üzerinden geçer ve {BRAND} sunucusunda saklanır (Bölüm 1.5).
        Yayıncının panelden, masaüstü uygulamasından, otomatik bildirimlerle ya da telefonundaki WhatsApp Business
        uygulamasından gönderdiği mesajlar da buna dahildir. Saklananlar: karşı tarafın telefon numarası ve WhatsApp
        profil adı, mesajların metni, zamanı ve iletim durumu, yayıncının sohbete verdiği etiketler ve kişinin pazarlama
        mesajı tercihi. Sohbetlerdeki fotoğraf, video, ses ve belgeler Cloudflare R2'de saklanır. Gelen PDF belgelerden
        dekont bilgileri (gönderen adı, tutar, tarih ve referans numarası) okunur; bunlar kendiliğinden ödeme kaydına
        dönüşmez. Telefon numarası görünmeyen bir kişiden gelen mesaj saklanmaz; yalnızca Meta'nın verdiği kullanıcı
        kimliğiyle bir sayaç tutulur.
      </p>
      <p>
        Hat, telefondaki WhatsApp Business uygulamasıyla birlikte kullanılacak biçimde bağlanırsa Meta geçmiş sohbetleri
        ve rehberdeki kişi adlarını da gönderebilir. Geçmiş mesajlar saklanır ama dosyaları indirilmez; rehberden gelen
        ad yalnızca profil adı bilinmeyen, var olan bir sohbete işlenir. Hat panelden bağlanırken yayıncının tarayıcısı
        Meta'nın betiğini yükleyip giriş penceresini açar; bu sırada IP adresi ve tarayıcı bilgisi Meta'ya gider. Bu
        verilerin veri sorumlusu hattın sahibi olan yayıncıdır; {BRAND} bunları yayıncı adına işler. Mesajları yayıncı
        ve WhatsApp bölümüne erişim verdiği çalışanları görür; {BRAND} yöneticisi de destek için sohbetleri salt okunur
        görebilir. Veriler yayıncının hesabı silinene kadar saklanır ve hesapla birlikte silinir (Bölüm 5). Hattın
        bağlantısının kesilmesi ve müşteri uygulamasından gelen silme talebi bu mesajları silmez.
      </p>

      <h2>2. YouTube API kullanımı</h2>
      <p>
        {BRAND}, YouTube Data API v3'ü iki ayrı akışta kullanır.
        Google API Hizmetleri Kullanıcı Verileri Politikası (Google API Services User Data Policy)
        ve <strong>Limited Use</strong> gerekliliklerine uygunluk taahhüt edilir.
      </p>

      <h3>2.1. Masaüstü uygulaması (yayıncının kendi hesabı)</h3>
      <p>İstenen OAuth izinleri (kapsamlar):</p>
      <ul>
        <li>
          <code>https://www.googleapis.com/auth/youtube</code> — Kanal bilgisi (görünen ad, profil resmi)
          ve canlı yayın chat mesajlarını okumak için
        </li>
        <li>
          <code>https://www.googleapis.com/auth/youtube.force-ssl</code> — Kullanıcının uygulama içinde
          açıkça tıkladığı an, tek tek mesaj silme veya kullanıcı banlama işlemleri için
        </li>
      </ul>
      <p>Masaüstü akışında YouTube API üzerinden alınan veriler:</p>
      <ul>
        <li>Kullanıcının kendi makinesinde işlenir</li>
        <li>
          Bölüm 1.2'deki istisnalar dışında {BRAND} sunucularına aktarılmaz. Siparişe dönüştürülen yorumların metni ile
          yorumu yazanın, çekilişe katılanın ya da kara listeye alınan izleyicinin kanal kimliği ve görünen adı, sipariş
          ve müşteri kayıtlarıyla birlikte sunucuya aktarılır (Bölüm 1.6). Masaüstü uygulamasının sunucuya yüklediği
          şifreli yedekler de bu kayıtları içerir (Bölüm 5)
        </li>
        <li>
          Sunucudaki bu bilgileri yayıncı ve yetkili çalışanları görür; {BRAND} yöneticisi de havale eşleştirme
          sayfasında ve masaüstü yedeklerini açtığı yönetim sayfasında görebilir (Bölüm 1.4 ve 1.6)
        </li>
        <li>Reklamcılık, profilleme veya makine öğrenmesi modeli eğitimi için kullanılmaz</li>
        <li>Üçüncü kişilere satılmaz veya devredilmez</li>
      </ul>
      <p>
        OAuth refresh token'ı kullanıcının makinesinde Windows Data Protection API (DPAPI)
        ile şifreli olarak saklanır. Kullanıcı dilediği an{' '}
        <a href="https://myaccount.google.com/permissions" target="_blank" rel="noreferrer">
          https://myaccount.google.com/permissions
        </a>{' '}
        adresinden izni iptal edebilir.
      </p>

      <h3>2.2. Kayıt formunda &quot;YouTube ile bağlan&quot; (alıcının kendi kanalı)</h3>
      <p>
        Kayıt formunda (Bölüm 1.3) alıcı, YouTube kanalını dilerse &quot;YouTube ile bağlan&quot; butonuyla, Google
        hesabına giriş yaparak bağlayabilir. Bu akışta tek bir OAuth kapsamı istenir:
      </p>
      <ul>
        <li>
          <code>https://www.googleapis.com/auth/youtube.readonly</code> — Sunucu tarafında tek
          bir <code>channels.list(mine=true)</code> çağrısı yapılır. Yanıttan yalnızca
          alıcının <strong>kendi</strong> kanalının adı, handle'ı (customUrl) ve kanal kimliği alınır; yanıttaki diğer
          kanal bilgileri (örneğin açıklama ve profil resminin adresi) kullanılmadan hemen atılır. Abonelikler, oynatma
          listeleri, videolar, analitik veya başka hiçbir veri okunmaz; hiçbir şey yazılmaz, değiştirilmez veya
          silinmez.
        </li>
      </ul>
      <p>Bu akışta:</p>
      <ul>
        <li>
          OAuth erişim token'ı sunucuda bir kez kullanılır ve hemen atılır — erişim veya
          yenileme token'ı <strong>saklanmaz</strong>
        </li>
        <li>
          Alınan handle ve kanal kimliği alıcının kendi kaydının bir parçası olarak saklanır; kanal adı yalnızca formda
          gösterilir. Bu bilgileri alıcının kayıt olduğu yayıncı ve yetkili çalışanları görür; {BRAND} yöneticisi de
          yönetim sayfalarında görebilir (Bölüm 1.4 ve 1.6). Saklama süresi: Bölüm 5,
          &quot;Kayıt formu ile toplanan alıcı bilgileri&quot; ve
          &quot;Yayıncının müşteri kayıtlarının sunucudaki kopyası&quot;
        </li>
        <li>Bu veri reklamcılık, profilleme veya makine öğrenmesi modeli eğitimi için kullanılmaz; üçüncü kişilere satılmaz veya devredilmez</li>
        <li>
          Alıcı dilediği an{' '}
          <a href="https://myaccount.google.com/permissions" target="_blank" rel="noreferrer">
            https://myaccount.google.com/permissions
          </a>{' '}
          adresinden uygulamanın erişimini iptal edebilir ve Bölüm 6'daki yolla kaydının
          silinmesini isteyebilir
        </li>
      </ul>
      <p>
        {BRAND} YouTube Data API Hizmetleri&apos;ni kullanır. Google&apos;ın kullanıcı verilerini
        işlemesi, <strong>Google Gizlilik Politikası&apos;na</strong>{' '}
        (<a href="https://policies.google.com/privacy" target="_blank" rel="noreferrer">
          http://www.google.com/policies/privacy
        </a>) tabidir.
      </p>

      <h2>3. Tarayıcı eklentisi (yalnızca TikTok)</h2>
      <p>
        YouTube, Instagram ve Facebook canlı yayın chat'leri platformların resmi
        API'leri üzerinden okunur. TikTok resmi bir açık API sunmadığından yalnızca
        TikTok için OrderDeck Chrome/Edge tarayıcı eklentisi kullanılır. Eklenti
        yalnızca:
      </p>
      <ul>
        <li>Kullanıcının açtığı canlı yayın sayfasındaki chat mesajlarını okur</li>
        <li>Mesajları yerel WebSocket bağlantısı ile masaüstü uygulamasına iletir</li>
        <li>Chat mesajlarını başka bir adrese göndermez</li>
        <li>
          TikTok sayfasındaki mesajları bulmaya yarayan güncel ayarları yaklaşık 10 dakikada bir {BRAND} sunucusundan
          indirir. Bu istek chat verisi taşımaz; isteğin IP adresi ve tarayıcı bilgisi sunucu erişim loglarına girer
          (Bölüm 5)
        </li>
      </ul>

      <h2>4. Çerezler ve site analitiği</h2>
      <p>
        <strong>orderdeckapp.com</strong> web sitesi şu an üçüncü taraf analitik veya reklam
        çerezi kullanmıyor. Yalnızca Caddy reverse proxy'nin standart sunucu logları
        (IP adresi, istek yolu, kullanıcı ajanı) tutulur ve 30 gün içinde silinir.
      </p>

      <h2>5. Veri saklama süreleri</h2>
      <ul>
        <li>
          Hesap verileri (e-posta, lisans, veri sorumlusu bilgileri ve önceki sürümleri): hesap silinene kadar. Lisans
          bedeline ilişkin fatura ve ödeme kayıtları, vergi ve ticaret mevzuatının öngördüğü süre boyunca muhasebe
          kayıtlarında saklanır. Bu süreler Vergi Usul Kanunu m. 253'e göre 5 yıl, Türk Ticaret Kanunu m. 82'ye göre 10
          yıldır. Hesap silinse de bu kayıtlar silinmez
        </li>
        <li>
          Kayıt formu ile toplanan alıcı bilgileri (sunucudaki form kaydı): yayıncının hesabı silinene kadar. Formu
          gönderenin IP adresi ve tarayıcı bilgisi form kaydından 90 gün sonra silinir; SMS izni verildiyse bu bilgiler
          SMS izin kayıtlarında daha uzun süre kalır (aşağıda). Müşteri uygulamasından gelen silme talebi bu kaydı
          silmez. Form bilgileri yayıncının müşteri kaydına da işlenir (aşağıdaki satır)
        </li>
        <li>
          Yayıncının müşteri kayıtlarının sunucudaki kopyası (Bölüm 1.6): yayıncının hesabı silinene kadar. Müşteri
          uygulamasından gelen silme talebi uygulandığında, kişinin hesabına bağlı kayıtlarda ad soyad, görünen ad,
          telefon, e-posta, adres, T.C. kimlik numarası, fatura bilgileri ve izinler silinir. Kullanıcı adı,
          yayıncının notları, kara liste bilgisi, grup bilgisi ve alıcı ödemeli işareti kalır. Silme kararı
          yayıncının bilgisayarlarına da iletilir. Birleştirilen kaydın kişisel bilgileri birleştirmede silinir
        </li>
        <li>
          SMS izin kayıtları (kayıt formu, müşteri uygulaması ve İYS sorgusu; Bölüm 1.6): güncel izin kaydı (telefon
          numarası ve izin durumu) yayıncının SMS hesabı açık kaldıkça saklanır. Yayıncının SMS hesabı kapatılınca ya da
          yayıncının hesabı silinince (ayrılış) bu kayıt 30 gün sonra silinir; hesap silindiyse daha erken de
          silinebilir. İzin, ret ve İYS bildirimlerinin ispat kayıtları (telefon numarası, zaman, IP adresi, tarayıcı
          bilgisi ve İYS'nin yanıtı) ayrılışa kadar saklanır ve ayrılıştan 3 yıl sonra silinir. Yayıncısı belirlenemeyen
          eski izin ve ispat kayıtları kendiliğinden silinmez. Müşteri uygulamasından gelen silme talebi bu kayıtları
          silmez; bağlı her yayıncı için izni geri çeker (ret) ve bunu da aynı bilgilerle kaydeder
        </li>
        <li>
          Sipariş ve ödeme kayıtları (sunucudaki kopya): yayıncının hesabı silinene kadar. Müşteri uygulamasından gelen
          silme talebi uygulandığında siparişlerdeki görünen ad (takma ad) ve yorum metni silinir. Ödeme kayıtlarındaki
          ödeyen adı, dekonttan okunan ödeme alıcısı bilgileri (ad ve IBAN) ve dekont dosyası da silinir. Kullanıcı adı,
          ürün kodu, fiyat, tutar, tarih ve banka referansı mali kayıt olarak kalır. Dekontun tek yönlü özeti, aynı
          dekontun yeniden yüklenmesini önlemek için kalır. Silinen bilgiler, daha önce alınmış yedeklerde o yedek
          silinene kadar kalır (aşağıdaki yedek satırları)
        </li>
        <li>
          Banka hesap hareketleri (Bölüm 1.4): bankanın gönderdiği kaydın kopyası 30 gün saklanır. Bir müşteriye
          bağlanmayan havalenin (yanıt bekleyen soru dahil) açıklama metni ve eşleştirmenin gerekçe metni de 30 gün
          saklanır. Hareketin geri kalanı ve eşleştirme sonucu 180 gün saklanır. Geri kalan bilgiler şunlardır: tutar,
          tarih, işlem kodu ve tipi, banka referans numarası, maskeli IBAN ve IBAN özeti, bir müşteriye bağlanan havalenin
          açıklama ve gerekçe metni. Eşleştirme sonucuna kapatma gerekçesi ve notu dahildir. Süreler hareketin işlem
          tarihinden işler. {BRAND}'e geç ulaşan hareket, alındıktan sonra en az 7 gün tutulur. Silme her gün otomatik
          yapılır
        </li>
        <li>
          Onaylanan havale için oluşturulan ödeme kaydı (onayı kimin ve ne zaman verdiği dahil) ve ödeme isteklerine
          işlenen tutar: yayıncının sipariş ve ödeme kayıtlarının parçasıdır. Banka hareketi silinse de kalır ve
          yayıncının hesabı silinene kadar saklanır
        </li>
        <li>
          Öğrenilen IBAN–müşteri bağı (yalnızca IBAN özeti ve maskeli hâli): bu bağı doğrulayan son havalenin işlem
          tarihinden 12 ay. Bağ daha önce kaldırılırsa (örneğin onay geri alınırsa), ilgili kişinin silme talebi
          uygulanırsa ya da yayıncının hesabı silinirse o anda silinir
        </li>
        <li>
          IBAN'ın karar durumu (yalnızca IBAN özetiyle; birden çok müşteriye bağlandığı, itiraz edildiği ve o IBAN'dan
          gelen son havalenin tarihi): son havalenin işlem tarihinden 12 ay. O IBAN'ın bir müşteriyle bağı daha uzun
          sürerse bağ silinene kadar
        </li>
        <li>
          Havale değerlendirmelerinin ve kararlarının kaydı (bunlara bağlı kargo kararları dahil) ile havale listelerinin
          görüntülenme kaydı: kaydedildiği günden 24 ay; hareket 180. günde silinse de bu kayıtlar kalır. Kayıtta işlemi
          kimin, ne zaman ve hangi uygulamadan yaptığı yer alır. Önerilen ya da seçilen müşteri, ilgili ödeme ve ödeme
          isteği, onaylanan tutar ve seçilen gerekçe de yer alır. Kayıt ad, IBAN, açıklama metni ve not içermez.
          Havaleyle onaylanmış ve onaylı kalan bir ödemenin onayına ilişkin kayıtlar 24 aydan sonra da, ödeme onaylı
          kaldıkça tutulur. Bu kayıtlardan müşteri bilgisi silinir; onayı kimin ve ne zaman verdiği kalır
        </li>
        <li>
          Yayıncının masaüstü uygulamasının ödeme ayarlarına yazdığı kendi IBAN'ı ve hesap sahibinin adı (açık hâliyle):
          yayıncı bu ayarı değiştirene ya da silene veya yayıncının hesabı silinene kadar. IBAN, müşterinin yüklediği
          dekontun yayıncının hesabına yapıldığını kontrol etmek için kullanılır. Hesap sahibinin adı yalnızca
          kaydedilir, sunucuda başka bir işte kullanılmaz
        </li>
        <li>
          Banka bağlantısındaki hesap kaydı (banka, para birimi ve IBAN'ın maskeli hâli; onaylı hesapta ayrıca IBAN özeti
          ve Obifin'in bildirim notu): banka bağlantısı sürdükçe. Bağlantı sona erdiğinde maskeli IBAN, özet ve not
          aşağıdaki banka verileriyle birlikte 30 gün sonra silinir. Kalan kayıt (banka, para birimi, hesabın Obifin'deki
          kimliği ve onay bilgisi) bağlantı kaldırılana kadar durur. Bağlantı kaldırılınca ya da yayıncının hesabı
          silinince kayıt tamamen silinir
        </li>
        <li>
          Banka bağlantısı sona erdiğinde (lisans biter ya da bağlantı durdurulur): {BRAND}'teki banka verileri
          (hareketler, eşleştirme sonuçları, IBAN bağları ve IBAN durumu) 30 gün sonra silinir. Lisansın bitmesiyle
          durdurulan bağlantıda lisans bu sürede yenilenirse silinmez. Karar kayıtları yukarıdaki 24 aylık süreyle
          silinir. Obifin'deki kopyanın silinmesi Obifin'den yazılı olarak istenir
        </li>
        <li>
          Banka hareketleriyle ilgili başvurular (Bölüm 6): başvurudaki IBAN özeti başvuru kapanınca, kısaltılmış IBAN
          kapanıştan 30 gün sonra silinir. Başvurunun kaydı (türü, tarihleri, doğrulama yöntemi ve sonucu), başvurunun
          karşılandığının belgesi olarak saklanır. Bu kayıtta başvuranın adı tutulmaz
        </li>
        <li>
          Sunucu veritabanının şifrelenmiş gecelik yedekleri: 30 gün (Bölüm 1.5). Sunucuda silinen bir bilgi, daha önce
          alınmış yedeklerde o yedek silinene kadar kalır
        </li>
        <li>
          Masaüstü uygulamasının sunucuya yüklediği yedekler (uygulamanın yerel veritabanının şifreli kopyası;
          yayıncının müşteri, sipariş, ödeme, kargo ve çekiliş kayıtlarını içerir): yeni yedek geldikçe son 5 yedek
          saklanır, daha eskileri silinir. Ayrıca her ayın ilk yedeği 12 ay saklanır; yayıncının en yeni yedeği bu
          süreyle silinmez. Yayıncı yedek yüklemeyi bırakırsa son 5 yedeği hesabı silinene kadar kalır. Cloudflare
          R2'deki kopya her gece sunucudakiyle eşitlenir; sunucudan silinen yedek bu eşitlemede R2'den de silinir.
          Sunucudaki yedek sayısı R2'dekinin yarısının altına düşerse (örneğin çok yedeği olan bir hesap silindiğinde)
          eşitleme güvenlik için durur; R2'deki silme, yöneticinin elle onayıyla tamamlanır. Yayıncının hesabı silinince
          bütün yedekleri silinir. Silme talebiyle silinen bilgiler, daha önce alınmış yedeklerde o yedek silinene kadar
          kalır
        </li>
        <li>
          Müşterilerin müşteri uygulamasından yüklediği dekontlar (PDF dosyası; ödeyenin ve ödeme alıcısının adı,
          IBAN'lar, tutar, tarih ve banka referansı içerebilir): müşterinin silme talebi uygulanana ya da yayıncının
          hesabı silinene kadar. Dosyalar Cloudflare R2'de saklanır. Dekonttan okunan metnin tamamı, gönderimden 30 gün
          sonra silinir. Gönderimin kaydında IP adresi ve tarayıcı bilgisi 90 gün sonra silinir. Kaydın geri kalanı
          yayıncının hesabı silinse de kalır: gönderim zamanı ve sonucu, şüphe işaretleri, dekont okumasının güven
          düzeyi ile kişinin uygulama hesabına, yayıncının lisansına ve ödemeye bağı
        </li>
        <li>
          Ürün fotoğrafları (yayıncının panelden yüklediği; Cloudflare R2): yayıncı fotoğrafı ya da ürünü silene kadar.
          Ürüne eklenmeden bırakılan fotoğraf, yüklendikten en az 24 saat sonra günlük temizlikte silinir. Fotoğraflar
          en geç yayıncının hesabı silinince silinir
        </li>
        <li>
          Yayın paylaşımlarının fotoğraf ve videoları (Cloudflare R2): yayıncı paylaşımı silene kadar. Sabitlenmemiş
          paylaşımın dosyası, paylaşım oluşturulduktan 30 gün sonra kendiliğinden silinir. Sabitlenen paylaşımın dosyası
          sabit kaldıkça durur; sabitleme kaldırılınca aynı 30 günlük süre işler, süre geçmişse dosya 1 gün daha durur.
          Paylaşımın metni sunucuda yayıncının hesabı silinene kadar kalır. Dosyalar en geç yayıncının hesabı silinince
          silinir
        </li>
        <li>
          WhatsApp mesajları (yalnızca hat bağlayan yayıncılarda; Bölüm 1.7): yayıncının hesabı silinene kadar. Hattın
          bağlantısının kesilmesi ve müşteri uygulamasından gelen silme talebi bu mesajları silmez. Sohbetlerdeki
          dosyalar Cloudflare R2'de saklanır ve hesapla birlikte silinir
        </li>
        <li>
          Müşteri uygulamasından gelen silme talepleri: talepteki telefon numarası, talep işlendikten 30 gün sonra
          silinir. Talebin kaydı (tarihleri ve yapılan silmenin özeti), talebin karşılandığının belgesi olarak saklanır
        </li>
        <li>Sunucu erişim logları: 30 gün</li>
        <li>
          Güvenlik ve denetim kayıtları (giriş, oturum yenileme ve çıkış olayları; veri dışa aktarma; lisans, çalışan ve
          yönetim işlemleri): kayıt tarihinden 24 ay. Kayıtlarda yayıncının e-posta adresi ile eklenen ya da silinen
          çalışanın adı ve e-postası bulunabilir. Denetim kayıtları yayıncının hesabı silinse de 24 ay dolana kadar
          kalır. Oturum kayıtları (oturumun açılma, yenilenme ve kapanma zamanı) hesap silinene kadar saklanır. Bu
          kayıtlardaki IP adresi 90 gün sonra silinir
        </li>
        <li>
          Canlı yayın chat mesajları: yalnızca uygulama açık kaldığı sürece
          (siparişe/etikete dönüştürülen yorumların metni hariç — o metin,
          sipariş kaydının parçası olarak sipariş kaydıyla aynı süre saklanır)
        </li>
        <li>OAuth token: kullanıcı izni iptal edene kadar (kullanıcının makinesinde)</li>
      </ul>

      <h2>6. Kullanıcı hakları</h2>
      <p>
        <a href="https://www.kvkk.gov.tr/Icerik/2036/Ilgili-Kisinin-Haklari" target="_blank" rel="noreferrer">
          KVKK'nın 11. maddesi
        </a>{' '}
        kapsamında, ilgili veri sorumlusuna başvurarak şu haklarınızı kullanabilirsiniz:
      </p>
      <ul>
        <li>Kişisel verilerinizin işlenip işlenmediğini öğrenme</li>
        <li>İşlenmişse buna ilişkin bilgi isteme</li>
        <li>İşlenme amacını ve verilerin bu amaca uygun kullanılıp kullanılmadığını öğrenme</li>
        <li>Verilerinizin yurt içinde ya da yurt dışında aktarıldığı üçüncü kişileri bilme</li>
        <li>Eksik ya da yanlış işlenmişse düzeltilmesini isteme</li>
        <li>KVKK m. 7'deki şartlarla silinmesini ya da yok edilmesini isteme (hesabın tamamen kapatılması dahil)</li>
        <li>Düzeltme ve silme işlemlerinin, verilerin aktarıldığı üçüncü kişilere bildirilmesini isteme</li>
        <li>
          Verilerin yalnızca otomatik sistemlerle analiz edilmesi sonucunda aleyhinize bir sonuç çıkmasına itiraz etme
        </li>
        <li>Verilerin kanuna aykırı işlenmesi yüzünden zarara uğrarsanız zararın giderilmesini isteme</li>
      </ul>
      <p>
        Başvurunuzu yazılı olarak Gazi Mah. Yeşilırmak Cad. No:172 Kepez/ANTALYA adresine iletebilirsiniz. Başvurunuzu
        emarglobal@hs01.kep.tr kayıtlı elektronik posta (KEP) adresimize ya da güvenli elektronik imza veya mobil imza
        ile de iletebilirsiniz. Bize daha önce bildirdiğiniz ve sistemimizde kayıtlı e-posta
        adresinizden <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a> adresine de yazabilirsiniz. Başvurunuzu en
        geç 30 gün içinde sonuçlandırır, cevabı yazılı olarak ya da e-postayla veririz.
      </p>
      <p>
        Banka hesap hareketleriyle (Bölüm 1.4) ilgili taleplerinizi, ödeme yaptığınız ya da
        çalıştığınız yayıncıya veya doğrudan bize iletebilirsiniz; bize gelen talebi yayıncıyla
        birlikte sonuçlandırırız. Bankaların kendi kayıtları bankaların
        sorumluluğundadır; {BRAND} o kayıtları değiştiremez veya silemez.
      </p>

      <h2>7. Veri güvenliği</h2>
      <p>
        Sunucularımızda iletim TLS 1.2+ ile şifrelenir. Yedekler AES-256 ile şifrelenmiş olarak
        tutulur. JWT token'ları güvenli bir secret ile imzalanır. Yine de internet üzerinden
        veri iletiminin %100 güvenli olduğu garanti edilemez; siz de hesap şifrenizi gizli
        tutmakla yükümlüsünüz.
      </p>

      <h2>8. Çocuklar</h2>
      <p>
        {BRAND} 18 yaş altı kullanıcılar için tasarlanmamıştır. Bilerek 18 yaş altı bir
        kişiden veri toplamayız.
      </p>

      <h2>9. Politika değişiklikleri</h2>
      <p>
        Bu politikayı güncellediğimizde, üst kısımdaki "Yürürlük tarihi" güncellenir.
        Önemli değişikliklerde kayıtlı kullanıcılara e-posta ile bilgi veririz.
      </p>

      <h2>10. İletişim</h2>
      <p>
        Gizlilik ile ilgili her tür soru için:{' '}
        <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a>
      </p>
    </LegalLayout>
  );
}
