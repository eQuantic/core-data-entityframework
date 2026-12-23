using System.Transactions;
using eQuantic.Core.Data.EntityFramework.MongoDb.Repository;
using eQuantic.Core.Data.EntityFramework.Repository.Read;
using eQuantic.Core.Data.Repository;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using Testcontainers.MongoDb;

namespace eQuantic.Core.Data.EntityFramework.MongoDb.Tests;

/// <summary>
///     <c>DeleteMany</c> and <c>UpdateMany</c> against a real MongoDB. They run on the driver, which has a mapping of its
///     own: translated with that one, a renamed element matched nothing, a value went to a field nobody reads, and both
///     reported success. So each test writes and reads back through Entity Framework.
/// </summary>
[TestFixture]
public sealed class MongoBulkTests
{
    private readonly MongoDbContainer _mongo = new MongoDbBuilder("mongo:7").WithReplicaSet().Build();
    private string _database = "";

    public enum Kind
    {
        Plain,
        Special
    }

    public sealed class Address
    {
        public string? City { get; set; }

        public string? Street { get; set; }

        public int Door { get; set; }

        public bool Checked { get; set; }

        public string? Note { get; set; }

        public Zone? Zone { get; set; }

        public Zone Area { get; set; } = new();
    }

    public sealed class Zone
    {
        public int Code { get; set; }

        public int Floor { get; set; }
    }

    public sealed class Line
    {
        public string Text { get; set; } = "";
    }

    public class Run : IEntity<int>
    {
        public int Id { get; set; }

        public int State { get; set; }

        public int Attempts { get; set; }

        public int Tenant { get; set; } = 1;

        public string? Name { get; set; }

        public Kind Kind { get; set; }

        public decimal Price { get; set; }

        public Guid Owner { get; set; }

        public DateTimeOffset At { get; set; }

        public List<string> Tags { get; set; } = [];

        public Address? Home { get; set; }

        public List<Line> Lines { get; set; } = [];

        public string NotMapped { get; set; } = "";

        public int GetKey() => Id;

        public void SetKey(int key) => Id = key;
    }

    public sealed class UrgentRun : Run
    {
        public string? Pager { get; set; }
    }

    private sealed class RunsContext(DbContextOptions<RunsContext> options, int tenant) : DbContext(options)
    {
        private readonly int _tenant = tenant;

        public DbSet<Run> Runs => Set<Run>();

        protected override void OnModelCreating(ModelBuilder builder)
        {
            var run = builder.Entity<Run>();
            run.ToCollection("runs");
            run.Property(x => x.State).HasElementName("st");
            run.Property(x => x.Kind).HasConversion<string>();
            run.Property(x => x.Price).HasBsonRepresentation(BsonType.String);
            run.Property<bool>("Hidden").HasElementName("hid");
            run.Ignore(x => x.NotMapped);
            run.OwnsOne(x => x.Home, home =>
            {
                home.HasElementName("home");
                home.Property(x => x.City).HasElementName("c");
                home.Ignore(x => x.Note);
                home.OwnsOne(x => x.Zone);
                home.OwnsOne(x => x.Area);
            });
            run.OwnsMany(x => x.Lines);
            run.HasQueryFilter(x => x.Tenant == _tenant && !EF.Property<bool>(x, "Hidden"));
            builder.Entity<UrgentRun>();
        }
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    [OneTimeSetUp]
    public async Task StartAsync()
    {
        try
        {
            await _mongo.StartAsync();
        }
        catch (Exception exception) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            Assert.Ignore($"The test container is unavailable (Docker required): {exception.Message}");
        }
    }

    [OneTimeTearDown]
    public async Task StopAsync() => await _mongo.DisposeAsync();

    [SetUp]
    public async Task SeedAsync()
    {
        _database = $"bulk_{Guid.NewGuid():N}";
        await using var context = NewContext();
        context.AddRange(
            new Run { Id = 1, State = 1, Attempts = 5, Home = new Address { City = "Porto", Street = "A", Door = 9, Checked = true, Zone = new Zone { Code = 1, Floor = 3 }, Area = new Zone { Code = 8 } } },
            new Run { Id = 2, State = 2, Attempts = 5 },
            new UrgentRun { Id = 3, State = 3, Pager = "555" },
            new Run { Id = 4, State = 1, Tenant = 2 });
        var hidden = new Run { Id = 5, State = 1 };
        context.Add(hidden);
        context.Entry(hidden).Property("Hidden").CurrentValue = true;
        await context.SaveChangesAsync();
    }

