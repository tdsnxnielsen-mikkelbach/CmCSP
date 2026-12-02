# Opt-in PostgreSQL and Service Bus deployment

`infra/critter-infra.bicep` is a standalone resource-group deployment. It is not part of `azd provision` or the normal CmCSP deployment. It creates PostgreSQL 17 Flexible Server (`Burstable`, `Standard_B2s`, 32 GiB, seven-day backups, no HA), an empty `cmcsp` database with Entra-only authentication and public access using the `AllowAllAzureIps` firewall rule, and a Standard Service Bus namespace with one queue. This follows the TdsCombined pattern: no private endpoint, VNet integration, or private DNS. It does not configure any app or job, migrate the existing SQL Server data, or add Application Insights.

## Prerequisites

- Use an existing resource group, preferably dedicated to these services, and choose unused, globally unique PostgreSQL server and Service Bus namespace names. Confirm `Standard_B2s` is available in your region/subscription (`az postgres flexible-server list-skus --location <region>`) and that `Microsoft.DBforPostgreSQL` and `Microsoft.ServiceBus` are registered. Deployed resources incur charges even without a cutover.
- Supply an existing PostgreSQL Entra admin's object ID, exact principal name (UPN for a user, display name for a group or service principal), and type (`User`, `Group`, or `ServicePrincipal`). It must belong to the deployment subscription's Entra tenant. Prefer an operator group; do not make a workload the database administrator. Password authentication is disabled from creation.
- Supply existing workload identities' **principal/object IDs**, not client/application IDs or ARM resource IDs. Assign only the intended sender and receiver. The deployer needs resource write permissions and `Microsoft.Authorization/roleAssignments/write` at the new queue scope or above.
- The server uses public networking with the Azure-services firewall rule, matching TdsCombined. That rule allows connections originating from Azure IP addresses; callers must still authenticate with Entra and have a PostgreSQL role. For a bootstrap client outside Azure, temporarily add a firewall rule for its public IP and remove it when finished. Do not treat the Azure-services rule as a private-network boundary.

## Compile, preview, and deploy explicitly

From the repository root, compile locally without emitting a template file:

```powershell
az bicep build --file .\infra\critter-infra.bicep --stdout > $null
```

