namespace OrderDeck.LicenseServer.Services.Backup;

public sealed record BackupSummary(
    int TotalSessions,
    int TotalLabels,
    int TotalUniqueCustomers,
    decimal TotalRevenue,
    decimal AvgRevenuePerSession,
    decimal AvgRevenuePerCustomer,
    TopSession? HighestSession,
    TopCustomer? TopCustomer);

public sealed record TopSession(string? Title, DateTimeOffset? StartedAt, decimal Total);

/// <param name="Username">Müşterinin gösterilen tanıtıcısı (<c>CustomerHandle.For</c>): YouTube kanal kimliği yerine
/// yedekteki görünen ad; öbür müşterilerde kullanıcı adının kendisi.</param>
public sealed record TopCustomer(string Username, decimal Total, int LabelCount);
