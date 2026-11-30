using Azure.Core;
using Azure.Identity;

namespace CmCSP.Services;

public static class AzureCredentialFactory
{
    public static TokenCredential Create()
    {
        // Container Apps markers also cover hosted workloads whose identity endpoint is missing.
        if (!IsSet("IDENTITY_ENDPOINT") &&
            !IsSet("CONTAINER_APP_NAME") &&
            !IsSet("CONTAINER_APP_JOB_NAME") &&
            !IsSet("CONTAINER_APP_JOB_EXECUTION_NAME"))
            return new ChainedTokenCredential(new AzureCliCredential(), new VisualStudioCredential());

        var clientId = Environment.GetEnvironmentVariable("AZURE_CLIENT_ID");
        if (string.IsNullOrWhiteSpace(clientId))
            return new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned);

        if (!Guid.TryParseExact(clientId, "D", out var id) || id == Guid.Empty)
            throw new InvalidOperationException("AZURE_CLIENT_ID must be the client ID of the workload's user-assigned managed identity.");

        return new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(id.ToString("D")));
    }

    private static bool IsSet(string name) =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name));
}
