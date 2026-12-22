using eQuantic.Core.Data.EntityFramework.MySql.Repository;
using eQuantic.Core.Data.EntityFramework.Relational.Repository;
using eQuantic.Core.Data.EntityFramework.Relational.Tests;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Testcontainers.MariaDb;
using Testcontainers.MySql;

namespace eQuantic.Core.Data.EntityFramework.MySql.Tests;

/// <summary>The store scenarios against a real MySQL.</summary>
[TestFixture]
public sealed class MySqlStoreTests : StoreScenarios
{
    private readonly MySqlContainer _server = new MySqlBuilder("mysql:8.0").Build();

    // MySQL has no schemas.
    protected override string? Schema => null;

    protected override Task StartServerAsync() => _server.StartAsync();

    [OneTimeTearDown]
    public async Task StopServerAsync() => await _server.DisposeAsync();

    protected override void UseServer(DbContextOptionsBuilder builder, string database, bool retry = false) =>
        builder.UseMySql(
            new MySqlConnectionStringBuilder(_server.GetConnectionString()) { UserID = "root", Database = database }.ConnectionString,
            new MySqlServerVersion("8.0.36"), mySql => _ = retry ? mySql.EnableRetryOnFailure() : mySql);

    protected override RelationalUnitOfWork<DbContext> NewUnitOfWork(DbContext context) =>
        new DefaultUnitOfWork(Services, context);

    protected override string CreateProcedure =>
        "CREATE PROCEDURE bump(k int) UPDATE jobs SET attempts = attempts + 1 WHERE id = k";

    protected override string? CreateFunction => null;

    protected override void ConfigureTypes(EntityTypeBuilder<Document> document)
    {
        document.Property(x => x.Code).HasColumnType("varchar(20)");
        document.Property(x => x.Size).HasColumnType("bigint(20)");
        document.Property<int>("Pages").HasColumnType("int");
        document.Property<short>("Shelf");
        document.Property<uint>("Copies");
        document.Property<double>("Weight");
        document.Property<DateOnly>("Day");
    }
}

/// <summary>The store scenarios against a real MariaDB.</summary>
[TestFixture]
public sealed class MariaDbStoreTests : StoreScenarios
{
    private readonly MariaDbContainer _server = new MariaDbBuilder("mariadb:11.4").Build();

    // MySQL has no schemas.
    protected override string? Schema => null;

    protected override Task StartServerAsync() => _server.StartAsync();

    [OneTimeTearDown]
    public async Task StopServerAsync() => await _server.DisposeAsync();

    protected override void UseServer(DbContextOptionsBuilder builder, string database, bool retry = false) =>
        builder.UseMySql(
            new MySqlConnectionStringBuilder(_server.GetConnectionString()) { UserID = "root", Database = database }.ConnectionString,
            new MariaDbServerVersion("11.4.0"), mySql => _ = retry ? mySql.EnableRetryOnFailure() : mySql);

    protected override RelationalUnitOfWork<DbContext> NewUnitOfWork(DbContext context) =>
        new DefaultUnitOfWork(Services, context);

    protected override string CreateProcedure =>
        "CREATE PROCEDURE bump(k int) UPDATE jobs SET attempts = attempts + 1 WHERE id = k";

    protected override string? CreateFunction => null;

    protected override void ConfigureTypes(EntityTypeBuilder<Document> document)
    {
        document.Property(x => x.Code).HasColumnType("varchar(20)");
        document.Property(x => x.Size).HasColumnType("bigint(20)");
        document.Property<int>("Pages").HasColumnType("int");
        document.Property<short>("Shelf");
        document.Property<uint>("Copies");
        document.Property<double>("Weight");
        document.Property<DateOnly>("Day");
    }
}
