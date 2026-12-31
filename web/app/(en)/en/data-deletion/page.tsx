import type { Metadata } from 'next';
import { LegalLayout } from '@/components/LegalLayout';
import { CONTACT_EMAIL, LEGAL_NAME, BRAND } from '@/lib/i18n';

export const metadata: Metadata = {
  title: 'Data Deletion Instructions',
  description: `How to delete data collected by ${BRAND}, including via Facebook Login.`,
};

const EFFECTIVE_DATE = '2027-01-01';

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
        For the customer, order and registration form records of broadcasters, the relevant broadcaster is the data
        controller; {BRAND} keeps these records on the broadcaster&apos;s behalf (<a href="/en/privacy-policy/">Privacy
        Policy</a>, Sections 1.3 and 1.6). For measuring the accuracy of bank-transfer matching (Privacy Policy,
        Sections 1.3 and 1.4), however, {BRAND} is the data controller; we conclude requests about this purpose
        ourselves. We conclude requests within 30 days at the latest, counted from the day they reach us, and reply in
        writing or by email.
      </p>

      <h2>1. Data obtained via Facebook</h2>
      <p>On the broadcaster&apos;s own Facebook Page live broadcast, {BRAND}:</p>
      <ul>
        <li>reads live <strong>comment text</strong> (to take orders),</li>
        <li>
          receives the commenter&apos;s Facebook-provided <strong>name and page-scoped ID (PSID)</strong> and the
          address of their profile picture,
        </li>
        <li>
          stores the <strong>Page access token</strong> granted via Facebook Login (encrypted, on the broadcaster&apos;s
          machine).
        </li>
      </ul>
      <p>
        The live chat stream itself is transient and is deleted when the app is closed. However, the <strong>customer
        record and order/label</strong> derived from a comment are retained on the broadcaster&apos;s computer and in
        the copy on the {BRAND} server, so the broadcaster can run their business. The address of the profile picture is
        written to the customer record on the broadcaster&apos;s computer (Privacy Policy, Section 1.2).
      </p>

      <h2>2. If you are a broadcaster (OrderDeck user)</h2>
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
          your registered email address. We conclude your request <strong>within 30 days at the latest</strong>, counted
          from the day it reaches us. What is deleted and what remains is described in Section 3.
        </li>
        <li>
          You can also forward a deletion request from one of your customers to us; we conclude it together with you
          within 30 days at the latest.
        </li>
      </ul>

      <h2>3. When a broadcaster account is deleted</h2>
      <p>Deleted:</p>
      <ul>
        <li>
          Your license, customer, order, payment, catalog, bank, registration form and WhatsApp records on the server.
        </li>
        <li>The desktop backups you uploaded to the server.</li>
        <li>
          Your files in Cloudflare R2: product photos, the files of live-stream posts, receipts uploaded by your
          customers and, if you connected a WhatsApp line, the files in its chats.
        </li>
        <li>
          Your account&apos;s session tokens, email delivery and notification records, and your data controller details.
        </li>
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
          synchronisation. When the number of backups on the server falls below half of the number in R2, the
          synchronisation stops as a safeguard; the deletion in R2 is then completed with an administrator&apos;s manual
          approval.
        </li>
        <li>
          Your customers&apos; SMS consent records (İYS): the current consent record is deleted 30 days after the most
          recent change in your consent records. This can also be right after the account is deleted. The proof records
          of consents and refusals (phone number, time, IP address and browser information) are deleted 3 years later.
          Old consent and proof records whose broadcaster cannot be determined are not deleted automatically.
        </li>
        <li>
          Your customers&apos; receipt submission records are not deleted; they remain as an audit trail against fraud.
          What remains: the submission time and outcome, suspicion flags, the confidence level of the receipt reading,
          and the link to the person&apos;s app account, to your license and to the payment. The text read from the
          receipt is deleted 30 days after submission, and the IP address and browser information after 90 days.
        </li>
        <li>
          The record of requests about your licenses&apos; bank transactions (their type, dates, verification method and
          outcome) remains as proof that the request was handled. Open requests are closed when the account is deleted.
          The IBAN hash in a request is deleted when it is closed, and the shortened IBAN 30 days after closing. The
          applicant&apos;s name is not kept in this record.
        </li>
        <li>
          Your account&apos;s audit records are deleted 24 months after the date of the record. They cover sign-in,
          session renewal and sign-out events, license and administrative actions, data exports, adding and deleting
          employees, and the deletion of the account. They contain your email address and the name and email address of
          the employees you added or deleted; the IP address is deleted after 90 days. A destruction record that
          contains no personal data and shows that the deletion was carried out is also kept.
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
          The full name, display name, phone, email, address, Turkish national ID number, invoice details and consents
          in the broadcaster records linked to your account. The deletion decision is also passed on to the
          broadcaster&apos;s computers.
        </li>
        <li>Your display name and comment text in orders.</li>
        <li>
          In payment records, the payer&apos;s name, the payment recipient&apos;s details read from the receipt and your
          receipt files.
        </li>
        <li>
          The text read from receipts, the IP address and the browser information in your receipt submission records.
        </li>
        <li>
          The description text (including any sender name in the description), the copy of the record sent by the bank
          and the IBAN links of transfers linked to you.
        </li>
      </ul>
      <p>What remains, and why:</p>
      <ul>
        <li>Your username and the product code, price, amount, date and bank reference remain as financial records.</li>
        <li>A one-way hash of your receipts remains, to prevent the same receipt from being uploaded again.</li>
        <li>
          Your receipt submission records remain as an audit trail against fraud. They contain the submission time and
          outcome, suspicion flags, the confidence level of the receipt reading, and the link to your app account, to
          the broadcaster&apos;s license and to the payment.
        </li>
        <li>
          The amount, date, and the masked form and hash of the IBAN of transfers linked to you remain as the
          broadcaster&apos;s bank transaction record, and are deleted 180 days after the transaction date.
        </li>
        <li>
          The broadcaster&apos;s notes (the broadcaster&apos;s own business record) and blacklist status (protection
          against fraud) are not deleted.
        </li>
        <li>
          The group key linking your records and the recipient-pays shipping mark are not deleted; they contain no name,
          contact or address information.
        </li>
        <li>
          SMS consent records (İYS) are not deleted. The request withdraws your SMS consent for each broadcaster you are
          linked to and records this with your phone number, the time, IP address and browser information. The current
          consent record is deleted 30 days after the broadcaster&apos;s SMS account is closed or its account is deleted
          (departure); if the account was deleted, it may be deleted earlier. The proof records are deleted 3 years
          after the departure. Old consent and proof records whose broadcaster cannot be determined are not deleted
          automatically.
        </li>
        <li>
          The server record of the information you sent with a registration form is not deleted by this request; it
          remains until the broadcaster&apos;s account is deleted.
        </li>
        <li>
          If you corresponded with the broadcaster&apos;s WhatsApp line, your messages are not deleted by this request;
          they remain until the broadcaster&apos;s account is deleted.
        </li>
        <li>Deleted information remains in backups taken earlier until that backup is deleted.</li>
        <li>
          The record of the request is kept as proof that it was handled; the phone number in the request is deleted 30
          days after the request is processed.
        </li>
      </ul>

      <h2>5. If you do not have an app account (viewer, commenter or buyer who filled in a registration form)</h2>
      <p>
        If you commented on a broadcaster&apos;s live broadcast, joined their giveaway or filled in their registration
        form, that broadcaster is the data controller for your records.
      </p>
      <ul>
        <li>You can contact the <strong>broadcaster (Page owner)</strong> directly.</li>
        <li>
          You can also send your request to us: email <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a> with the
          platform and your username (on Facebook, your name and any comment details). We forward your request to the
          relevant broadcaster and conclude it together with them.
        </li>
        <li>
          If you do not have a registered email address, you can also send your request in writing to our postal
          address, to our KEP address, or with a secure electronic signature or mobile signature. All application
          channels are listed in Section 6 of the <a href="/en/privacy-policy/">Privacy Policy</a>.
        </li>
        <li>
          For your data in bank transactions (Privacy Policy Section 1.4), add your IBAN to your request. Once your
          identity and your ownership of the IBAN are verified, the description text (including any sender name in the
          description), the copy of the record sent by the bank and the IBAN links of your transfers held by {BRAND} are
          deleted. The amount, date, and the masked form and hash of the IBAN remain; they are deleted 180 days after
          the transaction date. We conclude this request together with the broadcaster as well.
        </li>
        <li>
          If you gave SMS consent on a registration form, the SMS consent records (İYS) are not deleted this way. The
          current consent record is deleted 30 days after the broadcaster&apos;s SMS account is closed or its account is
          deleted (departure); if the account was deleted, it may be deleted earlier. The proof records (phone, time, IP
          address and browser information) are deleted 3 years after the departure. Old consent and proof records whose
          broadcaster cannot be determined are not deleted automatically.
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
