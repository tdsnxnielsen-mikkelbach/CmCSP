# Opt-in PostgreSQL and Service Bus deployment

`infra/critter-infra.bicep` is a standalone resource-group deployment. It is not part of `azd provision` or the normal CmCSP deployment. It creates PostgreSQL 17 Flexible Server (`Burstable`, `Standard_B2s`, 32 GiB, seven-day backups, no HA), an empty `cmcsp` database, its private endpoint and DNS zone group, and a Standard Service Bus namespace with one queue. It does not configure any app or job, migrate the existing SQL Server data, or add Application Insights.

## Prerequisites

- Use an existing resource group, preferably dedicated to these services, and choose unused, globally unique PostgreSQL server and Service Bus namespace names. Confirm `Standard_B2s` is available in your region/subscription (`az postgres flexible-server list-skus --location <region>`) and that `Microsoft.DBforPostgreSQL`, `Microsoft.Network`, and `Microsoft.ServiceBus` are registered. Deployed resources incur charges even without a cutover.
- Supply the ID of an existing private-endpoint-capable subnet with a free IP in the deployment subscription and the region specified by `location`. Do not use a delegated subnet. Supply the resource group (and subscription if different) of an existing `privatelink.postgres.database.azure.com` private DNS zone. The DNS zone group manages the server's record; the template does not create a VNet, link it to the zone, or change subnet policies. Ensure client networks resolve the zone via an existing VNet link or DNS forwarder/resolver.
- Supply an existing PostgreSQL Entra admin's object ID, exact principal name (UPN for a user, display name for a group or service principal), and type (`User`, `Group`, or `ServicePrincipal`). It must belong to the deployment subscription's Entra tenant. Prefer an operator group; do not make a workload the database administrator. Password authentication and public access are disabled from creation.
- Supply existing workload identities' **principal/object IDs**, not client/application IDs or ARM resource IDs. Assign only the intended sender and receiver. The deployer needs resource write permissions, `Microsoft.Authorization/roleAssignments/write` at the new queue scope or above, and permission to join the supplied subnet and associate the DNS zone. The deploying identity needs permission to approve the PostgreSQL private endpoint connection for automatic approval.

## Compile, preview, and deploy explicitly

From the repository root, compile locally without emitting a template file:

```powershell
az bicep build --file .\infra\critter-infra.bicep --stdout > $null
```

