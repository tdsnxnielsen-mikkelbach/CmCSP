// CmCSP – Application infrastructure (resource group scope)
// Creates: Storage Account, Container Registry, Key Vault, Log Analytics, Container Apps Environment,
//          Container App, scheduled collector publisher, and optional queue worker.
//
// All resources share a single resource group (rg-cmcsp-app).
// Storage concerns (export + cache) are also deployed here via main.bicep.

targetScope = 'resourceGroup'

@description('Base name used for the Container App and related resources.')
param appName string = 'cmcsp'

@description('Azure Container Registry name (must be globally unique, alphanumeric, 5–50 chars).')
param acrName string

@description('Key Vault name (globally unique, 3–24 chars, alphanumeric and hyphens).')
param keyVaultName string

@description('Azure region.')
param location string = 'swedencentral'

@description('Container image to deploy, e.g. cmcspacr.azurecr.io/cmcsp:latest. Leave empty for first-time deploy (placeholder image used).')
param containerImage string = 'mcr.microsoft.com/azuredocs/containerapps-helloworld:latest'

@description('Container image for the cost collector job. Defaults to placeholder on first deploy; updated by the azd postdeploy hook.')
param collectJobImage string = 'mcr.microsoft.com/azuredocs/containerapps-helloworld:latest'

@description('CPU allocation for the Container App (vCPU).')
param containerCpu string = '0.5'

@description('Memory allocation for the Container App.')
param containerMemory string = '1Gi'

@description('Minimum replica count. Keep at 1 for Blazor Server: scale-to-zero drops SignalR circuits and forces cold container + SQL-serverless resume on the next visit.')
param minReplicas int = 1

@description('Maximum replica count.')
param maxReplicas int = 4

@description('HTTP concurrent-requests threshold per replica before scaling out.')
param scaleHttpConcurrentRequests int = 50

@description('Number of parallel collector executions a single "Collect now" fans out to (scale lever for larger CSP estates: each execution handles a disjoint COLLECT_PARTITION_INDEX slice of the customer/subscription set). 1 = single execution.')
@minValue(1)
@maxValue(20)
param collectorPartitionCount int = 1

@description('Enable the opt-in Service Bus collection path.')
param collectionMessagingEnabled bool = false

@description('Service Bus namespace name without the servicebus.windows.net suffix.')
param serviceBusNamespaceName string = ''

@description('Pre-provisioned collection queue name.')
param serviceBusQueueName string = 'cmcsp-collection'

@description('Phase 9 (CSP multi-tenancy) master switch. false = single-tenant (home tenant only); true = partners see all registered customers and per-tenant scoping/GDAP applies. Requires the SQL data platform.')
param multiTenancyEnabled bool = false

@description('Phase 9: the CSP\'s own (home) Entra tenant GUID. A user whose token tid matches this is the partner. Leave empty to default to AzureCostManagement:TenantId.')
param homeTenantId string = ''

@description('Enable federated managed-identity credentials for ARM/Graph API calls. Requires a federated credential on the Entra app for both workload identities.')
param useManagedIdentityFederation bool = false

@description('Tags to apply to all resources.')
param tags object = {}

@description('When set, stamps the Container App with the azd-service-name tag so `azd deploy` can locate it. Leave empty for script-based deploys.')
param azdServiceName string = ''

// ── Log Analytics Workspace ──────────────────────────────────────────────────

resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2022-10-01' = {
  name: '${appName}-logs'
  location: location
  tags: tags
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
  }
}

// ── Azure Container Registry ─────────────────────────────────────────────────

resource acr 'Microsoft.ContainerRegistry/registries@2023-01-01-preview' = {
  name: acrName
  location: location
  tags: tags
  sku: { name: 'Basic' }
  properties: {
    adminUserEnabled: false // use managed identity pull — no username/password
  }
}

// ── User-assigned identity for ACR pulls ─────────────────────────────────────
// A dedicated pull identity (rather than each resource's SystemAssigned identity)
// is required to break a chicken-and-egg on first deploy: the Container App / Job
// declare this ACR in `registries`, and Container Apps validates registry access
// while provisioning the very first revision. A SystemAssigned identity does not
// exist until the resource is created, so its AcrPull role can only be assigned
// *after* provisioning has already started — the validation then hangs until it
// times out. This identity is created and granted AcrPull up-front, and the app
// and job take an explicit dependency on that grant (see `dependsOn` below).

