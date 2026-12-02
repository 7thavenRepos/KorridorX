using System.Security.Cryptography;
using System.Text;
using KorridorX.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace KorridorX.Services.Compliance;

/// <summary>
/// Serialises initial provider-session ownership across individual and business
/// owner tables. No database transaction is held across a provider request.
/// Both binding writers must take this lease before collision checks and save.
/// </summary>
public sealed class SignaSessionBindingLease : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;

    private SignaSessionBindingLease(NpgsqlConnection connection) => _connection = connection;

    public static async Task<SignaSessionBindingLease> AcquireAsync(
        AppDbContext db,
        string connectionFingerprint,
        string providerSessionId,
        CancellationToken ct = default)
    {
        var key = CreateLockKey(connectionFingerprint, providerSessionId);
        var connectionString = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            Pooling = false
        };
        var lease = new SignaSessionBindingLease(new NpgsqlConnection(connectionString.ConnectionString));
        try
        {
            await lease._connection.OpenAsync(ct);
            await using var command = new NpgsqlCommand(
                "SELECT pg_try_advisory_lock(hashtextextended(@key, 0))", lease._connection);
            command.Parameters.AddWithValue("key", key);
            if (await command.ExecuteScalarAsync(ct) is not true)
                throw new InvalidOperationException("This verification session is already being bound. Refresh shortly.");
            return lease;
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }

    public static string CreateLockKey(string connectionFingerprint, string providerSessionId)
    {
        if (connectionFingerprint is null || connectionFingerprint.Length != 64 ||
            connectionFingerprint.Any(x => !Uri.IsHexDigit(x)) ||
            providerSessionId is not { Length: 36 } ||
            !Guid.TryParseExact(providerSessionId, "D", out var session) || session == Guid.Empty)
            throw new ArgumentException("A valid Signa connection and session identity are required.");

        // One key regardless of UUID/hex casing. Do not expose the provider
        // session identifier as advisory-lock text or accidentally lock only a
        // person/reference instead of the cross-table session identity.
        var value = "Blaaiz|" + connectionFingerprint.ToLowerInvariant() + "|" + session.ToString("D");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        return "korridorx:signa-session-binding:" + hash;
    }

    // Disposing this non-pooled connection releases its session advisory lock
    // on every path, including exceptions and cancellation. Never return it to
    // a pool while a binding lock is held.
    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
