using Azure.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace CmCSP.Data;

public static class AzurePostgresRegistration
{
    public static bool AddCmCspAzurePostgres(this IHostApplicationBuilder builder, TokenCredential credential)
    {
        const string connectionName = "Postgres";
        const string settingName = "ConnectionStrings:Postgres";
        var connectionString = builder.Configuration.GetConnectionString(connectionName);
        if (string.IsNullOrWhiteSpace(connectionString))
            return false;

        NpgsqlConnectionStringBuilder settings;
        try
        {
            settings = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException($"{settingName} must be a valid Npgsql connection string.");
        }

        if (!string.IsNullOrEmpty(settings.Password) || !string.IsNullOrEmpty(settings.Passfile))
            throw new InvalidOperationException($"{settingName} must use Entra authentication without a password or passfile.");

        if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.Database) ||
            string.IsNullOrWhiteSpace(settings.Username))
            throw new InvalidOperationException($"{settingName} must specify the PostgreSQL host, database, and Entra database role (Username).");

        settings.SslMode = SslMode.VerifyFull;
        var passwordlessConnectionString = settings.ConnectionString;
        builder.AddAzureNpgsqlDataSource(connectionName, options =>
        {
            options.ConnectionString = passwordlessConnectionString;
            options.Credential = credential;
        });

        return true;
    }
}
