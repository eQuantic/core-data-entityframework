using eQuantic.Core.Data.EntityFramework.Relational.Repository;
using eQuantic.Core.Data.EntityFramework.Relational.Tests;
using eQuantic.Core.Data.EntityFramework.SqlServer.Repository;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;

namespace eQuantic.Core.Data.EntityFramework.SqlServer.Tests;

/// <summary>The store scenarios against a real SQL Server.</summary>
[TestFixture]
public sealed class SqlServerStoreTests : StoreScenarios
{
    private readonly MsSqlContainer _server = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    protected override Task StartServerAsync() => _server.StartAsync();

    [OneTimeTearDown]
    public async Task StopServerAsync() => await _server.DisposeAsync();

    protected override void UseServer(DbContextOptionsBuilder builder, string database, bool retry = false) =>
        builder.UseSqlServer(
            new SqlConnectionStringBuilder(_server.GetConnectionString()) { InitialCatalog = database }.ConnectionString,
            sqlServer => _ = retry ? sqlServer.EnableRetryOnFailure() : sqlServer);

    protected override RelationalUnitOfWork<DbContext> NewUnitOfWork(DbContext context) =>
        new DefaultUnitOfWork(Services, context);

    protected override string CreateProcedure =>
        "CREATE PROCEDURE bump @k int AS UPDATE jobs SET attempts = attempts + 1 WHERE id = @k";

    protected override string CreateFunction =>
        "CREATE FUNCTION jobs_after(@k int) RETURNS TABLE AS RETURN (SELECT * FROM dbo.jobs WHERE id > @k)";

    protected override string Function => "dbo.jobs_after";

    protected override string Collation => "Latin1_General_100_BIN2";

    protected override string OtherCollation => "Latin1_General_100_CS_AS";

    protected override string TextType => "nvarchar(max) NULL";

    protected override string Recollate(string table, string column, string type, string collation) =>
        $"ALTER TABLE {table} ALTER COLUMN {column} {type.Replace(" NULL", "")} COLLATE {collation} {(type.EndsWith(" NULL") ? "NULL" : "NOT NULL")}";

    private sealed class DefaultContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder) =>
            builder.Entity<Account>().Property<string>("Owner").UseCollation("DATABASE_DEFAULT");
    }

    [Test]
    public async Task The_collation_of_the_database_asked_for_by_name_is_not_drift()
    {
        var builder = new DbContextOptionsBuilder<DefaultContext>();
        UseServer(builder, $"default_{Guid.NewGuid():N}");
        await using var context = new DefaultContext(builder.Options);
        await context.Database.EnsureCreatedAsync();

        Assert.That(await DriftAsync(context), Is.Empty);
    }

    protected override void ConfigureTypes(EntityTypeBuilder<Document> document)
    {
        document.Property(x => x.Code).HasColumnType("varchar(20)");
        document.Property(x => x.Content).HasMaxLength(16);
        document.Property(x => x.Seen).HasColumnType("datetimeoffset(7)");
        document.Property<byte[]>("Version").IsRowVersion();
        document.Property<byte[]>("Stamp").HasColumnType("binary(8)");
        document.Property<DateOnly>("Day");
        document.Property<TimeOnly>("Hour").HasPrecision(2);
        document.Property<double>("Weight");
        document.Property<float>("Height");
    }
}
