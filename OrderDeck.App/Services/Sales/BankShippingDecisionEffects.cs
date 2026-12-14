using System.Collections.Concurrent;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.Services.Sales;

/// <summary>Sunucuda başarıyla tamamlanan banka kargo kararının yerel etkileri.</summary>
public sealed class BankShippingDecisionEffects
{
    private readonly IBankStateSource _bankState;
    private readonly CustomerRepository _customers;
    private readonly Func<Customer, decimal, Func<bool>, PaymentRequestResult> _openShippingWon;
    private readonly ConcurrentDictionary<(Scope Scope, Guid RequestId), byte> _handled = new();

    public BankShippingDecisionEffects(
        IBankStateSource bankState, CustomerRepository customers, PaymentRequestService paymentRequests)
        : this(bankState, customers, paymentRequests.OpenShippingWonWhatsApp) { }

    internal BankShippingDecisionEffects(
        IBankStateSource bankState, CustomerRepository customers,
        Func<Customer, decimal, Func<bool>, PaymentRequestResult> openShippingWon)
    {
        _bankState = bankState;
        _customers = customers;
        _openShippingWon = openShippingWon;
    }

    /// <summary>
    /// Yalnız başarılı HTTP cevabıyla çağrılır. Kapsam isteğin gönderildiği anda doğrulanan gözlemdir.
    /// Dönen metin varsa kararın ardından operatöre bilgi olarak gösterilir.
    /// </summary>
    public string? Apply(BankStateObservation scope, Guid requestId, ShippingDecideResultDto result)
    {
        bool IsCurrent() => _bankState.IsBankPostIdentityCurrent(scope);

        var expected = new Scope(scope);
        if (requestId == Guid.Empty || scope.Bank is not { WpfScopeVerified: true }
            || expected.LicenseId == Guid.Empty || expected.AccountId == Guid.Empty || expected.ReplicaId == Guid.Empty
            || !IsCurrent() || !_handled.TryAdd((expected, requestId), 0))
            return null;

        if (result.Shipped || string.IsNullOrWhiteSpace(result.CustomerKey))
            return null;

        var recipientPays = result.Decision == "recipient-pays";
        if (!recipientPays && (result.Decision != "ship-now" || result.Stored
            || result.ShipmentId is not { } shipmentId || shipmentId == Guid.Empty))
            return null;
        if (!recipientPays && (result.ShippedPool is null or < 0m))
            return "Kargolanan tutar doğrulanamadığı için WhatsApp açılamadı.";

        var missingCustomer = recipientPays
            ? "Müşteri bu bilgisayarda bulunamadığı için alıcı ödemeli işareti kurulamadı."
            : "Müşteri bu bilgisayarda bulunamadığı için WhatsApp açılamadı.";

        try
        {
            var person = _customers.GetPaymentPerson(result.CustomerKey);
            var customerId = person.LeasedId;
            if (!IsCurrent())
                return null;
            if (!person.Members.Any(member => member.Id == customerId && !member.Purged))
                return missingCustomer;

            if (recipientPays)
            {
                if (_customers.TrySetRecipientPaysActiveIfPresent(result.CustomerKey, customerId, true,
                        write => _bankState.IsBankPostIdentityCurrent(scope, write)))
                    return null;
                return IsCurrent() ? missingCustomer : null;
            }

            var customer = _customers.GetById(customerId);
            var currentPerson = _customers.GetPaymentPerson(result.CustomerKey);
            if (!IsCurrent())
                return null;
            if (customer is null || currentPerson.LeasedId != customerId
                || !currentPerson.Members.Any(member => member.Id == customerId && !member.Purged))
                return missingCustomer;

            return _openShippingWon(customer, result.ShippedPool!.Value, IsCurrent) switch
            {
                PaymentRequestResult.Opened or PaymentRequestResult.Blocked => null,
                PaymentRequestResult.PhoneRequired => "Müşterinin geçerli telefon numarası olmadığı için WhatsApp açılamadı.",
                _ => "WhatsApp açılamadı.",
            };
        }
        catch (Exception)
        {
            // Sunucu kararı kaydedildi. Yerel hata, aynı isteğin tekrar açılmasına yol açmaz.
            if (!IsCurrent())
                return null;
            return recipientPays ? "Alıcı ödemeli işareti kurulamadı." : "WhatsApp açılamadı.";
        }
    }

    private readonly record struct Scope(Guid LicenseId, long LicenseGeneration, Guid AccountId, long AuthGeneration,
        Guid ReplicaId)
    {
        public Scope(BankStateObservation observation)
            : this(observation.LicenseId, observation.LicenseGeneration, observation.AccountId,
                observation.AuthGeneration, observation.ReplicaId) { }
    }
}