var acrPullRoleId = '7f951dda-4ed3-4680-a7ca-43fe172d538d'

resource acrPullIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-${appName}-acrpull'
  location: location
  tags: tags
}

resource acrPullUamiRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(acr.id, acrPullIdentity.id, acrPullRoleId)
  scope: acr
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', acrPullRoleId)
    principalId: acrPullIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource webIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-${appName}-web'
  location: location
  tags: tags
}

resource collectIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-${appName}-collect'
  location: location
  tags: tags
}

// ── Key Vault ────────────────────────────────────────────────────────────────
// Stores secrets referenced as environment variables by the Container App.
// The Container App managed identity is granted 'Key Vault Secrets User'.

resource kv 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: keyVaultName
  location: location
  tags: tags
  properties: {
    sku: { family: 'A', name: 'standard' }
    tenantId: subscription().tenantId
    enableRbacAuthorization: true   // use RBAC (not access policies)
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
    publicNetworkAccess: 'Enabled'
  }
}

// ── Container Apps Environment ───────────────────────────────────────────────

resource caEnv 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: '${appName}-env'
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logAnalytics.properties.customerId
        sharedKey: logAnalytics.listKeys().primarySharedKey
      }
    }
  }
}

// ── Container App ────────────────────────────────────────────────────────────

