using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.Licensing.Api
{
    public sealed partial class LicenseApiClient
    {
        public Task<BankApiResult<BankRevertResultDto>> RevertBankTransferAsync(
            Guid licenseId, Guid transferId, BankRevertRequest request, long expectedAuthGeneration, CancellationToken ct) =>
            SendBankAsync<BankRevertResultDto>(licenseId, HttpMethod.Post,
                $"{BankTransfersPath}/{transferId:D}/revert", ct, request, expectedAuthGeneration: expectedAuthGeneration);

        public Task<BankApiResult<AllocationReverseResultDto>> ReverseBankAllocationAsync(
            Guid licenseId, Guid allocationId, AllocationReverseRequest request, long expectedAuthGeneration, CancellationToken ct) =>
            SendBankAsync<AllocationReverseResultDto>(licenseId, HttpMethod.Post,
                $"/api/panel/payment-expectations/allocations/{allocationId:D}/reverse", ct, request,
                expectedAuthGeneration: expectedAuthGeneration);
    }
}

namespace OrderDeck.Licensing.Api.Models
{
    public sealed record AllocationReverseRequest(Guid? RequestId);

    public sealed record AllocationReverseResultDto(Guid AllocationId, DateTimeOffset ReversedAt);
}
