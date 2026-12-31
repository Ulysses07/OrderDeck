import type { Metadata } from 'next';
import { LegalLayout } from '@/components/LegalLayout';
import { CONTACT_EMAIL, LEGAL_NAME, BRAND } from '@/lib/i18n';

export const metadata: Metadata = {
  title: 'Veri Silme Talimatları',
  description: `${BRAND} ve Facebook Login ile toplanan verilerin nasıl sildirileceği.`,
};

const EFFECTIVE_DATE = '2027-01-01';

export default function DataDeletionTr() {
  return (
    <LegalLayout
      locale="tr"
      routeKey="dataDeletion"
      title="Veri Silme Talimatları"
      effectiveDate={EFFECTIVE_DATE}
    >
      <p>
        Bu sayfa, <strong>{BRAND}</strong> aracılığıyla (Facebook Login ve bağlı
        platformlar dahil) toplanan verilerin nasıl sildirileceğini açıklar.
        Veri sorumlusu: {LEGAL_NAME}. İletişim:{' '}
        <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a>
      </p>
      <p>
        Yayıncıların müşteri, sipariş ve kayıt formu kayıtlarında veri sorumlusu ilgili yayıncıdır; {BRAND} bu kayıtları
        yayıncı adına tutar (<a href="/gizlilik-politikasi/">Gizlilik Politikası</a>, Bölüm 1.3 ve 1.6). Havale
        eşleştirmesinin doğruluk ölçümünde (Gizlilik Politikası, Bölüm 1.3 ve 1.4) ise veri sorumlusu {BRAND}'tir; bu
        amaca ilişkin başvuruları doğrudan biz sonuçlandırırız. Başvuruları, bize ulaştığı günden başlayarak en geç 30
        gün içinde sonuçlandırır, sonucu yazılı olarak ya da e-postayla bildiririz.
      </p>

      <h2>1. Facebook üzerinden toplanan veriler</h2>
      <p>
        {BRAND}, yayıncının kendi Facebook Sayfasına ait canlı yayınında:
      </p>
      <ul>
        <li>Canlı yayın <strong>yorum metinlerini</strong> (sipariş almak için) okur,</li>
        <li>
          Yorumu yazan kullanıcının Facebook tarafından sağlanan <strong>adını, sayfa-kapsamlı kimliğini
          (PSID)</strong> ve profil resminin adresini alır,
        </li>
        <li>Facebook Login ile verilen <strong>Sayfa erişim jetonunu</strong> (yayıncının
          makinesinde şifreli olarak) saklar.</li>
      </ul>
      <p>
        Canlı chat akışının kendisi geçicidir ve uygulama kapatıldığında silinir. Ancak yorumdan
        oluşturulan <strong>müşteri kaydı ve sipariş/etiket</strong> bilgileri, yayıncının işini yürütebilmesi için
        yayıncının bilgisayarında ve {BRAND} sunucusundaki kopyada saklanır. Profil resminin adresi yayıncının
        bilgisayarındaki müşteri kaydına yazılır (Gizlilik Politikası, Bölüm 1.2).
      </p>

      <h2>2. Yayıncıysanız (OrderDeck kullanıcısı)</h2>
      <ul>
        <li>
          Uygulamadaki <strong>Müşteri Detayı</strong> ekranından siparişleri <strong>iptal edebilir</strong> ve müşteri
          notlarını düzenleyebilirsiniz. Uygulamada bir müşteri kaydını kalıcı olarak silme yolu yoktur.
        </li>
        <li>
          Ayarlar → Facebook üzerinden <strong>“Bağlantıyı Kaldır”</strong> ile Sayfa erişim jetonunu ve OAuth
          verilerini kaldırabilirsiniz.
        </li>
        <li>
          Hesabınızın ve ilişkili verilerin silinmesi için kayıtlı e-posta
          adresinizden <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a> adresine yazın. Talebinizi <strong>en geç
          30 gün içinde</strong> sonuçlandırırız; süre talebin bize ulaştığı günden işler. Neyin silinip neyin kaldığı
          Bölüm 3'te yazar.
        </li>
        <li>
          Bir müşterinizin silme talebini de bize iletebilirsiniz; talebi sizinle birlikte en geç 30 gün içinde
          sonuçlandırırız.
        </li>
      </ul>

      <h2>3. Yayıncı hesabı silindiğinde</h2>
      <p>Silinenler:</p>
      <ul>
        <li>Sunucudaki lisans, müşteri, sipariş, ödeme, katalog, banka, kayıt formu ve WhatsApp kayıtlarınız.</li>
        <li>Sunucuya yüklediğiniz masaüstü yedekleri.</li>
        <li>
          Cloudflare R2'deki dosyalarınız: ürün fotoğrafları, yayın paylaşımlarının dosyaları, müşterilerinizin
          yüklediği dekontlar ve WhatsApp hattı bağladıysanız sohbetlerdeki dosyalar.
        </li>
        <li>Hesabınızın oturum anahtarları, e-posta gönderim ve bildirim kayıtları ile veri sorumlusu bilgileriniz.</li>
        <li>Hesap kaydınızdaki e-posta adresi, ad ve parola.</li>
      </ul>
      <p>
        Banka bağlantısı varsa önce bağlantı kaldırılır ve banka verileri silinir. Obifin'deki kopyanın silinmesi
        Obifin'den yazılı olarak istenir.
      </p>
      <p>Kalanlar ve nedenleri:</p>
      <ul>
        <li>
          Lisans bedeline ilişkin fatura ve ödeme kayıtları, vergi ve ticaret mevzuatının öngördüğü süre boyunca
          muhasebe kayıtlarında saklanır. Bu süreler Vergi Usul Kanunu m. 253'e göre 5 yıl, Türk Ticaret Kanunu m. 82'ye
          göre 10 yıldır. Hesap silinse de bu kayıtlar silinmez.
        </li>
        <li>
          Sunucu veritabanının şifrelenmiş gecelik yedekleri 30 gün saklanır; silinen kayıtlar bu yedeklerde, yedeğin
          süresi dolana kadar kalır. Masaüstü yedeklerinin Cloudflare R2'deki kopyası sonraki gecelik eşitlemede
          silinir. Sunucudaki yedek sayısı R2'dekinin yarısının altına düştüğünde eşitleme güvenlik için durur; bu
          durumda R2'deki silme yöneticinin elle onayıyla tamamlanır.
        </li>
        <li>
          Müşterilerinizin SMS izin kayıtları (İYS): güncel izin kaydı, izin kayıtlarınızdaki en son değişiklikten 30
          gün sonra silinir; bu, hesabın silinmesinden hemen sonra da olabilir. İzin ve ret işlemlerinin ispat kayıtları
          (telefon numarası, zaman, IP adresi ve tarayıcı bilgisi) 3 yıl sonra silinir. Yayıncısı belirlenemeyen eski
          izin ve ispat kayıtları kendiliğinden silinmez.
        </li>
        <li>
          Müşterilerinizin dekont gönderim kayıtları silinmez; dolandırıcılığa karşı denetim izi olarak kalır. Kalan
          bilgiler: gönderim zamanı ve sonucu, şüphe işaretleri, dekont okumasının güven düzeyi ile kişinin uygulama
          hesabına, lisansınıza ve ödemeye bağı. Dekonttan okunan metin gönderimden 30 gün, IP adresi ve tarayıcı
          bilgisi 90 gün sonra silinir.
        </li>
        <li>
          Lisanslarınızdaki banka hareketleriyle ilgili başvuruların kaydı (türü, tarihleri, doğrulama yöntemi ve
          sonucu), başvurunun karşılandığının belgesi olarak kalır; açık başvurular hesap silinirken kapatılır.
          Başvurudaki IBAN özeti kapanışta, kısaltılmış IBAN kapanıştan 30 gün sonra silinir. Bu kayıtta başvuranın adı
          tutulmaz.
        </li>
        <li>
          Hesabınızın denetim kayıtları kayıt tarihinden 24 ay sonra silinir. Bunlar giriş, oturum yenileme ve çıkış
          olayları, lisans ve yönetim işlemleri, veri dışa aktarma, çalışan ekleme ve silme ile hesabın silinmesinin
          kayıtlarıdır. Kayıtlarda e-posta adresiniz ile eklediğiniz ya da sildiğiniz çalışanların adı ve e-postası
          bulunur; IP adresi 90 gün sonra silinir. Silmenin yapıldığını gösteren, kişisel veri içermeyen imha kaydı da
          saklanır.
        </li>
        <li>
          Bilgisayarlarınızdaki uygulama verileri hesabın silinmesiyle silinmez; bu veriler sizin bilgisayarınızda,
          sizin denetiminizdedir.
        </li>
      </ul>

      <h2>4. Müşteri uygulaması kullanıcısıysanız</h2>
      <p>
        Müşteri uygulamasındaki hesap silme talebiyle verilerinizin silinmesini isteyebilirsiniz. Talebiniz en geç 30
        gün içinde sonuçlandırılır.
      </p>
      <p>Talep uygulandığında silinenler:</p>
      <ul>
        <li>
          Uygulama hesabınızdaki ad, telefon, e-posta, adres ve T.C. kimlik numarası; oturumlarınız, bildirim
          kayıtlarınız ve destek talepleriniz.
        </li>
        <li>
          Hesabınıza bağlı yayıncı kayıtlarındaki ad soyad, görünen ad, telefon, e-posta, adres, T.C. kimlik numarası,
          fatura bilgileri ve izinler. Silme kararı yayıncının bilgisayarlarına da iletilir.
        </li>
        <li>Siparişlerdeki görünen adınız ve yorum metni.</li>
        <li>Ödeme kayıtlarındaki ödeyen adı, dekonttan okunan ödeme alıcısı bilgileri ve dekont dosyalarınız.</li>
        <li>Dekont gönderim kayıtlarındaki okunan metin, IP adresi ve tarayıcı bilgisi.</li>
        <li>
          Size bağlanmış havalelerin açıklama metni (açıklamada geçen gönderen adı dahil), bankanın gönderdiği kaydın
          kopyası ve IBAN bağları.
        </li>
      </ul>
      <p>Kalanlar ve nedenleri:</p>
      <ul>
        <li>Kullanıcı adınız ile ürün kodu, fiyat, tutar, tarih ve banka referansı mali kayıt olarak kalır.</li>
        <li>Dekontlarınızın tek yönlü özeti, aynı dekontun yeniden yüklenmesini önlemek için kalır.</li>
        <li>
          Dekont gönderim kayıtlarınız dolandırıcılığa karşı denetim izi olarak kalır: gönderim zamanı ve sonucu, şüphe
          işaretleri, dekont okumasının güven düzeyi ile uygulama hesabınıza, yayıncının lisansına ve ödemeye bağı.
        </li>
        <li>
          Size bağlanmış havalelerin tutarı, tarihi, IBAN'ın maskeli hâli ve özeti, yayıncının banka hareketi kaydı
          olarak kalır ve işlem tarihinden 180 gün sonra silinir.
        </li>
        <li>
          Yayıncının notları (yayıncının kendi iş kaydı) ve kara liste bilgisi (dolandırıcılığa karşı koruma) silinmez.
        </li>
        <li>
          Kayıtlarınızı birbirine bağlayan grup bilgisi ve alıcı ödemeli gönderim işareti silinmez; bunlar ad, iletişim
          ya da adres bilgisi içermez.
        </li>
        <li>
          SMS izin kayıtları (İYS) silinmez. Talep, bağlı olduğunuz her yayıncı için SMS izninizi geri çeker ve bunu
          telefon numaranız, zaman, IP adresi ve tarayıcı bilgisiyle kaydeder. Güncel izin kaydı, yayıncının SMS hesabı
          kapatıldıktan ya da hesabı silindikten (ayrılış) 30 gün sonra silinir; hesap silindiyse daha erken de
          silinebilir. İspat kayıtları ayrılıştan 3 yıl sonra silinir. Yayıncısı belirlenemeyen eski izin ve ispat
          kayıtları kendiliğinden silinmez.
        </li>
        <li>
          Kayıt formuyla gönderdiğiniz bilgilerin sunucudaki kaydı bu talep ile silinmez; yayıncının hesabı silinene
          kadar kalır.
        </li>
        <li>
          Yayıncının WhatsApp hattıyla yazıştıysanız mesajlarınız bu talep ile silinmez; yayıncının hesabı silinene
          kadar kalır.
        </li>
        <li>Silinen bilgiler, daha önce alınmış yedeklerde o yedek silinene kadar kalır.</li>
        <li>
          Talebin kaydı, talebin karşılandığının belgesi olarak saklanır; talepteki telefon numarası talep işlendikten
          30 gün sonra silinir.
        </li>
      </ul>

      <h2>5. Uygulama hesabınız yoksa (izleyici, yorumcu ya da kayıt formunu dolduran alıcı)</h2>
      <p>
        Bir yayıncının canlı yayınına yorum yaptıysanız, çekilişine katıldıysanız ya da kayıt formunu doldurduysanız
        kayıtlarınızın veri sorumlusu o yayıncıdır.
      </p>
      <ul>
        <li>Başvurunuzu doğrudan <strong>yayıncıya (Sayfa sahibine)</strong> iletebilirsiniz.</li>
        <li>
          Başvurunuzu bize de gönderebilirsiniz: <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a> adresine
          platformu ve kullanıcı adınızı (Facebook'ta adınızı ve varsa yorum ayrıntısını) yazın. Başvurunuzu ilgili
          yayıncıya iletir ve yayıncıyla birlikte sonuçlandırırız.
        </li>
        <li>
          Kayıtlı e-posta adresiniz yoksa başvurunuzu yazılı olarak posta adresimize, KEP adresimize ya da güvenli
          elektronik imza veya mobil imzayla da gönderebilirsiniz. Bütün başvuru
          yolları <a href="/gizlilik-politikasi/">Gizlilik Politikası</a> Bölüm 6'da yazar.
        </li>
        <li>
          Banka hareketlerindeki bilgileriniz için (Gizlilik Politikası Bölüm 1.4) başvurunuza IBAN'ınızı ekleyin.
          Kimliğiniz ve IBAN'ın size ait olduğu doğrulanınca {BRAND}'teki havalelerinizin açıklama metni (açıklamada
          geçen gönderen adı dahil), bankanın gönderdiği kaydın kopyası ve IBAN bağları silinir. Tutar, tarih ile
          IBAN'ın maskeli hâli ve özeti kalır; bunlar işlem tarihinden 180 gün sonra silinir. Bu başvuruyu da yayıncıyla
          birlikte sonuçlandırırız.
        </li>
        <li>
          Kayıt formunda SMS izni verdiyseniz SMS izin kayıtları (İYS) bu yolla silinmez. Güncel izin kaydı, yayıncının
          SMS hesabı kapatıldıktan ya da hesabı silindikten (ayrılış) 30 gün sonra silinir; hesap silindiyse daha erken
          de silinebilir. İspat kayıtları (telefon, zaman, IP adresi ve tarayıcı bilgisi) ayrılıştan 3 yıl sonra
          silinir. Yayıncısı belirlenemeyen eski izin ve ispat kayıtları kendiliğinden silinmez.
        </li>
        <li>
          Havaleye bağlı dekont kayıtlarındaki bilgiler ve onaylı ödeme kayıtları bu yolla silinmez; gerekçesini size
          yazılı olarak bildiririz. Obifin'deki kopyanın silinmesi Obifin'den yazılı olarak istenir; bankanın kendi
          kayıtları bankanın sorumluluğundadır.
        </li>
      </ul>
      <p>Başvurunuzu en geç 30 gün içinde sonuçlandırır, sonucu size bildiririz.</p>

      <h2>6. Facebook Login verisi</h2>
      <p>
        Facebook hesabınızla verdiğiniz izinleri istediğiniz zaman{' '}
        <a href="https://www.facebook.com/settings?tab=business_tools" target="_blank" rel="noopener noreferrer">
          Facebook → Ayarlar → İş Araçları</a>{' '}
        bölümünden kaldırabilirsiniz. İzin kaldırıldığında {BRAND} artık verinize
        erişemez; makinede saklanan jeton da geçersiz olur.
      </p>
    </LegalLayout>
  );
}
