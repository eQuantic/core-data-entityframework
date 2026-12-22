using eQuantic.Core.Data.EntityFramework.PostgreSql.Repository;
using eQuantic.Core.Data.EntityFramework.Relational.Repository;
using eQuantic.Core.Data.EntityFramework.RowLocks.Tests;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;

namespace eQuantic.Core.Data.EntityFramework.PostgreSql.Tests;

/// <summary>The row locks against a real PostgreSQL: <c>FOR UPDATE OF … [SKIP LOCKED]</c>.</summary>
[TestFixture]
public sealed class PostgreSqlRowLockTests : RowLockScenarios
{
    private readonly PostgreSqlContainer _server = new PostgreSqlBuilder("postgres:16-alpine").Build();

    protected override Task StartServerAsync() => _server.StartAsync();

    [OneTimeTearDown]
    public async Task StopServerAsync() => await _server.DisposeAsync();

    protected override void UseServer(DbContextOptionsBuilder builder) => builder.UseNpgsql(_server.GetConnectionString());

    protected override void SplitQueries(DbContextOptionsBuilder builder) => builder.UseNpgsql(
        _server.GetConnectionString(), npgsql => npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery));

    protected override RelationalUnitOfWork<DbContext> NewUnitOfWork(DbContext context) =>
        new DefaultUnitOfWork(Services, context);
}
