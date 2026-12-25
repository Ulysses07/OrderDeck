import type { Metadata } from 'next';
import { LegalLayout } from '@/components/LegalLayout';
import { CONTACT_EMAIL, LEGAL_NAME, BRAND } from '@/lib/i18n';

export const metadata: Metadata = {
  title: 'Terms of Service',
  description: `${BRAND} terms of service, license and liability terms.`,
};

const EFFECTIVE_DATE = '2026-12-25';

export default function TermsEn() {
  return (
    <LegalLayout
      locale="en"
      routeKey="terms"
      title="Terms of Service"
      effectiveDate={EFFECTIVE_DATE}
    >
      <p>
        These Terms govern the agreement between you and <strong>{LEGAL_NAME}</strong>{' '}
        when you use the <strong>{BRAND}</strong> Windows desktop application or the{' '}
        <strong>orderdeckapp.com</strong> website. By using the service, you accept
        these Terms.
      </p>

      <h2>1. Service description</h2>
      <p>
        {BRAND} is a Windows desktop application designed for live auction streamers,
        primarily in Türkiye. Its core capabilities are:
      </p>
      <ul>
        <li>Multi-platform live-stream chat aggregation in a single panel</li>
        <li>Real-time thermal label printing</li>
        <li>Giveaway management (keyword + spinning wheel)</li>
        <li>Spam and troll filter</li>
        <li>YouTube live moderation integration</li>
      </ul>

      <h2>2. License model</h2>
      <ul>
        <li>
          An {BRAND} license is a <strong>time-limited</strong> right to use the application and is
          assigned to the {BRAND} account of the person or business that buys it. The license term, the
          number of devices it can be activated on and the price are stated at purchase.
        </li>
        <li>
          A 14-day free trial starts the first time you open the application; no payment information
          is required. The trial is tied to the computer: uninstalling and reinstalling the application
          does not restart it. During the trial you can try the features that run on your computer.
          Live-stream chat is not received from any platform during this period; online services
          tied to a license, such as the broadcaster panel and the registration form, are not
          available either.
        </li>
        <li>
          When the trial or the license term ends, the application still opens and you can still view
          your records. Actions such as starting a stream, printing labels and running giveaways are
          disabled. When the license term ends, the online services tied to the license also stop.
        </li>
        <li>
          The application regularly verifies the license over the internet; if the license cannot be
          verified, the application may switch to this restricted mode.
        </li>
        <li>
          The end of the term does not delete the records on your computer. Some data on the server,
          such as the data of the bank connection, is deleted after the license ends, according to the
          periods stated in the <a href="/en/privacy-policy/">Privacy Policy</a>. When you renew the
          license, the restrictions are lifted and you continue on the same device with your records.
        </li>
        <li>
          If all activations are in use, the activation on an old device must be removed before the
          license can be used on a new one. To have it removed, write to{' '}
          <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a>; an {BRAND} administrator removes it.
          Each Windows user account on a computer counts as a separate device, and so does a
          reinstall of Windows.
        </li>
        <li>
          Updates released during the license term are included in the license and are installed from
          within the application. Some online features may not work in older versions; in that case
          the application asks you to update.
        </li>
        <li>Refund policy: full refund within 14 days of the original purchase.</li>
      </ul>

      <h2>3. Acceptable use</h2>
      <p>While using {BRAND} you agree to refrain from:</p>
      <ul>
        <li>Auction fraud, fake bids or otherwise misleading sales practices</li>
        <li>
          Selling goods that violate applicable law (counterfeit, copyright-infringing,
          prohibited substances, etc.)
        </li>
        <li>
          Violating the terms of service of the streaming platforms (Instagram, TikTok,
          Facebook, YouTube)
        </li>
        <li>Reverse-engineering {BRAND} or attempting to bypass license enforcement</li>
        <li>Generating excessive automated API traffic that disrupts the service</li>
        <li>Attempting unauthorised access to other users' accounts or data</li>
      </ul>
      <p>
        Violations of this section may result in account suspension or termination
        without prior notice.
      </p>

      <h2>4. Intellectual property</h2>
      <p>
        All intellectual property rights in the {BRAND} brand, logo, design, source code
        and documentation are reserved. Your license only grants you the right to use the
        application within the scope of your license.
      </p>

      <h2>5. Third-party services</h2>
      <p>
        The application connects to third-party services to function: the YouTube Data
        API (Google), the Graph API (Meta) for Instagram and Facebook, and the TikTok
        environment via a browser extension. Each of these services has its own terms and privacy policies, which
        apply to your use of them. {BRAND} makes no guarantee of uninterrupted
        availability of those third-party services.
      </p>
      <p>
        {BRAND} uses YouTube API Services. By using {BRAND}, you agree to be bound by the{' '}
        <strong>YouTube Terms of Service</strong>{' '}
        (<a href="https://www.youtube.com/t/terms" target="_blank" rel="noopener noreferrer">
          https://www.youtube.com/t/terms
        </a>).
      </p>

      <h2>6. Warranty disclaimer</h2>
      <p>
        {BRAND} is provided "as is". No warranty is given that the service will be
        uninterrupted, error-free, or fit for any particular purpose. Hardware
        compatibility, printer drivers, internet connectivity and upstream platform
        changes are your responsibility.
      </p>

      <h2>7. Limitation of liability</h2>
      <p>
        To the maximum extent permitted by law, {LEGAL_NAME} is not liable for any
        indirect, incidental, special or punitive damages (including loss of profit,
        data or business interruption) arising out of or in connection with the
        service. Total aggregate liability for direct damages is limited to the amount
        of fees paid by you to {LEGAL_NAME} in the preceding 12 months.
      </p>

      <h2>8. Suspension and termination</h2>
      <ul>
        <li>Your account may be suspended or terminated if you breach these Terms.</li>
        <li>
          You may ask for your account to be deleted by writing to{' '}
          <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a> from your registered email address. An{' '}
          {BRAND} administrator carries out the deletion; what is deleted and what remains is described on the{' '}
          <a href="/en/data-deletion/">Data Deletion</a> page.
        </li>
        <li>
          Upon account deletion your license rights end; refunds, if any, are evaluated
          per Section 2.
        </li>
      </ul>

      <h2>9. Changes to these Terms</h2>
      <p>
        These Terms may be updated from time to time. For material changes, registered
        users are notified by email at least 30 days in advance. Continued use of the
        service after the change takes effect constitutes acceptance of the new Terms.
      </p>

      <h2>10. Governing law and jurisdiction</h2>
      <p>
        This agreement is governed by the laws of the Republic of Türkiye. Disputes
        shall be settled in the competent courts and enforcement offices of the
        Republic of Türkiye.
      </p>

      <h2>11. Contact</h2>
      <p>
        For questions: <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a>
      </p>
    </LegalLayout>
  );
}