    private RunsContext NewContext(int tenant = 1) => new(new DbContextOptionsBuilder<RunsContext>()
        .UseMongoDB(_mongo.GetConnectionString(), _database).Options, tenant);

    // No IMongoClient in the container: the operations run on the client of the context.
    private static Data.Repository.ISet<TEntity> Set<TEntity>(DbContext context) where TEntity : class, IEntity =>
        new DefaultUnitOfWork(new NoServices(), context).CreateSet<TEntity>();

    private Run Stored(int id = 1)
    {
        using var context = NewContext();
        return context.Runs.IgnoreQueryFilters().AsNoTracking().Single(x => x.Id == id);
    }

    private int[] Ids()
    {
        using var context = NewContext();
        return context.Runs.IgnoreQueryFilters().Select(x => x.Id).ToList().Order().ToArray();
    }

    [Test]
    public async Task DeleteMany_finds_a_renamed_element_and_keeps_to_the_global_filter()
    {
        await using var context = NewContext();

        Assert.That(Set<Run>(context).DeleteMany(x => x.State == 1), Is.EqualTo(1));
        Assert.That(Ids(), Is.EqualTo(new[] { 2, 3, 4, 5 }), "another tenant's and the hidden one stay");
        Assert.That(await Set<Run>(context).DeleteManyAsync(x => true), Is.EqualTo(2));
        Assert.That(Ids(), Is.EqualTo(new[] { 4, 5 }));
    }

    // Either may be null, and a part that is null is no part of the filter.
    private static System.Linq.Expressions.Expression<Func<Run, bool>> Given(int? state, List<int>? ids) =>
        x => (state == null || x.State == state) && (ids == null || ids.Contains(x.Id));

    // With no list, no document at all.
    private static System.Linq.Expressions.Expression<Func<Run, bool>> Among(List<int>? ids) =>
        x => ids != null && ids.Contains(x.Id);

    [Test]
    public async Task A_bulk_write_takes_only_the_parts_of_a_filter_that_were_given()
    {
        await using var context = NewContext();
        var runs = Set<Run>(context);

        Assert.That(await runs.UpdateManyAsync(Among(null), x => new Run { Attempts = 99 }), Is.Zero);
        Assert.That(runs.DeleteMany(Among(null)), Is.Zero);
        Assert.That(await runs.UpdateManyAsync(Given(null, [2]), x => new Run { Attempts = 60 }), Is.EqualTo(1));
        Assert.That(runs.UpdateMany(Given(1, null), x => new Run { Attempts = 50 }), Is.EqualTo(1));
        Assert.That((Stored().Attempts, Stored(2).Attempts), Is.EqualTo((50, 60)));
        Assert.That(await runs.DeleteManyAsync(Given(2, null)), Is.EqualTo(1));
        Assert.That(await runs.DeleteManyAsync(Given(null, null)), Is.EqualTo(2), "no filter but the global one");
        Assert.That(Ids(), Is.EqualTo(new[] { 4, 5 }));
    }

    [Test]
    public async Task A_read_takes_only_the_parts_of_a_filter_that_were_given()
    {
        await using var context = NewContext();
        var runs = new AsyncQueryableReadRepository<Run, int>(new DefaultUnitOfWork(new NoServices(), context));

        foreach (var (state, ids, expected) in new (int?, List<int>?, int[])[]
                 {
                     (null, null, [1, 2, 3]), (2, null, [2]), (null, [1, 3], [1, 3]), (2, [1], []), (null, [], []),
                 })
        {
            Assert.That((await runs.GetFilteredAsync(Given(state, ids))).Select(x => x.Id).Order(), Is.EqualTo(expected),
                $"state {state?.ToString() ?? "null"}, {ids?.Count.ToString() ?? "null"} ids");
        }

        Assert.That(await runs.GetFilteredAsync(Among(null)), Is.Empty);
    }

    private sealed class MaybeTenantContext(DbContextOptions<MaybeTenantContext> options, int? tenant) : DbContext(options)
    {
        private readonly int? _tenant = tenant;

        protected override void OnModelCreating(ModelBuilder builder)
        {
            var run = builder.Entity<Run>();
            run.ToCollection("runs");
            run.Property(x => x.State).HasElementName("st");
            run.Property(x => x.Kind).HasConversion<string>();
            run.Property(x => x.Price).HasBsonRepresentation(BsonType.String);
            run.Ignore(x => x.NotMapped);
            run.Ignore(x => x.Home);
            run.OwnsMany(x => x.Lines);
            run.HasQueryFilter(x => _tenant == null || x.Tenant == _tenant);
        }
    }

