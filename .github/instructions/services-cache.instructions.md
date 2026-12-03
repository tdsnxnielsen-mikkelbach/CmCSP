---
applyTo: "src/**/Services/**/*.cs"
---
## Cache & Data Platform Architecture — Always Read Before Editing

The application targets .NET 10. Its presentation stack is Blazor Interactive
Server + Radzen.Blazor + ApexCharts; shared models and services must not depend
on a UI library's filter/date-range types.

Cost data flows through three concerns that must be kept distinct. Any change to a
service file must preserve this contract:

1. **Source feed** — Cost Management **blob exports** (CSV) written daily to the
   `cost-exports` container. This is the authoritative input; it is parsed, never cached.
2. **Durable store** — Azure **SQL Server** or opt-in Azure Database for **PostgreSQL**
   `CostFact` table. Parsed/aggregated rows are upserted here so data survives cache eviction
   and restarts.
3. **Cache** — `ICacheService` (in-memory **L1** + distributed **L2**) holding the
   ready-to-serve dataset lists for fast page loads.

### Cache Tiers (`ICacheService`)
Consumers depend on the `ICacheService` abstraction; the backing store is chosen by config/DI.
Cache reads, writes and removals are asynchronous (`TryGetValueAsync`, `SetAsync`,
`RemoveAsync`) so distributed-cache latency never blocks a request thread. Both implementations
compress serialized L2 payloads with gzip while continuing to read legacy uncompressed entries:

| Implementation | L1 | L2 | When |
|----------------|----|----|------|
| `RedisCacheService` | `IMemoryCache` | Azure Managed **Redis** (SSL :10000, MI auth) | `AzureCostManagement:Redis:Enabled=true` (data platform) |
| `AzureStorageCacheService` | `IMemoryCache` | Azure Table/Blob (legacy fallback) | Redis disabled |

- **Redis is preferred** and uses native TTL eviction (no cleanup job). Auth is
  managed-identity only in Azure (shared `TokenCredential` → `ConfigureForAzureWithTokenCredentialAsync`);
  there are no connection-string/access-key secrets. It degrades to L1-only on connect failure.
- Never call Redis, Table or Blob Storage directly from a service — always go through
  `ICacheService` (`TryGetValueAsync` / `SetAsync` / `RemoveAsync`).

### Cache Keys
| Key | Dataset | Owner |
|-----|---------|-------|
| `cm_main` | Cost by service/meter | `BlobCostManagementService` |
| `cm_main_daily_sub` | Daily main-cost totals by subscription | `BlobCostManagementService` / `CostManagementService` |
| `cm_rg` | Cost by resource group | `BlobCostManagementService` |
| `cm_tag` | Cost by tag | `BlobCostManagementService` |
| `cm_main_amort` | API-backed amortized cost | `CostManagementService` |

In multi-tenant mode keys are prefixed through the current `TenantScope`.
Preserve customer/partner cache separation, scoped SQL reads, and ownership
stamping on writes; view filters never widen the authorized tenant scope.

### Read / Write Paths (`BlobCostManagementService`)
- **Read (web app):** when `IDbContextFactory<CmcspDbContext>` is injected (SQL enabled),
  `PopulateAllCachesAsync` loads rows from `CostFact` (`LoadFromSqlAsync`) and warms the cache.
  Only on an empty `CostFact` (before the first collection) does it fall back to a one-off
  blob parse. With no SQL it parses the exports directly.
- **Write (collector):** `RefreshAsync(ct)` parses the exports and, when SQL is enabled,
  upserts the aggregated rows into `CostFact` (`UpsertFactsAsync`, batched at `SaveBatchSize`,
  keyed by `NaturalKey`) before warming the cache. Amortized data stays API-only.
- The `CostFact` natural key includes `SubscriptionId`, so disjoint per-subscription writes
  never conflict — this is what makes the collector's `parallelism > 1` partitioning safe.

### Concurrency Rules
- `BlobCostManagementService` uses a scope-keyed `SemaphoreSlim` to prevent duplicate cold loads
  for the same tenant without making unrelated tenants wait. When adding `await` inside the
  double-check pattern, re-check the cache after acquiring the lock.
- `CacheWarmupService` is a **rehydrator only**: on startup it repopulates L1 from the shared
  tier via `ICacheService.TryGetValueAsync`; it never issues live API calls. A shared-tier miss is
  skipped, not fetched.
- Fresh collection is owned by **`CostCollectorJob`** (nightly + on-demand), which calls
  `ICostManagementService.RefreshAsync()`. Any new cache key must also be produced there.
- Inventory, security and carbon enrichments are separate on-demand ARM reads with
  their own in-process memoization, not collected cost datasets.
- AI token usage (`AiUsageService`) is a separate, uncached dataset: the collector writes
  `AiUsageFact` from the Cost Management Query API inside each `CostCollectionContext`
  (best-effort, never failing the run); the web app reads it tenant-scoped straight from the
  database. It has no cache key.

### Configuration
TTL and store settings live in `CostManagementOptions` (`appsettings.json` → `AzureCostManagement`):
- `CacheExpirationMinutes` — L1 TTL.
- `Redis.Enabled`, `Redis.HostName`, `Redis.Port` (10000), `Redis.KeyPrefix` (`cmcsp:`).
- `AzureCache.*` — legacy Table/Blob cache; only wired when Redis is disabled.
- SQL Server durable store: top-level `ConnectionStrings:Sql` (Entra-token, no secret).
- PostgreSQL durable store: top-level `ConnectionStrings:Postgres` with a passwordless Npgsql
  connection. `Aspire.Azure.Npgsql` uses the shared `TokenCredential`; the PostgreSQL EF Core
  provider is selected instead of SQL Server when it is configured. Never configure both.
- With either database provider configured, `AddDbContextFactory<CmcspDbContext>` is registered
  and DI injects it into `BlobCostManagementService`.

### Do Not
- Do not store new cache keys without producing them in `CostCollectorJob` via `RefreshAsync`.
- Do not add connection-string or access-key secrets for Redis/SQL/Storage — all are MI-only.
- Do not call the L2 store directly; always go through `ICacheService`.
- Do not reintroduce a cache-cleanup job — Redis native TTL handles eviction.