resource containerApp 'Microsoft.App/containerApps@2024-03-01' = {
  name: appName
  location: location
  tags: union(tags, empty(azdServiceName) ? {} : { 'azd-service-name': azdServiceName })
  identity: {
    // The dedicated workload identity handles runtime access; ACR pulls use their separate identity.
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${acrPullIdentity.id}': {}
      '${webIdentity.id}': {}
    }
  }
  // Ensure the pull identity already holds AcrPull before the first revision is
  // provisioned, otherwise registry validation hangs until it times out.
  dependsOn: [
    acrPullUamiRole
    kvSecretsRole
    kvSecretsOfficerRole
  ]
  properties: {
    managedEnvironmentId: caEnv.id
    configuration: {
      ingress: {
        external: true
        targetPort: 80
        transport: 'http'
        allowInsecure: false
      }
      // Register this ACR for image pulls using the dedicated user-assigned
      // identity (granted AcrPull above). `azd provision` runs with the public
      // MCR placeholder image; the registry entry must already be present so the
      // later `azd deploy` image swap to <acr>/cmcsp/web-csp-cost can authenticate.
      registries: [
        {
          server: acr.properties.loginServer
          identity: acrPullIdentity.id
        }
      ]
      // The postprovision hook wires the Key Vault reference after seeding the secret.
    }
    template: {
      containers: [
        {
          name: appName
          image: containerImage
          resources: {
            cpu: json(containerCpu)
            memory: containerMemory
          }
          env: [
            // ── Core configuration ──────────────────────────────────────────
            // All AzureCostManagement settings flow through environment variables.
            // Format: double-underscore maps to colon in ASP.NET Core config.
            // Legacy ClientSecret and connection strings should be stored in Key Vault
            // and referenced via secretRef; federated deployments omit ClientSecret.
            {
              name: 'KeyVaultUri'
              value: kv.properties.vaultUri
            }
            {
              name: 'AZURE_CLIENT_ID'
              value: webIdentity.properties.clientId
            }
            {
              name: 'ASPNETCORE_ENVIRONMENT'
              value: 'Production'
            }
            {
              name: 'ASPNETCORE_URLS'
              value: 'http://+:80'
            }
            // ── Cost Management API (Query mode) ────────────────────────────
            // TenantId and ClientId are plain strings. ClientSecret is only used when
            // federation is disabled; federated OIDC uses the web UAMI assertion.
            {
              name: 'AzureCostManagement__TenantId'
              value: '' // set via az containerapp update (postprovision hook)
            }
            {
              name: 'AzureCostManagement__ClientId'
              value: '' // set via az containerapp update (postprovision hook)
            }
            {
              name: 'AzureCostManagement__UseManagedIdentityFederation'
              value: '${useManagedIdentityFederation}'
            }
            // Postprovision sets the web UAMI client assertion settings when enabled.
            // ── Blob Export mode ────────────────────────────────────────────
            {
              name: 'AzureCostManagement__ExportBlob__Enabled'
              value: 'true'
            }
            {
              name: 'AzureCostManagement__ExportBlob__StorageAccountUri'
              value: '' // set to https://<exportStorageAccount>.blob.core.windows.net
            }
            {
              name: 'AzureCostManagement__ExportBlob__ContainerName'
              value: 'cost-exports'
            }
            {
              name: 'AzureCostManagement__ExportBlob__BlobPrefix'
              value: 'exports'
            }            
            {
              name: 'AzureCostManagement__ExportBlob__StorageAccountResourceId'
              value: '' // set to the ARM resource ID of the export storage account
            }            // ── Azure distributed cache ─────────────────────────────────────
            {
              name: 'AzureCostManagement__AzureCache__Enabled'
              value: 'true'
            }
            {
              name: 'AzureCostManagement__AzureCache__StorageAccountUri'
              value: '' // set to https://<exportStorageAccount>.blob.core.windows.net
            }
            {
              name: 'AzureCostManagement__AzureCache__TableName'
              value: 'cmcspcache'
            }
            {
              name: 'AzureCostManagement__AzureCache__CacheContainerName'
              value: 'cmcspcache'
            }
            // ── Cost collector job coordinates (for the "Collect now" button) ─
            // The app's managed identity starts this job via ARM jobs/start
            // (granted by collectJobOperatorAssignment) and polls its status.
            {
              name: 'CollectorJob__SubscriptionId'
              value: subscription().subscriptionId
            }
            {
              name: 'CollectorJob__ResourceGroup'
              value: resourceGroup().name
            }
            {
              name: 'CollectorJob__JobName'
              value: '${appName}-collect'
            }
            {
              // How many parallel executions "Collect now" launches (scale-out for larger
              // estates). Each execution self-selects COLLECT_PARTITION_INDEX 0..count-1.
              name: 'CollectorJob__PartitionCount'
              value: '${collectorPartitionCount}'
            }
            {
              name: 'CollectionMessaging__Enabled'
              value: '${collectionMessagingEnabled}'
            }
            {
              name: 'CollectionMessaging__FullyQualifiedNamespace'
              value: empty(serviceBusNamespaceName) ? '' : '${serviceBusNamespaceName}.servicebus.windows.net'
            }
            {
              name: 'CollectionMessaging__QueueName'
              value: serviceBusQueueName
            }
            {
              name: 'CollectionMessaging__PartitionCount'
              value: '${collectorPartitionCount}'
            }
            // ── Phase 9: CSP multi-tenancy ──────────────────────────────────
            // Off by default = single-tenant. When true, partners see all registered
            // customers and per-tenant scoping/GDAP applies (requires the SQL data platform).
            {
              name: 'AzureCostManagement__MultiTenancy__Enabled'
              value: '${multiTenancyEnabled}'
            }
            {
              // Empty -> the app falls back to AzureCostManagement:TenantId (the home tenant).
              name: 'AzureCostManagement__MultiTenancy__HomeTenantId'
              value: homeTenantId
            }
            // ── Ion Gateway + Partner Center (margin enrichment) ────────────
            // Base URLs + auth mode are non-secret and set here. The API keys are wired by the
            // postprovision hook (Key Vault secret → Container App secret → secretRef env) only
            // when supplied, so an unconfigured deployment simply runs with native cost only.
            {
              name: 'IonGateway__BaseUrl'
              value: 'https://gateway.greentree-40a949e3.swedencentral.azurecontainerapps.io'
            }
            {
              name: 'PartnerCenter__BaseUrl'
              value: 'https://ca-pct.yellowplant-f470b585.swedencentral.azurecontainerapps.io'
            }
            {
              name: 'PartnerCenter__AuthMode'
              value: 'secureapp'
            }
          ]
        }
      ]
      scale: {
        minReplicas: minReplicas
        maxReplicas: maxReplicas
        // Explicit HTTP scale rule. Default autoscale only reacts to CPU (~4 cores),
        // which a SignalR/IO-bound dashboard rarely hits, so it would never scale out.
        // Concurrency-based scaling matches the workload; Container Apps provides the
        // session affinity Blazor Server needs across replicas.
        rules: [
          {
            name: 'http-concurrency'
            http: {
              metadata: {
                concurrentRequests: '${scaleHttpConcurrentRequests}'
              }
            }
          }
        ]
      }
    }
  }
}