    [Test]
    public async Task A_global_filter_may_have_a_part_that_is_not_given()
    {
        var options = new DbContextOptionsBuilder<MaybeTenantContext>().UseMongoDB(_mongo.GetConnectionString(), _database).Options;
        await using var one = new MaybeTenantContext(options, 2);
        await using var all = new MaybeTenantContext(options, null);

        Assert.That(await Set<Run>(one).UpdateManyAsync(x => x.State == 1, x => new Run { Attempts = 7 }), Is.EqualTo(1));
        Assert.That(await Set<Run>(all).UpdateManyAsync(x => x.State == 1, x => new Run { Attempts = 8 }), Is.EqualTo(3));
    }

    [Test]
    public async Task The_global_filter_is_the_one_of_the_context_that_runs()
    {
        // The model is built once, by whichever context came first, and its filter names that one.
        await using var first = NewContext();
        Assert.That(first.Model.GetEntityTypes(), Is.Not.Empty);
        await using var context = NewContext(tenant: 2);

        Assert.That(await Set<Run>(context).DeleteManyAsync(x => x.State == 1), Is.EqualTo(1));
        Assert.That(Ids(), Is.EqualTo(new[] { 1, 2, 3, 5 }));
    }

    [Test]
    public async Task A_derived_entity_leaves_the_others_of_its_collection()
    {
        await using var context = NewContext();

        Assert.That(await Set<UrgentRun>(context).UpdateManyAsync(x => true, x => new UrgentRun { Attempts = 9 }), Is.EqualTo(1));
        Assert.That(Stored().Attempts, Is.EqualTo(5));
        Assert.That(Set<UrgentRun>(context).DeleteMany(x => x.Attempts == 9), Is.EqualTo(1));
        Assert.That(Ids(), Is.EqualTo(new[] { 1, 2, 4, 5 }));
    }

    [Test]
    public async Task UpdateMany_writes_every_value_as_entity_framework_reads_it()
    {
        await using var context = NewContext();
        var owner = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(1));
        var tags = new List<string> { "x", "$y" };

        var updated = await Set<Run>(context).UpdateManyAsync(x => x.Id == 1, x => new Run
        {
            State = 7, Name = "$State", Kind = Kind.Special, Owner = owner, At = at, Tags = tags
        });

        var run = Stored();
        Assert.That(updated, Is.EqualTo(1));
        Assert.That((run.State, run.Name, run.Kind, run.Owner, run.At), Is.EqualTo((7, "$State", Kind.Special, owner, at)));
        Assert.That(run.Tags, Is.EqualTo(tags));
        Assert.That(run.Attempts, Is.EqualTo(5), "it was not given");

