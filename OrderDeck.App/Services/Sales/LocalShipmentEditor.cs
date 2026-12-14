using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;

namespace OrderDeck.App.Services.Sales;

/// <summary>
/// Yerel kargo işlemleri (spec 2026-10-13 §5.3, mod Off yolu) çağıranın iş parçacığında biter.
/// Elle gir'de <see cref="SalesEditRouter"/> kip denetimini aynı yazma işlemine verir.
/// Hazırlık reddi sonuçta döner, bağlama hatası çağırana iletilir.
/// </summary>
public sealed class LocalShipmentEditor(ShipmentService shipments, CustomerRepository? customers = null) : IShipmentEditor
{
    public Task<SalesShipmentStepResult> RunLocalManualShipmentAsync(
        string customerId, ShipmentDirective directive, long? modeSeenAt, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(AttachManualShipment(customerId, directive));
    }

    internal SalesShipmentStepResult AttachManualShipment(string customerId, ShipmentDirective directive,
        Func<DbWrite, LocalShipmentRejection?>? checkMode = null)
    {
        LocalShipmentRejection? rejection = null;
        var writeStarted = false;
        var committed = false;
        var labelsAttached = false;
        bool Prepare(DbWrite write)
        {
            writeStarted = true;
            rejection = checkMode?.Invoke(write);
            if (rejection is not null) return false;
            if (directive != ShipmentDirective.RecipientPays) return true;

            try
            {
                customers?.SetRecipientPaysActive(customerId, true, write);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                rejection = new LocalShipmentRejection("Kaydetme başarısız. Alıcı ödemeli müşteri işareti yazılamadı.");
                return false;
            }
        }

        ShipmentDecisionContext? threshold;
        string? warning = null;
        try
        {
            if (!shipments.TryAttachAfterPayment(customerId, directive, Prepare, out threshold,
                    onCommitted: attached =>
                    {
                        committed = true;
                        labelsAttached = attached;
                    }))
                return new SalesShipmentStepResult(null, null, []) { LocalRejection = rejection };
        }
        catch (Exception) when (!writeStarted)
        {
            return new SalesShipmentStepResult(null, null, [])
            {
                LocalRejection = new LocalShipmentRejection("Kaydetme başarısız. Kargo kaydı başlatılamadı."),
            };
        }
        catch (Exception) when (committed)
        {
            // Boş dosya da kalıcıdır. Yalnız gerçekten bağlanan etiketler için bağlama bildir.
            threshold = null;
            warning = SalesCommandMessages.LocalThresholdUnavailable(labelsAttached);
        }
        return new SalesShipmentStepResult(threshold, warning, []) { LocalCommitted = true, AttachApplied = labelsAttached };
    }

    public Task<SalesShipmentStepResult> RunDekontShipmentStepAsync(
        string customerId, ShipmentDirective directive, CancellationToken ct = default) =>
        Task.FromResult(SalesShipmentStepResult.Local(shipments.AttachAfterPayment(customerId, directive)));

    public Task<SalesShipmentDecisionResult> DecideShipmentAsync(
        string shipmentId, ShipmentDecision decision, CancellationToken ct = default)
    {
        var updated = shipments.ApplyDecision(shipmentId, decision, out var pooled);
        return Task.FromResult(new SalesShipmentDecisionResult(updated, pooled, null, []));
    }
}