// ── Role: Container App UAMI → Key Vault Secrets User ────────────────────────

var kvSecretsUserRoleId = '4633458b-17de-408a-b874-0445c86b69e6'

resource kvSecretsRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(kv.id, webIdentity.id, kvSecretsUserRoleId)
  scope: kv
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', kvSecretsUserRoleId)
    principalId: webIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// ── Role: Container App UAMI → Key Vault Secrets Officer (write secrets) ────
// Required so the app can persist user-added subscription IDs to Key Vault.

var kvSecretsOfficerRoleId = 'b86a8fe4-44ce-4948-aee5-eccb2c155cd7'

resource kvSecretsOfficerRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(kv.id, webIdentity.id, kvSecretsOfficerRoleId)
  scope: kv
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', kvSecretsOfficerRoleId)
    principalId: webIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// ── Cost Collector Job ───────────────────────────────────────────────────────
// Refreshes the shared cost-data cache (the four aggregate datasets every page reads).
// Two ways to run:
//   • Schedule – nightly at 02:00 UTC (cronExpression below).
//   • Manual   – started on demand from the dashboard "Collect now" button, which calls
//                the ARM `jobs/start` action using the Container App's managed identity
//                (granted via collectJobOperatorAssignment below).
// A Schedule-triggered job can still be started manually via the start API, so a single
// job resource serves both paths. Runtime storage/Key Vault access uses its own
// user-assigned identity (storage roles granted in main.bicep, KV role below).

