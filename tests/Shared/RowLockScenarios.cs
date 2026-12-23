using System.Data.Common;
using eQuantic.Core.Data.EntityFramework.Relational.Repository;
using eQuantic.Core.Data.EntityFramework.Repository.Read;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace eQuantic.Core.Data.EntityFramework.RowLocks.Tests;

/// <summary>
///     A read with <c>ForUpdate</c> (eQuantic.Core.Data 7.4.0) claims the rows it returns for its transaction, on every
///     relational provider. Entity Framework has no operator for it, so a provider that forgot the option would run the
///     read, return the rows and lock nothing. Only two transactions open at once against a real server can tell, and that
///     is what each scenario here does; every provider's test project compiles this file and says how to reach its server.
/// </summary>
public abstract class RowLockScenarios
{
    private static readonly TimeSpan AtOnce = TimeSpan.FromSeconds(15);

    public class Job : IEntity<Guid>
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        public string Batch { get; set; } = "";

        public int Number { get; set; }

        public string Payload { get; set; } = "";

        public bool Running { get; set; }

        public bool IsDeleted { get; set; }

        public Origin Origin { get; set; } = new();

        public int? TeamId { get; set; }

        public Team? Team { get; set; }

        public List<Step> Steps { get; set; } = [];

        public List<Note> Notes { get; set; } = [];

        public Guid GetKey() => Id;

