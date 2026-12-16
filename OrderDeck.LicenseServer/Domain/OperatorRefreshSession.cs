namespace OrderDeck.LicenseServer.Domain;

public sealed class OperatorRefreshSession
{
    public Guid Id { get; set; }
    public Guid OperatorId { get; set; }
    public Guid LicenseId { get; set; }
    public Guid CustomerId { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}
