using Azure.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace CmCSP.Data;

public static class CmCspDatabaseRegistration
{
    public static bool AddCmCspDbContextFactory(this IHostApplicationBuilder builder, TokenCredential credential)
    {
        var provider = ConfigurePostgres(builder, credential);
        if (!provider && string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("Sql")))
            return false;

        builder.Services.AddDbContextFactory<CmcspDbContext>((services, options) =>
            Configure(services, options, provider));
        return true;
    }

    public static bool AddCmCspDbContext(this IHostApplicationBuilder builder, TokenCredential credential)
    {
        var provider = ConfigurePostgres(builder, credential);
        if (!provider && string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("Sql")))
            return false;

        builder.Services.AddDbContext<CmcspDbContext>((services, options) =>
            Configure(services, options, provider));
        return true;
    }

    private static bool ConfigurePostgres(IHostApplicationBuilder builder, TokenCredential credential)
    {
        var postgres = builder.Configuration.GetConnectionString("Postgres");
        var sqlServer = builder.Configuration.GetConnectionString("Sql");
        if (!string.IsNullOrWhiteSpace(postgres) && !string.IsNullOrWhiteSpace(sqlServer))
            throw new InvalidOperationException(
                "Configure only one database provider: ConnectionStrings:Postgres or ConnectionStrings:Sql.");

        return !string.IsNullOrWhiteSpace(postgres) && builder.AddCmCspAzurePostgres(credential);
    }

    private static void Configure(IServiceProvider services, DbContextOptionsBuilder options, bool usePostgres)
    {
        if (usePostgres)
        {
            options.UseNpgsql(services.GetRequiredService<NpgsqlDataSource>());
            return;
        }

        var sqlServer = services.GetRequiredService<IConfiguration>().GetConnectionString("Sql");
        if (string.IsNullOrWhiteSpace(sqlServer))
            throw new InvalidOperationException("ConnectionStrings:Sql is not configured.");

        options.UseSqlServer(sqlServer);
    }
}
