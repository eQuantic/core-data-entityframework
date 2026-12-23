using eQuantic.Core.Data.EntityFramework.MySql.Repository;
using eQuantic.Core.Data.EntityFramework.Relational.Repository;
using eQuantic.Core.Data.EntityFramework.Relational.Tests;
using eQuantic.Core.Data.Evolution;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Testcontainers.MariaDb;
using Testcontainers.MySql;

namespace eQuantic.Core.Data.EntityFramework.MySql.Tests;

/// <summary>What MySQL and MariaDB have in common, and the scenarios that are only theirs.</summary>
public abstract class MySqlFamilyScenarios : StoreScenarios
{
    protected abstract string ConnectionString { get; }

    protected abstract ServerVersion Version { get; }

    // MySQL has no schemas.
    protected override string? Schema => null;

    protected override void UseServer(DbContextOptionsBuilder builder, string database, bool retry = false) =>
        builder.UseMySql(
            new MySqlConnectionStringBuilder(ConnectionString) { UserID = "root", Database = database }.ConnectionString,
            Version, mySql => _ = retry ? mySql.EnableRetryOnFailure() : mySql);

    protected override RelationalUnitOfWork<DbContext> NewUnitOfWork(DbContext context) =>
        new DefaultUnitOfWork(Services, context);

    protected override string CreateProcedure =>
        "CREATE PROCEDURE bump(k int) UPDATE jobs SET attempts = attempts + 1 WHERE id = k";

    protected override string? CreateFunction => null;

    protected override string Collation => "utf8mb4_bin";

    protected override string OtherCollation => "utf8mb4_unicode_ci";

    protected override string TextType => "longtext NULL";

    protected override string Recollate(string table, string column, string type, string collation) =>
        $"ALTER TABLE {table} MODIFY {column} {type.Replace(" NULL", "")} COLLATE {collation} {(type.EndsWith(" NULL") ? "NULL" : "NOT NULL")}";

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

    public sealed class Ticket
    {
        public int Id { get; set; }

        public string Code { get; set; } = "";

        public string? Data { get; set; }

        public Guid Owner { get; set; }

        public DayOfWeek Day { get; set; }

        public byte[]? Content { get; set; }
    }

    private sealed class TicketContext(DbContextOptions options, Action<ModelBuilder> configure) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var ticket = builder.Entity<Ticket>();
            ticket.ToTable("tickets");
            ticket.Property(x => x.Code).HasMaxLength(20);
            ticket.Property(x => x.Data).HasColumnType("json");
            ticket.Property(x => x.Day).HasConversion<string>();
            configure(builder);
        }
    }

    private async Task<DbContext> NewTicketsAsync(Action<ModelBuilder> configure)
    {
        // A provider of its own for each model: Entity Framework keeps one model for a type of context.
        var builder = new DbContextOptionsBuilder<TicketContext>().EnableServiceProviderCaching(false);
        UseServer(builder, $"tickets_{Guid.NewGuid():N}");
        var context = new TicketContext(builder.Options, configure);
        await context.Database.EnsureCreatedAsync();
        return context;
    }

    private static readonly Action<ModelBuilder> OfTheModel = builder => builder.UseCollation("utf8mb4_bin");

    private static readonly Action<ModelBuilder> OfTheTable = builder => builder.Entity<Ticket>().UseCollation("utf8mb4_bin");

    // The provider gives the columns the collation of their table or of their model, so that is what they declare.
    [Test]
    public async Task A_collation_the_model_or_the_table_declares_is_its_columns([Values] bool table)
    {
        await using var context = await NewTicketsAsync(table ? OfTheTable : OfTheModel);
        Assert.That(await DriftAsync(context), Is.Empty);

        await context.Database.ExecuteSqlRawAsync(Recollate("tickets", "Code", "varchar(20)", OtherCollation));

        var finding = (await DriftAsync(context)).Single();
        Assert.That(finding.Kind, Is.EqualTo(DriftKind.TypeDiffers));
        Assert.That(finding.Expected, Is.EqualTo("varchar(20) collate utf8mb4_bin"));
    }

    // The provider leaves it out when it creates the column, and the model still has it.
    [Test]
    public async Task A_json_column_takes_no_collation_from_the_model([Values("model", "table", "column")] string declaredOn)
    {
        await using var context = await NewTicketsAsync(builder =>
        {
            var ticket = builder.Entity<Ticket>();
            _ = declaredOn switch
            {
                "model" => (object)builder.UseCollation(OtherCollation),
                "table" => ticket.UseCollation(OtherCollation),
                _ => ticket.Property(x => x.Data).UseCollation(OtherCollation),
            };
        });

        Assert.That(await DriftAsync(context), Is.Empty);
    }

    [Test]
    public async Task The_collation_the_provider_gives_a_guid_was_not_declared()
    {
        await using var context = await NewTicketsAsync(_ => { });

        // As a table made by hand has it.
        await context.Database.ExecuteSqlRawAsync(Recollate("tickets", "Owner", "char(36)", OtherCollation));

        Assert.That(await DriftAsync(context), Is.Empty);
    }

    /// <summary>Collations the server takes by a name and gives back by another.</summary>
    protected abstract string[] Aliases { get; }

    [Test]
    public async Task Another_name_of_the_same_collation_is_not_drift()
    {
        foreach (var alias in Aliases)
        {
            await using var context = await NewTicketsAsync(builder =>
            {
                var code = builder.Entity<Ticket>().Property(x => x.Code).UseCollation(alias);
                _ = alias.StartsWith("utf8_") ? code.HasCharSet("utf8") : code;
            });

            Assert.That(await DriftAsync(context), Is.Empty, alias);
        }
    }
}

/// <summary>The store scenarios against a real MySQL.</summary>
[TestFixture]
public sealed class MySqlStoreTests : MySqlFamilyScenarios
{
    private readonly MySqlContainer _server = new MySqlBuilder("mysql:8.0").Build();

    protected override Task StartServerAsync() => _server.StartAsync();

    [OneTimeTearDown]
    public async Task StopServerAsync() => await _server.DisposeAsync();

    protected override string ConnectionString => _server.GetConnectionString();

    protected override ServerVersion Version => new MySqlServerVersion("8.0.36");

    protected override string[] Aliases => ["utf8_unicode_ci"];
}

/// <summary>The store scenarios against a real MariaDB.</summary>
[TestFixture]
public sealed class MariaDbStoreTests : MySqlFamilyScenarios
{
    private readonly MariaDbContainer _server = new MariaDbBuilder("mariadb:11.4").Build();

    protected override Task StartServerAsync() => _server.StartAsync();

    [OneTimeTearDown]
    public async Task StopServerAsync() => await _server.DisposeAsync();

    protected override string ConnectionString => _server.GetConnectionString();

    protected override ServerVersion Version => new MariaDbServerVersion("11.4.0");

    // The second goes with any character set, whose name the server puts before it.
    protected override string[] Aliases => ["utf8_unicode_ci", "uca1400_as_cs"];
}