For an approved Azure change, set `$resourceGroup` to the target resource group and prepare an operator-owned `critter.parameters.json` (not committed) with these `parameters` entries in [ARM parameter file format](https://learn.microsoft.com/azure/azure-resource-manager/templates/parameter-files):

| Parameter | Value |
|---|---|
| `location` | Region of the private endpoint subnet's VNet |
| `postgresServerName` | New PostgreSQL server name |
| `postgresEntraAdminObjectId`, `postgresEntraAdminPrincipalName`, `postgresEntraAdminPrincipalType` | Required existing Entra administrator details |
| `postgresPrivateEndpointSubnetId` | Full subnet resource ID |
| `postgresPrivateDnsZoneResourceGroupName` | Resource group of the existing PostgreSQL private DNS zone |
| `postgresPrivateDnsZoneSubscriptionId` | Optional; defaults to deployment subscription |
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

- Verify PostgreSQL reports public access and password auth disabled, the Entra admin is correct, and the private endpoint connection is **Approved**. From a client with a route to the endpoint, verify that the `postgresFqdn` output resolves to the private IP and connect over TLS on port 5432 as the Entra admin. Use the server FQDN, not the private IP, for certificate verification. The existing Container Apps environment is **not VNet integrated**. Neither the Aspire client integration nor a DNS link on its own makes PostgreSQL reachable from the current apps and jobs.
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
  psql "host=<postgres-fqdn> port=5432 dbname=cmcsp user=<postgres-entra-admin> sslmode=verify-full" `
    -v ON_ERROR_STOP=1 -v "home_tenant_id=<home-tenant-guid>" `
    -v "web_role=id-cmcsp-web" -v "collector_role=id-cmcsp-collect" `
    -f .\infra\sql\postgres-schema.sql
  ```

  The script creates the EF Core tables/indexes, seeds the home customer, grants the workload roles table and sequence DML permissions, creates the `wolverine` schema with `USAGE`/`CREATE` for the collector role, and assigns any unscoped facts to the home tenant. Wolverine's worker identity needs schema creation rights so its durable inbox/outbox tables can be initialized at startup; the web role does not receive access to that schema. It is idempotent for initial bootstrap; it is **not** an ongoing migration system. Later schema changes require reviewed migrations. Do not start the app against the new database before bootstrap is complete.
- Set `ConnectionStrings__Postgres` separately for each opted-in workload. Use the `postgresFqdn` and `postgresDatabaseName` outputs and the corresponding database role as `Username`. Example for the collector:

  ```text
  Host=<postgres-fqdn>;Database=cmcsp;Username=id-cmcsp-collect;SSL Mode=VerifyFull
  ```

  The postprovision hook accepts `WEB_POSTGRES_CONNECTION_STRING` and `COLLECTOR_POSTGRES_CONNECTION_STRING` and applies them to the web app, collector job, and (when enabled) collection worker. Keep these passwordless Npgsql connection strings in the local azd environment, not source control. The web, collector, and backfill select PostgreSQL's EF Core provider when `ConnectionStrings__Postgres` is set. Do not set both `ConnectionStrings__Postgres` and `ConnectionStrings__Sql`. The existing Azure SQL provider remains the default when only `Sql` is configured. The PostgreSQL client uses [`Aspire.Azure.Npgsql`](https://aspire.dev/integrations/cloud/azure/azure-postgresql/azure-postgresql-connect/#use-the-azure-npgsql-integration-for-entra-id) with CmCSP's shared Azure credential; no Aspire AppHost or stored database password is required. `AZURE_CLIENT_ID` in Azure still selects the workload's managed identity by **client ID**. For a local Entra test, use `az login` and the database role mapped to your developer identity, from a network that can reach the private endpoint.
- Run the collector in `--check-postgres` mode from a private-network-connected host to check the connection without collecting costs or running migrations. Locally, run `dotnet run --project .\src\CostCollectorJob -- --check-postgres`. For the managed-identity check, run the collector image with `--check-postgres` as its sole argument in a one-off job that has the collector identity and private connectivity. A successful check runs `SELECT 1` and exits `0`; check each workload identity before enabling its PostgreSQL consumer.

The PostgreSQL provider is opt-in. Existing SQL Server deployments remain unchanged. The new PostgreSQL server starts empty: no existing SQL Server rows are copied. Complete a separately validated historical backfill and data reconciliation before routing production traffic to PostgreSQL. Burstable B2s can throttle under sustained load; check CPU credits and connection usage before any cutover.

## Enable the queue-driven collection path

The worker and queue path are opt-in. The existing Container Apps environment is not VNet-integrated and cannot currently reach the PostgreSQL private endpoint. Do not enable this path until private DNS and network routing from Container Apps to PostgreSQL are in place, the identities and schema are bootstrapped, and data migration/reconciliation is complete.

1. Deploy `critter-infra.bicep` with the web UAMI principal ID as `serviceBusSenderPrincipalId`, and the collector UAMI principal ID as both `serviceBusScheduledPublisherPrincipalId` and `serviceBusReceiverPrincipalId`. The queue-scoped RBAC grants are least-privilege: the web app and scheduled publisher can send, while the collector worker can receive.
2. Set `COLLECTION_MESSAGING_ENABLED=true`, `SERVICE_BUS_NAMESPACE_NAME`, and `SERVICE_BUS_QUEUE_NAME` in the azd environment before `azd provision`. This creates a continuously running collector Container App that scales from zero using queue depth, and changes the scheduled collector job into a message publisher. The worker's scale rule uses the collector user-assigned identity resource ID; it does not use a connection string or Service Bus SAS key.
3. Set `WEB_POSTGRES_CONNECTION_STRING` and `COLLECTOR_POSTGRES_CONNECTION_STRING` to the passwordless connection strings for their respective Entra database roles. The worker uses the collector string. Do not enable the existing SQL data platform alongside these PostgreSQL connection strings.
4. Run `azd provision`, review the resulting role assignments and worker settings, then `azd deploy` to publish the shared collector image to the scheduled publisher and worker. The UI's manual trigger sends a partitioned request directly to the pre-provisioned queue; it polls partition audit rows by request correlation ID.
5. Confirm the worker initializes its Wolverine durable inbox/outbox in the `wolverine` schema, the scale rule can read queue depth, and the worker processes test messages before any production cutover.

## Service Bus and redeployment checks

- Verify Service Bus local/SAS auth is disabled. Standard uses a public endpoint with TLS 1.2 minimum and Entra RBAC; **Private Link requires Premium**. Standard supports sessions and duplicate detection, but neither is enabled here. If the transport later needs either feature, use a new queue; these settings are chosen at creation. Verify the Sender/Receiver assignments are scoped to the queue and allow time for RBAC propagation before testing each identity. The runtime uses pre-provisioned entities and Entra token credentials; Wolverine system queues and broker auto-provisioning remain disabled.
- Incremental redeployments do not remove an old role assignment or PostgreSQL admin when its object ID changes. Explicitly revoke superseded access during any later identity rotation.

References: Microsoft Learn [PostgreSQL compute](https://learn.microsoft.com/azure/postgresql/compute-storage/concepts-compute), [PostgreSQL resource API](https://learn.microsoft.com/azure/templates/microsoft.dbforpostgresql/2025-08-01/flexibleservers), [PostgreSQL Private Link](https://learn.microsoft.com/azure/postgresql/network/concepts-networking-private-link), [PostgreSQL Entra auth](https://learn.microsoft.com/azure/postgresql/security/security-entra-configure), [Service Bus Entra RBAC](https://learn.microsoft.com/azure/service-bus-messaging/authenticate-application), [Service Bus local auth](https://learn.microsoft.com/azure/service-bus-messaging/disable-local-authentication), and [Service Bus Private Link](https://learn.microsoft.com/azure/service-bus-messaging/private-link-service).
