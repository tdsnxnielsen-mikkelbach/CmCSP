targetScope = 'resourceGroup'

param location string

@minLength(6)
@maxLength(50)
param namespaceName string

@minLength(1)
@maxLength(260)
param queueName string

@minLength(36)
@maxLength(36)
param senderPrincipalId string

@minLength(36)
@maxLength(36)
param scheduledPublisherPrincipalId string

@minLength(36)
@maxLength(36)
param receiverPrincipalId string

param tags object = {}

var senderRoleId = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '69a216fc-b8fb-44d8-bc22-1f3c2cd27a39')
var receiverRoleId = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4f6d3b9b-027b-4f4c-9142-0e5a2a2247e0')

resource serviceBus 'Microsoft.ServiceBus/namespaces@2024-01-01' = {
  name: namespaceName
  location: location
  tags: tags
  sku: {
    name: 'Standard'
    tier: 'Standard'
  }
  properties: {
    disableLocalAuth: true
    minimumTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled' // Private endpoints require Premium.
  }
}

resource queue 'Microsoft.ServiceBus/namespaces/queues@2024-01-01' = {
  parent: serviceBus
  name: queueName
  properties: {
    deadLetteringOnMessageExpiration: true
    enableExpress: false
    maxDeliveryCount: 10
    maxSizeInMegabytes: 1024
  }
}

resource sender 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: queue
  name: guid(queue.id, senderPrincipalId, senderRoleId)
  properties: {
    principalId: senderPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: senderRoleId
  }
}

resource scheduledPublisher 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: queue
  name: guid(queue.id, scheduledPublisherPrincipalId, senderRoleId)
  properties: {
    principalId: scheduledPublisherPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: senderRoleId
  }
}

resource receiver 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: queue
  name: guid(queue.id, receiverPrincipalId, receiverRoleId)
  properties: {
    principalId: receiverPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: receiverRoleId
  }
}

output namespaceEndpoint string = serviceBus.properties.serviceBusEndpoint
output queueName string = queue.name
output queueId string = queue.id
