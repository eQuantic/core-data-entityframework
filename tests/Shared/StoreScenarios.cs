using eQuantic.Core.Data.EntityFramework.Relational.Evolution;
using eQuantic.Core.Data.EntityFramework.Relational.Repository;
using eQuantic.Core.Data.EntityFramework.Relational.Sql;
using eQuantic.Core.Data.EntityFramework.Repository.Read;
using eQuantic.Core.Data.EntityFramework.Repository.Write;
using eQuantic.Core.Data.Evolution;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace eQuantic.Core.Data.EntityFramework.Relational.Tests;

/// <summary>
///     What the unit of work, the repositories and the SQL executor promise, against a real server of every relational
///     provider. Each scenario reads the outcome back through a context of its own: most of the defects they were
///     written for ended without an error, with the wrong rows in the database.
/// </summary>
public abstract class StoreScenarios
{
    public sealed class Job : IEntity<int>
    {
        public int Id { get; set; }

        public int Attempts { get; set; }

        public string? Name { get; set; }

        public List<Step> Steps { get; set; } = [];

        public int GetKey() => Id;

        public void SetKey(int key) => Id = key;
    }

    public sealed class Step
    {
        public int Id { get; set; }

        public int JobId { get; set; }

        /// <summary>Out of every read, by the model's global filter.</summary>
        public bool Hidden { get; set; }

        public List<Log> Logs { get; set; } = [];
    }

    public sealed class Log
    {
        public int Id { get; set; }

        public int StepId { get; set; }
    }

    public sealed class SeatKey
    {
        // Not the order of the primary key, which is by row first.
        public int Number { get; set; }

        public int Row { get; set; }
    }

    public sealed class Seat : IEntity<SeatKey>
    {
        public int Row { get; set; }

        public int Number { get; set; }

        public string? Guest { get; set; }

        public SeatKey GetKey() => new() { Row = Row, Number = Number };

        public void SetKey(SeatKey key) => (Row, Number) = (key.Row, key.Number);
    }

    public sealed class Account : IEntity<int>
    {
        public int Id { get; set; }

        public int Balance { get; set; }

        /// <summary>The concurrency token: a save made with an old one conflicts.</summary>
        public int Version { get; set; }

        public int GetKey() => Id;

        public void SetKey(int key) => Id = key;
    }

    protected sealed class StoreContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Job> Jobs => Set<Job>();

