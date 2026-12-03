using Azure.Core;
using Azure.Identity;
using Microsoft.Identity.Client;
using System.Text.Json;
using System.Collections.Concurrent;
using CmCSP.Models;

namespace CmCSP.Services;

/// <summary>
/// Acquires OAuth2 bearer tokens for the Azure Management API.
///
/// API authentication uses managed-identity federation, a legacy client secret, or the shared
/// workload credential directly. Web OIDC adds a managed-identity assertion during authorization-code
/// redemption when federation is enabled; the secret fallback is only for non-federated deployments.
///
/// Phase 9 (multi-tenancy): when a per-customer <see cref="TenantScope"/> is ambient and the
/// service is running in service-principal mode, ARM tokens are acquired against the customer's
/// own tenant authority (GDAP delegated access). MSAL keeps a per-tenant token cache, so tenants
/// never share cached tokens. In the single-tenant path the scope is Unscoped and behaviour is
/// identical to before. Managed-identity mode cannot cross tenants, so it always uses the home
/// identity regardless of scope unless managed-identity federation is enabled.
/// </summary>
public sealed class AzureTokenService
{
    private static readonly string[]    MsalScopes       = ["https://management.azure.com/.default"];
    private static readonly string[]    AzureScopes      = ["https://management.azure.com/.default"];
    private static readonly string[]    GraphMsalScopes  = ["https://graph.microsoft.com/.default"];
    private static readonly string[]    GraphAzureScopes = ["https://graph.microsoft.com/.default"];

    private readonly IConfidentialClientApplication? _app;
    private readonly TokenCredential                 _credential;
    private readonly TenantScopeAccessor?            _scopeAccessor;
    private readonly string                          _homeTenantId;
    private readonly string                          _clientId;
    private readonly bool                            _useManagedIdentityFederation;
    private readonly ConcurrentDictionary<string, ClientAssertionCredential> _federatedCredentials =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// <c>true</c> when using an Entra app service principal, with a client secret or federation;
    /// <c>false</c> when using the shared workload credential.
    /// Export provisioning requires the SP path — call this before attempting provisioning.
    /// </summary>
    public bool UsingServicePrincipal => _app is not null || _useManagedIdentityFederation;

    public AzureTokenService(
        CostManagementOptions options,
        TokenCredential credential,
        TenantScopeAccessor? scopeAccessor = null)
    {
        _credential = credential;
        _scopeAccessor = scopeAccessor;
        _clientId = options.ClientId;
        _homeTenantId  = string.IsNullOrWhiteSpace(options.MultiTenancy.HomeTenantId)
            ? options.TenantId
            : options.MultiTenancy.HomeTenantId;
        _useManagedIdentityFederation = options.UseManagedIdentityFederation;

        if (_useManagedIdentityFederation)
        {
            if (string.IsNullOrWhiteSpace(_clientId))
                throw new InvalidOperationException(
                    "AzureCostManagement:ClientId is required when managed-identity federation is enabled.");
            if (!Guid.TryParse(_homeTenantId, out _))
                throw new InvalidOperationException(
                    "AzureCostManagement:TenantId or MultiTenancy:HomeTenantId must be a valid tenant ID for managed-identity federation.");
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AZURE_CLIENT_ID")))
                throw new InvalidOperationException(
                    "AZURE_CLIENT_ID must select the user-assigned managed identity trusted by the app registration.");
        }
        else if (!string.IsNullOrEmpty(options.ClientSecret))
        {
            _app = ConfidentialClientApplicationBuilder
                .Create(options.ClientId)
                .WithClientSecret(options.ClientSecret)
                .WithAuthority(AzureCloudInstance.AzurePublic, options.TenantId)
                .Build();
        }
    }

    /// <summary>
    /// Acquires an ARM token for the tenant resolved from the ambient <see cref="TenantScope"/>
    /// (the home tenant in the single-tenant path).
    /// </summary>
    public Task<string> GetAccessTokenAsync(CancellationToken ct = default) =>
        GetAccessTokenAsync(ResolveCustomerTenantId(), ct);

