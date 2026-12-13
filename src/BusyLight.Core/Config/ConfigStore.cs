using Microsoft.Data.Sqlite;

namespace BusyLight.Core.Config;

/// <summary>
/// Key/value settings in a per-user SQLite database.
/// Table: settings(key, value, description, is_sensitive, updated_utc).
/// </summary>
public sealed class ConfigStore
{
    private const string ProtectedPrefix = "enc:";
    private readonly string _connectionString;
    private readonly IValueProtector _protector;

    public string DatabasePath { get; }

    public ConfigStore(string databasePath, IValueProtector protector)
    {
        DatabasePath = databasePath;
        _protector = protector;
        // Pooling off so the file is not held open between calls (lets the user copy/replace it).
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
    }

    /// <summary>
    /// Creates the database and seeds any missing settings with their defaults and descriptions.
    /// Safe to call on every start: existing values are never overwritten.
    /// Returns true when the database file did not exist before (first run).
    /// </summary>
    public bool EnsureCreated()
    {
        var directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var firstRun = !File.Exists(DatabasePath);

        using var connection = Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText =
                """
                CREATE TABLE IF NOT EXISTS settings (
                    key          TEXT PRIMARY KEY,
                    value        TEXT NOT NULL DEFAULT '',
                    description  TEXT NOT NULL DEFAULT '',
                    is_sensitive INTEGER NOT NULL DEFAULT 0,
                    updated_utc  TEXT NOT NULL DEFAULT ''
                );
                """;
            create.ExecuteNonQuery();
        }

        using var transaction = connection.BeginTransaction();
        foreach (var definition in SettingDefinitions.All)
        {
            using var seed = connection.CreateCommand();
            seed.Transaction = transaction;
            seed.CommandText =
                """
                INSERT INTO settings (key, value, description, is_sensitive, updated_utc)
                VALUES ($key, $value, $description, $sensitive, $now)
                ON CONFLICT(key) DO UPDATE SET description = excluded.description, is_sensitive = excluded.is_sensitive;
                """;
            seed.Parameters.AddWithValue("$key", definition.Key);
            seed.Parameters.AddWithValue("$value", definition.Default);
            seed.Parameters.AddWithValue("$description", definition.Description);
            seed.Parameters.AddWithValue("$sensitive", definition.IsSensitive ? 1 : 0);
            seed.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
            seed.ExecuteNonQuery();
        }
        transaction.Commit();
        return firstRun;
    }

    public string Get(string key)
    {
        var definition = SettingDefinitions.Find(key);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        var raw = command.ExecuteScalar() as string;
        if (raw == null) return definition?.Default ?? "";

        if (definition is { IsSensitive: true } && raw.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
        {
            try
            {
                return _protector.Unprotect(raw[ProtectedPrefix.Length..]);
            }
            catch
            {
                // Database copied from another user/PC: the value cannot be decrypted. Treat as not set.
                return "";
            }
        }
        return raw;
    }

    public void Set(string key, string value)
    {
        var definition = SettingDefinitions.Find(key)
            ?? throw new ArgumentException($"Unknown setting '{key}'.", nameof(key));
        value ??= "";
        var stored = definition.IsSensitive && value.Length > 0
            ? ProtectedPrefix + _protector.Protect(value)
            : value;

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO settings (key, value, description, is_sensitive, updated_utc)
            VALUES ($key, $value, $description, $sensitive, $now)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$key", definition.Key);
        command.Parameters.AddWithValue("$value", stored);
        command.Parameters.AddWithValue("$description", definition.Description);
        command.Parameters.AddWithValue("$sensitive", definition.IsSensitive ? 1 : 0);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
        command.ExecuteNonQuery();
    }

    /// <summary>The value exactly as stored on disk (used by tests to prove sensitive values are not plain text).</summary>
    internal string? GetRaw(string key)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
