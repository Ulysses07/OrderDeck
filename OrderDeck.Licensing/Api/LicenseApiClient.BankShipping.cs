using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.Licensing.Api;

public sealed partial class LicenseApiClient
{
    private const string BankShippingStepsPath = BankTransfersPath + "/shipping-steps";

    public Task<BankApiResult<ShippingStepListDto>> GetBankShippingStepsAsync(
        Guid licenseId, CancellationToken ct, long? expectedAuthGeneration = null) =>
        SendBankAsync<ShippingStepListDto>(licenseId, HttpMethod.Get,
            $"{BankShippingStepsPath}?state=pending", ct,
            isValid: list => list.Items.All(item => item is not null && item.Id != Guid.Empty
                && HasNoNulls(item.AllowedDecisions)),
            expectedAuthGeneration: expectedAuthGeneration);

    public Task<BankApiResult<ShippingCandidatesDto>> GetBankShippingCandidatesAsync(
        Guid licenseId, Guid stepId, CancellationToken ct, long? expectedAuthGeneration = null) =>
        SendBankAsync<ShippingCandidatesDto>(licenseId, HttpMethod.Get,
            $"{BankShippingStepsPath}/{stepId:D}/candidates", ct,
            isValid: candidates => HasNoNulls(candidates.Streams) && HasNoNulls(candidates.Orders),
            expectedAuthGeneration: expectedAuthGeneration);

    public Task<BankApiResult<ShippingDecideResultDto>> DecideBankShippingStepAsync(
        Guid licenseId, Guid stepId, ShippingDecideRequest request, long expectedAuthGeneration, CancellationToken ct,
        Func<bool>? canRetry = null) =>
        SendBankAsync<ShippingDecideResultDto>(licenseId, HttpMethod.Post,
            $"{BankShippingStepsPath}/{stepId:D}/decide", ct, request, expectedAuthGeneration: expectedAuthGeneration, canRetry: canRetry);
}
