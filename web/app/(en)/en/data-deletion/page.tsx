import type { Metadata } from 'next';
import { LegalLayout } from '@/components/LegalLayout';
import { CONTACT_EMAIL, LEGAL_NAME, BRAND } from '@/lib/i18n';

export const metadata: Metadata = {
  title: 'Data Deletion Instructions',
  description: `How to delete data collected by ${BRAND}, including via Facebook Login.`,
};

const EFFECTIVE_DATE = '2026-12-25';

export default function DataDeletionEn() {
  return (
    <LegalLayout
      locale="en"
      routeKey="dataDeletion"
      title="Data Deletion Instructions"
      effectiveDate={EFFECTIVE_DATE}
    >
      <p>
        This page explains how to delete data collected through <strong>{BRAND}</strong>,
        including data obtained via Facebook Login and connected platforms.
        Data controller: {LEGAL_NAME}. Contact:{' '}
        <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a>
      </p>
      <p>
        For the customer, order and registration form records of operators, the relevant operator is the data
        controller; {BRAND} keeps these records on the operator&apos;s behalf (<a href="/en/privacy-policy/">Privacy
        Policy</a>, Sections 1.3 and 1.6). We conclude requests within 30 days at the latest and reply in writing or by
        email.
      </p>

      <h2>1. Data obtained via Facebook</h2>
      <p>On the operator&apos;s own Facebook Page live broadcast, {BRAND}:</p>
      <ul>
        <li>reads live <strong>comment text</strong> (to take orders),</li>
        <li>receives the commenter&apos;s Facebook-provided <strong>name and page-scoped
          ID (PSID)</strong>,</li>
        <li>stores the <strong>Page access token</strong> granted via Facebook Login
          (encrypted, on the operator&apos;s machine).</li>
      </ul>
      <p>
        The live chat stream itself is transient and is deleted when the app is closed. However, the <strong>customer
        record and order/label</strong> derived from a comment are retained on the operator&apos;s computer and in the
        copy on the {BRAND} server, so the operator can run their business.
      </p>

      <h2>2. If you are the operator (OrderDeck user)</h2>
      <ul>
        <li>
          You can <strong>cancel</strong> orders and edit customer notes from the <strong>Customer
          Details</strong> screen in the app. The app has no way to permanently delete a customer record.
        </li>
        <li>
          Use <strong>“Disconnect”</strong> under Settings → Facebook to remove the Page access token and OAuth data.
        </li>
        <li>
          To delete your account and associated data, email <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a> from
          your registered email address. After verifying your request, we conclude it <strong>within 30 days at the
          latest</strong>. What is deleted and what remains is described in Section 3.
        </li>
        <li>
          You can also forward a deletion request from one of your customers to us; we conclude it together with you
          within 30 days at the latest.
        </li>
      </ul>

      <h2>3. When an operator account is deleted</h2>
      <p>Deleted:</p>
      <ul>
        <li>Your license, customer, order, payment, catalog, bank and registration form records on the server.</li>
        <li>The desktop backups you uploaded to the server.</li>
        <li>
          Your files in Cloudflare R2: product photos, the files of live-stream posts and receipts uploaded by your
          customers.
        </li>
        <li>Your account&apos;s session, email delivery and notification records, and your data controller details.</li>
        <li>The email address, name and password in your account record.</li>
      </ul>
      <p>
        If there is a bank connection, it is removed first and the bank data is deleted. Deletion of the copy held by
        Obifin is requested from Obifin in writing.
      </p>
      <p>What remains, and why:</p>
      <ul>
        <li>
          Invoice and payment records for the license fee are kept in accounting records for the period required by tax
          and commercial law. These periods are 5 years under the Tax Procedure Law (Art. 253) and 10 years under the
          Turkish Commercial Code (Art. 82). These records are not deleted when the account is deleted.
        </li>
        <li>
          Encrypted nightly backups of the server database are kept for 30 days; deleted records remain in these backups
          until the backup expires. The copy of desktop backups in Cloudflare R2 is deleted in the next nightly
          synchronisation. When many backups are deleted at once, this deletion is completed with an
          administrator&apos;s manual approval.
        </li>
        <li>
          The administrative record of the deletion is kept with your account&apos;s email address for 24 months, so
          that the deletion can be traced. A destruction record that contains no personal data is also kept.
        </li>
        <li>
          Application data on your computers is not deleted when the account is deleted; it is on your computers, under
          your control.
        </li>
      </ul>

      <h2>4. If you use the customer app</h2>
      <p>
        You can ask for your data to be deleted with the account deletion request in the customer app. Your request is
        concluded within 30 days at the latest.
      </p>
      <p>Deleted when the request is carried out:</p>
      <ul>
        <li>
          The name, phone, email, address and Turkish national ID number in your app account; your sessions,
          notification registrations and support requests.
        </li>
        <li>
          The full name, display name, phone, email, address, Turkish national ID number and consents in the operator
          records linked to your account. The deletion decision is also passed on to the operator&apos;s computers.
        </li>
        <li>Your display name and comment text in orders.</li>
        <li>
          In payment records, the payer&apos;s name, the payment recipient&apos;s details read from the receipt and your
          receipt files.
        </li>
        <li>
          The description text, sender name, the copy of the record sent by the bank and the IBAN links of transfers
          linked to you.
        </li>
      </ul>
      <p>What remains, and why:</p>
      <ul>
        <li>Your username and the product code, price, amount, date and bank reference remain as financial records.</li>
        <li>A one-way hash of your receipts remains, to prevent the same receipt from being uploaded again.</li>
        <li>
          The operator&apos;s notes (the operator&apos;s own business record) and blacklist status (protection against
          fraud) are not deleted.
        </li>
        <li>
          The server record of the information you sent with a registration form is not deleted by this request; it
          remains until the operator&apos;s account is deleted.
        </li>
        <li>Deleted information remains in backups taken earlier until that backup is deleted.</li>
        <li>
          The record of the request is kept as proof that it was handled; the phone number in the request is deleted 30
          days after the request is processed.
        </li>
      </ul>

      <h2>5. If you do not have an app account (viewer, commenter or buyer who filled in a registration form)</h2>
      <p>
        If you commented on an operator&apos;s live broadcast, joined their giveaway or filled in their registration
        form, that operator is the data controller for your records.
      </p>
      <ul>
        <li>You can contact the <strong>operator (Page owner)</strong> directly.</li>
        <li>
          You can also send your request to us: email <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a> with the
          platform and your username (on Facebook, your name and any comment details). We forward your request to the
          relevant operator and conclude it together with them.
        </li>
        <li>
          For your data in bank transactions (Privacy Policy Section 1.4), add your IBAN to your request. Once your
          identity and your ownership of the IBAN are verified, the description text, sender name, the copy of the
          record sent by the bank and the IBAN links of your transfers held by {BRAND} are deleted. The amount, date and
          the masked form and hash of the IBAN remain. We conclude this request together with the operator as well.
        </li>
        <li>
          Information in receipt records linked to a transfer and approved payment records are not deleted this way; we
          tell you the reason in writing. Deletion of the copy held by Obifin is requested from Obifin in writing; the
          bank&apos;s own records are the bank&apos;s responsibility.
        </li>
      </ul>
      <p>We conclude your request within 30 days at the latest and tell you the result.</p>

      <h2>6. Facebook Login data</h2>
      <p>
        You can remove the permissions granted with your Facebook account at any time from{' '}
        <a href="https://www.facebook.com/settings?tab=business_tools" target="_blank" rel="noopener noreferrer">
          Facebook → Settings → Business Integrations</a>. Once removed, {BRAND} can no
        longer access your data, and any token stored on the machine becomes invalid.
      </p>
    </LegalLayout>
  );
}
