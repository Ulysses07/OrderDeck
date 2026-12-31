import { Check } from 'lucide-react';
import { ROUTE_MAP, type Locale } from '@/lib/i18n';
import { tr } from '@/messages/tr';
import { en } from '@/messages/en';
import Link from 'next/link';

/**
 * Tek kart: süreli lisans. Süre, cihaz sayısı ve fiyat satın alırken bildirilir
 * (kullanım koşulları m.2), bu yüzden kart fiyat göstermez. Her kullanıcı tüm
 * platformları (IG, TikTok, FB, YouTube) tek lisansla kullanır.
 */
export function PricingTable({ locale }: { locale: Locale }) {
  const m = locale === 'tr' ? tr : en;
  const path = (k: keyof typeof ROUTE_MAP) => ROUTE_MAP[k][locale];
  const plan = m.pricing.plan;

  return (
    <section className="mx-auto max-w-3xl px-5 py-16">
      <div className="text-center">
        <h2 className="text-3xl font-bold tracking-tight md:text-4xl">{m.pricing.title}</h2>
        <p className="mt-3 text-base text-[var(--color-text-dim)]">{m.pricing.subtitle}</p>
      </div>

      <div className="mt-12">
        <div
          className="relative overflow-hidden rounded-2xl border border-[var(--color-accent)] bg-[var(--color-surface)] p-6 md:p-10"
          style={{
            backgroundImage:
              'radial-gradient(80% 60% at 50% 0%, rgba(32,197,247,0.10) 0%, transparent 65%)',
          }}
        >
          <div className="text-center">
            <span className="inline-block rounded-full border border-[var(--color-border-strong)] bg-[var(--color-bg)] px-3 py-1 text-xs font-medium uppercase tracking-wider text-[var(--color-accent-hot)]">
              {plan.badge}
            </span>
            <h3 className="mt-4 text-2xl font-bold">{plan.name}</h3>
            <p className="mt-2 text-sm text-[var(--color-text-mute)]">{plan.tagline}</p>
            <p className="mt-2 text-xs text-[var(--color-text-mute)]">{plan.priceSubnote}</p>
          </div>

          <ul className="mt-8 grid gap-3 text-sm text-[var(--color-text-dim)] sm:grid-cols-2">
            {plan.features.map((f) => (
              <li key={f} className="flex items-start gap-2">
                <Check
                  size={16}
                  className="mt-0.5 shrink-0 text-[var(--color-accent-hot)]"
                  aria-hidden
                />
                <span>{f}</span>
              </li>
            ))}
          </ul>

          <Link
            href={path('contact')}
            className="mt-8 block rounded-lg bg-[var(--color-accent)] py-3 text-center text-sm font-semibold text-white hover:bg-[var(--color-accent-hot)] transition-colors"
          >
            {m.pricing.cta}
          </Link>
        </div>
      </div>

      <p className="mt-8 text-center text-xs text-[var(--color-text-mute)]">{m.pricing.note}</p>
    </section>
  );
}