resource collectJob 'Microsoft.App/jobs@2024-03-01' = {
  name: '${appName}-collect'
  location: location
  tags: tags
  identity: {
    // The dedicated workload identity handles runtime access; ACR pulls use their separate identity.
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${acrPullIdentity.id}': {}
      '${collectIdentity.id}': {}
    }
  }
  dependsOn: [
    acrPullUamiRole
    collectJobKvSecretsRole
  ]
  properties: {
    environmentId: caEnv.id
    configuration: {
      triggerType: 'Schedule'
      replicaTimeout: 1800     // 30 min – cost collection across many subscriptions can be slow
      replicaRetryLimit: 1
      scheduleTriggerConfig: {
        // 08:00 UTC – run AFTER the daily Cost Management export has landed (observed ~06:30 UTC).
        // Running earlier (the old 02:00) made the collector re-parse the PREVIOUS day's export,
        // leaving the dashboard ~1 day staler than necessary.
        cronExpression: '0 8 * * *'  // nightly at 08:00 UTC
        // Default parallelism: 1 — one replica collects every subscription. Per-subscription
        // partitioning is now data-safe (CostFact's natural key includes SubscriptionId, so
        // disjoint partitions never conflict). To fan out, set COLLECT_PARTITION_COUNT > 1 and
        // give each scheduled execution a distinct COLLECT_PARTITION_INDEX (0..count-1); the
        // collector then handles only `index % count` of the subscription set. Container Apps
        // Jobs provide no native per-replica task index, so use separate executions (or bump
        // parallelism only with an index source) rather than relying on replica identity.
        parallelism: 1
        replicaCompletionCount: 1
      }
      // Register this ACR using the dedicated pull identity (see Container App note above).
      // The job image is swapped to <acr>/cmcsp-collect by the postdeploy hook.
      registries: [
        {
          server: acr.properties.loginServer
          identity: acrPullIdentity.id
        }
      ]
      // The postprovision hook wires the Key Vault reference after seeding the secret.
    }
    template: {
      containers: [
        {
          name: '${appName}-collect'
          image: collectJobImage
          args: collectionMessagingEnabled ? ['--publish-scheduled'] : []
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: [
            {
              name: 'KeyVaultUri'
              value: kv.properties.vaultUri
            }
            {
              name: 'AZURE_CLIENT_ID'
              value: collectIdentity.properties.clientId
            }
            {
              name: 'ASPNETCORE_ENVIRONMENT'
              value: 'Production'
            }
            {
              name: 'COLLECT_TRIGGER'
              value: 'schedule' // overridden to 'manual' on UI-started executions
            }
            {
              // Default partition count for scheduled runs (1 = single execution collects
              // everything; the collector fans out over customers internally). UI-started
              // scaled runs override COLLECT_PARTITION_COUNT/INDEX per execution.
              name: 'COLLECT_PARTITION_COUNT'
              value: '${collectorPartitionCount}'
            }
            {
              name: 'CollectionMessaging__Enabled'
              value: '${collectionMessagingEnabled}'
            }
            {
              name: 'CollectionMessaging__FullyQualifiedNamespace'
              value: empty(serviceBusNamespaceName) ? '' : '${serviceBusNamespaceName}.servicebus.windows.net'
            }
            {
              name: 'CollectionMessaging__QueueName'
              value: serviceBusQueueName
            }
            {
              name: 'CollectionMessaging__PartitionCount'
              value: '${collectorPartitionCount}'
            }
            // ── Cost Management API (Query mode fallback) ───────────────────
            {
              name: 'AzureCostManagement__TenantId'
              value: '' // set via az containerapp job update (postprovision hook)
            }
            {
              name: 'AzureCostManagement__ClientId'
              value: '' // set via az containerapp job update (postprovision hook)
            }
            {
              name: 'AzureCostManagement__UseManagedIdentityFederation'
              value: '${useManagedIdentityFederation}'
            }
            // ── Blob Export mode ────────────────────────────────────────────
            {
              name: 'AzureCostManagement__ExportBlob__Enabled'
              value: 'true'
            }
            {
              name: 'AzureCostManagement__ExportBlob__StorageAccountUri'
              value: '' // set via postprovision hook
            }
            {
              name: 'AzureCostManagement__ExportBlob__ContainerName'
              value: 'cost-exports'
            }
            {
              name: 'AzureCostManagement__ExportBlob__BlobPrefix'
              value: 'exports'
            }
            {
              name: 'AzureCostManagement__ExportBlob__StorageAccountResourceId'
              value: '' // set via postprovision hook
            }
            // ── Azure distributed cache (also hosts the audit table) ────────
            {
              name: 'AzureCostManagement__AzureCache__Enabled'
              value: 'true'
            }
            {
              name: 'AzureCostManagement__AzureCache__StorageAccountUri'
              value: '' // set via postprovision hook
            }
            {
              name: 'AzureCostManagement__AzureCache__TableName'
              value: 'cmcspcache'
            }
            {
              name: 'AzureCostManagement__AzureCache__CacheContainerName'
              value: 'cmcspcache'
            }
            // ── Phase 9: CSP multi-tenancy ──────────────────────────────────
            // Gates the collector's per-customer fan-out. Off = single-tenant collection.
            {
              name: 'AzureCostManagement__MultiTenancy__Enabled'
              value: '${multiTenancyEnabled}'
            }
            {
              name: 'AzureCostManagement__MultiTenancy__HomeTenantId'
              value: homeTenantId
            }
          ]
        }
      ]
    }
  }
}

