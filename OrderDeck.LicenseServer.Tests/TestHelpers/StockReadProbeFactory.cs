using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>Her sınama kendi sorgu önbelleğiyle başlar. InMemory'de deftere ilk başvuruyu gözler.</summary>
internal sealed class StockReadProbeFactory : ApiFactory
{
    private readonly Probe _probe = new();
    public bool LedgerRead => _probe.LedgerRead;
    public IReadOnlyList<Type> CountReads => _probe.CountReads;

    protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
    {
        ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
    };

    protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(_probe);

    private sealed class Probe : ExpressionVisitor, IQueryExpressionInterceptor
    {
        public bool LedgerRead { get; private set; }
        public List<Type> CountReads { get; } = [];

        public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
        {
            Visit(queryExpression);
            return queryExpression;
        }

        public override Expression? Visit(Expression? node)
        {
            if (node?.Type == typeof(IQueryable<StockMovement>)) LedgerRead = true;
            if (node is EntityQueryRootExpression root)
            {
                var type = root.EntityType.ClrType;
                if (type == typeof(Order) || type == typeof(Shipment) || type == typeof(StockMovement))
                    CountReads.Add(type);
            }
            return base.Visit(node);
        }
    }
}
