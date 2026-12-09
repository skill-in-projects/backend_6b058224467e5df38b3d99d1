using Npgsql;
using Pgvector.Npgsql;

namespace Backend.Services;

/// <summary>Opens database connections. The app's database role has a restricted default search_path, so public is set first.</summary>
public sealed class Database
{
    private readonly NpgsqlDataSource _dataSource;

    public Database(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Database connection string not found");

        // UseVector lets the app read and write vector columns (the treatment search keeps its embeddings there)
        var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
        dataSourceBuilder.UseVector();
        _dataSource = dataSourceBuilder.Build();
    }

    public async Task<NpgsqlConnection> OpenAsync(CancellationToken ct = default)
    {
        var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var setPath = new NpgsqlCommand("SET search_path = public, \"$user\";", conn);
        await setPath.ExecuteNonQueryAsync(ct);
        return conn;
    }

    /// <summary>Asks the database a tiny question. Throws if it does not answer before the token is cancelled.</summary>
    public async Task PingAsync(CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT 1", conn);
        await cmd.ExecuteScalarAsync(ct);
    }
}
