using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace EntityFrameworkCore.Locking.SqlServer;

internal interface ITimeoutSession
{
    object Identity { get; }
    int Read();
    Task<int> ReadAsync(CancellationToken cancellationToken);
    void Set(int milliseconds);
    Task SetAsync(int milliseconds, CancellationToken cancellationToken);
    void Quarantine(Exception failure);
}

internal sealed class SqlTimeoutSession(DbCommand query, ILogger logger) : ITimeoutSession
{
    public object Identity => query.Connection!;

    private DbCommand Create(string sql)
    {
        var command = query.Connection!.CreateCommand();
        command.Transaction = query.Transaction;
        command.CommandText = sql;
        command.CommandTimeout = 5;
        return command;
    }

    public int Read()
    {
        using var command = Create("SELECT @@LOCK_TIMEOUT;");
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public async Task<int> ReadAsync(CancellationToken cancellationToken)
    {
        await using var command = Create("SELECT @@LOCK_TIMEOUT;");
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public void Set(int milliseconds)
    {
        using var command = Create("SET LOCK_TIMEOUT " + milliseconds.ToString(CultureInfo.InvariantCulture) + ";");
        command.ExecuteNonQuery();
    }

    public async Task SetAsync(int milliseconds, CancellationToken cancellationToken)
    {
        await using var command = Create("SET LOCK_TIMEOUT " + milliseconds.ToString(CultureInfo.InvariantCulture) + ";");
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Quarantine(Exception failure)
    {
        logger.LogError(failure, "Cannot restore SQL Server LOCK_TIMEOUT; invalidating the connection pool and closing the unsafe connection.");
        var connection = (SqlConnection)query.Connection!;
        SqlConnection.ClearPool(connection);
        connection.Close();
    }
}

internal sealed class LockTimeoutScope : IDisposable, IAsyncDisposable
{
    private static readonly ConditionalWeakTable<object, LockTimeoutScope> Active = new();
    private readonly ITimeoutSession session;
    private int previous;
    private int disposed;

    private LockTimeoutScope(ITimeoutSession session)
    {
        this.session = session;
        lock (Active)
        {
            if (Active.TryGetValue(session.Identity, out _))
                throw new InvalidOperationException("Overlapping LOCK_TIMEOUT scopes on one connection are not supported. Dispose the active reader first.");
            Active.Add(session.Identity, this);
        }
    }

    internal static void EnsureAvailable(object connection)
    {
        lock (Active)
            if (Active.TryGetValue(connection, out _))
                throw new InvalidOperationException("A scoped LOCK_TIMEOUT reader is still active on this connection.");
    }

    internal static LockTimeoutScope Enter(ITimeoutSession session, int milliseconds)
    {
        var scope = new LockTimeoutScope(session);
        try { scope.previous = session.Read(); }
        catch { scope.Release(); throw; }
        try { session.Set(milliseconds); }
        catch (Exception failure)
        {
            try { scope.Dispose(); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
        return scope;
    }

    internal static async Task<LockTimeoutScope> EnterAsync(
        ITimeoutSession session, int milliseconds, CancellationToken cancellationToken)
    {
        var scope = new LockTimeoutScope(session);
        try { scope.previous = await session.ReadAsync(cancellationToken).ConfigureAwait(false); }
        catch { scope.Release(); throw; }
        try { await session.SetAsync(milliseconds, cancellationToken).ConfigureAwait(false); }
        catch (Exception failure)
        {
            try { await scope.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
        return scope;
    }

    private void Release()
    {
        lock (Active) Active.Remove(session.Identity);
    }

    private InvalidOperationException RestorationFailed(Exception failure)
    {
        try { session.Quarantine(failure); }
        catch (Exception quarantine) { return new("LOCK_TIMEOUT restoration and connection quarantine failed.", new AggregateException(failure, quarantine)); }
        return new("LOCK_TIMEOUT restoration failed; the unsafe connection was quarantined.", failure);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { session.Set(previous); }
        catch (Exception failure) { throw RestorationFailed(failure); }
        finally { Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { await session.SetAsync(previous, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception failure) { throw RestorationFailed(failure); }
        finally { Release(); }
    }
}
