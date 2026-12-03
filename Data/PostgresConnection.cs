using Npgsql;

namespace BitSprint.Data;

internal static class PostgresConnection
{
    public static NpgsqlDataSource CreateDataSource(IConfiguration configuration)
    {
        var value = configuration.GetConnectionString("BitSprintPostgres");
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException("ConnectionStrings:BitSprintPostgres is required.");
        }

        NpgsqlConnectionStringBuilder settings;
        try
        {
            settings = new NpgsqlConnectionStringBuilder(value);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("ConnectionStrings:BitSprintPostgres is invalid.");
        }

        if (Uri.CheckHostName(settings.Host) != UriHostNameType.Dns
            || string.IsNullOrWhiteSpace(settings.Database)
            || string.IsNullOrWhiteSpace(settings.Username)
            || string.IsNullOrWhiteSpace(settings.Password)
            || settings.Port is < 1 or > 65535
            || settings.SslMode != SslMode.VerifyFull)
        {
            throw new InvalidOperationException(
                "ConnectionStrings:BitSprintPostgres requires one DNS hostname, valid port, database, username, password, and SSL Mode=VerifyFull.");
        }

        settings.GssEncryptionMode = GssEncryptionMode.Disable;
        settings.Timeout = Math.Clamp(settings.Timeout, 1, 10);
        settings.CommandTimeout = Math.Clamp(settings.CommandTimeout, 1, 30);
        settings.Pooling = true;
        settings.MinPoolSize = 0;
        settings.MaxPoolSize = Math.Clamp(settings.MaxPoolSize, 1, 10);
        settings.PersistSecurityInfo = false;
        settings.IncludeErrorDetail = false;
        settings.LogParameters = false;

        try
        {
            return NpgsqlDataSource.Create(settings);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("ConnectionStrings:BitSprintPostgres is invalid.");
        }
    }
}
