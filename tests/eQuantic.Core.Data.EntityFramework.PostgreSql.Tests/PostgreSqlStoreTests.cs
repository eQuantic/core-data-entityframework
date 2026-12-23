using eQuantic.Core.Data.EntityFramework.PostgreSql.Repository;
using eQuantic.Core.Data.EntityFramework.Relational.Repository;
using eQuantic.Core.Data.EntityFramework.Relational.Tests;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace eQuantic.Core.Data.EntityFramework.PostgreSql.Tests;

/// <summary>The store scenarios against a real PostgreSQL.</summary>
[TestFixture]
public sealed class PostgreSqlStoreTests : StoreScenarios
{
    private readonly PostgreSqlContainer _server = new PostgreSqlBuilder("postgres:16-alpine").Build();

    protected override Task StartServerAsync() => _server.StartAsync();

    [OneTimeTearDown]
    public async Task StopServerAsync() => await _server.DisposeAsync();

    protected override void UseServer(DbContextOptionsBuilder builder, string database, bool retry = false) =>
        builder.UseNpgsql(
            new NpgsqlConnectionStringBuilder(_server.GetConnectionString()) { Database = database }.ConnectionString,
            npgsql => _ = retry ? npgsql.EnableRetryOnFailure() : npgsql);

    protected override RelationalUnitOfWork<DbContext> NewUnitOfWork(DbContext context) =>
        new DefaultUnitOfWork(Services, context);

    protected override string CreateProcedure =>
        "CREATE PROCEDURE bump(k int) LANGUAGE sql AS 'UPDATE jobs SET attempts = attempts + 1 WHERE id = k'";

    protected override string CreateFunction =>
        "CREATE FUNCTION jobs_after(k int) RETURNS SETOF jobs LANGUAGE sql AS 'SELECT * FROM jobs WHERE id > k'";

    protected override string Collation => "C";

    protected override string OtherCollation => "POSIX";

    protected override string TextType => "text";

    protected override string Recollate(string table, string column, string type, string collation) =>
        $"ALTER TABLE {table} ALTER COLUMN {column} TYPE {type} COLLATE \"{collation}\"";

    protected override void ConfigureTypes(EntityTypeBuilder<Document> document)
    {
        document.Property(x => x.Code).HasColumnType("varchar(20)");
        document.Property(x => x.Size).HasColumnType("int8");
        document.Property(x => x.Signed).HasColumnType("bool");
        document.Property(x => x.Seen).HasColumnType("timestamptz(3)");
        document.Property<string[]>("Tags").HasColumnType("varchar(10)[]");
        document.Property<DateTime[]>("Visits").HasColumnType("timestamptz(3)[]");
        document.Property<DateOnly>("Day");
        document.Property<TimeOnly>("Hour").HasColumnType("time(3)");
        document.Property<string>("Data").HasColumnType("jsonb");
        document.Property<double>("Weight").HasColumnType("float8");
    }
}
