using eQuantic.Core.Data.EntityFramework.MySql.Repository;
using eQuantic.Core.Data.EntityFramework.Relational.Repository;
using eQuantic.Core.Data.EntityFramework.RowLocks.Tests;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MariaDb;
using Testcontainers.MySql;

namespace eQuantic.Core.Data.EntityFramework.MySql.Tests;

/// <summary>The row locks against a real MySQL: <c>FOR UPDATE OF … [SKIP LOCKED]</c>.</summary>
[TestFixture]
public sealed class MySqlRowLockTests : RowLockScenarios
{
    private readonly MySqlContainer _server = new MySqlBuilder("mysql:8.0").Build();

    protected override string? Schema => null;

    protected override Task StartServerAsync() => _server.StartAsync();

    [OneTimeTearDown]
    public async Task StopServerAsync() => await _server.DisposeAsync();

    protected override void UseServer(DbContextOptionsBuilder builder) =>
        builder.UseMySql(_server.GetConnectionString(), new MySqlServerVersion("8.0.36"));

    protected override void SplitQueries(DbContextOptionsBuilder builder) => builder.UseMySql(
        _server.GetConnectionString(), new MySqlServerVersion("8.0.36"),
        mySql => mySql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery));

    protected override RelationalUnitOfWork<DbContext> NewUnitOfWork(DbContext context) =>
        new DefaultUnitOfWork(Services, context);
}

/// <summary>The row locks against a real MariaDB, which has no <c>OF</c>: <c>FOR UPDATE [SKIP LOCKED]</c>.</summary>
[TestFixture]
public sealed class MariaDbRowLockTests : RowLockScenarios
{
    private readonly MariaDbContainer _server = new MariaDbBuilder("mariadb:11.4").Build();

    protected override bool LocksOnlyTheEntity => false;

    protected override string? Schema => null;

    protected override Task StartServerAsync() => _server.StartAsync();

    [OneTimeTearDown]
    public async Task StopServerAsync() => await _server.DisposeAsync();

    protected override void UseServer(DbContextOptionsBuilder builder) =>
        builder.UseMySql(_server.GetConnectionString(), new MariaDbServerVersion("11.4.0"));

    protected override void SplitQueries(DbContextOptionsBuilder builder) => builder.UseMySql(
        _server.GetConnectionString(), new MariaDbServerVersion("11.4.0"),
        mySql => mySql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery));

    protected override RelationalUnitOfWork<DbContext> NewUnitOfWork(DbContext context) =>
        new DefaultUnitOfWork(Services, context);
}
