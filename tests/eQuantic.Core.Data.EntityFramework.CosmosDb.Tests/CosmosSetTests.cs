using eQuantic.Core.Data.EntityFramework.CosmosDb.Repository;
using Microsoft.EntityFrameworkCore;

namespace eQuantic.Core.Data.EntityFramework.CosmosDb.Tests;

/// <summary>
///     Exercises the Cosmos set's bulk operations against the EF Core in-memory provider (no emulator).
///     Cosmos has no server-side set-based delete/update, so the set loads and modifies through the context;
///     these tests prove the load-then-modify path deletes/updates the right rows, returns the matched
///     count, and — critically — that <c>UpdateMany</c> touches only the assigned members.
/// </summary>
public class CosmosSetTests
{
    private string _database = "";

    [SetUp]
    public void NewDatabase() => _database = Guid.NewGuid().ToString();

    private TestContext NewContext(params TestDoc[] seed)
    {
        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInMemoryDatabase(_database)
            .Options;
        var context = new TestContext(options);
        if (seed.Length > 0)
        {
            context.Docs.AddRange(seed);
            context.SaveChanges();
        }

        return context;
    }

    [Test]
    public void DeleteMany_RemovesMatching_ReturnsCount()
    {
        using var context = NewContext(
            new TestDoc { Id = 1, Status = "New" },
            new TestDoc { Id = 2, Status = "Paid" },
            new TestDoc { Id = 3, Status = "Paid" });
        var set = new Set<TestDoc>(context);

        var deleted = set.DeleteMany(d => d.Status == "Paid");

        Assert.That(deleted, Is.EqualTo(2));
        Assert.That(context.Docs.Count(), Is.EqualTo(1));
        Assert.That(context.Docs.Single().Id, Is.EqualTo(1));
    }

    [Test]
    public async Task DeleteManyAsync_RemovesMatching_ReturnsCount()
    {
        await using var context = NewContext(
            new TestDoc { Id = 1, Status = "New" },
            new TestDoc { Id = 2, Status = "Paid" });
        var set = new Set<TestDoc>(context);

        var deleted = await set.DeleteManyAsync(d => d.Status == "Paid");

        Assert.That(deleted, Is.EqualTo(1));
        Assert.That(context.Docs.Count(), Is.EqualTo(1));
    }

    [TestCase(null, 2)]
    [TestCase("Paid", 1)]
    public void DeleteMany_TakesOnlyThePartsOfTheFilterThatWereGiven(string? status, int expected)
    {
        using var context = NewContext(
            new TestDoc { Id = 1, Status = "New" },
            new TestDoc { Id = 2, Status = "Paid" });
        List<int>? ids = null;
        var set = new Set<TestDoc>(context);

        Assert.That(set.DeleteMany(d => ids != null && ids.Contains(d.Id)), Is.Zero);
        Assert.That(set.DeleteMany(d => (status == null || d.Status == status) && (ids == null || ids.Contains(d.Id))),
            Is.EqualTo(expected));
    }

    [Test]
    public void DeleteMany_NoMatch_ReturnsZero()
    {
        using var context = NewContext(new TestDoc { Id = 1, Status = "New" });
        var set = new Set<TestDoc>(context);

        Assert.That(set.DeleteMany(d => d.Status == "Paid"), Is.EqualTo(0));
        Assert.That(context.Docs.Count(), Is.EqualTo(1));
    }

    [Test]
    public void UpdateMany_AppliesOnlyTheSetMembers_LeavingOthersIntact()
    {
        using var context = NewContext(
            new TestDoc { Id = 1, Status = "New", Count = 4 },
            new TestDoc { Id = 2, Status = "New", Count = 7 });
        var set = new Set<TestDoc>(context);

        var updated = set.UpdateMany(d => d.Status == "New", d => new TestDoc { Status = "Paid" });

        Assert.That(updated, Is.EqualTo(2));
        var docs = context.Docs.OrderBy(d => d.Id).ToList();
        Assert.That(docs.All(d => d.Status == "Paid"), Is.True);
        // Count was not part of the update expression, so it must be preserved (not reset to 0).
        Assert.That(docs[0].Count, Is.EqualTo(4));
        Assert.That(docs[1].Count, Is.EqualTo(7));
    }