        public void SetKey(Guid key) => Id = key;
    }

    /// <summary>In the job's own table, told apart by a discriminator.</summary>
    public sealed class UrgentJob : Job
    {
        public string? Pager { get; set; }
    }

    /// <summary>Owned, in the job's own columns.</summary>
    public sealed class Origin
    {
        public string? Host { get; set; }
    }

    /// <summary>Owned, in a table of its own that every read of a job joins.</summary>
    public sealed class Note
    {
        public string Text { get; set; } = "";
    }

    public sealed class Team
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }

    public sealed class Step
    {
        public int Id { get; set; }

        public Guid JobId { get; set; }

        public int Position { get; set; }
    }

    /// <summary>Spread over two tables, so no single row holds one.</summary>
    public class Shape : IEntity<int>
    {
        public int Id { get; set; }

        public int GetKey() => Id;

        public void SetKey(int key) => Id = key;
    }

    public sealed class Circle : Shape
    {
        public int Radius { get; set; }
    }

    protected sealed class QueueContext(DbContextOptions options, string tenantBatch, string? schema)
        : DbContext(options)
    {
        // A global filter with a parameter: it runs in the statement that locks and again over the rows it locked.
        private readonly string _tenantBatch = tenantBatch;

        public DbSet<Job> Jobs => Set<Job>();

        protected override void OnModelCreating(ModelBuilder builder)
        {
            var job = builder.Entity<Job>();
            job.ToTable("queued_jobs", schema);
            job.Property(x => x.Batch).HasMaxLength(64);
            job.Property(x => x.Payload).HasMaxLength(200);
            job.HasDiscriminator<string>("Kind").HasValue<Job>("job").HasValue<UrgentJob>("urgent");
            job.OwnsOne(x => x.Origin);
            job.OwnsMany(x => x.Notes).ToTable("job_notes");
            job.HasOne(x => x.Team).WithMany().HasForeignKey(x => x.TeamId);
            job.HasMany(x => x.Steps).WithOne().HasForeignKey(x => x.JobId);
            job.HasQueryFilter(x => !x.IsDeleted && x.Batch == _tenantBatch);

            // What a claim filters and orders by. MySQL and SQL Server lock every row a locking read scans, so without
            // it the first claim would hold the whole queue.
            job.HasIndex(x => new { x.Batch, x.Number });

            builder.Entity<Team>().Property(x => x.Id).ValueGeneratedNever();
            builder.Entity<Shape>().ToTable("shapes").Property(x => x.Id).ValueGeneratedNever();
            builder.Entity<Circle>().ToTable("circles");
        }
    }

    /// <summary>One worker: its own context, connection and transaction, and the statements it ran.</summary>
    protected sealed class Worker : DbCommandInterceptor, IAsyncDisposable
    {
        public Worker(RowLockScenarios scenarios, string batch, Action<DbContextOptionsBuilder>? configure = null)
        {
            var builder = new DbContextOptionsBuilder<QueueContext>().AddInterceptors(this);
            scenarios.UseServer(builder);
            configure?.Invoke(builder);
            Context = new QueueContext(builder.Options, batch, scenarios.Schema);
            UnitOfWork = scenarios.NewUnitOfWork(Context);
        }

        public QueueContext Context { get; }

        public RelationalUnitOfWork<DbContext> UnitOfWork { get; }

        public List<string> Reads { get; } = [];

        public AsyncQueryableReadRepository<Job, Guid> Jobs => new(UnitOfWork);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Reads.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            UnitOfWork.Dispose();
            await Context.DisposeAsync();
        }
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    protected static IServiceProvider Services { get; } = new NoServices();

    /// <summary>Starts the server that <see cref="UseServer" /> reaches; the fixture that made it disposes it.</summary>
    protected abstract Task StartServerAsync();

    protected abstract void UseServer(DbContextOptionsBuilder builder);

    protected abstract RelationalUnitOfWork<DbContext> NewUnitOfWork(DbContext context);

    /// <summary>The schema of the queue's table, on the engines that have schemas.</summary>
    protected virtual string? Schema => "work";

    /// <summary>Whether the lock can be kept to the entity's rows when a filter joins another table. MariaDB cannot.</summary>
    protected virtual bool LocksOnlyTheEntity => true;

    /// <summary>Whether the statement that chooses the rows is a source of its own, as it is everywhere but SQL Server.</summary>
    protected virtual bool LocksByClause => true;

    [OneTimeSetUp]
    public async Task StartAsync()
    {
        try
        {
            await StartServerAsync();
        }
        catch (Exception exception) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            // A machine without Docker. In CI the same failure is a failure: a lock nobody tested is the defect.
            Assert.Ignore($"The test container is unavailable (Docker required): {exception.Message}");
        }

        await using var worker = NewWorker("");
        await worker.Context.Database.EnsureCreatedAsync();
        worker.Context.AddRange(new Team { Id = 1, Name = "red" }, new Circle { Id = 1, Radius = 2 });
        await worker.Context.SaveChangesAsync();
    }

    private Worker NewWorker(string batch, Action<DbContextOptionsBuilder>? configure = null) => new(this, batch, configure);

    private async Task<Worker> NewWorkerInTransactionAsync(string batch, Action<DbContextOptionsBuilder>? configure = null)
    {
        var worker = NewWorker(batch, configure);
        await worker.UnitOfWork.BeginTransactionAsync();
        return worker;
    }

    /// <summary>Ten jobs, numbered 1 to 10, of a batch of the test's own: all of team 1, with two steps and a note.</summary>
    private async Task<string> QueueAsync(Action<Job>? change = null)
    {
        var batch = Guid.NewGuid().ToString("N");
        await using var worker = NewWorker(batch);
        for (var number = 1; number <= 10; number++)
        {
            var job = number == 10 ? new UrgentJob { Pager = "555" } : new Job();
            job.Batch = batch;
            job.Number = number;
            job.TeamId = 1;
            job.Origin = new Origin { Host = $"host-{number}" };
            job.Steps = [new Step { Position = 1 }, new Step { Position = 2 }];
            job.Notes = [new Note { Text = $"note-{number}" }];
            change?.Invoke(job);
            worker.Context.Add(job);
        }

        await worker.Context.SaveChangesAsync();
        return batch;
    }

    private static QueryOptions<Job> Claim(int take) => new QueryOptions<Job>()
        .OrderBy(x => x.Number)
        .Take(take)
        .ForUpdate(skipLocked: true);

    private static int[] Numbers(IEnumerable<Job> jobs) => jobs.Select(job => job.Number).ToArray();

    // Every read that must not wait goes through here: a claim that blocks fails, rather than hang the suite.
    private static async Task<T> AtOnceAsync<T>(Task<T> read)
    {
        var finished = await Task.WhenAny(read, Task.Delay(AtOnce));
        Assert.That(finished, Is.SameAs(read), "the read waited for rows another transaction holds");
        return await read;
    }

    // ---------------------------------------------------------------- the claim

    [Test]
    public async Task Two_claims_never_share_a_row()
    {
        var batch = await QueueAsync();
        await using var first = await NewWorkerInTransactionAsync(batch);
        await using var second = await NewWorkerInTransactionAsync(batch);

        var mine = await first.Jobs.GetAllAsync(Claim(5));
        var theirs = await AtOnceAsync(second.Jobs.GetAllAsync(Claim(5)));

        Assert.That(Numbers(mine), Is.EqualTo(new[] { 1, 2, 3, 4, 5 }));
        Assert.That(Numbers(theirs), Is.EqualTo(new[] { 6, 7, 8, 9, 10 }),
            "the second skips the five the first holds, and takes the next");
    }

    [Test]
    public async Task A_claim_against_held_rows_returns_none_at_once()
    {
        var batch = await QueueAsync();
        await using var holder = await NewWorkerInTransactionAsync(batch);
        await using var claimer = await NewWorkerInTransactionAsync(batch);
        Assert.That((await holder.Jobs.GetAllAsync(Claim(10))).Count(), Is.EqualTo(10));

        Assert.That(await AtOnceAsync(claimer.Jobs.GetAllAsync(Claim(10))), Is.Empty);
    }

    [Test]
    public async Task Without_skipping_the_read_waits_and_returns_what_the_holder_wrote()
    {
        var batch = await QueueAsync();
        await using var holder = await NewWorkerInTransactionAsync(batch);
        await using var waiter = await NewWorkerInTransactionAsync(batch);
        var locking = new QueryOptions<Job>().Where(x => x.Number == 1).ForUpdate();
        var held = (await holder.Jobs.GetAllAsync(locking)).Single();

        var read = waiter.Jobs.GetAllAsync(locking);
        Assert.That(await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(2))), Is.Not.SameAs(read),
            "the row is held, so the second read waits");

        held.Payload = "written by the holder";
        await holder.UnitOfWork.CommitAsync();
        await holder.UnitOfWork.CommitTransactionAsync();

        Assert.That((await AtOnceAsync(read)).Single().Payload, Is.EqualTo("written by the holder"));
    }

    [Test]
    public async Task The_lock_ends_with_the_transaction()
    {
        var batch = await QueueAsync();
        await using var first = await NewWorkerInTransactionAsync(batch);
        await using var second = await NewWorkerInTransactionAsync(batch);
        foreach (var job in await first.Jobs.GetAllAsync(Claim(5)))
        {
            job.Running = true;
        }

        await first.UnitOfWork.CommitAsync();
        await first.UnitOfWork.CommitTransactionAsync();

        var next = await AtOnceAsync(second.Jobs.GetAllAsync(Claim(10)));
        Assert.That(next.Select(job => (job.Number, job.Running)),
            Is.EqualTo(Enumerable.Range(1, 10).Select(number => (number, number <= 5))));
    }

    [Test]
    public async Task A_first_locks_the_row_it_returns_and_no_other()
    {
        var batch = await QueueAsync();
        await using var first = await NewWorkerInTransactionAsync(batch);
        await using var second = await NewWorkerInTransactionAsync(batch);
        await using var third = await NewWorkerInTransactionAsync(batch);

        // The options' own Take is larger than a first's: the smaller limit is the one that locks.
        var one = await first.Jobs.GetFirstAsync(Claim(10));
        var two = await AtOnceAsync(second.Jobs.GetFirstMappedAsync(x => x.Number, Claim(10)));
        var rest = await AtOnceAsync(third.Jobs.GetAllAsync(Claim(10)));

        Assert.That((one.Number, two), Is.EqualTo((1, 2)));
        Assert.That(Numbers(rest), Is.EqualTo(new[] { 3, 4, 5, 6, 7, 8, 9, 10 }));
    }

    [Test]
    public async Task A_row_is_locked_by_its_key()
    {
        var batch = await QueueAsync();
        await using var holder = await NewWorkerInTransactionAsync(batch);
        await using var claimer = await NewWorkerInTransactionAsync(batch);
        var id = (await holder.Jobs.GetFirstAsync(new QueryOptions<Job>().Where(x => x.Number == 4))).Id;

        Assert.That((await holder.Jobs.GetAsync(id, new QueryOptions<Job>().ForUpdate())).Number, Is.EqualTo(4));

        Assert.That(await AtOnceAsync(claimer.Jobs.GetAsync(id, new QueryOptions<Job>().ForUpdate(skipLocked: true))), Is.Null);
        Assert.That(Numbers(await AtOnceAsync(claimer.Jobs.GetAllAsync(Claim(10)))), Has.No.Member(4).And.Length.EqualTo(9));
    }

    [Test]
    public async Task A_claim_takes_the_window_after_its_skip()
    {
        var batch = await QueueAsync();
        await using var first = await NewWorkerInTransactionAsync(batch);

        var window = await first.Jobs.GetAllAsync(Claim(3).Skip(2));

        Assert.That(Numbers(window), Is.EqualTo(new[] { 3, 4, 5 }));
    }

    [Test]
    public async Task A_synchronous_claim_runs_when_it_is_asked_for_and_once()
    {
        var batch = await QueueAsync();
        await using var first = await NewWorkerInTransactionAsync(batch);
        await using var second = await NewWorkerInTransactionAsync(batch);

        var mine = first.Jobs.GetAll(Claim(5));
        var mapped = second.Jobs.GetMapped(x => x.Number, Claim(2));

        Assert.That(Numbers(await AtOnceAsync(Task.Run(() => second.Jobs.GetAll(Claim(10))))),
            Is.EqualTo(new[] { 6, 7, 8, 9, 10 }), "the first claim holds its rows before anyone enumerates it");
        Assert.That(Numbers(mine), Is.EqualTo(new[] { 1, 2, 3, 4, 5 }));
        Assert.That(mapped, Is.EqualTo(new[] { 6, 7 }));
    }

    // ---------------------------------------------------------------- the shape of the read

    [Test]
    public async Task The_claimed_rows_come_whole_and_in_order()
    {
        var batch = await QueueAsync();
        await using var worker = await NewWorkerInTransactionAsync(batch);

        var jobs = (await worker.Jobs.GetAllAsync(new QueryOptions<Job>()
            .OrderByDescending(x => x.Number)
            .Take(3)
            .Include(x => x.Steps, steps => steps.OrderByDescending(s => s.Position).Take(1))
            .Include(nameof(Job.Team))
            .ForUpdate(skipLocked: true))).ToList();

        Assert.That(Numbers(jobs), Is.EqualTo(new[] { 10, 9, 8 }), "a join over the locked rows does not reorder them");
        Assert.That(jobs[0], Is.TypeOf<UrgentJob>().With.Property(nameof(UrgentJob.Pager)).EqualTo("555"));
        Assert.That(jobs.Select(job => job.Origin.Host), Is.EqualTo(new[] { "host-10", "host-9", "host-8" }));
        Assert.That(jobs.Select(job => job.Notes.Single().Text), Is.EqualTo(new[] { "note-10", "note-9", "note-8" }));
        Assert.That(jobs.Select(job => job.Steps.Single().Position), Is.All.EqualTo(2));
        Assert.That(jobs.Select(job => job.Team!.Name), Is.All.EqualTo("red"));
    }

    [Test]
    public async Task A_filter_through_a_navigation_does_not_lock_the_row_it_joins()
    {
        var batch = await QueueAsync();
        await using var first = await NewWorkerInTransactionAsync(batch);
        await using var second = await NewWorkerInTransactionAsync(batch);
        var claim = Claim(5).Where(x => x.Team!.Name == "red");

        var mine = await first.Jobs.GetAllAsync(claim);
        var theirs = await AtOnceAsync(second.Jobs.GetAllAsync(claim));

        Assert.That(Numbers(mine), Is.EqualTo(new[] { 1, 2, 3, 4, 5 }));
        Assert.That(Numbers(theirs), Is.EqualTo(LocksOnlyTheEntity ? new[] { 6, 7, 8, 9, 10 } : []),
            "every job is of one team, which only MariaDB locks with them");
    }

    [Test]
    public async Task Parameters_of_the_filter_and_of_the_map_do_not_meet()
    {
        var batch = await QueueAsync();
        await using var worker = await NewWorkerInTransactionAsync(batch);

        // Both closures capture a variable of one name, which is the name Entity Framework gives its parameter.
        var mapped = await worker.Jobs.GetMappedAsync(Plus(100), Above(7).OrderBy(x => x.Number).ForUpdate());

        Assert.That(mapped, Is.EqualTo(new[] { 108, 109, 110 }));

        static QueryOptions<Job> Above(int number) => new QueryOptions<Job>().Where(x => x.Number > number);
        static System.Linq.Expressions.Expression<Func<Job, int>> Plus(int number) => x => x.Number + number;
    }

    [Test]
    public async Task A_claim_takes_only_the_parts_of_a_filter_that_were_given()
    {
        var batch = await QueueAsync();
        await using var holder = await NewWorkerInTransactionAsync(batch);
        await using var claimer = await NewWorkerInTransactionAsync(batch);

        Assert.That(await holder.Jobs.GetAllAsync(Matching(null, none: true)), Is.Empty);
        Assert.That(Numbers(await holder.Jobs.GetAllAsync(Matching(3))), Is.EqualTo(new[] { 3 }));
        Assert.That(Numbers(await AtOnceAsync(claimer.Jobs.GetAllAsync(Matching(null)))),
            Is.EqualTo(new[] { 1, 2, 4, 5, 6, 7, 8, 9, 10 }), "every row but the one the first holds");
    }

    private static QueryOptions<Job> Matching(int? number, bool none = false) => new QueryOptions<Job>()
        .Where(x => (number == null || x.Number == number) && !none)
        .OrderBy(x => x.Number)
        .ForUpdate(skipLocked: true);

    [Test]
    public async Task A_literal_that_looks_like_sql_is_left_as_it_is()
    {
        const string payload = "it's {0} \"@__number_0\" `@number` \\ -- }";
        var batch = await QueueAsync(job => job.Payload = job.Number == 3 ? payload : "plain");
        await using var worker = await NewWorkerInTransactionAsync(batch);
        var number = 1;

        var jobs = await worker.Jobs.GetAllAsync(new QueryOptions<Job>()
            .Where(x => x.Payload == "it's {0} \"@__number_0\" `@number` \\ -- }" && x.Number > number)
            .ForUpdate());

        Assert.That(jobs.Single().Payload, Is.EqualTo(payload));
    }

    [Test]
    public async Task The_global_filter_applies_unless_the_read_ignores_it()
    {
        var batch = await QueueAsync(job => job.IsDeleted = job.Number <= 8);
        await using var worker = await NewWorkerInTransactionAsync(batch);

        Assert.That(Numbers(await worker.Jobs.GetAllAsync(Claim(5))), Is.EqualTo(new[] { 9, 10 }));
        Assert.That(Numbers(await worker.Jobs.GetAllAsync(Claim(5).Where(x => x.Batch == batch).IgnoringQueryFilters())),
            Is.EqualTo(new[] { 1, 2, 3, 4, 5 }));
    }

    [Test]
    public async Task A_derived_entity_is_locked_in_the_table_it_shares()
    {
        var batch = await QueueAsync();
        await using var first = await NewWorkerInTransactionAsync(batch);
        await using var second = await NewWorkerInTransactionAsync(batch);

        var claimed = await new AsyncQueryableReadRepository<UrgentJob, Guid>(first.UnitOfWork)
            .GetAllAsync(new QueryOptions<UrgentJob>().ForUpdate());

        Assert.That(claimed.Single().Number, Is.EqualTo(10));
        Assert.That(Numbers(await AtOnceAsync(second.Jobs.GetAllAsync(Claim(10)))), Has.No.Member(10),
            "MySQL and SQL Server may hold more, having scanned them to find it, but never less");
    }

    [Test]
    public async Task A_split_query_is_read_as_one()
    {
        var batch = await QueueAsync();
        await using var worker = await NewWorkerInTransactionAsync(batch, SplitQueries);

        var jobs = await worker.Jobs.GetAllAsync(Claim(2).Include(nameof(Job.Steps)));

        Assert.That(jobs.Select(job => job.Steps.Count), Is.EqualTo(new[] { 2, 2 }));
        Assert.That(worker.Reads, Has.Count.EqualTo(1), "a second statement would choose, and lock, rows of its own");
    }

    [Test]
    public async Task A_claim_that_runs_again_is_not_compiled_again()
    {
        var batch = await QueueAsync();
        var compiled = 0;
        await using var worker = await NewWorkerInTransactionAsync(batch, builder => builder.LogTo(
            (id, _) => id == CoreEventId.QueryCompilationStarting, _ => compiled++));

        for (var above = 0; above < 5; above++)
        {
            var number = above;
            Assert.That(Numbers(await worker.Jobs.GetAllAsync(Claim(1).Where(x => x.Number > number))),
                Is.EqualTo(new[] { above + 1 }));
        }

        Assert.That(compiled, Is.LessThanOrEqualTo(2),
            "once for the statement that chooses the rows and once for the read: a worker polls its queue all day");
    }

    /// <summary>Makes split queries the context's default.</summary>
    protected abstract void SplitQueries(DbContextOptionsBuilder builder);

    // ---------------------------------------------------------------- customizations

    [Test]
    public async Task Customizations_choose_the_rows_and_say_how_they_load()
    {
        var batch = await QueueAsync();
        await using var first = await NewWorkerInTransactionAsync(batch);
        await using var second = await NewWorkerInTransactionAsync(batch);
        var options = new QueryOptions<Job>()
            .OrderBy(x => x.Number)
            .WithBeforeCustomization(query => query.Include(x => x.Steps).AsNoTracking().TagWith("claims a job"))
            .WithAfterCustomization(query => query.Where(x => x.Number > 6))
            .ForUpdate(skipLocked: true);

        var job = await first.Jobs.GetFirstAsync(options);

        Assert.That(job.Number, Is.EqualTo(7), "the filter of the after-customization applies before the first does");
        Assert.That(job.Steps, Has.Count.EqualTo(2));
        Assert.That(first.Context.ChangeTracker.Entries(), Is.Empty);
        Assert.That(first.Reads.Single(), Does.Contain("claims a job"));
        if (LocksByClause)
        {
            Assert.That(Numbers(await AtOnceAsync(second.Jobs.GetAllAsync(Claim(10)))),
                Is.EqualTo(new[] { 1, 2, 3, 4, 5, 6, 8, 9, 10 }));
        }
    }

    [Test]
    public async Task A_customization_that_skips_never_skips_twice()
    {
        var batch = await QueueAsync();
        await using var worker = await NewWorkerInTransactionAsync(batch);
        var options = new QueryOptions<Job>().OrderBy(x => x.Number)
            .WithAfterCustomization(query => query.Skip(2)).ForUpdate();

        if (LocksByClause)
        {
            Assert.That(() => worker.Jobs.GetAllAsync(options),
                Throws.TypeOf<NotSupportedException>().With.Message.Contains("QueryOptions.Skip"));
        }
        else
        {
            Assert.That(Numbers(await worker.Jobs.GetAllAsync(options)), Is.EqualTo(Enumerable.Range(3, 8)));
        }
    }

    [Test]
    public async Task A_customization_the_lock_cannot_reach_through_is_refused()
    {
        var batch = await QueueAsync();
        await using var worker = await NewWorkerInTransactionAsync(batch);
        var options = new QueryOptions<Job>()
            .WithBeforeCustomization(query => query.OrderBy(x => x.Number).Take(3))
            .Where(x => x.Number > 1)
            .ForUpdate();

        if (LocksByClause)
        {
            Assert.That(() => worker.Jobs.GetAllAsync(options),
                Throws.TypeOf<NotSupportedException>().With.Message.Contains("ForUpdate"));
        }
        else
        {
            Assert.That(Numbers(await worker.Jobs.GetAllAsync(options)), Is.EquivalentTo(new[] { 2, 3 }));
        }
    }

    // ---------------------------------------------------------------- refusals

    [Test]
    public async Task A_locking_read_outside_a_transaction_is_refused()
    {
        var batch = await QueueAsync();
        await using var worker = NewWorker(batch);

        Assert.That(() => worker.Jobs.GetAllAsync(Claim(5)),
            Throws.InvalidOperationException.With.Message.Contains("BeginTransactionAsync"));
        Assert.That(worker.Reads, Is.Empty);

        await worker.UnitOfWork.BeginTransactionAsync();
        await worker.UnitOfWork.CommitTransactionAsync();
        Assert.That(() => worker.Jobs.GetAllAsync(Claim(5)), Throws.InvalidOperationException, "the transaction ended");
    }

    [Test]
    public async Task A_row_lock_on_a_read_that_returns_no_rows_is_refused()
    {
        var batch = await QueueAsync();
        await using var worker = await NewWorkerInTransactionAsync(batch);
        var locking = new QueryOptions<Job>().ForUpdate();

        Assert.That(() => worker.Jobs.CountAsync(locking), Refused("CountAsync"));
        Assert.That(() => worker.Jobs.AnyAsync(locking), Refused("AnyAsync"));
        Assert.That(() => worker.Jobs.AllAsync(x => x.Number > 0, locking), Refused("AllAsync"));
        Assert.That(() => worker.Jobs.SumAsync(x => x.Number, locking), Refused("SumAsync"));
        Assert.That(() => worker.Jobs.GetPagedAsync(new PageRequest(1, 5), locking), Refused("GetPagedAsync"));
        Assert.That(worker.Reads, Is.Empty);

        static NUnit.Framework.Constraints.IResolveConstraint Refused(string read) =>
            Throws.TypeOf<NotSupportedException>().With.Message.Contains(read);
    }

    [Test]
    public async Task An_entity_spread_over_several_tables_is_refused()
    {
        await using var worker = await NewWorkerInTransactionAsync("");
        var shapes = new AsyncQueryableReadRepository<Shape, int>(worker.UnitOfWork);

        Assert.That((await shapes.GetAllAsync()).Count(), Is.EqualTo(1));
        Assert.That(() => shapes.GetAllAsync(new QueryOptions<Shape>().ForUpdate()),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("single table"));
    }

    [Test]
    public async Task An_ambient_transaction_holds_the_lock_too()
    {
        var batch = await QueueAsync();
        await using var second = await NewWorkerInTransactionAsync(batch);
        using var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Required,
            new System.Transactions.TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
            System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        await using var first = NewWorker(batch);

        var mine = await first.Jobs.GetAllAsync(Claim(5));
        IEnumerable<Job> theirs;
        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress,
                   System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            theirs = await AtOnceAsync(second.Jobs.GetAllAsync(Claim(5)));
        }

        Assert.That(Numbers(mine), Is.EqualTo(new[] { 1, 2, 3, 4, 5 }));
        Assert.That(Numbers(theirs), Is.EqualTo(new[] { 6, 7, 8, 9, 10 }));
    }
}
