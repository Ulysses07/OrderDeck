namespace OrderDeck.LicenseServer.Domain;

public sealed class OperatorRefreshToken
{
    public string TokenHash { get; set; } = "";
    public Guid SessionId { get; set; }
    public OperatorRefreshSession Session { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}
