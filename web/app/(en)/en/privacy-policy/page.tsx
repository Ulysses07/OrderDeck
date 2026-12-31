import type { Metadata } from 'next';
import { LegalLayout } from '@/components/LegalLayout';
import { CONTACT_EMAIL, LEGAL_NAME, BRAND } from '@/lib/i18n';

export const metadata: Metadata = {
  title: 'Privacy Policy',
  description: `How ${BRAND} handles personal data — scope, retention, sharing, user rights.`,
};

const EFFECTIVE_DATE = '2027-01-01';

/**
 * Effective date of the Turkish policy (web/app/(tr)/gizlilik-politikasi/page.tsx). The note below says the Turkish text
 * prevails; PolicyEffectiveDateParityTests (server tests) keeps this equal to the Turkish date. This page is a full
 * translation of the Turkish text: change both together. If this translation ever lags behind again, the note must name
 * the sections that are not yet reflected here.
 */
const TURKISH_EFFECTIVE_DATE = '2027-01-01';

export default function PrivacyEn() {
  return (
    <LegalLayout
      locale="en"
      routeKey="privacy"
      title="Privacy Policy"
      effectiveDate={EFFECTIVE_DATE}
    >
      <p>
        <strong>Note:</strong> This English text is a convenience translation. The Turkish version at{' '}
        <a href="/gizlilik-politikasi/">orderdeckapp.com/gizlilik-politikasi</a>, effective {TURKISH_EFFECTIVE_DATE},
        prevails.
      </p>
      <p>
        This Privacy Policy describes how the <strong>{BRAND}</strong> Windows desktop application and
        the <strong>orderdeckapp.com</strong> website collect, use, store and share personal data. Bank-transfer
        processing in the broadcaster panel and the customer app is described in Section 1.4; notifications sent to
        these apps, files uploaded to the server and where the server is located are described in Section 1.5. The copy
        of the broadcaster&apos;s customer records on the server is described in Section 1.6, and the messages of
        broadcasters who connect a WhatsApp line in Section 1.7.
      </p>
      <p>
        <strong>Data controller:</strong> {LEGAL_NAME}, a limited liability company registered in Türkiye. Postal
        address: Gazi Mah. Yeşilırmak Cad. No:172 Kepez/ANTALYA, Türkiye. Registered electronic mail (KEP):
        emarglobal@hs01.kep.tr. Contact:{' '}
        <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a>
      </p>
      <p>
        In this policy, &quot;{BRAND}&quot;, &quot;we&quot; and &quot;us&quot; refer to the company named above.
      </p>

      <h2>1. Data we collect</h2>
      <p>{BRAND} works with the following kinds of data:</p>

      <h3>1.1. Account and license data</h3>
      <ul>
        <li>Email address (for sign-up and license management)</li>
        <li>License key, machine fingerprint</li>
        <li>Payment amount and license status</li>
        <li>
          Records of sign-ins, session renewals and sign-outs (time, email address and IP address; for security and
          audit). The IP address is deleted after 90 days. The audit record is kept for 24 months and the session record
          until the account is deleted (Section 5)
        </li>
        <li>
          The broadcaster&apos;s data controller details shown on the registration form and in the customer app (name or
          trade name, postal address, email address for KVKK requests, KEP address if any) and their earlier versions
        </li>
      </ul>
      <p>
        Invoice and payment records for the license fee are kept in accounting records for the period required by tax
        and commercial law. These periods are 5 years under the Tax Procedure Law (Art. 253) and 10 years under the
        Turkish Commercial Code (Art. 82). These records are not deleted when the account is deleted.
      </p>

      <h3>1.2. Live-stream chat data</h3>
      <p>
        The application reads live-stream chat from the platforms you connect (Instagram,
        TikTok, Facebook, YouTube). YouTube, Instagram and Facebook comments come from the platforms&apos; official APIs,
        and TikTok comments from the browser extension (Section 3), directly to the broadcaster&apos;s computer; they do
        not pass through the {BRAND} server. These messages are:
      </p>
      <ul>
        <li><strong>Stored only on your own computer</strong> in a memory ring buffer (max 500 messages)</li>
        <li><strong>Discarded entirely</strong> when the application closes</li>
        <li><strong>Never sent to {BRAND} servers</strong> and never shared with third parties</li>
      </ul>
      <p>
        <strong>Exceptions:</strong> comments the broadcaster <strong>converts into an order/label</strong>, viewers who
        join a giveaway, and viewers the broadcaster blacklists from the chat. The text of a comment converted into an
        order is kept as part of the order record, so the broadcaster can run their business (orders, shipping, dispute
        tracking). A customer record is also created for the viewer who wrote the comment, joined the giveaway or was
        blacklisted. The record contains their platform, username or ID (on YouTube, the channel ID) and, if available,
        their display name and the address of their profile picture. The record of a blacklisted viewer also contains
        the blacklist reason written by the broadcaster. The comment of a viewer who joins a giveaway is not kept; their
        participation (when they joined and whether they won) is recorded on the broadcaster&apos;s computer. Order and
        customer records are kept on the broadcaster&apos;s computer and are also transferred to the {BRAND} server
        (Section 1.6); the address of the profile picture is not included in the customer copy on the server. The raw
        chat stream itself is never sent to our servers in bulk. See the <a href="/en/data-deletion">Data
        Deletion</a> page for details.
      </p>
      <p>
        On Instagram there is also a feature that sends the broadcaster&apos;s registration form link by private message
        to a viewer who writes &quot;!kayıt&quot; in a comment. If this feature is turned on, Meta also forwards all
        comments written on the broadcaster&apos;s Instagram live streams to the {BRAND} server. The feature is currently
        not enabled for any broadcaster; this text will be updated before it is turned on.
      </p>

      <h3>1.3. Buyer information collected via the registration form</h3>
      <p>
        Broadcasters may create a personal registration link (web form) to handle their
        viewers&apos; order, shipping, and invoicing. Information collected from buyers who
        fill out this form:
      </p>
      <ul>
        <li>
          Platform usernames (Instagram, YouTube, Facebook, TikTok — as declared by the buyer). If a YouTube username or
          channel address is entered, our server looks the channel up on YouTube (Section 1.5). If the channel is found
          and the buyer confirms it, the channel ID is also recorded. If a channel address was entered, the
          channel&apos;s username is also taken from YouTube and recorded
        </li>
        <li>
          If the buyer chooses the optional &quot;YouTube ile bağlan&quot; (&quot;Connect with YouTube&quot;, signing in
          with a Google account) or &quot;Facebook ile devam et&quot; (&quot;Continue with Facebook&quot;) button on the
          form: the verified identity of their own account. For YouTube, the channel&apos;s basic information is
          received. Of this, the channel title, username (handle) and channel ID are used; the rest (for example, the
          channel description and the address of the profile picture) is discarded immediately. The username and channel
          ID are recorded, and the channel title is only shown on the form. For Facebook, the ID and display name are
          received; only the display name is recorded. Details: Section 2.2 for YouTube and Section 1.5 for Facebook
        </li>
        <li>Full name, email, phone (WhatsApp) number, and shipping address</li>
        <li>Optional Turkish national ID (T.C. Kimlik No) for invoicing (only if the buyer chooses to provide it)</li>
        <li>
          If &quot;Kurumsal&quot; (&quot;Corporate&quot;) is chosen as the invoice type, invoice details: company name
          (trade name), tax ID number or, for a sole proprietorship, Turkish national ID number, tax office, the
          buyer&apos;s statement that they are an e-invoice taxpayer if they tick it, and the billing address if it
          differs from the shipping address
        </li>
        <li>Explicit consent to receive informational messages via WhatsApp and/or SMS (checkboxes)</li>
        <li>
          The IP address and browser information at the time the form is submitted (for security and audit; the copy in
          the form record is deleted after 90 days). If the buyer gave SMS consent, this information is also kept in the
          SMS consent records, together with the phone number and the time of consent, as proof of the consent (Section
          5)
        </li>
      </ul>
      <p>This data is processed for two separate purposes:</p>
      <ul>
        <li>
          On behalf of the broadcaster: for the relevant broadcaster&apos;s order, payment, shipping and invoicing
          processes (including identifying whose payment a bank transfer is, see Section 1.4). For this purpose, the
          broadcaster who created the form is the data controller; {BRAND} hosts the data on the broadcaster&apos;s behalf
          and delivers it to the broadcaster&apos;s application.
        </li>
        <li>
          On {BRAND}&apos;s own behalf: to measure how accurately bank-transfer matching works (Section 1.4). For this
          purpose, {BRAND} is the data controller.
        </li>
      </ul>
      <p>
        The data is never shared with or sold to third parties for marketing. Invoice details are processed to issue the
        invoice and deliver it to the buyer, to comply with the legal obligation arising from the invoice provisions of
        the Tax Procedure Law. They are transferred to the broadcaster&apos;s e-invoice integrator and to the Turkish
        Revenue Administration (Gelir İdaresi Başkanlığı). Messages are only sent through channels the buyer has
        explicitly consented to, and the buyer may withdraw consent at any time.
      </p>

      <h3>1.4. Broadcasters&apos; bank account transactions (bank transfer/EFT matching)</h3>
      <p>
        For broadcasters with a bank connection, {BRAND} reads the transactions on the broadcaster&apos;s bank account
        through Obifin, a service provider that collects bank account transactions. This data comes from the
        broadcaster&apos;s bank, not from the data subjects (for example, the buyer who sends a transfer). The purpose is
        to estimate which of the broadcaster&apos;s customers an incoming transfer belongs to and, if the broadcaster
        approves, to record it as that customer&apos;s payment and apply it to their payment requests and orders. No
        payment is approved automatically: the decision is made by the broadcaster or by an employee to whom the
        broadcaster has given access to the payments section. This feature is currently in a pilot phase and works only
        for broadcasters for whom {BRAND} has enabled it.
      </p>
      <p>
        Only incoming transactions are recorded; outgoing transactions are not recorded, and the sender&apos;s name is not
        stored as a separate field. The counterparty&apos;s IBAN is not stored in plain form. TR IBANs and 11-digit numbers
        (for example, a Turkish national ID number) in the description are masked before being recorded; numbers written
        in other forms may not be masked, and foreign IBANs and tax ID numbers are not masked. Decisions are recorded
        together with who made them. Bank transactions are kept for 180 days, the link between an IBAN and a customer for
        12 months and the decision records for 24 months (details in Section 5). The payment record created for an
        approved transfer remains in the broadcaster&apos;s payment records, together with who approved it.
      </p>
      <p>
        The data controller for this data is the broadcaster who owns the bank account; {BRAND} processes the data on the
        broadcaster&apos;s behalf and on the broadcaster&apos;s instructions. For measuring the accuracy of the matching and
        for deciding whether to enable automatic approval, however, {BRAND} is the data controller. Legal grounds
        (explicit consent is not relied on for this processing):
      </p>
      <ul>
        <li>
          Buyers who send transfers: performance of the sales contract between the buyer and the broadcaster, to identify
          which order a payment belongs to, to record the approved payment and apply it to payment requests, and to send
          the customer a confirmation notification (KVKK Art. 5/2-c)
        </li>
        <li>
          The broadcaster&apos;s own account information: performance of the service contract between the broadcaster
          and {BRAND} (KVKK Art. 5/2-c)
        </li>
        <li>
          Counterparties who are not buyers: the broadcaster&apos;s legitimate interest in linking incoming payments to the
          right person (KVKK Art. 5/2-f)
        </li>
        <li>
          Records of decisions and of viewing the lists (including those of the broadcaster&apos;s employees): proof in
          a possible dispute, that is, the establishment, exercise or protection of a right (KVKK Art. 5/2-e). Also the
          broadcaster&apos;s legitimate interest in keeping account of its payment approvals and in security (KVKK
          Art. 5/2-f)
        </li>
        <li>
          Measuring the accuracy of the matching: {BRAND}&apos;s legitimate interest in providing the service accurately
          and securely (KVKK Art. 5/2-f)
        </li>
      </ul>
      <p>
        Transactions reach {BRAND} from the broadcaster&apos;s bank through Obifin; in this service Obifin is a service
        provider used by {BRAND} (sub-processor). To deliver bank-transfer notifications, the device&apos;s notification
        token, the notification&apos;s title and text and the registration identifiers used by the app are transferred to a
        notification service provider abroad (Google, Firebase Cloud Messaging). The purpose is to deliver the
        notification to the device. These notifications do not contain the amount, IBAN, description text or customer
        name; the title of a notification sent to a customer contains the broadcaster&apos;s name. The data is kept on our
        server abroad and, together with the other data on the server, is included in the encrypted nightly backups
        stored in Cloudflare R2; backups are kept for 30 days (Section 1.5). {BRAND} does not sell this data or use it for
        marketing or advertising.
      </p>
      <p><strong>Details</strong></p>
      <p>
        Collection is automatic: the {BRAND} server queries Obifin about every 5 minutes. When the connection is first set
        up, only the transactions of the day it is set up and of the two days before are retrieved from the past; older
        transactions are not retrieved. Of the broadcaster&apos;s accounts, only transactions on accounts approved by an{' '}
        {BRAND} administrator are recorded; transactions on unapproved accounts are discarded without being recorded and
        are not retrieved retroactively even if the account is approved later. The connection is set up by an{' '}
        {BRAND} administrator at the broadcaster&apos;s request. The bank&apos;s web service password is not stored by {BRAND}; it
        is passed to Obifin when the connection is set up. {BRAND}&apos;s access credentials for Obifin are stored
        encrypted on the server.
      </p>
      <p>Information processed:</p>
      <ul>
        <li>
          The broadcaster&apos;s accounts: bank, currency and the masked IBAN. For an account approved by an{' '}
          {BRAND} administrator, the keyed hash of the IBAN and the notification note Obifin sends for that account are also kept.
          The account number and balance are not stored.
        </li>
        <li>The amount, currency and transaction time of each incoming transaction</li>
        <li>The bank&apos;s description text: it contains the description written by the sender and, at most banks, the sender&apos;s name</li>
        <li>Transaction code, transaction type and bank reference number</li>
        <li>
          The counterparty&apos;s IBAN: the IBAN itself is not stored. Only a keyed hash (HMAC) used to recognise the same
          IBAN again and a masked form showing the first 4 and last 3 characters are stored. If the value is not a valid
          IBAN, no hash is created and none of its characters are stored.
        </li>
        <li>
          The copy of the record the bank sends for the transaction, kept for investigating technical faults. Only the
          description, transaction description, sending bank, transaction code, reference number and receipt number fields
          remain in this copy. The descriptions are masked as described below; names appearing in the description remain.
          All other fields, including name fields, branch, account balance, IBAN, tax ID and Turkish national ID number,
          are discarded without being stored.
        </li>
      </ul>
      <p>
        IBANs and ID numbers are not stored in plain form in a separate field; the counterparty&apos;s tax ID and Turkish
        national ID number are not read. TR IBANs in the description text are masked before being recorded if they are
        written without spaces or grouped with single spaces. 11-digit numbers not written directly next to a digit or a
        letter are also masked. Turkish national ID numbers are masked even if written directly next to a letter. Numbers
        written in other forms may not be masked. For example, a mistyped IBAN, or one split with hyphens or dots, may not
        be masked. A phone number with 10 digits, with a country code, split with spaces or written directly next to a
        letter may not be masked either. Foreign IBANs and 10-digit tax ID numbers are not masked. These are stored
        together with the description text until the period in Section 5 expires.
      </p>
      <p>
        The transactions read do not belong only to the broadcaster&apos;s buyers: the transactions of everyone who sends
        money to the broadcaster&apos;s account (for example, transfers between the broadcaster&apos;s own accounts,
        marketplace payments and refunds) are read and stored in the same way. Outgoing transactions and transactions with
        an amount of zero are not recorded.
      </p>
      <p>
        For the estimate, the description of the incoming transfer is compared with the usernames and full names in the
        broadcaster&apos;s customer records; it is also checked whether the transfer comes from an IBAN previously linked to
        the same customer. If a transfer is linked to a customer in a verified way, it is recorded that the IBAN (only its
        hash and masked form) belongs to that customer. A verified link is created by approving a receipt, by the
        broadcaster or an authorised employee linking the transfer to one of their customers (approving the suggestion or
        choosing another customer), or by a manual match made by an {BRAND} administrator. If the same IBAN is linked to
        more than one customer, this is also recorded with the IBAN hash.
      </p>
      <p>
        The accuracy of the estimate is measured by comparing it with the decision the broadcaster makes when approving
        receipts in the panel, with the answers the broadcaster or an authorised employee gives to bank-transfer
        questions, and with the manual matches made by an {BRAND} administrator. {BRAND} carries out this measurement on
        its own behalf: the purpose is to see how accurately the matching works and to decide whether to enable
        automatic approval. The result of the measurement consists only of numbers; for this, an {BRAND} administrator
        sees the estimates, description texts and decisions on an administration page. This page also shows the username
        or display name of the suggested and the matched customer. For a manual match, customers can be searched by full
        name, display name or username; these names appear in the results. Automatic approval is currently not enabled
        for any broadcaster; this text will be updated before it is enabled.
      </p>
      <p>
        If bank-transfer questions are enabled on the broadcaster&apos;s account, the estimate for transfers made after
        they were enabled is shown as an approval question. The question is seen by the broadcaster and by the employees
        to whom the broadcaster has given access to the payments section, in the broadcaster panel and in the desktop
        application. When a new question is created, a notification is sent to these people&apos;s devices; it contains no
        names or amounts and only reports the number of new questions.
      </p>
      <p>What the question shows:</p>
      <ul>
        <li>The amount and transaction time of the transfer</li>
        <li>The masked IBAN of the counterparty</li>
        <li>The description text (masked as described above; names appearing in the description are visible)</li>
        <li>
          The suggested customer&apos;s username or display name (for some YouTube customers, their full name) and
          platform; if there is no suggestion, the possible customers
        </li>
        <li>
          Short notes explaining why the question is asked (for example, that more than one customer has paid from the
          same IBAN, or that the amount is the same as another customer&apos;s receipt)
        </li>
        <li>The suggested customer&apos;s payment requests and receipts for the same amount</li>
      </ul>
      <p>
        The IBAN hash and the copy of the record sent by the bank are not shown. If bank-transfer questions are not
        enabled, estimates are not shown in the broadcaster panel or the desktop application; they are never shown in the
        customer app.
      </p>
      <p>
        The broadcaster or an authorised employee may approve the suggestion (&quot;Yes&quot;) or link the transfer to
        another of their customers. In that case a payment record is created for that customer (the sender&apos;s name is
        not written) or the customer&apos;s pending receipt for this transfer is approved. The payment is applied to the
        selected payment requests. The orders in these requests are linked to the customer&apos;s shipment; the
        broadcaster is asked first when needed. If the transfer is linked to a receipt of the customer that was already
        approved, no new payment record is created.
      </p>
      <p>
        If the customer has a single customer app account linked to this broadcaster, the payment record appears in that
        account without the payer&apos;s name and the bank reference. If payment notifications are enabled, a confirmation
        notification without the amount is sent to the customer (&quot;Ödemen alındı.&quot;, that is, &quot;Your payment
        has been received.&quot;, or for an approved receipt &quot;Dekontun onaylandı.&quot;, that is, &quot;Your receipt
        has been approved.&quot;). The broadcaster may mark a receipt as a duplicate of a payment for the same amount that
        was already approved by bank transfer. In that case the receipt is rejected with the reason &quot;Bu ödeme banka
        havalesiyle zaten onaylandı&quot; (&quot;This payment has already been approved by bank transfer&quot;). The
        customer can see this reason in the customer app; no notification is sent.
      </p>
      <p>
        A transfer answered &quot;No&quot; is not asked again automatically. If the suggestion was based on an IBAN link, a
        dispute marker is recorded for that IBAN and shown in later questions. A transfer that is not a customer payment
        can be closed by choosing a reason (with a short note if needed) and reopened later. The following transfers
        appear, with their description text and masked IBAN, in the list of unmatched transfers: those with no
        suggestion, possible customer or receipt for the same amount; those answered &quot;No&quot;; and those whose
        approval was undone. These transfers can also be linked to a customer from that list.
      </p>
      <p>
        An approval can be undone later. When it is undone, the payment record is rejected with the reason &quot;Ödeme
        doğrulanamadı&quot; (&quot;Payment could not be verified&quot;) or the approved receipt goes back to review.
        Receipts rejected as duplicates of this payment also go back to review, and the amount applied to payment requests
        is reversed. If the shipment has not yet been handed to the carrier, the linking of the orders to the shipment
        through this payment is also undone. The IBAN link created by this transfer is deleted; if the transfer only
        refreshed a link created earlier, the link returns to its previous verification. A dispute marker is recorded for
        that IBAN. No notification is sent to the customer when an approval is undone. The rejected payment record appears
        in the customer app with the reason &quot;Ödeme doğrulanamadı&quot;; if the approval was undone because it was the
        wrong customer, the record disappears from that customer&apos;s app.
      </p>
      <p>
        While bank-transfer questions are enabled, the system&apos;s evaluation of each transfer made after they were
        enabled is recorded. It is also recorded whether each decision was made by the broadcaster or by which employee,
        when and from which application. These records also include the suggested or selected customer, the related
        payment and payment request, the approved amount and the selected reason. Who viewed the bank-transfer lists and
        when is also recorded. These records contain no names, IBANs, description texts or notes.
      </p>
      <p>
        The broadcaster&apos;s employees: which decision an employee with access to the payments section made for which
        transfer, when and from which application, and which bank-transfer lists they viewed, are kept in the records
        above. The broadcaster is the data controller for this data; {BRAND} keeps the records on the broadcaster&apos;s
        behalf and uses them only as numbers in the accuracy measurement. The purpose is to keep account of payment
        approvals, proof in a possible dispute, and security; the legal grounds are KVKK Art. 5/2-e and Art. 5/2-f, and
        explicit consent is not relied on. Decision records are kept for 24 months; the approval records of a payment that
        was approved by bank transfer and remains approved are kept as long as the payment remains approved. The employee
        who approved the transfer and the time of approval also appear in the payment record created or approved; the
        payment record is kept until the broadcaster&apos;s account is deleted (Section 5). Employees may submit requests
        under KVKK Art. 11 to the broadcaster or to us (Section 6).
      </p>

      <h3>1.5. Server and transfers abroad</h3>
      <p>
        The {BRAND} server is hosted on a virtual server provided by Hostinger International Ltd. (Cyprus) and running
        in a data center in Germany (Frankfurt). All data this policy says is kept on the server (for example, account
        and license data, registration form data, the copy of the broadcaster&apos;s customer and order records, and
        bank transactions) is therefore stored abroad. In addition, data is transferred abroad through the following
        service providers; the contracting company and its country are given in parentheses:
      </p>
      <ul>
        <li>
          Cloudflare R2 (Cloudflare, Inc., USA), cloud storage. The encrypted nightly backups of the server database,
          the encrypted backups uploaded to the server by the desktop application and uploaded files are stored here.
          The uploaded files are product photos, the photos and videos of live-stream posts, and receipts uploaded by
          customers. If the broadcaster connects a WhatsApp line, the files in its chats are also stored here and are
          opened in the panel directly from R2 (Section 1.7). Retention periods are given in Section 5. The backups and
          files are stored in Cloudflare&apos;s Eastern Europe (EEUR) region. Cloudflare&apos;s data processing addendum
          provides that data may also be processed outside Europe, including in the USA. The broadcaster panel opens
          product photos and live-stream posts, and the customer app opens live-stream posts, directly from Cloudflare
          R2. The panel also uploads product photos and the files of live-stream posts directly there. The server
          receives receipts from the customer app and stores them; receipts are only stored and are not opened in any
          app. The desktop application also downloads the cover photos of catalog products directly from Cloudflare R2
          through a signed address. In doing so, the user&apos;s IP address goes to Cloudflare; in the panel and the
          customer app, browser information goes there too. The purpose is backing up data and storing files.
        </li>
        <li>
          Firebase Cloud Messaging (Google LLC, USA), notifications in the broadcaster panel and the customer app: the
          notification token of the receiving device, the notification&apos;s title and text and the registration
          identifiers used by the app. Google runs this service on its global infrastructure; the data is not limited to a
          particular country. The data may be processed in countries where Google or its sub-processors have facilities,
          including the USA. The purpose is to deliver the notification to the device. Bank-transfer notifications do not
          contain the amount, IBAN, description text or customer name. Order notifications contain the amount. The
          notification sent to the broadcaster about a customer&apos;s password reset request contains the
          customer&apos;s name. A live-stream post notification contains the post&apos;s text (its first 140 characters),
          and a &quot;live stream started&quot; notification contains the stream&apos;s title. The title of notifications
          sent to customers contains the broadcaster&apos;s name.
        </li>
        <li>
          Brevo (Brevo SAS, France), email delivery: the recipient address and content of the account, password and
          license emails sent to broadcasters. Brevo hosts data in data centers in France and Belgium; its sub-processors
          include companies located in the USA. The purpose is delivering the email.
        </li>
        <li>
          YouTube Data API (YouTube LLC, USA): the YouTube username or channel address entered in the registration form
          is looked up with YouTube by our server to find and verify the channel. If the channel is found and the buyer
          confirms it, the channel ID is recorded (Section 1.3); the &quot;YouTube ile bağlan&quot;
          (&quot;Connect with YouTube&quot;) flow is described in Section 2.2. If the channel is found, the
          channel&apos;s profile picture is loaded into the buyer&apos;s browser directly from Google&apos;s server. In
          doing so, the buyer&apos;s IP address and browser information go to Google. The purpose is for the buyer to
          see that they have selected the right channel and for the record to be linked to the right channel.
        </li>
        <li>
          Instagram and Facebook Graph API (Meta Platforms Ireland Limited, Ireland, and Meta Platforms, Inc., USA).
          When a broadcaster connects the desktop application to an Instagram or Facebook account, the one-time
          authorization code issued by Meta is sent to Meta through our server. The access token received in return is
          passed to the broadcaster&apos;s computer; the server does not store it. If a buyer uses the
          &quot;Facebook ile devam et&quot; (&quot;Continue with Facebook&quot;) button on the registration form, the
          buyer&apos;s authorization code is also sent from our server to Meta. The buyer&apos;s Facebook ID and display
          name are received from Meta; only the name is recorded, and the access token is discarded immediately. The
          data is processed in Meta&apos;s data centers abroad, including in the USA. The purpose is connecting the
          account and verifying the buyer&apos;s name.
        </li>
        <li>
          WhatsApp Business Platform (Meta Platforms Ireland Limited, Ireland), only for broadcasters who connect a
          WhatsApp line. Messages and files received on or sent from that line, and the other party&apos;s phone number,
          pass through Meta (Section 1.7). The data is processed in Meta&apos;s data centers abroad, including in the
          USA. The purpose is to let the broadcaster correspond over this line. Without a connected line, this transfer
          does not take place.
        </li>
      </ul>

      <h3>1.6. The broadcaster&apos;s customer records (copy on the server)</h3>
      <p>
        A copy of the customer records in the broadcaster&apos;s desktop application is also kept on the {BRAND} server.
        The purpose is to keep the records the same on all of the broadcaster&apos;s computers and in the broadcaster
        panel (synchronisation). The copy is also used to link a customer app account to the broadcaster&apos;s record
        and for bank-transfer matching (Section 1.4). The SMS consent status of the phone numbers in the copy that have
        no SMS consent record is looked up in the Message Management System (İYS) through Netgsm. This happens once when
        the broadcaster&apos;s SMS (Netgsm) account is verified, and then automatically every day. Numbers that have
        consent in İYS are added to the SMS consent records (Section 5); numbers without consent are not recorded and
        are looked up again the next day. Records are created, for example, in these ways: a comment converted into an
        order, a giveaway, blacklisting from the chat, the registration form or the customer app.
      </p>
      <p>The copy contains:</p>
      <ul>
        <li>The platform and username (on YouTube, the channel ID), and the display name</li>
        <li>Full name, phone, email and address (including province and district)</li>
        <li>Turkish national ID number (stored encrypted on the server)</li>
        <li>
          If &quot;Kurumsal&quot; (&quot;Corporate&quot;) was chosen as the invoice type, invoice details: company name
          (trade name), tax ID number or, for a sole proprietorship, Turkish national ID number (stored encrypted on
          the server), tax office, the statement that they are an e-invoice taxpayer, whether the billing address is
          the same as the shipping address and, if it differs, the billing address (including province and district)
        </li>
        <li>WhatsApp and SMS consent</li>
        <li>Blacklist status and reason, and the broadcaster&apos;s notes</li>
        <li>
          A group key linking the same person&apos;s records on different platforms, and the recipient-pays shipping
          mark
        </li>
      </ul>
      <p>
        The broadcaster is the data controller for this data; {BRAND} keeps the records on the broadcaster&apos;s
        behalf. The records are seen by the broadcaster and its authorised employees. For broadcasters with a bank
        connection, an {BRAND} administrator sees customers&apos; usernames and names on the bank-transfer matching page
        (Section 1.4). An {BRAND} administrator can also open the backups uploaded to the server by the desktop
        application on an administration page and see the customer, order, live-stream and giveaway records in them;
        each opening is recorded.
      </p>
      <p>
        If more than one record is created for the same person (for example, on two computers), the records are merged
        into one. The personal data of the merged record is deleted. Its username remains so that data later arriving
        for the old record is routed to the right record; the broadcaster&apos;s note and blacklist status are not
        deleted either. The retention period is given in Section 5.
      </p>

      <h3>1.7. WhatsApp messages (for broadcasters who connect a line)</h3>
      <p>
        A broadcaster can connect their own WhatsApp Business line to {BRAND} from the panel or through
        an {BRAND} administrator. None of the data flows in this section take place unless a line is connected. If a
        line is connected, messages received on or sent from that line pass through Meta&apos;s WhatsApp Business
        Platform and are stored on the {BRAND} server (Section 1.5). This includes messages the broadcaster sends from
        the panel, from the desktop application, through automatic notifications or from the WhatsApp Business app on
        their phone. Stored: the other party&apos;s phone number and WhatsApp profile name, the text, time and delivery
        status of messages, the labels the broadcaster gives the chat, and the person&apos;s marketing message
        preference. Photos, videos, audio and documents in chats are stored in Cloudflare R2. Receipt details (sender
        name, amount, date and reference number) are read from incoming PDF documents; they do not become a payment
        record automatically. A message from a person whose phone number is not visible is not stored; only a counter
        with the user ID given by Meta is kept.
      </p>
      <p>
        If the line is connected so that it is also used with the WhatsApp Business app on the phone, Meta may also send
        past chats and contact names from the phone&apos;s address book. Past messages are stored, but their files are
        not downloaded; a name from the address book is only added to an existing chat whose profile name is not known.
        When the line is connected from the panel, the broadcaster&apos;s browser loads Meta&apos;s script and opens its
        sign-in window; in doing so, the IP address and browser information go to Meta. The data controller for this
        data is the broadcaster who owns the line; {BRAND} processes it on the broadcaster&apos;s behalf. The messages
        are seen by the broadcaster and the employees to whom the broadcaster has given access to the WhatsApp section.
        An {BRAND} administrator can also see the chats read-only for support. The data is kept until the
        broadcaster&apos;s account is deleted and is deleted with the account (Section 5). Disconnecting the line and a
        deletion request from the customer app do not delete these messages.
      </p>

      <h2>2. YouTube API usage</h2>
      <p>
        {BRAND} uses the YouTube Data API v3 in two separate flows. {BRAND}'s use
        of information received from YouTube APIs adheres to the{' '}
        <a href="https://developers.google.com/terms/api-services-user-data-policy" target="_blank" rel="noreferrer">
          Google API Services User Data Policy
        </a>, including the <strong>Limited Use</strong> requirements.
      </p>

      <h3>2.1. Desktop application (broadcaster&apos;s own account)</h3>
      <p>OAuth scopes requested:</p>
      <ul>
        <li>
          <code>https://www.googleapis.com/auth/youtube</code> — to read channel info
          (display name, profile picture) and live-chat messages
        </li>
        <li>
          <code>https://www.googleapis.com/auth/youtube.force-ssl</code> — for delete
          and ban moderation actions, executed only when the user explicitly clicks
          inside the application
        </li>
      </ul>
      <p>Data obtained via the YouTube API in the desktop flow:</p>
      <ul>
        <li>Is processed on the user&apos;s own machine</li>
        <li>
          Except as described in Section 1.2, is not transmitted to {BRAND} servers. The text of comments converted into
          orders, and the channel ID and display name of the viewer who wrote the comment, joined a giveaway or was
          blacklisted, are transferred to the server with the order and customer records (Section 1.6). The encrypted
          backups that the desktop application uploads to the server also contain these records (Section 5)
        </li>
        <li>
          This data on the server is seen by the broadcaster and its authorised employees; an {BRAND} administrator can
          also see it on the bank-transfer matching page and on the administration page used to open desktop backups
          (Sections 1.4 and 1.6)
        </li>
        <li>Is not used for advertising, profiling, or training machine-learning models</li>
        <li>Is not sold or transferred to third parties</li>
      </ul>
      <p>
        OAuth refresh tokens are stored on the user's machine, encrypted with the
        Windows Data Protection API (DPAPI). Users may revoke this access at any time
        via{' '}
        <a href="https://myaccount.google.com/permissions" target="_blank" rel="noreferrer">
          https://myaccount.google.com/permissions
        </a>.
      </p>

      <h3>2.2. Registration form &quot;YouTube ile bağlan&quot; (&quot;Connect with YouTube&quot;; buyer&apos;s own channel)</h3>
      <p>
        On the buyer registration form (Section 1.3), a buyer may optionally connect their YouTube channel with the
        &quot;YouTube ile bağlan&quot; (&quot;Connect with YouTube&quot;) button, by signing in with their Google
        account. This flow requests a single OAuth scope:
      </p>
      <ul>
        <li>
          <code>https://www.googleapis.com/auth/youtube.readonly</code> — used for one server-side call
          to <code>channels.list(mine=true)</code>. Of the response, only the title, handle (customUrl) and channel ID
          of the buyer&apos;s <strong>own</strong> channel are taken. The other channel information in the response (for
          example, the description and the address of the profile picture) is discarded immediately without being used.
          No subscriptions, playlists, videos, analytics or any other data are read; nothing is ever posted, modified or
          deleted.
        </li>
      </ul>
      <p>In this flow:</p>
      <ul>
        <li>
          The OAuth access token is used once, server-side, and immediately discarded —
          we store <strong>no</strong> access or refresh tokens
        </li>
        <li>
          The retrieved handle and channel ID are stored as part of that buyer&apos;s own registration; the channel
          title is only shown on the form. They are seen by the broadcaster the buyer is registering with and its
          authorised employees; an {BRAND} administrator can also see them on administration pages (Sections 1.4 and
          1.6). Retention: Section 5, &quot;Buyer information from the registration form&quot; and
          &quot;The copy of the broadcaster&apos;s customer records on the server&quot;
        </li>
        <li>The data is not used for advertising, profiling, or training machine-learning models, and is not sold or transferred to third parties</li>
        <li>
          Buyers may revoke the app&apos;s access at any time via{' '}
          <a href="https://myaccount.google.com/permissions" target="_blank" rel="noreferrer">
            https://myaccount.google.com/permissions
          </a>{' '}
          and may request deletion of their registration as described in Section 6
        </li>
      </ul>
      <p>
        {BRAND} uses YouTube API Services. Google&apos;s processing of user data is governed
        by the <strong>Google Privacy Policy</strong>{' '}
        (<a href="https://policies.google.com/privacy" target="_blank" rel="noreferrer">
          http://www.google.com/policies/privacy
        </a>).
      </p>

      <h2>3. Browser extension (TikTok only)</h2>
      <p>
        Live-stream chat for YouTube, Instagram and Facebook is read through the
        platforms&apos; official APIs. Because TikTok does not offer an open public
        API, OrderDeck uses a Chrome/Edge browser extension for TikTok only. The
        extension only:
      </p>
      <ul>
        <li>Reads chat messages from the live-stream page the user opens</li>
        <li>Forwards messages over a local WebSocket connection to the desktop app</li>
        <li>Sends chat messages to no other destination</li>
        <li>
          Downloads up-to-date settings that help it find messages on the TikTok page from the {BRAND} server about
          every 10 minutes. This request carries no chat data; the IP address and browser information of the request go
          into the server access logs (Section 5)
        </li>
      </ul>

      <h2>4. Cookies and site analytics</h2>
      <p>
        The <strong>orderdeckapp.com</strong> website does not currently use third-party
        analytics or advertising cookies. Only standard server access logs (IP, request
        path, user agent) from our Caddy reverse proxy are kept, and they are deleted
        within 30 days.
      </p>

      <h2>5. Data retention</h2>
      <ul>
        <li>
          Account data (email, license, data controller details and their earlier versions): until the account is
          deleted. Invoice and payment records for the license fee are kept in accounting records for the period
          required by tax and commercial law. These periods are 5 years under the Tax Procedure Law (Art. 253) and 10
          years under the Turkish Commercial Code (Art. 82). These records are not deleted when the account is deleted
        </li>
        <li>
          Buyer information from the registration form (the form record on the server): until the broadcaster&apos;s
          account is deleted. The submitter&apos;s IP address and browser information are deleted from the form record
          after 90 days; if SMS consent was given, this information remains longer in the SMS consent records (below). A
          deletion request from the customer app does not delete this record. The form data is also entered into the
          broadcaster&apos;s customer record (next item)
        </li>
        <li>
          The copy of the broadcaster&apos;s customer records on the server (Section 1.6): until the broadcaster&apos;s
          account is deleted. When a deletion request from the customer app is carried out, the full name, display name,
          phone, email, address, Turkish national ID number, invoice details and consents are deleted in the records
          linked to the person&apos;s account. The username, the broadcaster&apos;s notes, the blacklist status, the
          group key and the recipient-pays mark remain. The deletion decision is also passed on to the
          broadcaster&apos;s computers. The personal data of a merged record is deleted when it is merged
        </li>
        <li>
          SMS consent records (registration form, customer app and İYS lookup; Section 1.6): the current consent record
          (phone number and consent status) is kept while the broadcaster&apos;s SMS account remains open. When the
          broadcaster&apos;s SMS account is closed or the broadcaster&apos;s account is deleted (departure), this record
          is deleted 30 days later; if the account was deleted, it may be deleted earlier. The proof records of
          consents, refusals and İYS notifications (phone number, time, IP address, browser information and İYS&apos;s
          response) are kept until the departure and deleted 3 years after it. Old consent and proof records whose
          broadcaster cannot be determined are not deleted automatically. A deletion request from the customer app does
          not delete these records; it withdraws the consent (refusal) for each linked broadcaster and records this too,
          with the same information
        </li>
        <li>
          Order and payment records (the copy on the server): until the broadcaster&apos;s account is deleted. When a
          deletion request from the customer app is carried out, the display name (nickname) and comment text in the
          orders are deleted. In the payment records, the payer&apos;s name, the payment recipient&apos;s details read
          from the receipt (name and IBAN) and the receipt file are also deleted. The username, product code, price,
          amount, date and bank reference remain as financial records. A one-way hash of the receipt remains, to prevent
          the same receipt from being uploaded again. Deleted information remains in backups taken earlier until that
          backup is deleted (see the backup items below)
        </li>
        <li>
          Bank account transactions (Section 1.4): the copy of the record sent by the bank is kept for 30 days. The
          description text of a transfer not linked to a customer (including a question awaiting an answer) and the
          reasoning text of the matching are also kept for 30 days. The rest of the transaction and the matching result
          are kept for 180 days. The rest consists of the amount, date, transaction code and type, bank reference number,
          masked IBAN and IBAN hash, and the description and reasoning text of a transfer linked to a customer. The
          matching result includes the closing reason and note. The periods run from the transaction date. A transaction
          that reaches {BRAND} late is kept for at least 7 days after it is received. Deletion runs automatically every
          day
        </li>
        <li>
          The payment record created for an approved transfer (including who approved it and when) and the amount applied
          to payment requests: part of the broadcaster&apos;s order and payment records. It remains even if the bank
          transaction is deleted and is kept until the broadcaster&apos;s account is deleted
        </li>
        <li>
          A learned link between an IBAN and a customer (only the IBAN hash and masked form): 12 months from the
          transaction date of the last transfer that verified the link. If the link is removed earlier (for example, if an
          approval is undone), if the data subject&apos;s deletion request is carried out or if the broadcaster&apos;s
          account is deleted, it is deleted at that moment
        </li>
        <li>
          The decision status of an IBAN (only with the IBAN hash; that it was linked to more than one customer, that it
          was disputed, and the date of the last transfer from that IBAN): 12 months from the transaction date of the last
          transfer. If that IBAN&apos;s link to a customer lasts longer, until the link is deleted
        </li>
        <li>
          The record of evaluations and decisions on transfers (including the related shipment decisions) and the record
          of viewing the bank-transfer lists: 24 months from the day they were recorded; these records remain even if the
          transaction is deleted on day 180. The record contains who carried out the action, when and from which
          application. It also contains the suggested or selected customer, the related payment and payment request, the
          approved amount and the selected reason. The record contains no names, IBANs, description texts or notes. The
          records relating to the approval of a payment that was approved by bank transfer and remains approved are kept
          after 24 months as well, as long as the payment remains approved. Customer information is deleted from these
          records; who approved it and when remains
        </li>
        <li>
          The broadcaster&apos;s own IBAN and account holder name entered in the desktop application&apos;s payment
          settings (in plain form): until the broadcaster changes or deletes this setting, or until the
          broadcaster&apos;s account is deleted. The IBAN is used to check that a receipt uploaded by a customer was
          paid to the broadcaster&apos;s account. The account holder name is only recorded; it is not used for anything
          else on the server
        </li>
        <li>
          The account record in the bank connection (bank, currency and masked IBAN; for an approved account also the IBAN
          hash and Obifin&apos;s notification note): as long as the bank connection lasts. When the connection ends, the
          masked IBAN, hash and note are deleted 30 days later, together with the bank data below. The remaining record
          (bank, currency, the account&apos;s ID at Obifin and the approval information) stays until the connection is
          removed. When the connection is removed or the broadcaster&apos;s account is deleted, the record is deleted
          entirely
        </li>
        <li>
          When the bank connection ends (the license expires or the connection is stopped): the bank data held by{' '}
          {BRAND} (transactions, matching results, IBAN links and IBAN status) is deleted 30 days later. For a connection
          stopped because the license expired, it is not deleted if the license is renewed within this period. Decision
          records are deleted at the end of the 24-month period above. Deletion of the copy held by Obifin is requested
          from Obifin in writing
        </li>
        <li>
          Requests about bank transactions (Section 6): the IBAN hash in the request is deleted when the request is
          closed, and the shortened IBAN 30 days after closing. The record of the request (its type, dates, verification
          method and outcome) is kept as proof that the request was handled. The applicant&apos;s name is not kept in
          this record
        </li>
        <li>
          Encrypted nightly backups of the server database: 30 days (Section 1.5). Information deleted on the server
          remains in backups taken earlier until that backup is deleted
        </li>
        <li>
          Backups uploaded to the server by the desktop application (an encrypted copy of the application&apos;s local
          database; it contains the broadcaster&apos;s customer, order, payment, shipping and giveaway records): as new
          backups arrive, the last 5 backups are kept and older ones are deleted. In addition, the first backup of each
          month is kept for 12 months; the broadcaster&apos;s newest backup is not deleted by this rule. If the
          broadcaster stops uploading backups, its last 5 backups remain until its account is deleted. The copy in
          Cloudflare R2 is synchronised with the server every night; a backup deleted from the server is also deleted
          from R2 in this synchronisation. If the number of backups on the server falls below half of the number in R2
          (for example, when an account with many backups is deleted), the synchronisation stops as a safeguard. The
          deletion in R2 is then completed with an administrator&apos;s manual approval. When the broadcaster&apos;s
          account is deleted, all of its backups are deleted. Information deleted through a deletion request remains in
          backups taken earlier until that backup is deleted
        </li>
        <li>
          Receipts uploaded by customers from the customer app (PDF file; may contain the names of the payer and the
          payment recipient, IBANs, amount, date and bank reference): until the customer&apos;s deletion request is
          carried out or the broadcaster&apos;s account is deleted. The files are stored in Cloudflare R2. The full text
          read from the receipt is deleted 30 days after submission. In the record of the submission, the IP address and
          browser information are deleted after 90 days. The rest of the record remains even if the broadcaster&apos;s
          account is deleted. It contains the submission time and outcome, suspicion flags, the confidence level of the
          receipt reading, and its link to the person&apos;s app account, to the broadcaster&apos;s license and to the
          payment
        </li>
        <li>
          Product photos (uploaded by the broadcaster in the panel; Cloudflare R2): until the broadcaster deletes the
          photo or the product. A photo left without being added to a product is deleted in the daily clean-up, at least
          24 hours after it was uploaded. Photos are deleted at the latest when the broadcaster&apos;s account is
          deleted
        </li>
        <li>
          Photos and videos of live-stream posts (Cloudflare R2): until the broadcaster deletes the post. The file of a
          post that is not pinned is deleted automatically 30 days after the post was created. The file of a pinned post
          stays while it is pinned; when it is unpinned, the same 30-day period applies, and if that period has passed,
          the file stays for 1 more day. The text of the post remains on the server until the broadcaster&apos;s account
          is deleted. The files are deleted at the latest when the broadcaster&apos;s account is deleted
        </li>
        <li>
          WhatsApp messages (only for broadcasters who connect a line; Section 1.7): until the broadcaster&apos;s
          account is deleted. Disconnecting the line and a deletion request from the customer app do not delete these
          messages. Files in chats are stored in Cloudflare R2 and are deleted with the account
        </li>
        <li>
          Deletion requests from the customer app: the phone number in the request is deleted 30 days after the request
          is processed. The record of the request (its dates and a summary of the deletion carried out) is kept as proof
          that the request was handled
        </li>
        <li>Server access logs: 30 days</li>
        <li>
          Security and audit records (sign-in, session renewal and sign-out events; data exports; license, employee and
          administrative actions): 24 months from the date of the record. The records may contain the broadcaster&apos;s
          email address and the name and email address of an employee who was added or deleted. Audit records remain
          until the 24 months are over, even if the broadcaster&apos;s account is deleted. Session records (when a
          session was opened, renewed and closed) are kept until the account is deleted. The IP address in these records
          is deleted after 90 days
        </li>
        <li>
          Live-stream chat messages: only while the application is open
          (except the text of comments converted into an order/label — that
          text is retained as part of the order record, for as long as the
          order record itself)
        </li>
        <li>OAuth tokens: until the user revokes consent (stored on user's machine)</li>
      </ul>

      <h2>6. User rights</h2>
      <p>
        Under{' '}
        <a href="https://www.kvkk.gov.tr/Icerik/6649/Personal-Data-Protection-Law" target="_blank" rel="noreferrer">
          Article 11 of Türkiye&apos;s Personal Data Protection Law No. 6698 (KVKK)
        </a>, you have the following rights, which you exercise by applying to the relevant data controller:
      </p>
      <ul>
        <li>to learn whether your personal data is processed</li>
        <li>to request information about it if it has been processed</li>
        <li>to learn the purpose of the processing and whether the data is used in line with that purpose</li>
        <li>to know the third parties in Türkiye or abroad to whom your data is transferred</li>
        <li>to request correction if your data is incomplete or inaccurate</li>
        <li>
          to request erasure or destruction of your data under the conditions in Article 7 of the KVKK (including full
          account closure)
        </li>
        <li>
          to request that corrections and erasures be notified to the third parties to whom your data was transferred
        </li>
        <li>
          to object to a result against you that arises solely from the analysis of your data by automated systems
        </li>
        <li>to claim compensation if you suffer damage because your data was processed unlawfully</li>
      </ul>
      <p>
        You may submit your request in writing to our postal address, Gazi Mah. Yeşilırmak Cad. No:172 Kepez/ANTALYA,
        Türkiye. You may also submit it to our registered electronic mail (KEP) address, emarglobal@hs01.kep.tr, or with
        a secure electronic signature or mobile signature. Alternatively, you may write
        to <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a> from an email address that you have previously given
        us and that is registered in our system. We conclude requests within 30 days at the latest and reply in writing
        or by email.
      </p>
      <p>
        You may submit requests about bank account transactions (Section 1.4) to the broadcaster you paid or work for, or
        directly to us; we conclude requests we receive together with the broadcaster. Banks&apos; own records are the
        banks&apos; responsibility; {BRAND} cannot change or delete them.
      </p>

      <h2>7. Data security</h2>
      <p>
        Transit is encrypted with TLS 1.2+. Backups are stored encrypted with AES-256. JWT
        tokens are signed with a secure secret. That said, no method of internet
        transmission is 100% secure; you are also responsible for keeping your password
        confidential.
      </p>

      <h2>8. Children</h2>
      <p>
        {BRAND} is not intended for users under 18. We do not knowingly collect data
        from anyone under 18.
      </p>

      <h2>9. Policy changes</h2>
      <p>
        When this policy is updated, the "Effective date" at the top changes. For
        material changes, we notify registered users by email.
      </p>

      <h2>10. Contact</h2>
      <p>
        For any privacy-related question:{' '}
        <a href={`mailto:${CONTACT_EMAIL}`}>{CONTACT_EMAIL}</a>
      </p>
    </LegalLayout>
  );
}
