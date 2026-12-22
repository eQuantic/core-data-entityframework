using eQuantic.Core.Data.EntityFramework.Relational.Repository;
using eQuantic.Core.Data.EntityFramework.RowLocks.Tests;
using eQuantic.Core.Data.EntityFramework.Repository.Read;
using eQuantic.Core.Data.EntityFramework.SqlServer.Repository;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;

namespace eQuantic.Core.Data.EntityFramework.SqlServer.Tests;

/// <summary>The row locks against a real SQL Server: the <c>UPDLOCK, ROWLOCK[, READPAST]</c> table hint.</summary>
[TestFixture]
public sealed class SqlServerRowLockTests : RowLockScenarios
{
    private readonly MsSqlContainer _server = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    // A database of its own rather than master, created as Entity Framework creates one: with READ_COMMITTED_SNAPSHOT
    // on, under which READPAST is the hint with rules.
    private string ConnectionString =>
        new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(_server.GetConnectionString()) { InitialCatalog = "row_locks" }
            .ConnectionString;

    protected override bool LocksByClause => false;

    protected override Task StartServerAsync() => _server.StartAsync();

    [OneTimeTearDown]
    public async Task StopServerAsync() => await _server.DisposeAsync();

    protected override void UseServer(DbContextOptionsBuilder builder) => builder.UseSqlServer(ConnectionString);

    protected override void SplitQueries(DbContextOptionsBuilder builder) => builder.UseSqlServer(
        ConnectionString, sqlServer => sqlServer.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery));

    protected override RelationalUnitOfWork<DbContext> NewUnitOfWork(DbContext context) =>
        new DefaultUnitOfWork(Services, context);

    public sealed class Price : IEntity<int>
    {
        public int Id { get; set; }

        public decimal Amount { get; set; }

        public int GetKey() => Id;

        public void SetKey(int key) => Id = key;
    }

    private sealed class PricesContext(DbContextOptions<PricesContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var price = builder.Entity<Price>();
            price.ToTable("prices", table => table.IsTemporal());
            price.Property(x => x.Id).ValueGeneratedNever();
            price.Property(x => x.Amount).HasPrecision(18, 2);
        }
    }

    [Test]
    public async Task A_temporal_table_is_read_with_its_hidden_period()
    {
        var connection = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "prices" };
        await using var context = new PricesContext(
            new DbContextOptionsBuilder<PricesContext>().UseSqlServer(connection.ConnectionString).Options);
        await context.Database.EnsureCreatedAsync();
        context.Add(new Price { Id = 1, Amount = 9.5m });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var unitOfWork = new DefaultUnitOfWork(Services, context);
        await unitOfWork.BeginTransactionAsync();

        var price = await new AsyncQueryableReadRepository<Price, int>(unitOfWork)
            .GetFirstAsync(new QueryOptions<Price>().ForUpdate());

        Assert.That(price.Amount, Is.EqualTo(9.5m));
        Assert.That(context.Entry(price).Property<DateTime>("PeriodStart").CurrentValue, Is.Not.EqualTo(default(DateTime)));
    }
}
