using System.Collections;
using System.Data;
using System.Data.Common;

namespace EntityFrameworkCore.Locking.SqlServer;

internal sealed class TimeoutDataReader(DbDataReader inner, LockTimeoutScope scope, Action? onDisposed = null) : DbDataReader
{
    private int disposed;

    private void Complete()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Exception? closeFailure = null;
        try { inner.Dispose(); }
        catch (Exception exception) { closeFailure = exception; }
        try { scope.Dispose(); }
        catch (Exception cleanup) when (closeFailure is not null) { throw new AggregateException(closeFailure, cleanup); }
        finally { onDisposed?.Invoke(); }
        if (closeFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(closeFailure).Throw();
    }

    private async ValueTask CompleteAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Exception? closeFailure = null;
        try { await inner.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) { closeFailure = exception; }
        try { await scope.DisposeAsync().ConfigureAwait(false); }
        catch (Exception cleanup) when (closeFailure is not null) { throw new AggregateException(closeFailure, cleanup); }
        finally { onDisposed?.Invoke(); }
        if (closeFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(closeFailure).Throw();
    }

    public override void Close() => Complete();
    protected override void Dispose(bool disposing)
    {
        if (disposing) Complete();
    }
    public override ValueTask DisposeAsync() => CompleteAsync();

    private T ReadOperation<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (Exception failure)
        {
            try { Complete(); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
    }

    private async Task<bool> ReadOperationAsync(Func<Task<bool>> operation)
    {
        try { return await operation().ConfigureAwait(false); }
        catch (Exception failure)
        {
            try { await CompleteAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
    }

    public override bool Read() => ReadOperation(inner.Read);
    public override bool NextResult() => ReadOperation(inner.NextResult);
    public override Task<bool> ReadAsync(CancellationToken cancellationToken) =>
        ReadOperationAsync(() => inner.ReadAsync(cancellationToken));
    public override Task<bool> NextResultAsync(CancellationToken cancellationToken) =>
        ReadOperationAsync(() => inner.NextResultAsync(cancellationToken));
    public override object this[int ordinal] => inner[ordinal];
    public override object this[string name] => inner[name];
    public override int Depth => inner.Depth;
    public override int FieldCount => inner.FieldCount;
    public override int VisibleFieldCount => inner.VisibleFieldCount;
    public override bool HasRows => inner.HasRows;
    public override bool IsClosed => inner.IsClosed;
    public override int RecordsAffected => inner.RecordsAffected;
    public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);
    public override byte GetByte(int ordinal) => inner.GetByte(ordinal);
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
        inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
    public override char GetChar(int ordinal) => inner.GetChar(ordinal);
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
        inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
    public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);
    public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);
    public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);
    public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);
    public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);
    public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);
    public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);
    public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);
    public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);
    public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);
    public override string GetName(int ordinal) => inner.GetName(ordinal);
    public override int GetOrdinal(string name) => inner.GetOrdinal(name);
    public override string GetString(int ordinal) => inner.GetString(ordinal);
    public override object GetValue(int ordinal) => inner.GetValue(ordinal);
    public override int GetValues(object[] values) => inner.GetValues(values);
    public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);
    public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) =>
        inner.IsDBNullAsync(ordinal, cancellationToken);
    public override T GetFieldValue<T>(int ordinal) => inner.GetFieldValue<T>(ordinal);
    public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) =>
        inner.GetFieldValueAsync<T>(ordinal, cancellationToken);
    public override Stream GetStream(int ordinal) => inner.GetStream(ordinal);
    public override TextReader GetTextReader(int ordinal) => inner.GetTextReader(ordinal);
    public override DataTable? GetSchemaTable() => inner.GetSchemaTable();
    public override IEnumerator GetEnumerator() => new DbEnumerator(this, false);
}