resource collectionWorker 'Microsoft.App/containerApps@2025-02-02-preview' = if (collectionMessagingEnabled) {
  name: '${appName}-collect-worker'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${acrPullIdentity.id}': {}
      '${collectIdentity.id}': {}
    }
  }
  dependsOn: [
    acrPullUamiRole
    collectJobKvSecretsRole
  ]
  properties: {
    environmentId: caEnv.id
    configuration: {
      activeRevisionsMode: 'Single'
      registries: [
        {
          server: acr.properties.loginServer
          identity: acrPullIdentity.id
        }
      ]
    }
    template: {
      containers: [
        {
          name: '${appName}-collect-worker'
          image: collectJobImage
          args: ['--worker']
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: [
            {
              name: 'KeyVaultUri'
              value: kv.properties.vaultUri
            }
            {
              name: 'AZURE_CLIENT_ID'
              value: collectIdentity.properties.clientId
            }
            {
              name: 'ASPNETCORE_ENVIRONMENT'
              value: 'Production'
            }
            {
              name: 'CollectionMessaging__Enabled'
              value: 'true'
            }
            {
              name: 'CollectionMessaging__FullyQualifiedNamespace'
              value: empty(serviceBusNamespaceName) ? '' : '${serviceBusNamespaceName}.servicebus.windows.net'
            }
            {
              name: 'CollectionMessaging__QueueName'
              value: serviceBusQueueName
            }
            {
              name: 'CollectionMessaging__PartitionCount'
              value: '${collectorPartitionCount}'
            }
            {
              name: 'AzureCostManagement__TenantId'
              value: ''
            }
            {
              name: 'AzureCostManagement__ClientId'
              value: ''
            }
            {
              name: 'AzureCostManagement__UseManagedIdentityFederation'
              value: '${useManagedIdentityFederation}'
            }
            {
              name: 'AzureCostManagement__ExportBlob__Enabled'
              value: 'true'
            }
            {
              name: 'AzureCostManagement__ExportBlob__ContainerName'
              value: 'cost-exports'
            }
            {
              name: 'AzureCostManagement__ExportBlob__BlobPrefix'
              value: 'exports'
            }
            {
              name: 'AzureCostManagement__AzureCache__Enabled'
              value: 'true'
            }
            {
              name: 'AzureCostManagement__AzureCache__TableName'
              value: 'cmcspcache'
            }
            {
              name: 'AzureCostManagement__AzureCache__CacheContainerName'
              value: 'cmcspcache'
            }
            {
              name: 'AzureCostManagement__MultiTenancy__Enabled'
              value: '${multiTenancyEnabled}'
            }
            {
              name: 'AzureCostManagement__MultiTenancy__HomeTenantId'
              value: homeTenantId
            }
          ]
        }
      ]
      scale: {
        minReplicas: 0
        maxReplicas: 10
        rules: [
          {
            name: 'collection-queue-depth'
            custom: {
              type: 'azure-servicebus'
              metadata: {
                namespace: serviceBusNamespaceName
                queueName: serviceBusQueueName
                messageCount: '1'
              }
              identity: collectIdentity.id
            }
          }
        ]
      }
    }
  }
}

// ── Role: Collect Job UAMI → Key Vault Secrets User ──────────────────────────

resource collectJobKvSecretsRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(kv.id, collectIdentity.id, kvSecretsUserRoleId)
  scope: kv
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', kvSecretsUserRoleId)
    principalId: collectIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// ── Custom role: start the collect job + read its execution status ──────────
// No built-in role grants only `Microsoft.App/jobs/start`, so a tightly-scoped
// custom role is defined and assigned to the Container App MI on the collect job.
// This lets the dashboard "Collect now" button start the job and poll execution
// status without granting broad Container Apps management rights.

resource collectJobOperatorRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(resourceGroup().id, appName, 'collect-job-operator')
  properties: {
    roleName: 'CmCSP Collect Job Operator (${appName})'
    description: 'Start the cost collector job and read its execution status.'
    type: 'CustomRole'
    permissions: [
      {
        actions: [
          'Microsoft.App/jobs/read'
          'Microsoft.App/jobs/start/action'
          'Microsoft.App/jobs/executions/read'
        ]
        notActions: []
      }
    ]
    assignableScopes: [
      resourceGroup().id
    ]
  }
}

resource collectJobOperatorAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!collectionMessagingEnabled) {
  name: guid(collectJob.id, webIdentity.id, collectJobOperatorRole.id)
  scope: collectJob
  properties: {
    roleDefinitionId: collectJobOperatorRole.id
    principalId: webIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// ── Outputs ──────────────────────────────────────────────────────────────────

output containerAppFqdn string = containerApp.properties.configuration.ingress.fqdn
output containerAppName string = containerApp.name
output containerAppPrincipalId string = webIdentity.properties.principalId
output containerAppClientId string = webIdentity.properties.clientId
output containerAppIdentityResourceId string = webIdentity.id
output collectJobName string = collectJob.name
output collectJobPrincipalId string = collectIdentity.properties.principalId
output collectJobClientId string = collectIdentity.properties.clientId
output collectJobIdentityResourceId string = collectIdentity.id
output collectionWorkerName string = collectionMessagingEnabled ? '${appName}-collect-worker' : ''
output acrLoginServer string = acr.properties.loginServer
output keyVaultUri string = kv.properties.vaultUri
output logAnalyticsWorkspaceId string = logAnalytics.id
