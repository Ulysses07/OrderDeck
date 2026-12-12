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
    private readonly Func<Customer, decimal, PaymentRequestResult> _openShippingWon;
    private readonly ConcurrentDictionary<(Scope Scope, Guid RequestId), byte> _handled = new();

    public BankShippingDecisionEffects(
        IBankStateSource bankState, CustomerRepository customers, PaymentRequestService paymentRequests)
        : this(bankState, customers, paymentRequests.OpenShippingWonWhatsApp) { }

    internal BankShippingDecisionEffects(
        IBankStateSource bankState, CustomerRepository customers,
        Func<Customer, decimal, PaymentRequestResult> openShippingWon)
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
        var expected = new Scope(scope);
        if (requestId == Guid.Empty || scope.Bank is not { WpfScopeVerified: true }
            || expected.LicenseId == Guid.Empty || expected.AccountId == Guid.Empty || expected.ReplicaId == Guid.Empty
            || !IsCurrent(expected) || !_handled.TryAdd((expected, requestId), 0))
            return null;

        if (result.Shipped || string.IsNullOrWhiteSpace(result.CustomerKey))
            return null;

        var recipientPays = result.Decision == "recipient-pays";
        var pool = result.Pool;
        if (!recipientPays && (result.Decision != "ship-now" || result.Stored
            || result.ShipmentId is not { } shipmentId || shipmentId == Guid.Empty || pool is null || pool < 0m))
            return null;

        var missingCustomer = recipientPays
            ? "Müşteri bu bilgisayarda bulunamadığı için alıcı ödemeli işareti kurulamadı."
            : "Müşteri bu bilgisayarda bulunamadığı için WhatsApp açılamadı.";

        try
        {
            var person = _customers.GetPaymentPerson(result.CustomerKey);
            var customerId = person.LeasedId;
            if (!IsCurrent(expected))
                return null;
            if (!person.Members.Any(member => member.Id == customerId && !member.Purged))
                return missingCustomer;

            if (recipientPays)
            {
                _customers.SetRecipientPaysActive(customerId, true);
                return null;
            }

            var customer = _customers.GetById(customerId);
            if (!IsCurrent(expected))
                return null;
            if (customer is null)
                return missingCustomer;

            return _openShippingWon(customer, pool!.Value) switch
            {
                PaymentRequestResult.Opened => null,
                PaymentRequestResult.PhoneRequired => "Müşterinin geçerli telefon numarası olmadığı için WhatsApp açılamadı.",
                _ => "WhatsApp açılamadı.",
            };
        }
        catch (Exception)
        {
            // Sunucu kararı kaydedildi. Yerel hata, aynı isteğin tekrar açılmasına yol açmaz.
            if (!IsCurrent(expected))
                return null;
            return recipientPays ? "Alıcı ödemeli işareti kurulamadı." : "WhatsApp açılamadı.";
        }
    }

    private bool IsCurrent(Scope expected) =>
        _bankState.CurrentBankState is { Bank.WpfScopeVerified: true } current && new Scope(current) == expected;

    private readonly record struct Scope(Guid LicenseId, long LicenseGeneration, Guid AccountId, long AuthGeneration,
        Guid ReplicaId)
    {
        public Scope(BankStateObservation observation)
            : this(observation.LicenseId, observation.LicenseGeneration, observation.AccountId,
                observation.AuthGeneration, observation.ReplicaId) { }
    }
}
