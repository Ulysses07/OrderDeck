using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.Licensing.Api;

public sealed partial class LicenseApiClient
{
    public Task<BankApiResult<BankDecisionResultDto>> ConfirmBankTransferAsync(
        Guid licenseId, Guid transferId, BankConfirmRequest request, long expectedAuthGeneration, CancellationToken ct,
        Func<bool>? canRetry = null) =>
        SendBankAsync<BankDecisionResultDto>(licenseId, HttpMethod.Post,
            $"{BankTransfersPath}/{transferId:D}/confirm", ct, request, expectedAuthGeneration: expectedAuthGeneration, canRetry: canRetry);

    public Task<BankApiResult<BankDecisionResultDto>> DeclineBankTransferAsync(
        Guid licenseId, Guid transferId, BankDecisionRequest request, long expectedAuthGeneration, CancellationToken ct,
        Func<bool>? canRetry = null) =>
        SendBankAsync<BankDecisionResultDto>(licenseId, HttpMethod.Post,
            $"{BankTransfersPath}/{transferId:D}/decline", ct, request, expectedAuthGeneration: expectedAuthGeneration, canRetry: canRetry);

    public Task<BankApiResult<BankDecisionResultDto>> DismissBankTransferAsync(
        Guid licenseId, Guid transferId, BankDismissRequest request, long expectedAuthGeneration, CancellationToken ct,
        Func<bool>? canRetry = null) =>
        SendBankAsync<BankDecisionResultDto>(licenseId, HttpMethod.Post,
            $"{BankTransfersPath}/{transferId:D}/dismiss", ct, request, expectedAuthGeneration: expectedAuthGeneration, canRetry: canRetry);

    public Task<BankApiResult<BankDecisionResultDto>> RestoreBankTransferAsync(
        Guid licenseId, Guid transferId, BankDecisionRequest request, long expectedAuthGeneration, CancellationToken ct,
        Func<bool>? canRetry = null) =>
        SendBankAsync<BankDecisionResultDto>(licenseId, HttpMethod.Post,
            $"{BankTransfersPath}/{transferId:D}/restore", ct, request, expectedAuthGeneration: expectedAuthGeneration, canRetry: canRetry);
}