        protected override void OnModelCreating(ModelBuilder builder)
        {
            // Lower case, so that the same raw SQL reads on every engine.
            var job = builder.Entity<Job>();
            job.ToTable("jobs");
            job.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            job.Property(x => x.Attempts).HasColumnName("attempts");
            job.Property(x => x.Name).HasColumnName("name").HasMaxLength(100);
            job.HasMany(x => x.Steps).WithOne().HasForeignKey(x => x.JobId);

            var step = builder.Entity<Step>();
            step.Property(x => x.Id).ValueGeneratedNever();
            step.HasMany(x => x.Logs).WithOne().HasForeignKey(x => x.StepId);
            step.HasQueryFilter(x => !x.Hidden);
            builder.Entity<Log>().Property(x => x.Id).ValueGeneratedNever();

            builder.Entity<Seat>().HasKey(x => new { x.Row, x.Number });

            var account = builder.Entity<Account>();
            account.Property(x => x.Id).ValueGeneratedNever();
            account.Property(x => x.Version).IsConcurrencyToken();
        }
    }

    public class Document
    {
        public int Id { get; set; }

        public string Code { get; set; } = "";

        public string? Title { get; set; }

        public bool Signed { get; set; }

        public long Size { get; set; }

        public decimal Total { get; set; }

        public DateTime At { get; set; }

        public DateTimeOffset Seen { get; set; }

        public Guid Owner { get; set; }

        public byte[]? Content { get; set; }

        public Place From { get; set; } = new();

        public List<Line> Lines { get; set; } = [];
    }

    /// <summary>In the document's own table.</summary>
    public sealed class Contract : Document
    {
        public string? Party { get; set; }
    }

    public sealed class Place
    {
        public string? City { get; set; }
    }

    public sealed class Line
    {
        public string Text { get; set; } = "";
    }

    protected sealed class ArchiveContext(DbContextOptions options, StoreScenarios scenarios) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var document = builder.Entity<Document>();
            document.ToTable("documents", scenarios.Schema);
            document.Property(x => x.Code).UseCollation(scenarios.Collation);
            document.Property(x => x.Title).HasMaxLength(50);
            document.Property(x => x.Total).HasPrecision(12, 4);
            document.Property(x => x.At).HasPrecision(3);
            document.OwnsOne(x => x.From);
            document.OwnsMany(x => x.Lines).ToTable("lines", scenarios.Schema);
            builder.Entity<Contract>();
            scenarios.ConfigureTypes(document);
        }
    }

    protected sealed class MigratedContext(DbContextOptions options) : DbContext(options);

    [DbContext(typeof(MigratedContext))]
    [Migration("20260101000000_First")]
    protected sealed class First : Microsoft.EntityFrameworkCore.Migrations.Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("CREATE TABLE migrated (id int)");
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    protected static IServiceProvider Services { get; } = new NoServices();

    /// <summary>Starts the server that <see cref="UseServer" /> reaches; the fixture that made it disposes it.</summary>
    protected abstract Task StartServerAsync();

    protected abstract void UseServer(DbContextOptionsBuilder builder, string database, bool retry = false);

    protected abstract RelationalUnitOfWork<DbContext> NewUnitOfWork(DbContext context);

    /// <summary>Another schema than the connection's, on the engines that have schemas.</summary>
    protected virtual string? Schema => "archive";

    /// <summary>The columns whose type the engine reports under another name than the one the model may give.</summary>
    protected abstract void ConfigureTypes(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<Document> document);

    /// <summary>The collation the model gives the code of a document, which is not the one its database has by default.</summary>
    protected abstract string Collation { get; }

    /// <summary>One neither the model nor the database has.</summary>
    protected abstract string OtherCollation { get; }

    /// <summary>What gives a column that exists another collation.</summary>
    protected abstract string Recollate(string table, string column, string type, string collation);

    /// <summary>A procedure <c>bump</c> that adds one to the attempts of the job it is given.</summary>
    protected abstract string CreateProcedure { get; }

    /// <summary>A function <c>jobs_after</c> with the jobs whose id is above the one given; null where none returns rows.</summary>
    protected abstract string? CreateFunction { get; }

    protected virtual string Function => "jobs_after";

    [OneTimeSetUp]
    public async Task StartAsync()
    {
        try
        {
            await StartServerAsync();
        }
        catch (Exception exception) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            // A machine without Docker. In CI the same failure is a failure.
            Assert.Ignore($"The test container is unavailable (Docker required): {exception.Message}");
        }

        await using var context = NewContext();
        await context.Database.EnsureCreatedAsync();
        await context.Database.ExecuteSqlRawAsync(CreateProcedure);
        if (CreateFunction is { } function)
        {
            await context.Database.ExecuteSqlRawAsync(function);
        }
    }

    [SetUp]
    public async Task ResetAsync()
    {
        await using var context = NewContext();
        await context.Jobs.ExecuteDeleteAsync();
        await context.Set<Seat>().ExecuteDeleteAsync();
        await context.Set<Account>().ExecuteDeleteAsync();
        context.Add(new Job { Id = 1, Attempts = 5, Name = "first" });
        context.Add(new Account { Id = 1, Balance = 10, Version = 1 });
        await context.SaveChangesAsync();
    }

    private StoreContext NewContext(bool retry = false)
    {
        var builder = new DbContextOptionsBuilder<StoreContext>();
        UseServer(builder, "store", retry);
        return new StoreContext(builder.Options);
    }

    private (StoreContext Context, RelationalUnitOfWork<DbContext> UnitOfWork) NewStore(bool retry = false)
    {
        var context = NewContext(retry);
        return (context, NewUnitOfWork(context));
    }

    /// <summary>The job as the database has it.</summary>
    private Job? Stored(int id = 1)
    {
        using var context = NewContext();
        return context.Jobs.AsNoTracking().SingleOrDefault(x => x.Id == id);
    }

    [Test]
    public async Task UpdateMany_computes_a_value_from_the_row()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        var jobs = unitOfWork.CreateSet<Job>();

        var updated = jobs.UpdateMany(x => x.Id == 1, x => new Job { Attempts = x.Attempts + 1, Name = "again" });
        updated += await jobs.UpdateManyAsync(x => x.Id == 1, x => new Job { Attempts = x.Attempts * 2 });

        Assert.That(updated, Is.EqualTo(2));
        Assert.That(Stored()!.Attempts, Is.EqualTo(12));
        Assert.That(Stored()!.Name, Is.EqualTo("again"));
    }

    [Test]
    public void UpdateMany_refuses_what_it_cannot_write()
    {
        var (context, unitOfWork) = NewStore();
        using var _ = context;

        Assert.Throws<NotSupportedException>(() => unitOfWork.CreateSet<Job>()
            .UpdateMany(x => x.Id == 1, x => new Job { Attempts = 9, Steps = { new Step() } }));
        Assert.That(Stored()!.Attempts, Is.EqualTo(5));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExecuteTransaction_undoes_every_step_when_one_fails(bool retry)
    {
        var (context, unitOfWork) = NewStore(retry);
        await using var _ = context;
        var jobs = unitOfWork.CreateSet<Job>();

        Assert.Throws<InvalidOperationException>(() => unitOfWork.ExecuteTransaction(_ =>
        {
            jobs.UpdateMany(x => x.Id == 1, x => new Job { Attempts = 77 });
            throw new InvalidOperationException("the second step");
        }));
        Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.ExecuteTransactionAsync(async _ =>
        {
            await jobs.UpdateManyAsync(x => x.Id == 1, x => new Job { Attempts = 78 });
            throw new InvalidOperationException("the second step");
        }));

        Assert.That(Stored()!.Attempts, Is.EqualTo(5));
        Assert.That(context.Database.CurrentTransaction, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExecuteTransaction_commits_when_the_operation_returns(bool retry)
    {
        var (context, unitOfWork) = NewStore(retry);
        await using var _ = context;

        unitOfWork.ExecuteTransaction(_ =>
        {
            context.Add(new Job { Id = 2 });
            unitOfWork.Commit();
            unitOfWork.ExecuteNonQuery("UPDATE jobs SET attempts = 6 WHERE id = 1");
        });
        Assert.That(Stored(2), Is.Not.Null);
        Assert.That(Stored()!.Attempts, Is.EqualTo(6));

        await unitOfWork.ExecuteTransactionAsync(_ => unitOfWork.ExecuteCommandAsync("UPDATE jobs SET attempts = 7 WHERE id = 1"));
        Assert.That(Stored()!.Attempts, Is.EqualTo(7));
    }

    [Test]
    public async Task ExecuteTransaction_inside_a_transaction_is_part_of_it()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;

        await unitOfWork.BeginTransactionAsync();
        await unitOfWork.ExecuteTransactionAsync(_ => unitOfWork.ExecuteCommandAsync("UPDATE jobs SET attempts = 7 WHERE id = 1"));
        unitOfWork.ExecuteTransaction(_ => unitOfWork.ExecuteNonQuery("UPDATE jobs SET name = 'x' WHERE id = 1"));
        Assert.That(context.Database.CurrentTransaction, Is.Not.Null, "whoever began it ends it");
        await unitOfWork.RollbackTransactionAsync();

        Assert.That(Stored()!.Attempts, Is.EqualTo(5));
        Assert.That(Stored()!.Name, Is.EqualTo("first"));
    }

    [Test]
    public async Task ExecuteTransaction_leaves_an_operation_to_end_its_own_transaction()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;

        // What an operation had to do while ExecuteTransaction began none.
        await unitOfWork.ExecuteTransactionAsync(async _ =>
        {
            await unitOfWork.BeginTransactionAsync();
            await unitOfWork.ExecuteCommandAsync("UPDATE jobs SET attempts = 7 WHERE id = 1");
            await unitOfWork.CommitTransactionAsync();
        });
        Assert.That(Stored()!.Attempts, Is.EqualTo(7));

        unitOfWork.ExecuteTransaction(_ =>
        {
            unitOfWork.ExecuteNonQuery("UPDATE jobs SET attempts = 8 WHERE id = 1");
            unitOfWork.RollbackTransaction();
        });
        Assert.That(Stored()!.Attempts, Is.EqualTo(7));
    }

    [Test]
    public async Task Commands_run_after_a_transaction_ended()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;

        unitOfWork.BeginTransaction();
        unitOfWork.CommitTransaction();
        unitOfWork.ExecuteNonQuery("UPDATE jobs SET attempts = 6 WHERE id = 1");
        await unitOfWork.BeginTransactionAsync();
        await unitOfWork.RollbackTransactionAsync();
        await unitOfWork.ExecuteCommandAsync("UPDATE jobs SET name = 'after' WHERE id = 1");

        Assert.That(Stored()!.Attempts, Is.EqualTo(6));
        Assert.That(Stored()!.Name, Is.EqualTo("after"));
        Assert.That(unitOfWork.GetTransaction(), Is.Null);
    }

    [Test]
    public async Task Commands_join_the_transaction_of_the_context()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            unitOfWork.ExecuteNonQuery("UPDATE jobs SET attempts = 8 WHERE id = 1");
            Assert.That(unitOfWork.ExecuteRawSql("SELECT attempts FROM jobs", row => row.GetInt32(0)), Is.EqualTo(new[] { 8 }));
            await transaction.RollbackAsync();
        }

        Assert.That(Stored()!.Attempts, Is.EqualTo(5));
    }

    [Test]
    public async Task Commands_join_a_transaction_given_with_UseTransaction_and_leave_it_to_its_owner()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        await context.Database.OpenConnectionAsync();
        await using var transaction = await context.Database.GetDbConnection().BeginTransactionAsync();

        unitOfWork.UseTransaction(transaction);
        unitOfWork.ExecuteNonQuery("UPDATE jobs SET attempts = 8 WHERE id = 1");
        unitOfWork.CommitTransaction();
        await transaction.RollbackAsync();

        Assert.That(Stored()!.Attempts, Is.EqualTo(5));
    }

    [Test]
    public async Task Commands_give_the_connection_back()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        var connection = context.Database.GetDbConnection();

        unitOfWork.ExecuteNonQuery("UPDATE jobs SET attempts = 8 WHERE id = 1");
        unitOfWork.ExecuteCommand("SELECT COUNT(*) FROM jobs");
        unitOfWork.ExecuteRawSql("SELECT id FROM jobs", row => row.GetInt32(0));
        await unitOfWork.ExecuteCommandAsync("UPDATE jobs SET attempts = 8 WHERE id = 1");
        await unitOfWork.ExecuteCommandAsync("SELECT COUNT(*) FROM jobs");
        await unitOfWork.ExecuteRawSqlAsync("SELECT id FROM jobs", row => row.GetInt32(0));
        Assert.Catch(() => unitOfWork.ExecuteNonQuery("UPDATE nothing SET x = 1"));
        Assert.That(connection.State, Is.EqualTo(System.Data.ConnectionState.Closed));

        await context.Database.OpenConnectionAsync();
        unitOfWork.ExecuteNonQuery("UPDATE jobs SET attempts = 8 WHERE id = 1");
        Assert.That(connection.State, Is.EqualTo(System.Data.ConnectionState.Open), "it was open before the command");
    }

    [Test]
    public async Task ExecuteCommand_answers_the_first_value_or_the_rows_it_changed()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;

        Assert.That(unitOfWork.ExecuteCommand("SELECT attempts FROM jobs WHERE id = 1"), Is.EqualTo(5));
        Assert.That(unitOfWork.ExecuteCommand("SELECT attempts FROM jobs WHERE id = 9"), Is.Zero);
        Assert.That(unitOfWork.ExecuteCommand("UPDATE jobs SET attempts = 8 WHERE id = 1"), Is.EqualTo(1));
        Assert.That(await unitOfWork.ExecuteCommandAsync("SELECT MAX(attempts) FROM jobs WHERE id = 9"), Is.Zero, "a null");
        Assert.That(await unitOfWork.ExecuteCommandAsync("UPDATE jobs SET attempts = 9 WHERE id = 1"), Is.EqualTo(1));
        Assert.That(Stored()!.Attempts, Is.EqualTo(9));
    }

    [Test]
    public void Parameters_keep_their_place_and_may_be_null()
    {
        var (context, unitOfWork) = NewStore();
        using var _ = context;

        unitOfWork.ExecuteNonQuery("UPDATE jobs SET name = @name WHERE id = @id",
            o => o.WithParameters(ParamValue.Create("name", null), ParamValue.Create("id", 1)));
        Assert.That(Stored()!.Name, Is.Null);

        unitOfWork.ExecuteNonQuery("UPDATE jobs SET name = {1}, attempts = {0} WHERE id = {2}",
            o => o.WithParameters(1, "{2} '; DROP TABLE jobs; --", 1));
        Assert.That(Stored()!.Name, Is.EqualTo("{2} '; DROP TABLE jobs; --"));
        Assert.That(Stored()!.Attempts, Is.EqualTo(1));

        unitOfWork.ExecuteNonQuery("UPDATE jobs SET name = @Param0, attempts = @Param1 WHERE id = @Param2",
            o => o.WithParameters("x", 1, 1));
        Assert.That(unitOfWork.ExecuteQuery<Job>("SELECT * FROM jobs WHERE id = {0} AND attempts = {1}",
            o => o.WithParameters(1, 1)).Single().Name, Is.EqualTo("x"));
    }

    [Test]
    public async Task A_tag_never_runs()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;

        unitOfWork.ExecuteNonQuery("UPDATE jobs SET attempts = 6 WHERE id = 1",
            o => o.WithTag("report\nDELETE FROM jobs;\r\nDELETE FROM jobs;"));
        Assert.That(Stored()?.Attempts, Is.EqualTo(6));

        Assert.That(unitOfWork.ExecuteQuery<Job>("SELECT * FROM jobs", o => o.WithTag("rows of {0}\nDELETE FROM jobs;")).Count(),
            Is.EqualTo(1));
    }

    [Test]
    public async Task ExecuteProcedure_runs_the_procedure()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;

        unitOfWork.ExecuteProcedure("bump", o => o.WithParameters(1));
        await unitOfWork.ExecuteProcedureAsync("bump", o => o.WithParameters(ParamValue.Create("k", 1)));

        Assert.That(Stored()!.Attempts, Is.EqualTo(7));
    }

    [Test]
    public async Task ExecuteFunction_reads_the_rows_of_the_function()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;

        if (CreateFunction is null)
        {
            Assert.Throws<NotSupportedException>(() => unitOfWork.ExecuteFunction<Job>(Function, o => o.WithParameters(0)));
            return;
        }

        Assert.That(unitOfWork.ExecuteFunction<Job>(Function, o => o.WithParameters(0))?.Id, Is.EqualTo(1));
        Assert.That((await unitOfWork.ExecuteFunctionAsync<Job>(Function, o => o.WithParameters(ParamValue.Create("k", 0))))?.Id,
            Is.EqualTo(1));
        Assert.That(await unitOfWork.ExecuteFunctionAsync<Job>(Function, o => o.WithParameters(1)), Is.Null);
    }

    [Test]
    public async Task RollbackChanges_forgets_everything_not_saved()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        var job = await context.Jobs.SingleAsync(x => x.Id == 1);
        var account = await context.Set<Account>().SingleAsync();
        job.Attempts = 99;
        job.Steps.Add(new Step { Id = 1 });
        context.Add(new Job { Id = 2 });
        context.Remove(account);

        unitOfWork.RollbackChanges();

        Assert.That(job.Attempts, Is.EqualTo(5));
        Assert.That(context.Entry(account).State, Is.EqualTo(EntityState.Unchanged));
        Assert.That(await context.Jobs.FindAsync(2), Is.Null, "the database never had it");
        Assert.That(await unitOfWork.CommitAsync(), Is.Zero);

        // Changed first and removed after.
        job.Attempts = 60;
        context.Remove(job);
        unitOfWork.RollbackChanges();

        Assert.That(job.Attempts, Is.EqualTo(5));
        Assert.That(await unitOfWork.CommitAsync(), Is.Zero);
        Assert.That(Stored()!.Attempts, Is.EqualTo(5));
    }

    [Test]
    public async Task CommitAndRefreshChanges_wins_over_a_newer_version()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        var account = await context.Set<Account>().SingleAsync();

        foreach (var (balance, version) in new[] { (20, 2), (30, 3) })
        {
            await using (var other = NewContext())
            {
                await other.Set<Account>().ExecuteUpdateAsync(set => set.SetProperty(x => x.Version, x => x.Version + 10));
            }

            (account.Balance, account.Version) = (balance, version);
            Assert.That(version == 2 ? unitOfWork.CommitAndRefreshChanges() : await unitOfWork.CommitAndRefreshChangesAsync(),
                Is.EqualTo(1));
        }

        await using var fresh = NewContext();
        Assert.That((await fresh.Set<Account>().SingleAsync()).Balance, Is.EqualTo(30));
    }

    [Test]
    public async Task CommitAndRefreshChanges_reports_a_row_that_is_gone()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        var account = await context.Set<Account>().SingleAsync();
        await using (var other = NewContext())
        {
            await other.Set<Account>().ExecuteDeleteAsync();
        }

        account.Balance = 20;
        Assert.Throws<DbUpdateConcurrencyException>(() => unitOfWork.CommitAndRefreshChanges());
        Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => unitOfWork.CommitAndRefreshChangesAsync());

        context.Remove(account);
        Assert.That(await unitOfWork.CommitAndRefreshChangesAsync(), Is.Zero, "removing it is what both wanted");
    }

    [Test]
    public async Task A_repository_forgets_a_row_added_and_removed()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        var jobs = new WriteRepository<Job>(unitOfWork);
        var job = new Job { Id = 2 };

        jobs.Add(job);
        jobs.Remove(job);
        Assert.That(await unitOfWork.CommitAsync(), Is.Zero);

        jobs.Remove(new Job { Id = 1 });
        Assert.That(await unitOfWork.CommitAsync(), Is.EqualTo(1), "one it does not track is still removed");
        Assert.That(Stored(), Is.Null);
    }

    [Test]
    public async Task TrackItem_keeps_what_is_still_to_be_saved()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        var jobs = new WriteRepository<Job>(unitOfWork);
        var changed = await context.Jobs.SingleAsync(x => x.Id == 1);
        var added = new Job { Id = 2 };

        changed.Attempts = 6;
        jobs.Modify(changed);
        jobs.TrackItem(changed);
        jobs.Add(added);
        jobs.TrackItem(added);
        await unitOfWork.CommitAsync();

        Assert.That(Stored()!.Attempts, Is.EqualTo(6));
        Assert.That(Stored(2), Is.Not.Null);
    }

    [Test]
    public async Task Get_finds_a_row_by_a_composite_key()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        context.AddRange(new Seat { Row = 1, Number = 2, Guest = "here" }, new Seat { Row = 2, Number = 1, Guest = "there" });
        await unitOfWork.CommitAsync();
        context.ChangeTracker.Clear();
        var key = new SeatKey { Row = 1, Number = 2 };

        Assert.That(new QueryableReadRepository<Seat, SeatKey>(unitOfWork).Get(key)?.Guest, Is.EqualTo("here"));
        context.ChangeTracker.Clear();
        Assert.That((await new AsyncQueryableReadRepository<Seat, SeatKey>(unitOfWork).GetAsync(key))?.Guest, Is.EqualTo("here"));
        Assert.That(unitOfWork.CreateSet<Seat>().Find((SeatKey)null!), Is.Null, "no key finds no row, as with a single one");
    }

    [Test]
    public async Task LoadProperties_goes_through_a_collection()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        context.Add(new Step { Id = 1, JobId = 1, Logs = [new Log { Id = 1 }, new Log { Id = 2 }] });
        context.Add(new Step { Id = 2, JobId = 1, Logs = [new Log { Id = 3 }] });
        await unitOfWork.CommitAsync();
        var set = (RelationalSet<Job>)unitOfWork.CreateSet<Job>();

        context.ChangeTracker.Clear();
        var job = await context.Jobs.SingleAsync(x => x.Id == 1);
        set.LoadProperties(job, "Steps.Logs");
        Assert.That(job.Steps.Sum(x => x.Logs.Count), Is.EqualTo(3));

        context.ChangeTracker.Clear();
        job = await context.Jobs.SingleAsync(x => x.Id == 1);
        await set.LoadPropertiesAsync(job, "Steps", "Steps.Logs");
        Assert.That(job.Steps.Sum(x => x.Logs.Count), Is.EqualTo(3));
    }

    [Test]
    public async Task UpdateDatabase_migrates_every_database_it_is_called_for()
    {
        // At the same time, as when an application starts: two databases, and two contexts of the first one.
        var suffix = Guid.NewGuid().ToString("N")[..8];
        string[] databases = [$"first_{suffix}", $"second_{suffix}", $"first_{suffix}"];

        await Task.WhenAll(databases.Select(database => Task.Run(() =>
        {
            using var context = NewMigrated(database);
            NewUnitOfWork(context).UpdateDatabase();
            Assert.That(context.Database.GetPendingMigrations(), Is.Empty, "done when the call returns");
        })));

        foreach (var database in databases)
        {
            await using var context = NewMigrated(database);
            Assert.That(NewUnitOfWork(context).ExecuteCommand("SELECT COUNT(*) FROM migrated"), Is.Zero);
        }
    }

    private MigratedContext NewMigrated(string database)
    {
        var builder = new DbContextOptionsBuilder<MigratedContext>();
        UseServer(builder, database);
        return new MigratedContext(builder.Options);
    }

    private async Task<ArchiveContext> NewArchiveAsync()
    {
        var builder = new DbContextOptionsBuilder<ArchiveContext>();
        UseServer(builder, $"archive_{Guid.NewGuid():N}");
        var context = new ArchiveContext(builder.Options, this);
        await context.Database.EnsureCreatedAsync();
        return context;
    }

    protected static async Task<IReadOnlyList<DriftFinding>> DriftAsync(DbContext context)
    {
        var source = new EntityFrameworkDatabaseSnapshotSource(context);
        return DriftComparer.Compare(source.Expect(), await source.ObserveAsync()).Findings.ToList();
    }

    [Test]
    public async Task A_schema_entity_framework_created_has_no_drift()
    {
        await using var context = await NewArchiveAsync();

        Assert.That(await DriftAsync(context), Is.Empty);
        await using var transaction = await context.Database.BeginTransactionAsync();
        Assert.That(await DriftAsync(context), Is.Empty, "read in the transaction of the context");
    }

    [Test]
    public async Task A_column_missing_from_a_mapped_table_is_drift()
    {
        await using var context = await NewArchiveAsync();
        var table = context.Model.FindEntityType(typeof(Document))!;
        var sql = context.GetService<Microsoft.EntityFrameworkCore.Storage.ISqlGenerationHelper>();
        await context.Database.ExecuteSqlRawAsync(
            $"ALTER TABLE {sql.DelimitIdentifier(table.GetTableName()!, table.GetSchema())} DROP COLUMN {sql.DelimitIdentifier("From_City")}");

        var finding = (await DriftAsync(context)).Single();

        Assert.That(finding.Kind, Is.EqualTo(DriftKind.MissingField));
        Assert.That(finding.Field, Is.EqualTo("From_City"));
    }

    [Test]
    public async Task A_column_that_compares_another_way_than_the_model_says_is_drift()
    {
        await using var context = await NewArchiveAsync();

        await RecollateAsync(context, "Code", "varchar(20)", OtherCollation);

        var finding = (await DriftAsync(context)).Single();
        Assert.That(finding.Kind, Is.EqualTo(DriftKind.TypeDiffers));
        Assert.That(finding.Field, Is.EqualTo("Code"));
        Assert.That(finding.Expected, Does.EndWith($" collate {Collation}"));
        Assert.That(finding.Found, Does.EndWith($" collate {OtherCollation}"));
    }

    [Test]
    public async Task A_column_whose_collation_the_model_leaves_to_the_database_is_not_drift()
    {
        await using var context = await NewArchiveAsync();

        await RecollateAsync(context, "Party", TextType, OtherCollation);

        Assert.That(await DriftAsync(context), Is.Empty);
    }

    /// <summary>What Entity Framework gives a text with no length.</summary>
    protected abstract string TextType { get; }

    private Task RecollateAsync(DbContext context, string column, string type, string collation)
    {
        var table = context.Model.FindEntityType(typeof(Document))!;
        var sql = context.GetService<Microsoft.EntityFrameworkCore.Storage.ISqlGenerationHelper>();
        return context.Database.ExecuteSqlRawAsync(Recollate(
            sql.DelimitIdentifier(table.GetTableName()!, table.GetSchema()), sql.DelimitIdentifier(column), type, collation));
    }

    // ---------------------------------------------------------------- what a global filter hides from an include

    /// <summary>
    ///     An include loads the related rows a read of their entity would return, as on every other engine of
    ///     eQuantic.Core.Data: the filter goes before a shape's limit, and the read's opt-out reaches its includes.
    /// </summary>
    [Test]
    public async Task An_include_leaves_out_what_the_global_filter_hides()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        context.AddRange(new Step { Id = 1, JobId = 1 }, new Step { Id = 2, JobId = 1 }, new Step { Id = 3, JobId = 1, Hidden = true });
        context.Add(new Job { Id = 2, Steps = [new Step { Id = 4, Hidden = true }] });
        await unitOfWork.CommitAsync();
        var jobs = new AsyncQueryableReadRepository<Job, int>(unitOfWork);

        async Task<int[][]> StepsAsync(QueryOptions<Job> options)
        {
            context.ChangeTracker.Clear();
            return (await jobs.GetAllAsync(options.OrderBy(x => x.Id))).Select(x => x.Steps.Select(step => step.Id).Order().ToArray()).ToArray();
        }

        QueryOptions<Job> Newest() => new QueryOptions<Job>().Include(x => x.Steps, steps => steps.OrderByDescending(x => x.Id).Take(1));

        Assert.That(await StepsAsync(new QueryOptions<Job>().Include(x => x.Steps)), Is.EqualTo(new int[][] { [1, 2], [] }));
        Assert.That(await StepsAsync(Newest()), Is.EqualTo(new int[][] { [2], [] }), "a hidden row takes no place in the limit");
        Assert.That(await StepsAsync(new QueryOptions<Job>().Include(x => x.Steps).IgnoringQueryFilters()),
            Is.EqualTo(new int[][] { [1, 2, 3], [4] }));
        Assert.That(await StepsAsync(Newest().IgnoringQueryFilters()), Is.EqualTo(new int[][] { [3], [4] }));
    }

    // ---------------------------------------------------------------- what a negated filter answers over a null

    /// <summary>
    ///     A test over a null is false, so its negation is true and the row stays, as C# answers and as every other
    ///     engine of eQuantic.Core.Data does. SQL alone would drop it from a read and skip it in a bulk write.
    /// </summary>
    [Test]
    public async Task A_negated_filter_keeps_the_rows_whose_member_is_null()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        context.AddRange(new Job { Id = 2, Name = null }, new Job { Id = 3, Name = "third" });
        await unitOfWork.CommitAsync();
        var reads = new AsyncQueryableReadRepository<Job, int>(unitOfWork);
        var jobs = unitOfWork.CreateSet<Job>();

        foreach (var (filter, expected) in new (System.Linq.Expressions.Expression<Func<Job, bool>>, int[])[]
                 {
                     (x => x.Name != "first", [2, 3]), (x => !(x.Name == "first"), [2, 3]),
                     (x => !x.Name!.StartsWith("fi"), [2, 3]), (x => !x.Name!.Contains("ir"), [2]),
#if NET9_0_OR_GREATER
                     // Entity Framework 8 writes NOT (length > 4), which is not true for a null, and drops the row.
                     (x => !(x.Name!.Length > 4), [2]),
#endif
                 })
        {
            Assert.That((await reads.GetFilteredAsync(filter)).Select(x => x.Id).Order(), Is.EqualTo(expected), $"{filter}");
            Assert.That(await reads.CountAsync(new QueryOptions<Job>().Where(filter)), Is.EqualTo(expected.Length), $"{filter}");
            Assert.That(await jobs.UpdateManyAsync(filter, x => new Job { Attempts = 7 }), Is.EqualTo(expected.Length), $"{filter}");
        }

        Assert.That(await jobs.DeleteManyAsync(x => !x.Name!.StartsWith("fi")), Is.EqualTo(2));
        Assert.That((Stored()?.Attempts, Stored(2), Stored(3)), Is.EqualTo(((int?)5, (Job?)null, (Job?)null)));
    }

    // ---------------------------------------------------------------- filters whose parts are optional

    // Either may be null, and a part that is null is no part of the filter.
    private static System.Linq.Expressions.Expression<Func<Job, bool>> Given(string? name, List<int>? ids) =>
        x => (name == null || x.Name == name) && (ids == null || ids.Contains(x.Id));

    // With no list, no row at all.
    private static System.Linq.Expressions.Expression<Func<Job, bool>> Among(List<int>? ids) =>
        x => ids != null && ids.Contains(x.Id);

    [Test]
    public async Task A_read_takes_only_the_parts_of_a_filter_that_were_given()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        context.Add(new Job { Id = 2, Attempts = 6, Name = "second" });
        await unitOfWork.CommitAsync();
        var jobs = new AsyncQueryableReadRepository<Job, int>(unitOfWork);

        foreach (var (name, ids, expected) in new (string?, List<int>?, int[])[]
                 {
                     (null, null, [1, 2]), ("second", null, [2]), (null, [1], [1]), ("second", [1], []), (null, [], []),
                 })
        {
            Assert.That((await jobs.GetFilteredAsync(Given(name, ids))).Select(x => x.Id).Order(), Is.EqualTo(expected),
                $"name {name ?? "null"}, {ids?.Count.ToString() ?? "null"} ids");
            Assert.That(new QueryableReadRepository<Job, int>(unitOfWork).Count(new QueryOptions<Job>().Where(Given(name, ids))),
                Is.EqualTo(expected.Length));
        }

        Assert.That(await jobs.GetFilteredAsync(Among(null)), Is.Empty);
        Assert.That(await jobs.GetFilteredAsync(Among([2])), Has.Exactly(1).Items);
    }

    [Test]
    public async Task A_bulk_write_takes_only_the_parts_of_a_filter_that_were_given()
    {
        var (context, unitOfWork) = NewStore();
        await using var _ = context;
        context.Add(new Job { Id = 2, Attempts = 6, Name = "second" });
        await unitOfWork.CommitAsync();
        var jobs = unitOfWork.CreateSet<Job>();

        Assert.That(await jobs.UpdateManyAsync(Among(null), x => new Job { Attempts = 99 }), Is.Zero);
        Assert.That(jobs.DeleteMany(Among(null)), Is.Zero);
        Assert.That(await jobs.UpdateManyAsync(Given(null, [2]), x => new Job { Attempts = 60 }), Is.EqualTo(1));
        Assert.That(jobs.UpdateMany(Given("first", null), x => new Job { Attempts = 50 }), Is.EqualTo(1));
        Assert.That((Stored()!.Attempts, Stored(2)!.Attempts), Is.EqualTo((50, 60)));
        Assert.That(await jobs.DeleteManyAsync(Given("second", null)), Is.EqualTo(1));
        Assert.That(await jobs.DeleteManyAsync(Given(null, null)), Is.EqualTo(1), "no filter at all");
    }
}
