// =============================================================================
// AI spend budget (subscription scope)
// Monthly Cost Management budget filtered to the AI meter categories
// (Azure OpenAI / Foundry). Budgets are free; notifications are emailed to the
// subscription Owners plus any explicit addresses.
//
// Standalone deployment (does not rerun azd hooks):
//   az deployment sub create -l westeurope -f infra/modules/ai-budget.bicep \
//     -p amount=500 contactEmails="['finops@contoso.com']"
// =============================================================================
targetScope = 'subscription'

@description('Budget resource name.')
param budgetName string = 'cmcsp-ai-spend'

@description('Monthly AI budget in the billing currency.')
@minValue(1)
param amount int = 500

@description('Meter categories that count as AI spend.')
param meterCategories array = [
  'Foundry Models'
  'Foundry Tools'
  'Azure OpenAI'
  'Cognitive Services'
]

@description('Extra email recipients. The subscription Owners are always notified.')
param contactEmails array = []

@description('Budget start: first day of the current month (UTC).')
param startDate string = '${utcNow('yyyy-MM')}-01'

resource budget 'Microsoft.Consumption/budgets@2023-11-01' = {
  name: budgetName
  properties: {
    category: 'Cost'
    amount: amount
    timeGrain: 'Monthly'
    timePeriod: {
      startDate: startDate
    }
    filter: {
      dimensions: {
        name: 'MeterCategory'
        operator: 'In'
        values: meterCategories
      }
    }
    notifications: {
      actual80: {
        enabled: true
        operator: 'GreaterThanOrEqualTo'
        threshold: 80
        thresholdType: 'Actual'
        contactRoles: [ 'Owner' ]
        contactEmails: contactEmails
      }
      actual100: {
        enabled: true
        operator: 'GreaterThanOrEqualTo'
        threshold: 100
        thresholdType: 'Actual'
        contactRoles: [ 'Owner' ]
        contactEmails: contactEmails
      }
      forecast100: {
        enabled: true
        operator: 'GreaterThanOrEqualTo'
        threshold: 100
        thresholdType: 'Forecasted'
        contactRoles: [ 'Owner' ]
        contactEmails: contactEmails
      }
    }
  }
}

output budgetId string = budget.id