    /// <summary>
    /// Acquires an ARM token for a specific customer tenant (GDAP delegated access). When
    /// <paramref name="customerTenantId"/> is null/empty or the home tenant, the home authority
    /// is used. Cross-tenant acquisition requires service-principal mode; managed-identity mode
    /// ignores the tenant and uses the home identity.
    /// </summary>
    public async Task<string> GetAccessTokenAsync(string? customerTenantId, CancellationToken ct = default)
    {
        if (_useManagedIdentityFederation)
        {
            var federatedToken = await GetFederatedCredential(customerTenantId).GetTokenAsync(
                new TokenRequestContext(MsalScopes), ct);
            return federatedToken.Token;
        }

        if (_app is not null)
        {
            var builder = _app.AcquireTokenForClient(MsalScopes);

            // Per-tenant authority override for cross-tenant (GDAP) reads. MSAL caches the
            // resulting token per tenant, so customers never share a cached token.
            if (!string.IsNullOrWhiteSpace(customerTenantId) &&
                !string.Equals(customerTenantId, _homeTenantId, StringComparison.OrdinalIgnoreCase))
            {
                builder = builder.WithTenantId(customerTenantId);
            }

            var result = await builder.ExecuteAsync(ct);
            return result.AccessToken;
        }

        // A managed identity cannot acquire cross-tenant tokens directly with a
        // single identity, so the customer tenant is intentionally ignored here.
        var workloadToken = await _credential.GetTokenAsync(
            new TokenRequestContext(AzureScopes), ct);
        return workloadToken.Token;
    }

    /// <summary>
    /// Acquires a Microsoft Graph token for the home (partner) tenant. Used for directory reads
    /// that are home-tenant scoped, such as resolving a customer tenant's organisation display
    /// name via <c>tenantRelationships/findTenantInformationByTenantId</c>
    /// (requires the <c>CrossTenantInformation.ReadBasic.All</c> application permission).
    /// </summary>
    public async Task<string> GetGraphTokenAsync(CancellationToken ct = default)
    {
        if (_useManagedIdentityFederation)
        {
            var federatedToken = await GetFederatedCredential(_homeTenantId).GetTokenAsync(
                new TokenRequestContext(GraphMsalScopes), ct);
            return federatedToken.Token;
        }

        if (_app is not null)
        {
            var result = await _app.AcquireTokenForClient(GraphMsalScopes).ExecuteAsync(ct);
            return result.AccessToken;
        }

        var workloadToken = await _credential.GetTokenAsync(
            new TokenRequestContext(GraphAzureScopes), ct);
        return workloadToken.Token;
    }

    private ClientAssertionCredential GetFederatedCredential(string? tenantId)
    {
        var targetTenantId = string.IsNullOrWhiteSpace(tenantId) ? _homeTenantId : tenantId;
        return _federatedCredentials.GetOrAdd(targetTenantId, tenant =>
            new ClientAssertionCredential(
                tenant,
                _clientId,
                async ct =>
                {
                    var assertion = await _credential.GetTokenAsync(
                        new TokenRequestContext(["api://AzureADTokenExchange/.default"]), ct);
                    return assertion.Token;
                }));
    }

    /// <summary>
    /// The customer tenant to acquire tokens for, taken from the ambient scope. Returns null in
    /// the single-tenant/unscoped/partner-aggregate path so the home authority is used.
    /// </summary>
    private string? ResolveCustomerTenantId()
    {
        var scope = _scopeAccessor?.Current;
        if (scope is null || scope.IsUnscoped || scope.IsPartner || scope.IsDenied)
            return null;

        return string.IsNullOrWhiteSpace(scope.TenantId) ? null : scope.TenantId;
    }

    /// <summary>
    /// Returns the Entra App service principal's directory object id (the <c>oid</c> claim
    /// from its own access token), or <c>null</c> when not running in service-principal mode.
    /// Used as the <c>principalId</c> when assigning roles to the SP — avoids a Microsoft
    /// Graph lookup, since the SP's token already contains its object id.
    /// </summary>
    public Task<string?> GetServicePrincipalObjectIdAsync(CancellationToken ct = default) =>
        GetServicePrincipalObjectIdAsync(null, ct);

    /// <summary>
    /// Returns the Entra App service principal's directory object id <b>in the given tenant</b>.
    /// A multi-tenant app has a distinct SP object id in every tenant it is consented to, so a
    /// cross-tenant role assignment must use the customer tenant's SP id — which is the <c>oid</c>
    /// claim of an access token acquired against that tenant (no Microsoft Graph call needed).
    /// Returns <c>null</c> when not running in service-principal mode.
    /// </summary>
    public async Task<string?> GetServicePrincipalObjectIdAsync(string? customerTenantId, CancellationToken ct = default)
    {
        if (!UsingServicePrincipal) return null;

        var token = await GetAccessTokenAsync(customerTenantId, ct);
        var parts = token.Split('.');
        if (parts.Length < 2) return null;

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload += (payload.Length % 4) switch { 2 => "==", 3 => "=", _ => string.Empty };
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            return doc.RootElement.TryGetProperty("oid", out var oid) ? oid.GetString() : null;
        }
        catch
        {
            return null;
        }
    }
}
