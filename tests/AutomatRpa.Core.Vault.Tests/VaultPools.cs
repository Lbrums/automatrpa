using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Vault.Tests;

/// <summary>Releases the pooled connections of the vault files in one test's folder only.
/// <see cref="SqliteConnection.ClearAllPools"/> would also dispose the connections another test class, running in
/// parallel, is taking from the pool (CA-011.5 failed that way on Windows CI).</summary>
internal static class VaultPools
{
    public static void Clear(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.db", SearchOption.AllDirectories))
        {
            foreach (var mode in new[] { SqliteOpenMode.ReadWrite, SqliteOpenMode.ReadWriteCreate })
            {
                // The same connection string as VaultStore's, so the same pool.
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = true }.ToString());
                SqliteConnection.ClearPool(connection);
            }
        }
    }
}