For an approved Azure change, set `$resourceGroup` to the target resource group and prepare an operator-owned `critter.parameters.json` (not committed) with these `parameters` entries in [ARM parameter file format](https://learn.microsoft.com/azure/azure-resource-manager/templates/parameter-files):

| Parameter | Value |
|---|---|
| `location` | Azure region for PostgreSQL and Service Bus |
| `postgresServerName` | New PostgreSQL server name |
| `postgresEntraAdminObjectId`, `postgresEntraAdminPrincipalName`, `postgresEntraAdminPrincipalType` | Required existing Entra administrator details |
| `serviceBusNamespaceName` | New Service Bus namespace name |
| `serviceBusQueueName` | Optional; defaults to `cmcsp-collection` |
| `serviceBusSenderPrincipalId` | Existing web identity principal/object ID (manual-request sender) |
| `serviceBusScheduledPublisherPrincipalId` | Existing collector identity principal/object ID (nightly publisher) |
| `serviceBusReceiverPrincipalId` | Existing collector identity principal/object ID (worker receiver) |

Review the Azure what-if, then separately run `create` only after approval. Keep Incremental mode; this template does not describe the rest of the resource group.

```powershell
az deployment group what-if --resource-group $resourceGroup --mode Incremental `
  --template-file .\infra\critter-infra.bicep --parameters '@critter.parameters.json'

az deployment group create --resource-group $resourceGroup --mode Incremental `
  --template-file .\infra\critter-infra.bicep --parameters '@critter.parameters.json'
```

## Connect with the existing managed identities

- Verify PostgreSQL reports public access enabled, password auth disabled, the Azure-services firewall rule present, and the Entra admin correct. Connect over TLS on port 5432 using the `postgresFqdn` output; use the FQDN, not an IP address, for certificate verification. The Container Apps environment can use the public server endpoint without VNet integration or private DNS.
- Azure RBAC does not create database logins. As the Entra admin, connect to the built-in `postgres` database and create non-admin roles mapped to each workload's **principal/object ID** (not `AZURE_CLIENT_ID`). Example for the existing deployment:

  ```sql
  SELECT * FROM pg_catalog.pgaadauth_create_principal_with_oid(
    'id-cmcsp-web', '<web-principal-object-id>', 'service', false, false);
  SELECT * FROM pg_catalog.pgaadauth_create_principal_with_oid(
    'id-cmcsp-collect', '<collector-principal-object-id>', 'service', false, false);
  GRANT CONNECT ON DATABASE cmcsp TO "id-cmcsp-web", "id-cmcsp-collect";
  ```

  `CONNECT` is enough for the probe. The bootstrap below grants the web and collector roles DML access to the EF Core schema; grant separate least-privilege rights for any future Marten/Wolverine schemas. Do not make runtime identities database admins.
- Bootstrap the initial CmCSP schema after creating both identity roles. As the PostgreSQL Entra administrator, apply [postgres-schema.sql](../infra/sql/postgres-schema.sql) while connected to `cmcsp`, supplying the application's home tenant ID:

  ```powershell
  $env:PGPASSWORD = az account get-access-token `
    --resource https://ossrdbms-aad.database.windows.net `
    --query accessToken -o tsv --only-show-errors
  if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL Entra token acquisition failed.' }
  try {
    psql "host=<postgres-fqdn> port=5432 dbname=cmcsp user=<postgres-entra-admin> sslmode=verify-full sslrootcert=system" `
      -v ON_ERROR_STOP=1 -v "home_tenant_id=<home-tenant-guid>" `
      -v "web_role=id-cmcsp-web" -v "collector_role=id-cmcsp-collect" `
      -f .\infra\sql\postgres-schema.sql
    if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL schema bootstrap failed.' }
  } finally {
    Remove-Item Env:\PGPASSWORD
  }
  ```

  This example uses a libpq 17+ client and its system certificate store. Reuse the token setup when connecting to `postgres` to create the identity roles. If you added a temporary exact-IP firewall rule for bootstrap, remove it in a `finally` block and verify it is absent afterward.

  The script creates the EF Core tables/indexes, seeds the home customer, grants the workload roles table and sequence DML permissions, creates the `wolverine` schema with `USAGE`/`CREATE` for the collector role, and assigns any unscoped facts to the home tenant. Wolverine's worker identity needs schema creation rights so its durable inbox/outbox tables can be initialized at startup; the web role does not receive access to that schema. It is idempotent for initial bootstrap; it is **not** an ongoing migration system. Later schema changes require reviewed migrations. Do not start the app against the new database before bootstrap is complete.
- Set `ConnectionStrings__Postgres` separately for each opted-in workload. Use the `postgresFqdn` and `postgresDatabaseName` outputs and the corresponding database role as `Username`. Example for the collector:

  ```text
  Host=<postgres-fqdn>;Database=cmcsp;Username=id-cmcsp-collect;SSL Mode=VerifyFull
  ```

  The postprovision hook accepts `WEB_POSTGRES_CONNECTION_STRING` and `COLLECTOR_POSTGRES_CONNECTION_STRING` and applies them to the web app, collector job, and (when enabled) collection worker. Keep these passwordless Npgsql connection strings in the local azd environment, not source control. The web, collector, and backfill select PostgreSQL's EF Core provider when `ConnectionStrings__Postgres` is set. Do not set both `ConnectionStrings__Postgres` and `ConnectionStrings__Sql`. The existing Azure SQL provider remains the default when only `Sql` is configured. The PostgreSQL client uses [`Aspire.Azure.Npgsql`](https://aspire.dev/integrations/cloud/azure/azure-postgresql/azure-postgresql-connect/#use-the-azure-npgsql-integration-for-entra-id) with CmCSP's shared Azure credential; no Aspire AppHost or stored database password is required. `AZURE_CLIENT_ID` in Azure still selects the workload's managed identity by **client ID**. For a local Entra test, use `az login` and the database role mapped to your developer identity; your public IP must be allowed by the PostgreSQL firewall.
- Run the collector in `--check-postgres` mode to check the connection without collecting costs or running migrations. Locally, run `dotnet run --project .\src\CostCollectorJob -- --check-postgres` from an IP allowed by the PostgreSQL firewall. For the managed-identity check, run the collector image with `--check-postgres` as its sole argument in a one-off job with the collector identity. A successful check runs `SELECT 1` and exits `0`; check each workload identity before enabling its PostgreSQL consumer.

The PostgreSQL provider is opt-in. Existing SQL Server deployments remain unchanged. The new PostgreSQL server starts empty: no existing SQL Server rows are copied. Complete a separately validated historical backfill and data reconciliation before routing production traffic to PostgreSQL. Burstable B2s can throttle under sustained load; check CPU credits and connection usage before any cutover.

### Cutover and legacy retirement

To retire SQL Server and Redis after the data is reconciled, set `DEPLOY_DATA_PLATFORM=false` together with both PostgreSQL connection strings, run `azd provision`, and then run `azd deploy`. With the data platform disabled, the postprovision hook switches the shared cache to Azure Storage (`cmcspcache`). After the web app and a collector run are verified against PostgreSQL, remove any temporary operator firewall rules and delete the legacy SQL server and Redis Enterprise cluster. The `cost` environment has completed this cutover: PostgreSQL is authoritative, and the SQL and Redis resources have been deleted. Deleting the SQL server also removes its point-in-time restore backups.

## Enable the queue-driven collection path

The worker and queue path are opt-in. Do not enable this path until PostgreSQL is reachable through its public endpoint, the identities and schema are bootstrapped, and data migration/reconciliation is complete.

1. Deploy `critter-infra.bicep` with the web UAMI principal ID as `serviceBusSenderPrincipalId`, and the collector UAMI principal ID as both `serviceBusScheduledPublisherPrincipalId` and `serviceBusReceiverPrincipalId`. The queue-scoped RBAC grants are least-privilege: the web app and scheduled publisher can send, while the collector worker can receive.
2. Set `COLLECTION_MESSAGING_ENABLED=true`, `SERVICE_BUS_NAMESPACE_NAME`, and `SERVICE_BUS_QUEUE_NAME` in the azd environment before `azd provision`. This creates a continuously running collector Container App that scales from zero using queue depth, and changes the scheduled collector job into a message publisher. The worker's scale rule uses the collector user-assigned identity resource ID; it does not use a connection string or Service Bus SAS key.
3. Set `WEB_POSTGRES_CONNECTION_STRING` and `COLLECTOR_POSTGRES_CONNECTION_STRING` to the passwordless connection strings for their respective Entra database roles. The worker uses the collector string. Do not enable the existing SQL data platform alongside these PostgreSQL connection strings.
4. Run `azd provision`, review the resulting role assignments and worker settings, then `azd deploy` to publish the shared collector image to the scheduled publisher and worker. The UI's manual trigger sends a partitioned request directly to the pre-provisioned queue; it polls partition audit rows by request correlation ID.
   Set `COLLECTOR_PARTITION_COUNT` before provisioning to control fan-out (default `1`, maximum `20`). With multiple partitions, partition 0 waits for the other partitions' audit results before refreshing the partner aggregate cache; a failed partition prevents that refresh.
5. Confirm the worker initializes its Wolverine durable inbox/outbox in the `wolverine` schema, the scale rule can read queue depth, and the worker processes test messages before any production cutover.

## Service Bus and redeployment checks

- Verify Service Bus local/SAS auth is disabled. Standard uses a public endpoint with TLS 1.2 minimum and Entra RBAC; **Private Link requires Premium**. Standard supports sessions and duplicate detection, but neither is enabled here. If the transport later needs either feature, use a new queue; these settings are chosen at creation. Verify the Sender/Receiver assignments are scoped to the queue and allow time for RBAC propagation before testing each identity. The runtime uses pre-provisioned entities and Entra token credentials; Wolverine system queues and broker auto-provisioning remain disabled.
- Incremental redeployments do not remove an old role assignment or PostgreSQL admin when its object ID changes. Explicitly revoke superseded access during any later identity rotation.

References: Microsoft Learn [PostgreSQL compute](https://learn.microsoft.com/azure/postgresql/compute-storage/concepts-compute), [PostgreSQL resource API](https://learn.microsoft.com/azure/templates/microsoft.dbforpostgresql/2025-08-01/flexibleservers), [PostgreSQL Private Link](https://learn.microsoft.com/azure/postgresql/network/concepts-networking-private-link), [PostgreSQL Entra auth](https://learn.microsoft.com/azure/postgresql/security/security-entra-configure), [Service Bus Entra RBAC](https://learn.microsoft.com/azure/service-bus-messaging/authenticate-application), [Service Bus local auth](https://learn.microsoft.com/azure/service-bus-messaging/disable-local-authentication), and [Service Bus Private Link](https://learn.microsoft.com/azure/service-bus-messaging/private-link-service).
