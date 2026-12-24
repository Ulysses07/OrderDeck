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
const EFFECTIVE_DATE = '2026-12-25';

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
        ve <strong>orderdeckapp.com</strong> web sitesinin kişisel verileri nasıl topladığını,
        işlediğini, sakladığını ve paylaştığını açıklar. Banka havalesiyle ilgili olarak yayıncı panelinde ve
        müşteri uygulamasında yapılan işlemler Bölüm 1.4'te; bu uygulamalara giden bildirimler, sunucuya yüklenen
        dosyalar ve sunucunun bulunduğu yer Bölüm 1.5'te anlatılır.
      </p>
      <p>
        <strong>Veri sorumlusu:</strong> {LEGAL_NAME}. Posta adresi: Gazi Mah. Yeşilırmak Cad. No:172/A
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
        <li>Ödeme tutarı, lisans ve güncelleme paketi durumu</li>
        <li>IP adresi ve giriş zamanı (güvenlik kayıtları için, 90 gün içinde silinir)</li>
      </ul>

      <h3>1.2. Canlı yayın chat verileri</h3>
      <p>
        Uygulama, bağlanan platformların (Instagram, TikTok, Facebook, YouTube) canlı
        yayın chat'lerini okur. Bu mesajlar:
      </p>
      <ul>
        <li><strong>Sadece kullanıcının kendi bilgisayarında</strong> bellek tamponunda tutulur (en fazla son 500 mesaj)</li>
        <li>Uygulama kapatıldığında <strong>tamamen silinir</strong></li>
        <li><strong>{BRAND} sunucularına gönderilmez</strong>, üçüncü kişilerle paylaşılmaz</li>
      </ul>
      <p>
        <strong>Tek istisna:</strong> yayıncının <strong>siparişe/etikete
        dönüştürdüğü</strong> yorumlar. Sipariş kaydına dönüşen yorumun metni,
        yayıncının işini yürütebilmesi (sipariş, kargo, itiraz takibi) için
        sipariş kaydının bir parçası olarak yayıncının bilgisayarında saklanır
        ve sipariş verisiyle birlikte {BRAND} sunucularına aktarılır. Ham chat
        akışının kendisi hiçbir zaman toplu olarak sunucuya gönderilmez.
        Ayrıntı için <a href="/veri-silme">Veri Silme</a> sayfasına bakın.
      </p>

      <h3>1.3. Kayıt formu ile toplanan alıcı bilgileri</h3>
      <p>
        Yayıncılar, izleyicilerinin sipariş, kargo ve fatura işlemleri için kişisel bir
        kayıt linki (web formu) oluşturabilir. Bu formu dolduran alıcılardan toplanan
        bilgiler:
      </p>
      <ul>
        <li>Platform kullanıcı adları (Instagram, YouTube, Facebook, TikTok — alıcının bildirdiği)</li>
        <li>
          Alıcı formdaki opsiyonel &quot;Google ile bağla&quot; veya &quot;Facebook ile
          bağla&quot; butonunu kullanırsa: kendi hesabının doğrulanmış kimliği — YouTube
          için kanal adı, handle ve kanal kimliği; Facebook için görünen ad (YouTube
          akışının ayrıntıları için Bölüm 2)
        </li>
        <li>Ad soyad, e-posta, telefon (WhatsApp) numarası ve kargo adresi</li>
        <li>Fatura için opsiyonel T.C. Kimlik Numarası (yalnızca alıcı girmek isterse)</li>
        <li>WhatsApp ve/veya SMS ile bilgilendirme mesajı almaya dair açık rıza (onay kutuları)</li>
      </ul>
      <p>
        Bu veriler yalnızca ilgili yayıncının sipariş, ödeme, kargo ve fatura süreçleri için
        işlenir (havaleyle yapılan ödemenin kime ait olduğunun tespiti dahil, bkz. Bölüm 1.4);
        üçüncü kişilerle pazarlama amacıyla paylaşılmaz veya satılmaz. Mesaj
        gönderimi yalnızca alıcının açıkça onay verdiği kanallardan yapılır; alıcı bu
        onayı dilediği an geri çekebilir. Bu verilerin veri sorumlusu, formu oluşturan
        yayıncıdır; {BRAND} verileri yayıncı adına barındırır ve yayıncının uygulamasına
        iletir. Havale eşleştirmesinin ne kadar doğru çalıştığını ise {BRAND} kendi adına ölçer (Bölüm 1.4).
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
        saklanır (ayrıntılar Bölüm 5'te); onaylanan havale için oluşturulan ödeme kaydı, onayı kimin verdiğiyle birlikte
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
          ispat, yani bir hakkın tesisi, kullanılması veya korunması (KVKK m. 5/2-e) ve yayıncının ödeme onaylarının
          hesabını tutma ve güvenlik konusundaki meşru menfaati (KVKK m. 5/2-f)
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
        hizmeti sağlayıcısına (Google, Firebase Cloud Messaging) aktarılır; amaç bildirimin cihaza ulaştırılmasıdır. Bu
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
        <li>Yayıncının hesabı: banka, para birimi, IBAN'ın maskeli hâli ve anahtarlı özeti</li>
        <li>Hesaba gelen her hareketin tutarı, para birimi ve işlem zamanı</li>
        <li>Bankanın açıklama metni: havaleyi gönderenin yazdığı açıklamayı ve çoğu bankada gönderenin adını içerir</li>
        <li>İşlem kodu, işlem tipi ve banka referans numarası</li>
        <li>
          Karşı tarafın IBAN'ı: IBAN'ın kendisi saklanmaz; yalnızca aynı IBAN'ın yeniden tanınmasına yarayan anahtarlı
          özeti (HMAC) ve ilk 4 ile son 3 karakteri görünen maskeli hâli saklanır (değer geçerli bir IBAN değilse özet
          üretilmez ve hiçbir karakteri saklanmaz)
        </li>
        <li>
          Bankanın hareket için gönderdiği kaydın teknik arıza incelemesi için tutulan kopyası: yalnızca açıklama, işlem
          açıklaması, gönderen banka, işlem kodu, referans numarası ve makbuz numarası alanları (açıklamalar aşağıda
          anlatıldığı gibi maskelenmiş olarak; açıklamada geçen adlar kalır); ad alanları, şube, hesap bakiyesi, IBAN,
          vergi kimlik ve T.C. kimlik numarası dahil diğer bütün alanlar saklanmadan atılır
        </li>
      </ul>
      <p>
        IBAN ve kimlik numaraları açık hâliyle ayrı bir alanda saklanmaz; karşı tarafın vergi kimlik ve T.C. kimlik
        numarası okunmaz. Açıklama metninde boşluksuz ya da tek boşluklarla gruplanarak yazılmış TR IBAN'lar, rakama ya
        da harfe bitişik yazılmamış 11 haneli numaralar ve harfe bitişik yazılmış olsa da T.C. Kimlik Numaraları
        kaydedilmeden önce maskelenir. Başka biçimde yazılmış numaralar maskelenmeyebilir: örneğin hatalı yazılmış ya da
        tire veya noktayla bölünmüş bir IBAN; 10 haneli, ülke koduyla, boşluklarla bölünerek ya da harfe bitişik
        yazılmış bir telefon numarası. Yurt dışı IBAN'lar ve 10 haneli vergi kimlik numaraları da maskelenmez. Bunlar
        açıklama metniyle birlikte Bölüm 5'teki süre dolana kadar saklanır.
      </p>
      <p>
        Okunan hareketler yalnızca yayıncının alıcılarına ait değildir: yayıncının hesabına para gönderen herkesin
        (örneğin yayıncının kendi hesapları arasındaki aktarımlar, pazaryeri ödemeleri ve iadeler) hareketleri de aynı
        biçimde okunur ve saklanır. Hesaptan giden hareketler ve tutarı sıfır olan hareketler kaydedilmez.
      </p>
      <p>
        Tahmin için gelen havalenin açıklaması, yayıncının müşteri kayıtlarındaki kullanıcı adları ve ad soyadlarla
        karşılaştırılır; havalenin daha önce aynı müşteriye bağlanmış bir IBAN'dan gelip gelmediğine de bakılır. Dekont
        onayıyla, yayıncının ya da yetkili çalışanının bir havaleyi bir müşterisine bağlamasıyla (öneriyi onaylaması ya
        da başka bir müşteri seçmesi) veya {BRAND} yöneticisinin elle eşlemesiyle doğrulanan bir bağdan, o IBAN'ın
        (yalnızca özeti ve maskeli hâliyle) o müşteriye ait olduğu kaydedilir. Aynı IBAN birden çok müşteriye bağlanırsa
        bu durum da IBAN özetiyle birlikte kaydedilir.
      </p>
      <p>
        Tahminin doğruluğu, yayıncının panelde dekont onaylarken verdiği kararla, yayıncının ya da yetkili çalışanının
        havale sorularına verdiği yanıtlarla ve {BRAND} yöneticisinin elle eşlemeleriyle karşılaştırılarak ölçülür. Bu
        ölçümü {BRAND} kendi adına yapar: amaç eşleştirmenin ne kadar doğru çalıştığını görmek ve otomatik onayın açılıp
        açılmayacağına karar vermektir. Ölçümün sonucu yalnızca sayılardan oluşur; {BRAND} yöneticisi bunun için
        tahminleri, açıklama metinlerini ve kararları bir yönetim sayfasında görür. Otomatik onay şu an hiçbir yayıncıda
        açık değildir; açılmadan önce bu metin güncellenir.
      </p>
      <p>
        Yayıncının hesabında havale soruları açıksa, açıldıktan sonra yapılan havalelerin tahmini yayıncıya ve ödemeler
        bölümüne erişim verdiği çalışanlarına, yayıncı panelinde ve masaüstü uygulamasında onay sorusu olarak
        gösterilir; yeni soru oluştuğunda bu kişilerin cihazlarına ad ve tutar içermeyen, yalnızca yeni soru sayısını
        bildiren bir bildirim gider. Soruda havalenin tutarı ve işlem zamanı, karşı tarafın IBAN'ının maskeli hâli,
        açıklama metni (yukarıda anlatıldığı gibi maskelenmiş olarak; açıklamada geçen adlar görünür), önerilen
        müşterinin kullanıcı adı ya da görünen adı (bazı YouTube müşterilerinde ad soyadı) ve platformu (öneri yoksa
        olası müşteriler), sorunun neden sorulduğunu açıklayan kısa notlar (örneğin aynı IBAN'dan birden çok müşterinin
        ödeme yaptığı ya da tutarın başka bir müşterinin dekontuyla aynı olduğu) ile önerilen müşterinin ödeme istekleri
        ve aynı tutardaki dekontlar gösterilir; IBAN özeti ve bankanın gönderdiği kaydın kopyası gösterilmez. Havale
        soruları açık değilse tahminler yayıncı panelinde ve masaüstü uygulamasında gösterilmez; müşteri uygulamasında
        hiçbir durumda gösterilmez.
      </p>
      <p>
        Yayıncı ya da yetkili çalışanı öneriyi onaylarsa (&quot;Evet&quot;) ya da havaleyi başka bir müşterisine
        bağlarsa, o müşteri adına bir ödeme kaydı oluşturulur (gönderen adı yazılmaz) ya da müşterinin bu havaleye ait
        bekleyen dekontu onaylanır; ödeme seçilen ödeme isteklerine işlenir ve bu isteklerdeki siparişler müşterinin
        kargo dosyasına bağlanır (gerektiğinde önce yayıncıya sorulur). Havale müşterinin daha önce onaylanmış bir
        dekontuna bağlanırsa yeni bir ödeme kaydı oluşturulmaz. Müşterinin bu yayıncıya bağlı tek bir müşteri uygulaması
        hesabı varsa ödeme kaydı o hesapta ödeyenin adı ve banka referansı olmadan görünür; ödeme bildirimleri açıksa
        müşteriye tutar içermeyen bir onay bildirimi gider (&quot;Ödemen alındı.&quot; ya da onaylanan dekont için
        &quot;Dekontun onaylandı.&quot;). Yayıncı bir dekontu, havaleyle zaten onaylanmış aynı tutardaki bir ödemenin
        tekrarı olarak işaretlerse dekont &quot;Bu ödeme banka havalesiyle zaten onaylandı&quot; gerekçesiyle
        reddedilir; müşteri bu gerekçeyi müşteri uygulamasında görebilir, bildirim gönderilmez.
      </p>
      <p>
        &quot;Hayır&quot; denen havale kendiliğinden yeniden sorulmaz; öneri IBAN bağına dayanıyorsa o IBAN için bir
        itiraz işareti kaydedilir ve sonraki sorularda gösterilir. Müşteri ödemesi olmayan bir havale gerekçesi
        seçilerek (gerekirse kısa bir notla) kapatılabilir ve sonradan yeniden açılabilir. Öneri, olası müşteri ya da
        aynı tutarda dekont çıkmayan, &quot;Hayır&quot; denen ya da onayı geri alınan havaleler açıklama metni ve
        maskeli IBAN'ıyla birlikte eşleşmeyenler listesinde görünür ve oradan da bir müşteriye bağlanabilir. Verilen
        onay sonradan geri alınabilir: ödeme kaydı &quot;Ödeme doğrulanamadı&quot; gerekçesiyle reddedilir ya da
        onaylanan dekont yeniden incelemeye döner; bu ödemenin tekrarı sayılarak reddedilmiş dekontlar da yeniden
        incelemeye döner ve ödeme isteklerine işlenen tutar geri alınır. Dosya henüz kargoya verilmediyse, siparişlerin
        bu ödemeyle kargo dosyasına bağlanması da geri alınır. Bu havalenin kurduğu IBAN bağı silinir; havale daha önce
        kurulmuş bir bağı yalnızca tazelediyse bağ önceki doğrulamasına döner. O IBAN için itiraz işareti kaydedilir.
        Geri almada müşteriye bildirim gönderilmez; reddedilen ödeme kaydı müşteri uygulamasında
        &quot;Ödeme doğrulanamadı&quot; gerekçesiyle görünür, onay yanlış müşteri gerekçesiyle geri alındıysa kayıt o
        müşterinin uygulamasından kalkar.
      </p>
      <p>
        Havale soruları açıkken sistemin, açıldıktan sonra yapılan her havale için yaptığı değerlendirme ile her kararın
        yayıncı tarafından mı yoksa hangi çalışanı tarafından, ne zaman ve hangi uygulamadan verildiği kaydedilir; bu
        kayıtlarda önerilen ya da seçilen müşteri, ilgili ödeme ve ödeme isteği, onaylanan tutar ve seçilen gerekçe de
        yer alır. Havale listelerinin kim tarafından ve ne zaman görüntülendiği de kaydedilir. Bu kayıtlar ad, IBAN,
        açıklama metni ve not içermez.
      </p>
      <p>
        Yayıncının çalışanları: ödemeler bölümüne erişimi olan bir çalışanın hangi havale için hangi kararı, ne zaman ve
        hangi uygulamadan verdiği ve hangi havale listelerini görüntülediği yukarıdaki kayıtlarda tutulur. Bu verilerin
        veri sorumlusu işveren olarak yayıncıdır; {BRAND} kayıtları yayıncı adına tutar ve doğruluk ölçümünde yalnızca
        sayı olarak kullanır. Amaç ödeme onaylarının hesabını tutmak, olası bir uyuşmazlıkta ispat ve güvenliktir;
        hukuki sebep KVKK m. 5/2-e ve m. 5/2-f'dir, açık rızaya dayanılmaz. Karar kayıtları 24 ay saklanır; havaleyle
        onaylanıp onaylı kalan bir ödemenin onay kayıtları ise ödeme onaylı kaldıkça tutulur. Havaleyi onaylayan çalışan
        ve onayın zamanı, oluşturulan ya da onaylanan ödeme kaydında da yer alır; ödeme kaydı yayıncının hesabı silinene
        kadar saklanır (Bölüm 5). Çalışanlar KVKK m. 11 kapsamındaki haklarını yayıncıya ya da bize iletebilir
        (Bölüm 6).
      </p>

      <h3>1.5. Sunucu ve yurt dışına aktarım</h3>
      <p>
        {BRAND} sunucusu, Hostinger International Ltd.'in (Kıbrıs) sağladığı ve Almanya'daki (Frankfurt) veri merkezinde
        çalışan bir sanal sunucuda barındırılır. Bu politikada sunucuda tutulduğu belirtilen bütün veriler (örneğin
        hesap ve lisans bilgileri, kayıt formu bilgileri, sipariş kayıtları ve banka hareketleri) bu nedenle yurt
        dışında saklanır. Ayrıca aşağıdaki hizmet sağlayıcılar aracılığıyla veriler yurt dışına aktarılır; parantez
        içinde sözleşme yapılan şirket ve ülkesi yazar:
      </p>
      <ul>
        <li>
          Cloudflare R2 (Cloudflare, Inc., ABD), bulut depolama: sunucu veritabanının şifrelenmiş gecelik yedekleri (30
          gün saklanır), masaüstü uygulamasının sunucuya yüklediği şifreli yedekler ve sunucuya yüklenen dosyalar
          (örneğin ürün ve yayın fotoğrafları, müşterilerin yüklediği dekontlar). Dosyalar Cloudflare'in Doğu Avrupa
          (EEUR) bölgesinde saklanır; Cloudflare'in veri işleme eki, verilerin ABD dahil Avrupa dışında da
          işlenebileceğini öngörür. Amaç verilerin yedeklenmesi ve dosyaların saklanmasıdır.
        </li>
        <li>
          Firebase Cloud Messaging (Google LLC, ABD), yayıncı paneli ve müşteri uygulaması bildirimleri: bildirimin
          gideceği cihazın bildirim anahtarı, bildirimin başlığı ve metni ile uygulamanın kullandığı kayıt kimlikleri.
          Google bu hizmeti küresel altyapısında çalıştırır; veriler belirli bir ülkeyle sınırlı değildir ve ABD dahil,
          Google'ın ya da alt veri işleyenlerinin tesisi bulunan ülkelerde işlenebilir. Amaç bildirimin cihaza
          ulaştırılmasıdır. Banka havalesi bildirimleri tutar, IBAN, açıklama metni ve müşteri adı içermez. Sipariş
          bildirimlerinde tutar, müşterinin parola sıfırlama talebiyle ilgili yayıncıya giden bildirimde müşterinin adı,
          yayın paylaşımı bildiriminde paylaşımın metni (ilk 140 karakteri), yayın başladı bildiriminde yayının başlığı
          yer alır; müşteriye giden bildirimlerin başlığında yayıncının adı bulunur.
        </li>
        <li>
          Brevo (Brevo SAS, Fransa), e-posta iletimi: yayıncılara giden hesap, parola ve lisans e-postalarının alıcı
          adresi ve içeriği. Brevo verileri Fransa ve Belçika'daki veri merkezlerinde barındırır; alt veri işleyenleri
          arasında ABD'de bulunan şirketler de vardır. Amaç e-postanın iletilmesidir.
        </li>
        <li>
          YouTube Data API (YouTube LLC, ABD): kayıt formunda yazılan YouTube kullanıcı adı, kanalın doğrulanması için
          YouTube'a sorulur; &quot;Google ile bağla&quot; akışı Bölüm 2.2'de anlatılır.
        </li>
      </ul>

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
        <li>Sadece kullanıcının kendi makinesinde işlenir</li>
        <li>{BRAND} sunucularına aktarılmaz</li>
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

      <h3>2.2. Kayıt formunda &quot;Google ile bağla&quot; (alıcının kendi kanalı)</h3>
      <p>
        Alıcı kayıt formunda (Bölüm 1.3) alıcı, YouTube kullanıcı adını elle yazmak
        yerine dilerse &quot;Google ile bağla&quot; butonunu kullanabilir. Bu akışta tek
        bir OAuth kapsamı istenir:
      </p>
      <ul>
        <li>
          <code>https://www.googleapis.com/auth/youtube.readonly</code> — Sunucu tarafında
          tek bir <code>channels.list(mine=true)</code> çağrısıyla yalnızca alıcının{' '}
          <strong>kendi</strong> kanalının adı, handle'ı (customUrl) ve kanal kimliği
          okunur. Abonelikler, oynatma listeleri, videolar, analitik veya başka hiçbir
          veri okunmaz; hiçbir şey yazılmaz, değiştirilmez veya silinmez.
        </li>
      </ul>
      <p>Bu akışta:</p>
      <ul>
        <li>
          OAuth erişim token'ı sunucuda bir kez kullanılır ve hemen atılır — erişim veya
          yenileme token'ı <strong>saklanmaz</strong>
        </li>
        <li>
          Alınan kanal adı, handle ve kanal kimliği yalnızca alıcının kendi kaydının bir
          parçası olarak saklanır ve yalnızca alıcının kayıt olduğu yayıncıya görünür
          (saklama süresi: Bölüm 5, &quot;Kayıt formu ile toplanan alıcı bilgileri&quot;)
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
        <li>Hiçbir veriyi başka bir adrese göndermez</li>
      </ul>

      <h2>4. Çerezler ve site analitiği</h2>
      <p>
        <strong>orderdeckapp.com</strong> web sitesi şu an üçüncü taraf analitik veya reklam
        çerezi kullanmıyor. Yalnızca Caddy reverse proxy'nin standart sunucu logları
        (IP adresi, istek yolu, kullanıcı ajanı) tutulur ve 30 gün içinde silinir.
      </p>

      <h2>5. Veri saklama süreleri</h2>
      <ul>
        <li>Hesap verileri (e-posta, lisans): hesap silinene kadar</li>
        <li>Kayıt formu ile toplanan alıcı bilgileri: ilgili yayıncı silene kadar</li>
        <li>Sipariş ve ödeme kayıtları (sunucudaki kopya): yayıncının hesabı silinene kadar</li>
        <li>
          Banka hesap hareketleri (Bölüm 1.4): bankanın gönderdiği kaydın kopyası 30 gün; bir müşteriye bağlanmayan
          havalenin (yanıt bekleyen soru dahil) açıklama metni ve eşleştirmenin gerekçe metni 30 gün; hareketin geri
          kalanı (tutar, tarih, işlem kodu ve tipi, banka referans numarası, maskeli IBAN ve IBAN özeti, bir müşteriye
          bağlanan havalenin açıklama ve gerekçe metni) ile eşleştirme sonucu (kapatma gerekçesi ve notu dahil) 180 gün.
          Süreler hareketin işlem tarihinden işler; {BRAND}'e geç ulaşan hareket alındıktan sonra en az 7 gün tutulur.
          Silme her gün otomatik yapılır
        </li>
        <li>
          Onaylanan havale için oluşturulan ödeme kaydı (onayı kimin ve ne zaman verdiği dahil) ve ödeme isteklerine
          işlenen tutar: yayıncının sipariş ve ödeme kayıtlarının parçasıdır; banka hareketi silinse de kalır ve
          yayıncının hesabı silinene kadar saklanır
        </li>
        <li>
          Öğrenilen IBAN–müşteri bağı (yalnızca IBAN özeti ve maskeli hâli): bu bağı doğrulayan son havalenin işlem
          tarihinden 12 ay; bağ daha önce kaldırılırsa (örneğin onay geri alınırsa), ilgili kişinin silme talebi
          uygulanırsa ya da yayıncının hesabı silinirse o anda silinir
        </li>
        <li>
          IBAN'ın karar durumu (yalnızca IBAN özetiyle; birden çok müşteriye bağlandığı, itiraz edildiği ve o IBAN'dan
          gelen son havalenin tarihi): son havalenin işlem tarihinden 12 ay; o IBAN'ın bir müşteriyle bağı daha uzun
          sürerse bağ silinene kadar
        </li>
        <li>
          Havale değerlendirmelerinin ve kararlarının (bunlara bağlı kargo kararları dahil) ve havale listelerinin
          görüntülenmesinin kaydı (işlemi kimin, ne zaman ve hangi uygulamadan yaptığı; önerilen ya da seçilen müşteri,
          ilgili ödeme ve ödeme isteği, onaylanan tutar ve seçilen gerekçe; kayıt ad, IBAN, açıklama metni ve not
          içermez): kaydedildiği günden 24 ay, hareket 180. günde silinse de. Havaleyle onaylanmış ve onaylı kalan bir
          ödemenin onayına ilişkin kayıtlar 24 aydan sonra da, ödeme onaylı kaldıkça tutulur; bu kayıtlardan müşteri
          bilgisi silinir, onayı kimin ve ne zaman verdiği kalır
        </li>
        <li>
          Yayıncının banka hesabı bilgileri (banka, para birimi, IBAN'ın maskeli hâli ve özeti): banka bağlantısı
          kaldırılana ya da yayıncının hesabı silinene kadar; bağlantı sona erdiğinde IBAN'ın maskeli hâli ve özeti,
          aşağıdaki banka verileriyle birlikte 30 gün sonra silinir
        </li>
        <li>
          Banka bağlantısı sona erdiğinde (lisans biter ya da bağlantı durdurulur): {BRAND}'teki banka verileri
          (hareketler, eşleştirme sonuçları, IBAN bağları ve IBAN durumu) 30 gün sonra silinir; lisansın bitmesiyle
          durdurulan bağlantıda lisans bu sürede yenilenirse silinmez. Karar kayıtları yukarıdaki 24 aylık süreyle
          silinir. Obifin'deki kopyanın silinmesi Obifin'den yazılı olarak istenir
        </li>
        <li>Sunucu veritabanının şifrelenmiş gecelik yedekleri: 30 gün (Bölüm 1.5)</li>
        <li>Sunucu erişim logları: 30 gün</li>
        <li>Güvenlik kayıtları: 90 gün</li>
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
        kapsamındaki haklarınızı kullanabilirsiniz; örneğin kişisel verilerinizin işlenip işlenmediğini öğrenebilir,
        bunlar hakkında bilgi isteyebilir, düzeltilmelerini ya da silinmelerini (hesabın tamamen kapatılması dahil)
        isteyebilirsiniz.
      </p>
      <p>
        Başvurunuzu yazılı olarak Gazi Mah. Yeşilırmak Cad. No:172/A Kepez/ANTALYA adresine, emarglobal@hs01.kep.tr
        kayıtlı elektronik posta (KEP) adresimize, güvenli elektronik imza veya mobil imza ile ya da bize daha önce
        bildirdiğiniz ve sistemimizde kayıtlı e-posta adresinizden{' '}
        <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a> adresine iletebilirsiniz. Başvurunuzu en geç 30 gün
        içinde sonuçlandırır, cevabı yazılı olarak ya da e-postayla veririz.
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