    [Test]
    public async Task UpdateManyAsync_EvaluatesEntityReferencingValues()
    {
        await using var context = NewContext(
            new TestDoc { Id = 1, Status = "New", Count = 4 },
            new TestDoc { Id = 2, Status = "New", Count = 10 });
        var set = new Set<TestDoc>(context);

        var updated = await set.UpdateManyAsync(d => d.Status == "New", d => new TestDoc { Count = d.Count + 1 });

        Assert.That(updated, Is.EqualTo(2));
        var docs = context.Docs.OrderBy(d => d.Id).ToList();
        Assert.That(docs[0].Count, Is.EqualTo(5));
        Assert.That(docs[1].Count, Is.EqualTo(11));
    }

    [Test]
    public async Task Bulk_operations_leave_the_changes_still_to_be_committed()
    {
        await using var context = NewContext(
            new TestDoc { Id = 1, Status = "New", Count = 4 },
            new TestDoc { Id = 2, Status = "New", Count = 7 },
            new TestDoc { Id = 3, Status = "Old", Count = 1 },
            new TestDoc { Id = 4, Status = "Old", Count = 1 });
        var set = new Set<TestDoc>(context);
        var changed = await context.Docs.SingleAsync(d => d.Id == 1);
        var removed = await context.Docs.SingleAsync(d => d.Id == 3);
        var gone = await context.Docs.SingleAsync(d => d.Id == 4);
        changed.Count = 40;
        gone.Count = 10;
        removed.Count = 90;
        context.Remove(removed);
        context.Add(new TestDoc { Id = 5, Status = "New", Count = 9 });

        Assert.That(await set.UpdateManyAsync(d => d.Status == "New", d => new TestDoc { Status = "Paid" }), Is.EqualTo(2));
        Assert.That(set.DeleteMany(d => d.Id == 4), Is.EqualTo(1));

        // The store has what the operations did, and nothing of what the context holds.
        await using var other = NewContext();
        Assert.That(await other.Docs.OrderBy(d => d.Id).Select(d => $"{d.Id} {d.Status} {d.Count}").ToListAsync(),
            Is.EqualTo(new[] { "1 Paid 4", "2 Paid 7", "3 Old 1" }));

        await context.SaveChangesAsync();
        other.ChangeTracker.Clear();
        Assert.That(await other.Docs.OrderBy(d => d.Id).Select(d => $"{d.Id} {d.Status} {d.Count}").ToListAsync(),
            Is.EqualTo(new[] { "1 Paid 40", "2 Paid 7", "5 New 9" }));
    }

    [Test]
    public async Task Bulk_operations_leave_a_change_in_a_complex_type_to_be_committed()
    {
        // The in-memory provider does not query complex types, so the operation is on another entity of the context.
        await using var context = new TripContext(new DbContextOptionsBuilder<TripContext>().UseInMemoryDatabase(_database).Options);
        var changed = new Trip { Id = 1, To = new Place { City = "Porto", Spot = new Spot { Door = 1 } } };
        var removed = new Trip { Id = 2, To = new Place { City = "Porto", Spot = new Spot { Door = 1 } } };
        context.AddRange(changed, removed, new TestDoc { Id = 1, Status = "New" });
        await context.SaveChangesAsync();
        (changed.To.City, changed.To.Spot.Door) = ("Faro", 2);
        (removed.To.City, removed.To.Spot.Door) = ("Faro", 2);
        context.Remove(removed);
        var saved = new List<int>();
        context.SavedChanges += (_, done) => saved.Add(done.EntitiesSavedCount);

        await new Set<TestDoc>(context).UpdateManyAsync(d => d.Id == 1, d => new TestDoc { Status = "Paid" });

        Assert.That((changed.To.City, changed.To.Spot.Door), Is.EqualTo(("Faro", 2)));
        Assert.That((removed.To.City, removed.To.Spot.Door), Is.EqualTo(("Faro", 2)));
        Assert.That(context.Entry(removed).State, Is.EqualTo(EntityState.Deleted));
        await context.SaveChangesAsync();
        Assert.That(saved, Is.EqualTo(new[] { 1, 2 }), "the document by the operation, and the two trips by the commit");
    }

    private sealed class Trip
    {
        public int Id { get; set; }

        public Place To { get; set; } = new();
    }

    private sealed class Place
    {
        public string? City { get; set; }

        public Spot Spot { get; set; } = new();
    }

    private sealed class Spot
    {
        public int Door { get; set; }
    }

    private sealed class TripContext(DbContextOptions<TripContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<TestDoc>();
            builder.Entity<Trip>().ComplexProperty(x => x.To, to => to.IsRequired().ComplexProperty(x => x.Spot).IsRequired());
        }
    }
}
