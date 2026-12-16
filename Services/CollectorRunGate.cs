using Microsoft.Data.Sqlite;

namespace Webezida.Services;

/// <summary>Process gate backed by a renewable SQLite lease for multi-process deployments.</summary>
public sealed class CollectorRunGate
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly string _connectionString;
    private readonly string _ownerId = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
    private readonly TimeSpan _leaseDuration;
    private readonly TimeSpan _renewInterval;
    private CancellationTokenSource _leaseLost = new();
    private CancellationTokenSource? _renewalStop;
    private Task? _renewalTask;
    private int _leaseWasLost;
    private const string LeaseKey = "collector";

    public CollectorRunGate(AppStorage storage, string? sqliteConnectionString = null)
    {
        _connectionString = ResolveLeaseConnectionString(storage, sqliteConnectionString);
        var configuredSeconds = int.TryParse(Environment.GetEnvironmentVariable("WEBEZIDA_COLLECTOR_LEASE_SECONDS"), out var seconds)
            ? Math.Clamp(seconds, 1, 86_400)
            : 300;
        _leaseDuration = TimeSpan.FromSeconds(configuredSeconds);
        _renewInterval = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(100).Ticks, _leaseDuration.Ticks / 3));
    }

    /// <summary>Cancelled when this process can no longer prove ownership of the durable lease.</summary>
    public CancellationToken LeaseLostToken => _leaseLost.Token;

    /// <summary>Remains true after exit until the next lease acquisition, so callers can record loss.</summary>
    public bool LeaseWasLost => Volatile.Read(ref _leaseWasLost) != 0;

    public async Task<bool> TryEnterAsync(CancellationToken cancellationToken = default)
    {
        if (!await _lock.WaitAsync(0, cancellationToken)) return false;
        try
        {
            var acquired = await TryAcquireLeaseAsync(cancellationToken);
            if (!acquired)
            {
                _lock.Release();
                return false;
            }

            _leaseLost.Dispose();
            _leaseLost = new CancellationTokenSource();
            Volatile.Write(ref _leaseWasLost, 0);
            _renewalStop = new CancellationTokenSource();
            _renewalTask = RenewUntilStoppedAsync(_renewalStop.Token);
            return true;
        }
        catch
        {
            _lock.Release();
            throw;
        }
    }

    public async Task ExitAsync(CancellationToken cancellationToken = default)
    {
        var stop = _renewalStop;
        stop?.Cancel();
        try
        {
            if (_renewalTask is { } renewal)
            {
                try { await renewal; }
                catch (OperationCanceledException) { }
            }
            await ReleaseLeaseAsync(cancellationToken);
        }
        finally
        {
            _renewalTask = null;
            _renewalStop?.Dispose();
            _renewalStop = null;
            _leaseLost.Dispose();
            _leaseLost = new CancellationTokenSource();
            _lock.Release();
        }
    }

    private async Task<bool> TryAcquireLeaseAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var connection = await OpenConnectionAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                var now = DateTime.UtcNow;
                command.CommandText = """
                    INSERT INTO CollectorLeases (LeaseKey, OwnerId, LeaseUntilUtc, Version)
                    VALUES ($key, $owner, $until, 1)
                    ON CONFLICT(LeaseKey) DO UPDATE SET
                        OwnerId = excluded.OwnerId,
                        LeaseUntilUtc = excluded.LeaseUntilUtc,
                        Version = CollectorLeases.Version + 1
                    WHERE CollectorLeases.LeaseUntilUtc <= $now OR CollectorLeases.OwnerId = $owner;
                    """;
                command.Parameters.AddWithValue("$key", LeaseKey);
                command.Parameters.AddWithValue("$owner", _ownerId);
                command.Parameters.AddWithValue("$now", now.ToString("O"));
                command.Parameters.AddWithValue("$until", now.Add(_leaseDuration).ToString("O"));
                return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
            }
            catch (SqliteException ex) when (IsBusy(ex) && attempt < 8)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), cancellationToken);
            }
        }
    }

    private async Task RenewUntilStoppedAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_renewInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (!await RenewLeaseAsync(cancellationToken))
                {
                    MarkLeaseLost();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch
        {
            MarkLeaseLost();
        }
    }

    private void MarkLeaseLost()
    {
        Volatile.Write(ref _leaseWasLost, 1);
        if (!_leaseLost.IsCancellationRequested) _leaseLost.Cancel();
    }

    private async Task<bool> RenewLeaseAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var connection = await OpenConnectionAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                var now = DateTime.UtcNow;
                command.CommandText = """
                    UPDATE CollectorLeases
                    SET LeaseUntilUtc = $until, Version = Version + 1
                    WHERE LeaseKey = $key AND OwnerId = $owner AND LeaseUntilUtc > $now;
                    """;
                command.Parameters.AddWithValue("$until", now.Add(_leaseDuration).ToString("O"));
                command.Parameters.AddWithValue("$key", LeaseKey);
                command.Parameters.AddWithValue("$owner", _ownerId);
                command.Parameters.AddWithValue("$now", now.ToString("O"));
                return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
            }
            catch (SqliteException ex) when (IsBusy(ex) && attempt < 8)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), cancellationToken);
            }
        }
    }

    private async Task ReleaseLeaseAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var connection = await OpenConnectionAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM CollectorLeases WHERE LeaseKey = $key AND OwnerId = $owner";
                command.Parameters.AddWithValue("$key", LeaseKey);
                command.Parameters.AddWithValue("$owner", _ownerId);
                await command.ExecuteNonQueryAsync(cancellationToken);
                return;
            }
            catch (SqliteException ex) when (IsBusy(ex) && attempt < 8)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), cancellationToken);
            }
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static bool IsBusy(SqliteException exception) =>
        exception.SqliteErrorCode is 5 or 6 || exception.SqliteExtendedErrorCode is 5 or 6;

    private static string ResolveLeaseConnectionString(AppStorage storage, string? sqliteConnectionString)
    {
        var builder = string.IsNullOrWhiteSpace(sqliteConnectionString)
            ? new SqliteConnectionStringBuilder { DataSource = storage.DatabasePath }
            : new SqliteConnectionStringBuilder(sqliteConnectionString);

        if (string.IsNullOrWhiteSpace(builder.DataSource))
            builder.DataSource = storage.DatabasePath;

        var source = builder.DataSource.Trim();
        if (builder.Mode == SqliteOpenMode.Memory
            || source.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            || source.Contains("file::memory:", StringComparison.OrdinalIgnoreCase)
            || source.Contains("mode=memory", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Collector leases require the same file-backed SQLite database used by AppDbContext.");

        if (builder.Mode == SqliteOpenMode.ReadOnly)
            throw new InvalidOperationException("Collector leases require a writable SQLite database connection.");

        if (!Path.IsPathRooted(source) && !source.Contains(':'))
            builder.DataSource = Path.Combine(storage.DataDirectory, source);

        builder.Mode = SqliteOpenMode.ReadWrite;
        return builder.ToString();
    }
}
