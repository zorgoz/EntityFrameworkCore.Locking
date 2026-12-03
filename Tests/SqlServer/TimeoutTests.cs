using System.Data;
using System.Data.Common;
using Xunit;

namespace EntityFrameworkCore.Locking.SqlServer.Tests;

[Trait("Tier", "Syntax")]
public sealed class TimeoutTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reader_restores_previous_timeout_only_after_closing(bool asynchronous)
    {
        var session = new Session();
        var scope = asynchronous
            ? await LockTimeoutScope.EnterAsync(session, 0, default)
            : LockTimeoutScope.Enter(session, 0);
        var data = new DataTable();
        data.Columns.Add("Id", typeof(int));
        data.Rows.Add(1);
        var inner = data.CreateDataReader();
        session.OnRestore = () => Assert.True(inner.IsClosed);
        var reader = new TimeoutDataReader(inner, scope);
        Assert.Equal(0, session.Value);
        Assert.True(asynchronous ? await reader.ReadAsync() : reader.Read());
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal(0, session.Value);
        if (asynchronous) await reader.DisposeAsync(); else reader.Close();
        reader.Dispose();
        Assert.Equal(912, session.Value);
        Assert.Equal([0, 912], session.Writes);
        using var retry = LockTimeoutScope.Enter(session, 20);
        Assert.Equal(20, session.Value);
    }

    [Fact]
    public async Task Cancellation_while_setting_still_restores_without_the_canceled_token()
    {
        var session = new Session { CancelFirstSet = true };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            LockTimeoutScope.EnterAsync(session, 0, cancellation.Token));
        Assert.Equal(912, session.Value);
        Assert.False(session.CleanupTokenCanceled);
        using var retry = LockTimeoutScope.Enter(session, 50);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_failure_closes_reader_and_restores_timeout(bool asynchronous)
    {
        var session = new Session();
        var scope = await LockTimeoutScope.EnterAsync(session, 0, default);
        var data = new DataTable().CreateDataReader();
        data.Close();
        var reader = new TimeoutDataReader(data, scope);
        if (asynchronous)
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync());
        else
            Assert.Throws<InvalidOperationException>(() => reader.Read());
        Assert.Equal(912, session.Value);
        await reader.DisposeAsync();
        Assert.Equal(2, session.Writes.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restoration_failure_is_not_silenced_and_quarantines_connection(bool asynchronous)
    {
        var session = new Session();
        var scope = LockTimeoutScope.Enter(session, 0);
        session.FailRestore = true;
        var exception = asynchronous
            ? await Assert.ThrowsAsync<InvalidOperationException>(async () => await scope.DisposeAsync())
            : Assert.Throws<InvalidOperationException>(() => scope.Dispose());
        Assert.Contains("quarantined", exception.Message);
        Assert.True(session.Quarantined);
    }

    [Fact]
    public async Task Failed_initial_set_and_failed_restoration_preserve_both_failures()
    {
        var session = new Session { CancelFirstSet = true, FailRestore = true };
        var failure = await Assert.ThrowsAsync<AggregateException>(() =>
            LockTimeoutScope.EnterAsync(session, 0, default));
        Assert.IsType<OperationCanceledException>(failure.InnerExceptions[0]);
        Assert.IsType<InvalidOperationException>(failure.InnerExceptions[1]);
        Assert.True(session.Quarantined);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reader_and_restoration_failures_preserve_both_errors(bool asynchronous)
    {
        var session = new Session();
        var scope = LockTimeoutScope.Enter(session, 0);
        session.FailRestore = true;
        var data = new DataTable().CreateDataReader();
        data.Close();
        var reader = new TimeoutDataReader(data, scope);
        var failure = asynchronous
            ? await Assert.ThrowsAsync<AggregateException>(() => reader.ReadAsync())
            : Assert.Throws<AggregateException>(() => reader.Read());
        Assert.Equal(2, failure.InnerExceptions.Count);
        Assert.True(session.Quarantined);
    }

    [Fact]
    public void Overlapping_scopes_and_commands_are_rejected_until_disposal()
    {
        var session = new Session();
        var first = LockTimeoutScope.Enter(session, 0);
        Assert.Throws<InvalidOperationException>(() => LockTimeoutScope.Enter(session, 10));
        Assert.Throws<InvalidOperationException>(() => LockTimeoutScope.EnsureAvailable(session.Identity));
        first.Dispose();
        LockTimeoutScope.EnsureAvailable(session.Identity);
        using var second = LockTimeoutScope.Enter(session, 5);
    }

    [Fact]
    public void Read_capture_failure_does_not_leak_a_scope_or_write_a_default()
    {
        var session = new Session { FailRead = true };
        Assert.Throws<InvalidOperationException>(() => LockTimeoutScope.Enter(session, 0));
        Assert.Empty(session.Writes);
        session.FailRead = false;
        using var scope = LockTimeoutScope.Enter(session, 0);
    }

    private sealed class Session : ITimeoutSession
    {
        public object Identity { get; } = new();
        internal int Value { get; private set; } = 912;
        internal List<int> Writes { get; } = [];
        internal bool FailRead { get; set; }
        internal bool FailRestore { get; set; }
        internal bool CancelFirstSet { get; set; }
        internal bool CleanupTokenCanceled { get; private set; }
        internal bool Quarantined { get; private set; }
        internal Action? OnRestore { get; set; }
        public int Read() => FailRead ? throw new InvalidOperationException("capture failed") : Value;
        public Task<int> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());
        public void Set(int milliseconds)
        {
            Writes.Add(milliseconds);
            if (Writes.Count > 1)
            {
                if (FailRestore) throw new InvalidOperationException("restore failed");
                OnRestore?.Invoke();
            }
            Value = milliseconds;
        }
        public Task SetAsync(int milliseconds, CancellationToken cancellationToken)
        {
            Set(milliseconds);
            if (CancelFirstSet && Writes.Count == 1) throw new OperationCanceledException(cancellationToken);
            if (Writes.Count > 1) CleanupTokenCanceled |= cancellationToken.IsCancellationRequested;
            return Task.CompletedTask;
        }
        public void Quarantine(Exception failure) => Quarantined = true;
    }
}
