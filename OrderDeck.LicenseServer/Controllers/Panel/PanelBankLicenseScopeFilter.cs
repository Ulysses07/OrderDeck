using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Primitives;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>Yetkili ve başlık taşıyan isteği, model bağlamasından önce kiracının panel lisansına bağlar.</summary>
public sealed class PanelBankLicenseScopeFilter(BankTransferReader reader) : IAsyncResourceFilter
{
    private const string Header = "X-OrderDeck-Bank-License";
    private static readonly object VerifiedLicenseKey = new();

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var httpContext = context.HttpContext;
        // Bölüm, sahip ve sürüm reddi bu filtreden önce yetki aşamasında döner (PanelAccessFilter); kapıyı geçmemiş bir
        // istek yine de buraya ulaşırsa başlık sorgulanmaz, lisans aranmaz.
        if (!httpContext.Request.Headers.TryGetValue(Header, out var values)
            || !PanelAccessFilter.IsAllowed(context))
        {
            await next();
            return;
        }

        if (await VerifyAsync(httpContext, values) is not { } verified)
        {
            context.Result = new NotFoundResult();
            return;
        }

        httpContext.Items[VerifiedLicenseKey] = verified;
        await next();
    }

    private async Task<Guid?> VerifyAsync(HttpContext context, StringValues values)
    {
        if (values.Count != 1 || !Guid.TryParse(values[0], out var expected) || expected == Guid.Empty)
            return null;

        var selected = await reader.BankLicenseAsync(context.User.GetTenantCustomerId(), context.RequestAborted);
        return selected == expected ? selected : null;
    }

    internal static Guid? VerifiedLicenseId(HttpContext context) =>
        context.Items.TryGetValue(VerifiedLicenseKey, out var verified) && verified is Guid licenseId ? licenseId : null;

    internal static Task<Guid?> ResolveAsync(HttpContext context, BankTransferReader reader, CancellationToken ct) =>
        VerifiedLicenseId(context) is { } licenseId
            ? Task.FromResult<Guid?>(licenseId)
            : reader.BankLicenseAsync(context.User.GetTenantCustomerId(), ct);
}
