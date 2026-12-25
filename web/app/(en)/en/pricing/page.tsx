import type { Metadata } from 'next';
import { Nav } from '@/components/Nav';
import { Footer } from '@/components/Footer';
import { PricingTable } from '@/components/PricingTable';
import { CtaBanner } from '@/components/CtaBanner';

export const metadata: Metadata = {
  title: 'Pricing',
  description: 'OrderDeck — term license; updates included for the license term. 14-day free trial.',
};

export default function PricingEn() {
  return (
    <>
      <Nav locale="en" routeKey="pricing" />
      <main>
        <PricingTable locale="en" />
        <CtaBanner locale="en" />
      </main>
      <Footer locale="en" />
    </>
  );
}
