# Repro: master-table tenancy disposes tenant databases that are still in use

Marten `10.4.0` / Weasel `10.2.0`, `MasterTableTenancy` (database per tenant,
tenants in a master table).

```
dotnet run
```

Requires the .NET 11 SDK and a running Docker engine. Observed result: exit code
`1`, last line:

```
RESULT: DEFECT REPRODUCED. In 'race', the handed-out database and the re-resolved database failed with ObjectDisposedException. In 're-record', the handed-out database and the re-resolved database failed with ObjectDisposedException.
```

## Reported upstream

| | Issue | Fix |
| --- | --- | --- |
| Race (Weasel) | [JasperFx/weasel#952](https://github.com/JasperFx/weasel/issues/952) | [JasperFx/weasel#953](https://github.com/JasperFx/weasel/pull/953) |
| Re-record (Marten) | [JasperFx/marten#6343](https://github.com/JasperFx/marten/issues/6343) | [JasperFx/marten#6344](https://github.com/JasperFx/marten/pull/6344) |

With both fixes, built locally, the program ends with exit code `0`.

## Summary

Two paths of `MasterTableTenancyBase` dispose a tenant database while its tenant
stays enabled:

- **Race.** If tenant records change while `BuildDatabasesAsync` runs, the
  refresh withdraws and disposes the tenant databases it published to the
  tenancy cache earlier in the same run. A caller that took one of these
  databases from the cache in the meantime is left with a disposed
  `NpgsqlDataSource`. A change to any tenant counts, for example adding an
  unrelated tenant.
- **Re-record.** `AddDatabaseRecordAsync` for a tenant that is already cached,
  with the same connection string, builds a new database and disposes the cached
  one. Both use the same `NpgsqlDataSource`, so the new database is unusable
  from the start. No concurrency is involved.

In both cases, resolving the tenant again in the same process returns a new
`MartenDatabase` that uses the same disposed `NpgsqlDataSource`.

### Relation to weasel#947

[weasel#947](https://github.com/JasperFx/weasel/issues/947) (open) reports the
shared cause below: `DefaultNpgsqlDataSourceFactory` keeps handing out a data
source that a disposed tenant database took down. There it is reached by
evicting a tenant (disable, remove, or a refresh that drops it). This repro adds
two paths where **the tenant stays enabled and nothing is evicted**:

- The race also breaks the database a caller already holds, which #947 does not
  cover: the refresh disposes a `MartenDatabase` it has handed out. A fix of
  the factory alone may hide that symptom, but the refresh would still dispose
  a database in use.
- The re-record path needs no second process, no concurrency and no eviction:
  one call of a public API on an enabled, cached tenant.

## Exit codes

| Code | Meaning |
| --- | --- |
| `1` | **Defect reproduced.** In the race scenario, the re-record scenario, or both, the handed-out database, the re-resolved database, or both failed with `ObjectDisposedException`. The result line names which. |
| `0` | **Not reproduced.** In both scenarios the handed-out and the re-resolved database work. This is what a fix should produce. |
| `2` | **Inconclusive.** A precondition failed: in any scenario the handed-out database did not work before the tenant change, or the control scenario lost a database. Also: an infrastructure or setup failure (Docker, a synchronisation timeout, an unexpected exception). Not evidence either way. |

## Versions

| Component | Version |
| --- | --- |
| .NET SDK / runtime | 11.0.1xx (tested with SDK 11.0.101 / runtime 11.0.1 and SDK 11.0.100 / runtime 11.0.0) |
| Marten | 10.4.0 |
| Weasel.Core, Weasel.Postgresql | 10.2.0 (the minimum version Marten 10.4.0 accepts) |
| Npgsql | 11.0.0 |
| Testcontainers.PostgreSql | 4.17.0 |
| PostgreSQL | `postgres:19.0` image, started by Testcontainers |

These were the latest stable releases on nuget.org on 2026-12-17, and
`postgres:19.0` the latest PostgreSQL 19 image. The Weasel default branch had no
commits after `v10.2.0` on that day, so the linked source is also current.

All packages are pinned exactly, and `packages.lock.json` is committed.
`nuget.config` uses nuget.org only. The program starts and removes its own
throwaway PostgreSQL container and connects to nothing else.

## What the program does

It runs three scenarios against the same container. Each scenario has its own
master table and its own tenant databases.

The node under test is a `DocumentStore` whose tenancy is a
`MasterTableTenancy`, set up as `MultiTenantedDatabasesWithMasterDatabaseTable`
does it. Every check is a Marten query (`Query<ProbeDocument>().CountAsync()`):

- on a database a caller holds:
  `store.QuerySession(SessionOptions.ForDatabase(tenantId, database))`,
- on the tenant as an application resolves it: `store.QuerySession(tenantId)`.

### Control and race

1. A *writer* `MasterTableTenancy` records `tenant-a` and `tenant-b`. A second
   tenancy, the *node under test*, has its own `StoreOptions` and starts with an
   empty cache, like a second host of a fleet.
2. The node runs `BuildDatabasesAsync()` on a background task.
3. Once the refresh has published its first tenant and starts building the
   second, it is paused (see [Synchronisation](#synchronisation)).
4. A concurrent resolver calls `GetTenantAsync()` for the first tenant and gets
   the database the refresh has just published. Check *before*.
5. **Race scenario only:** the node adds `tenant-c` (`AddDatabaseRecordAsync`),
   which moves the tenancy's generation counter. The **control scenario** skips
   this step.
6. The refresh is released and completes.
7. Check *after*: the handed-out database again. Check *re-resolved*: a query
   session for the tenant. The program also resolves the tenant with
   `GetTenantAsync()` and prints whether that database is the same instance and
   shares the old `NpgsqlDataSource`.

The only difference between control and race is step 5.

### Re-record

1. A writer records `tenant-a`. The node under test resolves it with
   `GetTenantAsync()`, which caches it. Check *before*.
2. The node calls `AddDatabaseRecordAsync("tenant-a", ...)` with the connection
   string already recorded, so the record does not change.
3. Check *after* and *re-resolved*, as above.

No refresh and no pause are involved.

## Expected vs. observed

Expected: a database the tenancy has handed to a caller stays usable until its
tenant is removed or disabled, and a database it hands out is usable. Neither
holds here, although the tenant stays enabled the whole time.

For the re-record scenario, disposing the replaced database could be argued to
be intended. The re-resolved database, which the tenancy has just built and
cached, failing is not.

Observed output (macOS arm64, Docker 29.9.3; Testcontainers and Docker log lines
omitted):

```
Marten 10.4.0, Weasel 10.2.0, Npgsql 11.0.0, .NET 11.0.0, PostgreSQL 19.0
--- scenario 'control' (change tenants during refresh: False)
refresh paused; 'tenant-a' is already published to the cache
resolver got 'tenant-a': usable
refresh completed
handed-out database for 'tenant-a' after the refresh: usable
re-resolved database for 'tenant-a': same instance = True, same NpgsqlDataSource = True, state = usable
--- scenario 'race' (change tenants during refresh: True)
refresh paused; 'tenant-a' is already published to the cache
resolver got 'tenant-a': usable
tenant-c added while the refresh is paused
refresh completed
handed-out database for 'tenant-a' after the refresh: ObjectDisposedException (Npgsql.PoolingDataSource)
re-resolved database for 'tenant-a': same instance = False, same NpgsqlDataSource = True, state = ObjectDisposedException (Npgsql.PoolingDataSource)
--- scenario 're-record' (record an already cached tenant again, same connection string)
resolver got 'tenant-a': usable
tenant-a recorded again
handed-out database for 'tenant-a' after the re-record: ObjectDisposedException (Npgsql.PoolingDataSource)
re-resolved database for 'tenant-a': same instance = False, same NpgsqlDataSource = True, state = ObjectDisposedException (Npgsql.PoolingDataSource)
RESULT: DEFECT REPRODUCED. In 'race', the handed-out database and the re-resolved database failed with ObjectDisposedException. In 're-record', the handed-out database and the re-resolved database failed with ObjectDisposedException.
```

In control and race, the master table is read without `ORDER BY`, so the first
tenant may be `tenant-b` instead of `tenant-a`.

## The defects in the source

All links point to Weasel tag `v10.2.0` and Marten tag `V10.4.0`.

### Race: the refresh withdraws what it published

1. [`BuildDatabasesAsync`](https://github.com/JasperFx/weasel/blob/v10.2.0/src/Weasel.Core/MultiTenancy/MasterTableTenancyBase.cs#L311)
   reads the generation counter, then the enabled tenants.
2. For each tenant that is not cached yet, it
   [calls `publishFromTable`](https://github.com/JasperFx/weasel/blob/v10.2.0/src/Weasel.Core/MultiTenancy/MasterTableTenancyBase.cs#L349).
   [`publishFromTable`](https://github.com/JasperFx/weasel/blob/v10.2.0/src/Weasel.Core/MultiTenancy/MasterTableTenancyBase.cs#L1401)
   builds a database and publishes it to the cache with `TryAdd`. From then on
   any caller can resolve it.
3. After the loop it
   [checks whether the generation moved](https://github.com/JasperFx/weasel/blob/v10.2.0/src/Weasel.Core/MultiTenancy/MasterTableTenancyBase.cs#L370).
   Any eviction, `AddDatabaseRecordAsync`, disable or delete moves it, for any
   tenant.
4. If it moved, the refresh removes every entry it published and
   [disposes it](https://github.com/JasperFx/weasel/blob/v10.2.0/src/Weasel.Core/MultiTenancy/MasterTableTenancyBase.cs#L376).
   It does not check whether a caller already holds the entry.

The single-tenant resolve path,
[`publishResolved`](https://github.com/JasperFx/weasel/blob/v10.2.0/src/Weasel.Core/MultiTenancy/MasterTableTenancyBase.cs#L1334-L1350),
documents that the database it disposes is "never one anybody else can have
been handed". The withdrawal in `BuildDatabasesAsync` has no such guarantee.

The withdrawal arrived with weasel#942,
[commit `1b7c6fc`](https://github.com/JasperFx/weasel/commit/1b7c6fc), first
released in Weasel `10.1.0`. This statement comes from the source history only.
Older versions were not run here, because Marten `10.4.0` requires Weasel
`>= 10.2.0`.

### Re-record: the replaced database takes the new one's data source with it

[`AddDatabaseRecordAsync`](https://github.com/JasperFx/weasel/blob/v10.2.0/src/Weasel.Core/MultiTenancy/MasterTableTenancyBase.cs#L962)
[builds a fresh database](https://github.com/JasperFx/weasel/blob/v10.2.0/src/Weasel.Core/MultiTenancy/MasterTableTenancyBase.cs#L990),
swaps it into the cache and
[disposes the one it replaced](https://github.com/JasperFx/weasel/blob/v10.2.0/src/Weasel.Core/MultiTenancy/MasterTableTenancyBase.cs#L998).
With the same connection string, both share one `NpgsqlDataSource` (see below),
so disposing the old database disposes the new one's data source.

### Shared cause: one cached `NpgsqlDataSource` per connection string

- Marten builds each tenant database with
  [`NpgsqlDataSourceFactory.Create(connectionString)`](https://github.com/JasperFx/marten/blob/V10.4.0/src/Marten/Storage/MasterTableTenancy.cs#L65).
  [`MartenDatabase.Dispose`](https://github.com/JasperFx/marten/blob/V10.4.0/src/Marten/Storage/MartenDatabase.cs#L208-L218)
  disposes that data source when it owns it.
- Weasel's
  [`DefaultNpgsqlDataSourceFactory`](https://github.com/JasperFx/weasel/blob/v10.2.0/src/Weasel.Postgresql/Connections/DefaultNpgsqlDataSourceFactory.cs#L9-L26)
  caches one `NpgsqlDataSource` per connection string and returns the cached
  instance even after it has been disposed.

So every database built for one connection string shares one data source, yet
each one disposes it as if it owned it. This is what breaks the re-record
scenario, and why the re-resolved database fails in the race scenario
(`same NpgsqlDataSource = True`).

## Synchronisation

Without help, the window between steps 2 and 4 of the race is short. To make the
interleaving deterministic, the program subclasses `MasterTableTenancy` and
overrides only `BuildDatabase`: the second call blocks until the program
releases it. This changes no behaviour. The refresh passes that point anyway,
after the first tenant is published and before the generation check.

The 30-second bound applies only to these synchronisation waits: the blocked
build, the wait for the pause and the wait for the released refresh. The pause
is always released in a `finally` block. A timeout or a failed refresh ends with
code `2`, never with `1`.

The control scenario runs the same code with the same pause, but without the
concurrent tenant change. It shows that the pause on its own disposes nothing.
The re-record scenario uses the unmodified `MasterTableTenancy`.

## Impact

- A tenant database that callers are using can be disposed while its tenant
  stays enabled. Operations on it then fail with `ObjectDisposedException`.
- Recording an existing tenant again, even unchanged, leaves that tenant
  unusable on the node that recorded it.
- Retrying in the same process does not help, because the re-resolved database
  gets the same disposed `NpgsqlDataSource`.

## Limits of this evidence

- The deterministic interleaving of the race depends on the pause in the
  overridden `BuildDatabase`. This repository does not show that the same
  interleaving occurs without it.
- We first saw an intermittent `ObjectDisposedException` in an application
  test that activates two dynamically added tenants concurrently on one host.
  That is what led to this repro. The test is not part of this repository, and
  it has not been shown that that failure follows exactly one of these paths.
- The re-record scenario was run only with an unchanged connection string.
- This repro was run only with `postgres:19.0`; the image tag is set in
  `Program.cs`. No other PostgreSQL version was run with it.
- Only `MasterTableTenancy` with Marten's default `NpgsqlDataSourceFactory` was
  tested.
- The proposed fixes (see [Reported upstream](#reported-upstream)) were run
  with this program only as locally packed packages, not as released ones:
  - Weasel: the refresh withdraws only what it published for tenants
    invalidated since its read. Publishing only after the generation check
    would not work: `publishResolved` explains why the check comes after the
    publish.
  - Marten: master-table tenant databases do not dispose the data source the
    factory shares; the factory disposes it with the store. This also fixes
    weasel#947 for Marten.
