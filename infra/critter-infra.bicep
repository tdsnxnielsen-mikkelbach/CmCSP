// Standalone opt-in deployment. Not referenced by main.bicep or azd.
targetScope = 'resourceGroup'

@description('Azure region for the new resources. Must match the private endpoint subnet VNet region.')
param location string

@description('Globally unique name for a new PostgreSQL Flexible Server.')
@minLength(3)
@maxLength(63)
param postgresServerName string

@description('Object ID of the PostgreSQL Entra administrator in the deployment subscription tenant.')
@minLength(36)
@maxLength(36)
param postgresEntraAdminObjectId string

@description('Exact principal name of the PostgreSQL Entra administrator: user UPN or group/service principal display name.')
@minLength(1)
param postgresEntraAdminPrincipalName string

@description('Directory principal type of the PostgreSQL Entra administrator.')
@allowed(['User', 'Group', 'ServicePrincipal'])
param postgresEntraAdminPrincipalType string

@description('Full resource ID of an existing subnet that can host the PostgreSQL private endpoint, in the deployment subscription.')
@minLength(1)
param postgresPrivateEndpointSubnetId string

@description('Resource group containing the existing privatelink.postgres.database.azure.com private DNS zone.')
@minLength(1)
param postgresPrivateDnsZoneResourceGroupName string

@description('Subscription containing the existing PostgreSQL private DNS zone.')
param postgresPrivateDnsZoneSubscriptionId string = subscription().subscriptionId

@description('Globally unique name for a new Service Bus namespace.')
@minLength(6)
@maxLength(50)
param serviceBusNamespaceName string

@description('Name of the pre-provisioned Service Bus queue.')
@minLength(1)
@maxLength(260)
param serviceBusQueueName string = 'cmcsp-collection'

@description('Object (principal) ID of the existing workload managed identity allowed to send to this queue.')
@minLength(36)
@maxLength(36)
param serviceBusSenderPrincipalId string

@description('Object (principal) ID of the collector identity used by the nightly publisher.')
@minLength(36)
@maxLength(36)
param serviceBusScheduledPublisherPrincipalId string

@description('Object (principal) ID of the existing workload managed identity allowed to receive from this queue.')
@minLength(36)
@maxLength(36)
param serviceBusReceiverPrincipalId string

param tags object = {}

module postgres 'modules/postgresql-flexible.bicep' = {
  name: 'postgres-${uniqueString(deployment().name, postgresServerName)}'
  params: {
    location: location
    serverName: postgresServerName
    entraAdminObjectId: trim(postgresEntraAdminObjectId)
    entraAdminPrincipalName: trim(postgresEntraAdminPrincipalName)
    entraAdminPrincipalType: postgresEntraAdminPrincipalType
    privateEndpointSubnetId: postgresPrivateEndpointSubnetId
    privateDnsZoneResourceGroupName: postgresPrivateDnsZoneResourceGroupName
    privateDnsZoneSubscriptionId: postgresPrivateDnsZoneSubscriptionId
    tags: tags
  }
}

module serviceBus 'modules/service-bus.bicep' = {
  name: 'servicebus-${uniqueString(deployment().name, serviceBusNamespaceName)}'
  params: {
    location: location
    namespaceName: serviceBusNamespaceName
    queueName: serviceBusQueueName
    senderPrincipalId: toLower(trim(serviceBusSenderPrincipalId))
    scheduledPublisherPrincipalId: toLower(trim(serviceBusScheduledPublisherPrincipalId))
    receiverPrincipalId: toLower(trim(serviceBusReceiverPrincipalId))
    tags: tags
  }
}

output postgresFqdn string = postgres.outputs.serverFqdn
output postgresDatabaseName string = postgres.outputs.databaseName
output postgresPrivateEndpointId string = postgres.outputs.privateEndpointId
output serviceBusEndpoint string = serviceBus.outputs.namespaceEndpoint
output serviceBusQueueName string = serviceBus.outputs.queueName
output serviceBusQueueId string = serviceBus.outputs.queueId
