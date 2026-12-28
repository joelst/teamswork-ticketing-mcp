// ---------------------------------------------------------------------------------------------------------------
// The MCP server container app. Deployed after core.bicep and after the image has been pushed to ACR.
// Scale-to-zero Consumption workload: costs nothing while idle, a few cents under normal agent traffic.
// ---------------------------------------------------------------------------------------------------------------
targetScope = 'resourceGroup'

@minLength(3)
@maxLength(12)
param namePrefix string = 'taasmcp'

@minLength(2)
@maxLength(8)
param environmentName string = 'prod'

param location string = resourceGroup().location

@description('Full image reference, e.g. myacr.azurecr.io/teamswork-taas-mcp:1234.')
param containerImage string

@description('Name of the Container Apps environment created by core.bicep.')
param containerAppsEnvironmentName string

@description('Resource ID of the user-assigned identity created by core.bicep.')
param identityId string

@description('ACR login server, e.g. myacr.azurecr.io.')
param registryLoginServer string

@description('Key Vault secret URI holding the Ticketing API key (versionless), from core.bicep output apiKeySecretUri.')
param apiKeySecretUri string

@description('Microsoft Entra tenant ID that issues tokens for the server.')
param entraTenantId string

@description('Application (client) ID of the MCP server app registration.')
param entraClientId string

@description('Optional public base URL (custom domain) used in protected-resource metadata. Leave empty to derive from the request.')
param publicBaseUrl string = ''

@description('Upstream Ticketing API base URL: US (default) https://teamswork.azure-api.net/ticketing/v1, EU https://ticketing-apim-eu.azure-api.net/ticketing/v1, AUS https://ticketing-apim-aus.azure-api.net/ticketing/v1.')
param ticketingBaseUrl string = 'https://teamswork.azure-api.net/ticketing/v1'

@description('IANA time zone used to compute the default timezone offset.')
param defaultTimeZoneId string = 'America/Chicago'

@description('Entra object ID of the service account used to attribute writes made with app-only tokens (e.g. Foundry managed identity). Optional.')
param serviceAccountId string = ''
param serviceAccountName string = ''
param serviceAccountEmail string = ''

// Required, so a deployment without it fails here rather than as a container that won't start: without it, text an
// agent has read could make any outside address a ticket's requestor, and so the recipient of its notifications.
@description('Comma-separated email domains allowed for people outside the assignee list (requestors, people fields), e.g. contoso.com. * allows any domain.')
@minLength(1)
param externalEmailDomains string

@description('Comma-separated Entra client application IDs permitted to call the MCP endpoint. Empty allows any client.')
param acceptedClientApplicationIds string = ''

@description('Comma-separated Entra client application IDs denied access, even if also accepted.')
param blockedClientApplicationIds string = ''

@description('Workspace-based Application Insights connection string for low-cardinality custom metrics. Empty disables export.')
param applicationInsightsConnectionString string = ''

@minValue(0)
@maxValue(10)
param minReplicas int = 0

// One replica: the upstream rate limit (the vendor's 100 requests per minute for the API key), each caller's share of
// it, and the in-flight cap are kept in the server's memory, so a second replica would double every one of them. Raise
// this only after moving those limits to a store the replicas share.
@minValue(1)
@maxValue(1)
param maxReplicas int = 1

param tags object = {
  workload: 'teamswork-taas-mcp'
  environment: environmentName
}

var appName = '${namePrefix}-${environmentName}-app'

resource containerAppsEnv 'Microsoft.App/managedEnvironments@2024-03-01' existing = {
  name: containerAppsEnvironmentName
}

var serviceAccountEnv = empty(serviceAccountId) ? [] : [
  { name: 'Ticketing__ServiceAccount__Id', value: serviceAccountId }
  { name: 'Ticketing__ServiceAccount__Name', value: serviceAccountName }
  { name: 'Ticketing__ServiceAccount__Email', value: serviceAccountEmail }
]


var clientApplicationIdsEnv = concat(
  empty(acceptedClientApplicationIds) ? [] : [
    { name: 'Entra__AcceptedClientApplicationIds', value: acceptedClientApplicationIds }
  ],
  empty(blockedClientApplicationIds) ? [] : [
    { name: 'Entra__BlockedClientApplicationIds', value: blockedClientApplicationIds }
  ],
  empty(applicationInsightsConnectionString) ? [] : [
    { name: 'ApplicationInsights__ConnectionString', value: applicationInsightsConnectionString }
  ])

resource app 'Microsoft.App/containerApps@2024-03-01' = {
  name: appName
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${identityId}': {}
    }
  }
  properties: {
    managedEnvironmentId: containerAppsEnv.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      maxInactiveRevisions: 3
      ingress: {
        external: true
        targetPort: 8080
        transport: 'http'
        allowInsecure: false
        traffic: [
          {
            latestRevision: true
            weight: 100
          }
        ]
      }
      registries: [
        {
          server: registryLoginServer
          identity: identityId
        }
      ]
      secrets: [
        {
          name: 'ticketing-api-key'
          keyVaultUrl: apiKeySecretUri
          identity: identityId
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'mcp'
          image: containerImage
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
          env: concat([
            { name: 'ASPNETCORE_HTTP_PORTS', value: '8080' }
            { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
            { name: 'DOTNET_EnableDiagnostics', value: '0' }
            { name: 'Ticketing__ApiKey', secretRef: 'ticketing-api-key' }
            { name: 'Ticketing__BaseUrl', value: ticketingBaseUrl }
            { name: 'Ticketing__DefaultTimeZoneId', value: defaultTimeZoneId }
            { name: 'Entra__TenantId', value: entraTenantId }
            { name: 'Entra__ClientId', value: entraClientId }
            { name: 'Entra__PublicBaseUrl', value: publicBaseUrl }
            { name: 'Ticketing__ExternalEmailDomains', value: externalEmailDomains }
          ], serviceAccountEnv, clientApplicationIdsEnv)
          // The default timeout is one second, which a quarter of a vCPU overruns now and then while the app is healthy.
          probes: [
            {
              type: 'Startup'
              httpGet: { path: '/healthz', port: 8080, scheme: 'HTTP' }
              initialDelaySeconds: 2
              periodSeconds: 3
              failureThreshold: 10
            }
            {
              type: 'Liveness'
              httpGet: { path: '/healthz', port: 8080, scheme: 'HTTP' }
              periodSeconds: 30
              timeoutSeconds: 5
              failureThreshold: 3
            }
            {
              type: 'Readiness'
              httpGet: { path: '/healthz', port: 8080, scheme: 'HTTP' }
              periodSeconds: 10
              timeoutSeconds: 5
              failureThreshold: 3
            }
          ]
        }
      ]
      scale: {
        minReplicas: minReplicas
        maxReplicas: maxReplicas
        rules: [
          {
            name: 'http-concurrency'
            http: {
              metadata: {
                concurrentRequests: '20'
              }
            }
          }
        ]
      }
    }
  }
}

output containerAppName string = app.name
output containerAppFqdn string = app.properties.configuration.ingress.fqdn
output mcpEndpoint string = 'https://${app.properties.configuration.ingress.fqdn}/mcp'
output latestRevisionName string = app.properties.latestRevisionName