        // And finds them again by the same values.
        Assert.That(await Set<Run>(context).UpdateManyAsync(
            x => x.Owner == owner && x.At == at && x.Kind == Kind.Special && x.Tags.Contains("x"), x => new Run { Name = null }),
            Is.EqualTo(1));
        Assert.That(Stored().Name, Is.Null);
    }

    [Test]
    public async Task UpdateMany_computes_a_value_from_the_document()
    {
        await using var context = NewContext();

        Set<Run>(context).UpdateMany(x => x.State <= 2, x => new Run { Attempts = x.Attempts + x.State });

        Assert.That((Stored(1).Attempts, Stored(2).Attempts), Is.EqualTo((6, 7)));
    }

    [Test]
    public async Task UpdateMany_sets_the_values_given_to_an_owned_entity()
    {
        await using var context = NewContext();
        var city = "$Lisboa";

        await Set<Run>(context).UpdateManyAsync(x => x.Home!.City == "Porto",
            x => new Run { State = 7, Home = new Address { City = city, Zone = new Zone { Code = 2 } } });

        var run = Stored();
        Assert.That((run.State, run.Home!.City, run.Home.Street, run.Home.Zone!.Code), Is.EqualTo((7, city, "A", 2)));
        Assert.That((run.Home.Door, run.Home.Checked, run.Home.Zone.Floor), Is.EqualTo((9, true, 3)), "they were not given");
        Assert.That(run.Home.Area.Code, Is.EqualTo(8), "nor the one every address starts with");

        await Set<Run>(context).UpdateManyAsync(x => x.Id == 1, x => new Run { Home = new Address { Door = 0 } });
        Assert.That((Stored().Home!.Door, Stored().Home!.Checked), Is.EqualTo((0, true)), "a zero that was given");

        var toSecond = true;
        await Set<Run>(context).UpdateManyAsync(x => x.Id == 1,
            x => new Run { Home = toSecond ? new Address { Zone = new Zone { Floor = 4 } } : new Address { City = "Braga" } });
        run = Stored();
        Assert.That((run.Home!.City, run.Home.Checked, run.Home.Zone!.Code, run.Home.Zone.Floor), Is.EqualTo((city, true, 2, 4)),
            "the one that was chosen says what it gives");

        // An object made elsewhere does not say which of its values were given.
        var home = new Address { City = "Faro" };
        await Set<Run>(context).UpdateManyAsync(x => x.Id == 1, x => new Run { Home = home });
        run = Stored();
        Assert.That((run.Home!.City, run.Home.Street, run.Home.Checked), Is.EqualTo(("Faro", "A", false)));

        await Set<Run>(context).UpdateManyAsync(x => x.Id == 1, x => new Run { Home = null });
        Assert.That(Stored().Home, Is.Null);
    }

    [Test]
    public async Task UpdateMany_refuses_what_it_cannot_write()
    {
        await using var context = NewContext();
        var runs = Set<Run>(context);

        Assert.Throws<NotSupportedException>(() => runs.UpdateMany(x => x.Id == 1, x => new Run { State = 9, Lines = new List<Line>() }));
        Assert.Throws<NotSupportedException>(() => runs.UpdateMany(x => x.Id == 1, x => new Run { State = 9, Tags = { "x" } }));
        Assert.Throws<NotSupportedException>(() => runs.UpdateMany(x => x.Id == 1, x => new Run { State = 9, NotMapped = "x" }));
        Assert.Throws<NotSupportedException>(() => runs.UpdateMany(x => x.Id == 1, x => new Run { Home = new Address { City = x.Name } }));
        Assert.Throws<NotSupportedException>(() => runs.UpdateMany(x => x.Id == 1, x => new Run { Home = new Address { City = "x", Note = "x" } }));
        Assert.Throws<NotSupportedException>(() => runs.UpdateMany(x => x.Id == 1, x => new Run { Home = new Address { Area = { Floor = 2 } } }));
        Assert.Throws<NotSupportedException>(() => runs.UpdateMany(x => x.Id == 1, x => x));
        Assert.That(Stored().State, Is.EqualTo(1));
    }

    [Test]
    public async Task What_the_server_would_get_wrong_is_refused()
    {
        await using var context = NewContext();
        var runs = Set<Run>(context);

        // Both are stored as text, where "10" comes before "5".
        Assert.Throws<NotSupportedException>(() => runs.DeleteMany(x => x.Price > 5));
        Assert.Throws<NotSupportedException>(() => runs.DeleteMany(x => x.Id == 1 && Kind.Special >= x.Kind));
        Assert.That(runs.UpdateMany(x => x.Id == 1 && x.Price == 0, x => new Run { Price = 10 }), Is.EqualTo(1));
        Assert.That(Stored().Price, Is.EqualTo(10));

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.ThrowsAsync<NotSupportedException>(() => runs.DeleteManyAsync(x => true), "it would not be undone");
        }

        Assert.That(Ids(), Is.EqualTo(new[] { 1, 2, 3, 4, 5 }));
    }

    [Test]
    public async Task Bulk_operations_are_part_of_the_transaction_of_the_context()
    {
        await using var context = NewContext();

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            Assert.That(await Set<Run>(context).UpdateManyAsync(x => x.Id == 1, x => new Run { State = 9 }), Is.EqualTo(1));
            Assert.That(Set<Run>(context).UpdateMany(x => x.State == 9, x => new Run { Attempts = 9 }), Is.EqualTo(1));
            Assert.That(await Set<Run>(context).DeleteManyAsync(x => x.Id == 2), Is.EqualTo(1));
            Assert.That(Set<Run>(context).DeleteMany(x => x.Id == 3), Is.EqualTo(1));
            await transaction.RollbackAsync();
        }

        Assert.That(Ids(), Is.EqualTo(new[] { 1, 2, 3, 4, 5 }));
        Assert.That((Stored().State, Stored().Attempts), Is.EqualTo((1, 5)));
    }

    [Test]
    public async Task Only_one_of_many_claims_a_document()
    {
        var claims = await Task.WhenAll(Enumerable.Range(1, 8).Select(async worker =>
        {
            await using var context = NewContext();
            return await Set<Run>(context).UpdateManyAsync(x => x.Id == 1 && x.State == 1, x => new Run { State = 10, Attempts = worker });
        }));

        Assert.That(claims.Sum(), Is.EqualTo(1));
    }
}
