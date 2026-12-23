# eQuantic.Core.Data.EntityFramework

**The Entity Framework Core implementation of [eQuantic.Core.Data](https://github.com/eQuantic/core-data).**
You code against the provider-agnostic `IRepository<TEntity, TKey>` / `IUnitOfWork` contracts; this package
supplies the EF Core engine for **SQL Server, PostgreSQL, MySQL, MongoDB and Azure Cosmos DB**.

```csharp
// A repository over any IEntity<TKey>, obtained from your DbContext-backed unit of work:
var repo = unitOfWork.GetAsyncRepository<OrderData, Guid>();

// Query typed and fluent — one QueryOptions, no magic strings:
var page = await repo.GetPagedAsync(
    PageRequest.Of(pageIndex: 1, pageSize: 20),
    new QueryOptions<OrderData>()
        .Where(o => o.Total, FilterOperator.GreaterThan, 100m)
        .And(o => o.Customer.Name, FilterOperator.Contains, term)
        .OrderByDescending(o => o.CreatedAt)
        .Include(nameof(OrderData.Customer))
        .NoTracking());

// page is a PagedResult<OrderData>: Items + TotalCount + PageIndex/PageSize/PageCount + Has*Page
```

## Why

The Repository pattern keeps your domain ignorant of the persistence engine — you code against
`IRepository<TEntity, TKey>` and can swap SQL Server for PostgreSQL, MongoDB or Cosmos DB without touching a
line of domain code. What usually rots is the *query surface*: a sprawl of `GetPaged`/`GetFiltered`
overloads and `Action<Configuration>` callbacks, with filters passed as magic strings.

On the `eQuantic.Core.Data.Abstractions` contracts, this provider collapses that into **one `QueryOptions<TEntity>`
per read** — authored typed and fluent, checked at compile time, and translated to EF Core server-side.

## Getting started

Install the provider for your database — pick the major that matches your runtime (see
[Versioning](#versioning) below):

```bash
dotnet add package eQuantic.Core.Data.EntityFramework.SqlServer --version 8.*
```

Give your entities a key via `IEntity<TKey>`, keep your usual `DbContext`, and derive the provider's unit of
work:

```csharp
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.EntityFramework.SqlServer.Repository;
using Microsoft.EntityFrameworkCore;

public class OrderData : IEntity<Guid>
{
    public Guid Id { get; set; }
    public decimal Total { get; set; }
    public Guid GetKey() => Id;
    public void SetKey(Guid key) => Id = key;
}

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<OrderData> Orders => Set<OrderData>();
}

public interface IAppUnitOfWork : IQueryableUnitOfWork { }

public class AppUnitOfWork(IServiceProvider sp, AppDbContext ctx)
    : UnitOfWork<AppDbContext>(sp, ctx), IAppUnitOfWork;
```

Register the context and repositories — `AddRelationalRepositories` for the SQL providers,
`AddQueryableRepositories` for the document providers (MongoDB, Cosmos DB):

```csharp
services.AddDbContext<AppDbContext>(o => o.UseSqlServer(connectionString));
services.AddRelationalRepositories<IAppUnitOfWork, AppUnitOfWork>();
```

Then inject `IAppUnitOfWork`, ask it for a repository, and query with a `QueryOptions` (the snippet above).
The full slice — specifications, custom repositories, a domain service — is in the
[walkthrough](Repository.md).

> Swap the suffix (`PostgreSql`, `MySql`, `MongoDb`, `CosmosDb`) and the `UseXxx` call to target another
> database.

On the SQL providers, derive your interface from `ISqlUnitOfWork` instead (in
`eQuantic.Core.Data.EntityFramework.Relational.Sql`) when you need [transactions, raw SQL](#transactions-and-raw-sql) or
[row locks](#claiming-rows). It is an `IQueryableUnitOfWork` that has them:

```csharp
public interface IAppUnitOfWork : ISqlUnitOfWork { }
```

## What this package gives you

`eQuantic.Core.Data.Abstractions` defines the **contracts** — `IRepository`, `IUnitOfWork`,
`QueryOptions`, `PageRequest`, `PagedResult`, specifications — with the persistence engine kept out of the
type signatures (`IRepository<TEntity, TKey>`, not `IRepository<TUnitOfWork, TEntity, TKey>`).

That is the only eQuantic package this one depends on. It carries no engine: installing an EF Core
provider from here brings the vocabulary and Entity Framework, and nothing of the native
`eQuantic.Core.Data` engine — no SQL renderer, no expression interpreters, no analyzers. If you want the
native engine as well, reference it yourself; the two implement the same contracts side by side.

This package is the **Entity Framework Core implementation** of those contracts. It translates a single
`QueryOptions<TEntity>` into an EF `IQueryable` — applying, in order, custom *before* hooks, the
specification and predicate filter, eager `Include`s (shaped ones through a filtered include), sortings
(server-side / EF-translatable, nulls placed first or last on request), `Skip`/`Take`, `AsNoTracking`, `IgnoreQueryFilters`, query tags and custom *after* hooks — and returns `PagedResult<T>`
from paged reads. A read can also [lock the rows it returns](#claiming-rows). The relational providers also carry a parameterized raw-SQL executor (functions and
stored procedures, always via `DbParameter`).

## How you query

`QueryOptions<TEntity>` mirrors the eQuantic.Linq query builders, so filters read like code and fail at
compile time — not at runtime:

```csharp
new QueryOptions<OrderData>()
    .Where(o => o.Total, FilterOperator.GreaterThanOrEqual, 100m)   // typed member selector
    .And(o => o.Status, FilterOperator.Equal, OrderStatus.Paid)     // clauses fold left to right:
    .Or(o => o.Customer.IsVip, FilterOperator.Equal, true)          //   (total>=100 AND paid) OR vip
    .OrderByDescending(o => o.CreatedAt)
    .ThenBy("customer.name")                                        // string path for dynamic columns
    .Include(nameof(OrderData.Customer))
    .NoTracking();
```

You reach for whichever filter form fits — member selector, `string` path, `ISpecification<T>`,
`Expression<Func<T,bool>>`, a serialized `ExpressionModel<T>`, or an `eQuantic.Linq.Web` query string — all
end up as one predicate the provider translates. The full query-string grammar is documented in the
[eQuantic.Linq reference](https://github.com/eQuantic/core-linq/blob/main/docs/query-string-syntax.md).

## Claiming rows

When several workers drain one table (an outbox, a job queue), each wants a batch of rows no other worker
takes. `ForUpdate` locks the rows a read returns until the transaction ends, and `skipLocked: true` leaves out
the rows another transaction holds instead of waiting for them:

```csharp
// unitOfWork is an ISqlUnitOfWork
await unitOfWork.BeginTransactionAsync();

var batch = await jobs.GetAllAsync(new QueryOptions<Job>()
    .Where(x => x.State == JobState.Queued)
    .OrderBy(x => x.QueuedAt)
    .Take(50)
    .ForUpdate(skipLocked: true));

foreach (var job in batch)
{
    job.State = JobState.Running;
}

await unitOfWork.CommitAsync();
await unitOfWork.CommitTransactionAsync();
```

- PostgreSQL and MySQL end the statement that chooses the rows with `FOR UPDATE OF … [SKIP LOCKED]`; SQL Server
  reads the table with the `UPDLOCK, ROWLOCK[, READPAST]` hint. Includes and maps work as in any read, and only the
  entity's own rows are locked. MariaDB has no `OF`: a filter or an order through a navigation locks the rows it
  joins too.
- It needs a transaction, and throws `InvalidOperationException` without one: the lock would end with the statement.
- **Index what the claim filters and orders by.** MySQL and SQL Server lock every row a locking read scans, not only
  the rows it returns, so without an index the first claim holds the whole table.
- A row the context already tracks keeps the values it was loaded with, as in any Entity Framework read. Claim on a
  fresh context, or with `NoTracking()`, to see what the last holder wrote.
- What cannot be locked is refused with `NotSupportedException`, never run without its lock: MongoDB, Cosmos DB and
  any other provider; a read that counts or tests rows (`CountAsync`, `AnyAsync`, `SumAsync`, `GetPagedAsync`); an
  entity spread over several tables or read from a view; and, outside SQL Server, a customization that skips rows or
  limits them before another step.

## Changing many rows at once

`UpdateMany` and `DeleteMany` run in the store, at once, in the transaction of the context if it has one
([Cosmos DB](#providers) has to load the documents first). They keep to the model's global filters, and a value may read
the row it changes:

```csharp
var claimed = await jobs.UpdateManyAsync(
    x => x.Id == id && x.State == JobState.Queued,
    x => new Job { State = JobState.Running, Attempts = x.Attempts + 1 });
```

They return how many rows they changed, so a claim like this one succeeds for a single worker. What cannot be written is
refused with `NotSupportedException`, never left out. On MongoDB, an owned entity is set value by value: the ones that
`new Address { City = "Porto" }` does not give, or gives as null, stay as they are. An object made outside the update
gives every value it holds, a zero or a `false` included.

## Transactions and raw SQL

The relational units of work implement `ISqlUnitOfWork`. `ExecuteTransactionAsync` commits when the operation returns
and undoes everything when it throws; within a transaction already open, it is part of it:

```csharp
// unitOfWork is an ISqlUnitOfWork
await unitOfWork.ExecuteTransactionAsync(async sql =>
{
    await orders.UpdateManyAsync(x => x.Id == id, x => new OrderData { Status = OrderStatus.Paid });
    await sql.ExecuteCommandAsync("UPDATE stock SET reserved = reserved - {0} WHERE sku = {1}",
        o => o.WithParameters(quantity, sku));
});
```

- Raw commands run in whichever transaction the context is in, and leave its connection as they found it.
- Parameters are positional (`{0}`, or `@Param0`) or named (`ParamValue.Create("sku", sku)`, read as `@sku`).
- `ExecuteCommand` and `ExecuteProcedure` return the first value of the rows they read or, when there are none, how many
  rows they changed.
- `ExecuteFunction` reads the rows of a function that returns a table (PostgreSQL and SQL Server; MySQL has none).

## Providers

| Package | Database |
|---|---|
| `eQuantic.Core.Data.EntityFramework.SqlServer` | SQL Server |
| `eQuantic.Core.Data.EntityFramework.PostgreSql` | PostgreSQL |
| `eQuantic.Core.Data.EntityFramework.MySql` | MySQL and MariaDB (Pomelo on .NET 8, its fork Microting on .NET 10) |
| `eQuantic.Core.Data.EntityFramework.MongoDb` | MongoDB (EF Core provider) |
| `eQuantic.Core.Data.EntityFramework.CosmosDb` | Azure Cosmos DB (EF Core provider) |

The three relational providers share `eQuantic.Core.Data.EntityFramework.Relational`; the document providers
(`MongoDb`, `CosmosDb`) are non-relational and build directly on the base
`eQuantic.Core.Data.EntityFramework`. Register your `DbContext`-backed unit of work and the open-generic
repositories through `AddRelationalRepositories<TUnitOfWorkInterface, TUnitOfWorkImpl>()` (relational) or the
base `AddQueryableRepositories<TUnitOfWork>()` (document) — the full wiring is in the
[walkthrough](Repository.md).

**Azure Cosmos DB:** scope a read to one logical partition with the Cosmos-specific `WithPartitionKey`
extension so it doesn't fan out into a cross-partition scan:

```csharp
using eQuantic.Core.Data.EntityFramework.CosmosDb;

new QueryOptions<OrderData>()
    .WithPartitionKey(tenantId)
    .Where(o => o.Status, FilterOperator.Equal, OrderStatus.Paid);
```

Cosmos has no server-side set-based delete/update (`ExecuteDelete`/`ExecuteUpdate` are relational-only), so
`DeleteMany`/`UpdateMany` load the matching documents and modify them through the context. Changes the context
holds and has not committed stay out of them.

**MongoDB:** `UpdateMany` and `DeleteMany` go to the server through the driver, with the names, converters and global
filters of your model and the client of your context. They need MongoDB 4.2 or later. They refuse to run inside a
`TransactionScope`, which MongoDB takes no part in (use `Database.BeginTransaction`, on a replica set), and to compare
with `<` or `>` a property stored as text, which the server would order as text.

The 8.x and 10.x packages bring version 8.5 and 10.1 of MongoDB's own Entity Framework provider, which refuses complex
types, keeps a `byte[]` row version in `_version` and throws when a query orders by a converted property. Read its
[breaking changes](https://github.com/mongodb/mongo-efcore-provider/blob/main/BREAKING-CHANGES.md) before you upgrade.

**MySQL on .NET 10:** Pomelo has no release for EF Core 10, so the 10.x package brings
[`Microting.EntityFrameworkCore.MySql`](https://github.com/microting/Pomelo.EntityFrameworkCore.MySql), a maintained
fork with the same namespaces and the same `UseMySql`. Replace a direct reference to Pomelo with it.

## Versioning

Pick the package major that matches your runtime — this library targets **.NET 8** and **.NET 10**, and each
runtime is published as its **own package major** so the EF Core lines never mix:

| Your app | Install | Targets |
|---|---|---|
| .NET 8 | **8.x** | `net8.0`, EF Core 8 |
| .NET 10 | **10.x** | `net10.0`, EF Core 10 |

> The shared multi-framework assemblies (the referenceable base `eQuantic.Core.Data.EntityFramework` and
> `eQuantic.Core.Data.EntityFramework.Relational`) stay in the **4.x** line on purpose — a neutral lane that
> must not be read as a .NET version. You normally consume only the provider package for your runtime
> (8.x / 10.x), which pulls the right shared assemblies transitively.

## Checking the database against your model

Entity Framework records which migrations *ran*, and `has-pending-model-changes` compares the model to
the migrations. Neither looks at the schema — so neither can tell you that a column was altered by hand
on staging, that a migration stopped halfway, or that an environment was restored from a backup older
than the last release. **Only looking answers those.**

```csharp
using eQuantic.Core.Data.EntityFramework.Relational.Evolution;

services.AddDbContext<ShopContext>(options => options.UseNpgsql(connectionString));
services.AddDriftCheck<ShopContext>();
```

That registers `IDatabaseSnapshotSource`, which describes both sides of the comparison — what the model
says the tables should be, and what the database actually has — in the provider's own store-type
vocabulary, so a healthy schema compares silently:

```csharp
using eQuantic.Core.Data.Evolution;

var source = provider.GetRequiredService<IDatabaseSnapshotSource>();
var report = DriftComparer.Compare(source.Expect(), await source.ObserveAsync());

if (report.Breaks)
{
    // something the application reads on every query is not there, or not as it expects
}
```

`report.Breaks` separates the differences that stop the application from the ones that do not: a column
the model does not map belongs to somebody else — databases get shared — and tables you do not map are
not read at all. The command-line tool [`eqdata drift`](https://github.com/eQuantic/core-data/blob/master/docs/guides/migrations/tooling.md)
runs the same check and exits non-zero on the first kind, which makes it a deployment gate.

How a column compares its text is part of the check: `UseCollation` on a property (on MySQL and MariaDB, on
its table or on the model too, which is where their provider takes a column's collation from) and another
one in the database is a type that differs, since it decides which rows a filter finds and which a unique
index refuses. A column whose collation the model leaves to the database keeps whatever it has, unreported.

The model is Entity Framework's, so it is Entity Framework that says it: `[Facet(Comparison = …)]` and the
other modelling attributes of `eQuantic.Core.Data` are read by its own providers, and change nothing here.

Reading the catalogue is provider-specific: PostgreSQL, MySQL, MariaDB and SQL Server are covered. Any other
provider says it cannot answer rather than answering wrongly.

**Generating migrations is deliberately absent.** Entity Framework already does that, from the same
model, and better than a second generator could. What this adds is the part it leaves out.

## Learn more

- [Repository Pattern walkthrough](Repository.md) — data entities, unit of work, repository and
  specifications, end to end.
- [eQuantic.Core.Data.Abstractions](https://github.com/eQuantic/core-data) — the contracts and the
  `QueryOptions` / `PagedResult` / `PageRequest` query surface, backed by the
  [eQuantic.Linq](https://github.com/eQuantic/core-linq) query engine. This is what this package depends on.
- [eQuantic.Core.Data](https://github.com/eQuantic/core-data) — the native engine over the same contracts,
  for the six stores it drives without Entity Framework.

MIT © eQuantic Tech
