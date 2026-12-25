import type { Metadata } from 'next';
import { LegalLayout } from '@/components/LegalLayout';
import { CONTACT_EMAIL, LEGAL_NAME, BRAND } from '@/lib/i18n';

export const metadata: Metadata = {
  title: 'Kullanım Koşulları',
  description: `${BRAND} hizmet koşulları, lisans ve sorumluluk şartları.`,
};

const EFFECTIVE_DATE = '2026-12-25';

export default function TermsTr() {
  return (
    <LegalLayout
      locale="tr"
      routeKey="terms"
      title="Kullanım Koşulları"
      effectiveDate={EFFECTIVE_DATE}
    >
      <p>
        Bu koşullar, <strong>{BRAND}</strong> Windows masaüstü uygulamasını ve{' '}
        <strong>orderdeckapp.com</strong> web sitesini kullanırken sizinle{' '}
        <strong>{LEGAL_NAME}</strong> arasındaki sözleşmeyi düzenler. Hizmeti kullanmak,
        bu koşulları kabul ettiğiniz anlamına gelir.
      </p>

      <h2>1. Hizmetin tanımı</h2>
      <p>
        {BRAND}, Türkiye merkezli mezat yayıncıları için tasarlanmış bir Windows masaüstü
        uygulamasıdır. Sağladığı temel özellikler:
      </p>
      <ul>
        <li>Çoklu platform canlı yayın chat'lerinin tek panelde toplanması</li>
        <li>Anlık etiket yazıcı çıktısı</li>
        <li>Çekiliş yönetimi (anahtar kelime + çark çevirme)</li>
        <li>Spam ve trol filtresi</li>
        <li>YouTube canlı yayın moderasyon entegrasyonu</li>
      </ul>

      <h2>2. Lisans modeli</h2>
      <ul>
        <li>
          {BRAND} lisansı <strong>süreli</strong> bir kullanım hakkıdır ve satın alan kişinin ya da
          işletmenin {BRAND} hesabına tanımlanır. Lisansın süresi, kaç cihazda etkinleştirilebileceği
          ve bedeli satın alırken bildirilir.
        </li>
        <li>
          Uygulamayı ilk açtığınızda 14 günlük ücretsiz deneme başlar; ödeme bilgisi istenmez. Deneme
          bilgisayara bağlıdır; uygulamayı silip yeniden kurmak süreyi baştan başlatmaz. Denemede
          uygulamanın bilgisayarınızda çalışan özelliklerini deneyebilirsiniz. Bu sürede canlı yayın
          sohbeti hiçbir platformdan alınmaz; yayıncı paneli ve kayıt formu gibi lisansa bağlı çevrimiçi
          hizmetler de kullanılamaz.
        </li>
        <li>
          Deneme ya da lisans süresi bitince uygulama açılmaya devam eder ve kayıtlarınızı
          görebilirsiniz; yayın başlatma, etiket basma ve çekiliş gibi işlemler ise kapanır. Lisans
          süresi bitince lisansa bağlı çevrimiçi hizmetler de durur.
        </li>
        <li>
          Uygulama lisansı düzenli olarak internet üzerinden doğrular; doğrulama yapılamazsa bu kısıtlı
          kullanıma geçebilir.
        </li>
        <li>
          Sürenin bitmesi bilgisayarınızdaki kayıtları silmez. Sunucudaki bazı veriler, örneğin banka
          bağlantısının verileri, lisans bittikten sonra{' '}
          <a href="/gizlilik-politikasi/">Gizlilik Politikası</a> sayfasında yazan sürelerle silinir.
          Lisansı yenilediğinizde kısıtlama kalkar ve aynı cihazda kayıtlarınızla devam edersiniz.
        </li>
        <li>
          Etkinleştirme sayısı dolduysa, lisansı yeni bir cihazda kullanmak için eski cihazın
          etkinleştirmesinin kaldırılması gerekir. Bunun için{' '}
          <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a> adresine yazın; kaldırmayı {BRAND}{' '}
          yöneticisi yapar. Bir bilgisayardaki her Windows kullanıcı hesabı ayrı bir cihazdır;
          Windows'u yeniden kurmak da yeni bir cihaz sayılır.
        </li>
        <li>
          Lisans süresince çıkan güncellemeler lisansa dahildir ve uygulamanın içinden kurulur. Bazı
          çevrimiçi özellikler eski sürümlerde çalışmayabilir; bu durumda uygulama güncellemenizi ister.
        </li>
        <li>İade politikası: ilk ödeme tarihinden itibaren 14 gün içinde tam iade.</li>
      </ul>

      <h2>3. Kabul edilebilir kullanım</h2>
      <p>{BRAND} kullanırken aşağıdaki davranışlardan kaçınmayı kabul edersiniz:</p>
      <ul>
        <li>Mezat dolandırıcılığı, sahte teklif veya yanıltıcı satış pratikleri</li>
        <li>
          Satılan ürünlerin yasal mevzuata aykırı olması (taklit, telif ihlali, yasaklı
          maddeler vb.)
        </li>
        <li>Yayın platformlarının (Instagram, TikTok, Facebook, YouTube) hizmet koşullarını ihlal etmek</li>
        <li>{BRAND} altyapısını tersine mühendislik yapmak, lisans kontrolünü atlatmaya çalışmak</li>
        <li>Otomatik yöntemlerle aşırı API trafiği yaratıp hizmeti aksatmak</li>
        <li>Başka kullanıcıların hesap bilgilerine yetkisiz erişim girişimi</li>
      </ul>
      <p>
        Bu maddelere ihlalde, hesap önceden bildirim yapılmadan askıya alınabilir veya
        sonlandırılabilir.
      </p>

      <h2>4. Fikri mülkiyet</h2>
      <p>
        {BRAND} markası, logosu, tasarımı, kaynak kodu ve dokümantasyonu üzerindeki fikri
        mülkiyet hakları saklıdır. Lisans size yalnızca, lisans kapsamında uygulamayı
        kullanma hakkı verir.
      </p>

      <h2>5. Üçüncü taraf hizmetler</h2>
      <p>
        Uygulama, çalışmak için bağımsız üçüncü taraf hizmetlere bağlanır: YouTube Data
        API (Google), Instagram ve Facebook için Graph API (Meta) ve tarayıcı eklentisi
        aracılığıyla TikTok ortamı. Bu hizmetlerin kendi koşulları ve gizlilik politikaları geçerlidir.{' '}
        {BRAND}, bu hizmetlerin kesintisiz çalışacağını garanti etmez.
      </p>
      <p>
        {BRAND} YouTube Data API Hizmetleri&apos;ni kullanır. {BRAND}&apos;i kullanarak
        <strong> YouTube Hizmet Şartları&apos;na</strong>{' '}
        (<a href="https://www.youtube.com/t/terms" target="_blank" rel="noopener noreferrer">
          https://www.youtube.com/t/terms
        </a>) bağlı olmayı kabul etmiş olursunuz.
      </p>

      <h2>6. Garanti reddi</h2>
      <p>
        {BRAND} "olduğu gibi" sunulur. Kesintisiz, hatasız veya belirli bir amaca uygun
        çalışacağı yönünde herhangi bir garanti verilmez. Donanım uyumluluğu, yazıcı
        sürücüleri, internet bağlantısı ve üçüncü taraf platform değişiklikleri sizin
        sorumluluğunuzdadır.
      </p>

      <h2>7. Sorumluluğun sınırlandırılması</h2>
      <p>
        Yasaların izin verdiği azami ölçüde, {LEGAL_NAME}'nin bu hizmetten kaynaklanan her
        türlü dolaylı, arızi, özel veya cezai zarardan (kâr kaybı, veri kaybı, iş kesintisi
        dahil) sorumlu olmayacağı kabul edilir. Doğrudan zararlar için toplam sorumluluk,
        son 12 ay içinde tarafınızdan {LEGAL_NAME}'ne ödenen toplam tutarı aşamaz.
      </p>

      <h2>8. Hesap askıya alma ve fesih</h2>
      <ul>
        <li>Bu koşulları ihlal etmeniz durumunda hesabınız askıya alınabilir veya sonlandırılabilir.</li>
        <li>
          Hesabınızın silinmesini kayıtlı e-posta adresinizden{' '}
          <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a> adresine yazarak isteyebilirsiniz.
          Silmeyi {BRAND} yöneticisi yapar; neyin silinip neyin kaldığı{' '}
          <a href="/veri-silme/">Veri Silme</a> sayfasında yazar.
        </li>
        <li>Hesap silindiğinde lisans hakkınız sona erer; iadeler madde 2'deki politikaya göre değerlendirilir.</li>
      </ul>

      <h2>9. Koşullarda değişiklik</h2>
      <p>
        Bu koşullar zaman zaman güncellenebilir. Önemli değişikliklerde kayıtlı kullanıcılara
        en az 30 gün önceden e-posta ile bilgi verilir. Değişiklik sonrası hizmeti kullanmaya
        devam etmek, yeni koşulları kabul etmek anlamına gelir.
      </p>

      <h2>10. Uygulanacak hukuk ve yetki</h2>
      <p>
        Bu sözleşme Türkiye Cumhuriyeti hukukuna tabidir. Doğacak uyuşmazlıklarda Türkiye
        Cumhuriyeti mahkemeleri ve icra daireleri yetkilidir.
      </p>

      <h2>11. İletişim</h2>
      <p>
        Sorularınız için: <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a>
      </p>
    </LegalLayout>
  );
}
