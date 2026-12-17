# Repro: a master-table tenant refresh disposes a tenant database it already handed out

Marten `10.4.0` / Weasel `10.2.0`, `MasterTableTenancy` (database per tenant,
tenants in a master table).

```
dotnet run
```

Requires the .NET 11 SDK and a running Docker engine. Observed result: exit code
`1`, last line:

```
RESULT: DEFECT REPRODUCED. After the race, the handed-out database and the re-resolved database failed with ObjectDisposedException.
```

## Summary

If tenant records change while `MasterTableTenancyBase.BuildDatabasesAsync`
runs, the refresh withdraws and disposes the tenant databases it published to
the tenancy cache earlier in the same run. A caller that took one of these
databases from the cache in the meantime is left with a disposed
`NpgsqlDataSource`. A change to any tenant counts, for example adding an
unrelated tenant. If the same process resolves the tenant again, it gets a new
`MartenDatabase`, but that database uses the same disposed `NpgsqlDataSource`.

## Exit codes

| Code | Meaning |
| --- | --- |
| `1` | **Defect reproduced.** After the race, the handed-out database, the re-resolved database, or both failed with `ObjectDisposedException`. The result line names which. |
| `0` | **Not reproduced.** After the race both the handed-out and the re-resolved database work. This is what a fix should produce. |
| `2` | **Inconclusive.** A precondition failed: in either scenario the handed-out database did not work before the refresh completed, or the control scenario lost a database. Also: an infrastructure or setup failure (Docker, a synchronisation timeout, an unexpected exception). Not evidence either way. |

## Versions

| Component | Version |
| --- | --- |
| .NET SDK / runtime | 11.0.1xx (tested with SDK 11.0.101, runtime 11.0.1) |
| Marten | 10.4.0 |
| Weasel.Core, Weasel.Postgresql | 10.2.0 (the minimum version Marten 10.4.0 accepts) |
| Npgsql | 11.0.0 |
| Testcontainers.PostgreSql | 4.17.0 |
| PostgreSQL | `postgres:19.0` image, started by Testcontainers |

All packages are pinned exactly, and `packages.lock.json` is committed.
`nuget.config` uses nuget.org only. The program starts and removes its own
throwaway PostgreSQL container and connects to nothing else.

## What the program does

It runs two scenarios against the same container. Each scenario has its own
master table and its own tenant databases.

1. A *writer* `MasterTableTenancy` records `tenant-a` and `tenant-b`. A second
   tenancy, the *node under test*, has its own `StoreOptions` and starts with an
   empty cache, like a second host of a fleet.
2. The node runs `BuildDatabasesAsync()` on a background task.
3. Once the refresh has published its first tenant and starts building the
   second, it is paused (see [Synchronisation](#synchronisation)).
4. A concurrent resolver calls `GetTenantAsync()` for the first tenant and gets
   the database the refresh has just published. Check *before*: open a
   connection and run `select 1`.
5. **Race scenario only:** the node adds `tenant-c` (`AddDatabaseRecordAsync`),
   which moves the tenancy's generation counter. The **control scenario** skips
   this step.
6. The refresh is released and completes.
7. Check *after*: the handed-out database again. Check *re-resolved*: resolve
   the tenant again and check the returned database. The program also prints
   whether that database shares the old `NpgsqlDataSource`.

The only difference between the two scenarios is step 5.

## Expected vs. observed

Expected: a database the tenancy has handed to a caller stays usable until its
tenant is removed or disabled. Neither happens here: the tenant stays enabled
the whole time.

Observed output (macOS arm64, Docker 29.9.3; Testcontainers log lines omitted):

```
Marten 10.4.0, Weasel 10.2.0, Npgsql 11.0.0, .NET 11.0.1, PostgreSQL 19.0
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
RESULT: DEFECT REPRODUCED. After the race, the handed-out database and the re-resolved database failed with ObjectDisposedException.
```

The master table is read without `ORDER BY`, so the first tenant may be
`tenant-b` instead of `tenant-a`.

## The race in the source

All links point to Weasel tag `v10.2.0` and Marten tag `V10.4.0`.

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
5. Marten builds each tenant database with
   [`NpgsqlDataSourceFactory.Create(connectionString)`](https://github.com/JasperFx/marten/blob/V10.4.0/src/Marten/Storage/MasterTableTenancy.cs#L65).
   [`MartenDatabase.Dispose`](https://github.com/JasperFx/marten/blob/V10.4.0/src/Marten/Storage/MartenDatabase.cs#L208-L218)
   disposes that data source when it owns it.
6. Weasel's
   [`DefaultNpgsqlDataSourceFactory`](https://github.com/JasperFx/weasel/blob/v10.2.0/src/Weasel.Postgresql/Connections/DefaultNpgsqlDataSourceFactory.cs#L9-L26)
   caches one `NpgsqlDataSource` per connection string and returns the cached
   instance even after it has been disposed. This explains
   `same NpgsqlDataSource = True` for the re-resolved database.

The single-tenant resolve path,
[`publishResolved`](https://github.com/JasperFx/weasel/blob/v10.2.0/src/Weasel.Core/MultiTenancy/MasterTableTenancyBase.cs#L1334-L1350),
documents that the database it disposes is "never one anybody else can have
been handed". The withdrawal in `BuildDatabasesAsync` has no such guarantee.

The withdrawal arrived with weasel#942,
[commit `1b7c6fc`](https://github.com/JasperFx/weasel/commit/1b7c6fc), first
released in Weasel `10.1.0`. This statement comes from the source history only.
Older versions were not run here, because Marten `10.4.0` requires Weasel
`>= 10.2.0`.

## Synchronisation

Without help, the window between step 2 and step 4 above is short. To make the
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

## Impact

- A tenant database that callers are using can be disposed while its tenant
  stays enabled. Operations on it then fail with `ObjectDisposedException`.
- Retrying in the same process does not help, because the re-resolved database
  gets the same disposed `NpgsqlDataSource`.

## Limits of this evidence

- The deterministic interleaving depends on the pause in the overridden
  `BuildDatabase`. This repository does not show that the same interleaving
  occurs without it.
- We first saw an intermittent `ObjectDisposedException` in an application
  test that activates two dynamically added tenants concurrently on one host.
  That is what led to this repro. The test is not part of this repository, and
  it has not been shown that that failure follows exactly this interleaving.
- This repro was run only with `postgres:19.0`; the image tag is set in
  `Program.cs`. No other PostgreSQL version was run with it.
- Only `MasterTableTenancy` with Marten's default `NpgsqlDataSourceFactory` was
  tested.
- No fix was tried. Two possible directions:
  - do not dispose entries that were already published,
  - or publish only after the generation check.
