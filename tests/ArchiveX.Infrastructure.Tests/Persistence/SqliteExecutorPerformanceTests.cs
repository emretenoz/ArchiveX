using System.Diagnostics;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>Phase 8: query interruption on cancellation and the per-write statement cache.</summary>
public class SqliteExecutorPerformanceTests
{
    private static readonly int[] Keys = [1, 2, 2, 3, 3, 4];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A read that takes many seconds unless interrupted (recursive CTE over 2 billion rows, nothing stored).
    private const string Endless = "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < 2000000000) SELECT count(*) FROM n";

    [Fact]
    public async Task Cancelling_a_running_read_interrupts_it_and_the_pool_stays_usable()
    {
        using var lib = await TestLibrary.CreateAsync();
        var executor = lib.Get<SqliteExecutor>();
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        var watch = Stopwatch.StartNew();
        var read = executor.ReadAsync(c =>
        {
            started.SetResult();
            return c.Scalar<long>(null, Endless);
        }, cts.Token);
        await started.Task.WaitAsync(Ct);
        await Task.Delay(100, Ct);
        watch.Restart();
        await cts.CancelAsync();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"Interrupt took {watch.Elapsed}");

        // Pooled connections (including the interrupted one) run later statements normally.
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(42, await executor.ReadAsync(c => c.Scalar<long>(null, "SELECT 42"), CancellationToken.None));
            using var other = new CancellationTokenSource();
            Assert.Equal(7, await executor.ReadAsync(c => c.Scalar<long>(null, "SELECT 7"), other.Token));
        }
    }

    [Fact]
    public async Task A_cancellation_after_the_read_finished_never_reaches_a_later_statement()
    {
        using var lib = await TestLibrary.CreateAsync();
        var executor = lib.Get<SqliteExecutor>();
        for (var i = 0; i < 50; i++)
        {
            using var cts = new CancellationTokenSource();
            Assert.Equal(1, await executor.ReadAsync(c => c.Scalar<long>(null, "SELECT 1"), cts.Token));
            await cts.CancelAsync(); // registration already disposed: must be a no-op for the pooled connection
            Assert.Equal(1000, await executor.ReadAsync(c => c.Scalar<long>(null, "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < 1000) SELECT count(*) FROM n"), CancellationToken.None));
        }
    }

    [Fact]
    public async Task Writes_reuse_prepared_statements_and_release_them_at_the_end()
    {
        using var lib = await TestLibrary.CreateAsync();
        var executor = lib.Get<SqliteExecutor>();
        await executor.WriteAsync((c, tx) => c.Execute(tx, "CREATE TABLE t (k INTEGER PRIMARY KEY, v TEXT NOT NULL)"), Ct);

        var commands = new HashSet<SqliteCommand>();
        await executor.WriteAsync((c, tx) =>
        {
            for (var i = 0; i < 100; i++)
            {
                commands.Add(StatementCache.Rent(c, tx, "INSERT INTO t (k, v) VALUES ($k, $v)", [("$k", i), ("$v", "x")])!);
                c.Execute(tx, "INSERT INTO t (k, v) VALUES ($k, $v)", ("$k", 1000 + i), ("$v", "y" + i));
                Assert.Equal(i + 1, c.Scalar<long>(tx, "SELECT count(*) FROM t WHERE k >= $min", ("$min", 1000)));
            }
        }, Ct);

        Assert.Single(commands); // one prepared command for 100 executions
        Assert.Equal(100, await executor.ReadAsync(c => c.Scalar<long>(null, "SELECT count(*) FROM t WHERE k >= 1000"), Ct));

        // Outside a write there is no cache (reads and other connections prepare normally).
        using var plain = lib.Connections.Open();
        Assert.Null(StatementCache.Rent(plain, null, "SELECT 1", []));
    }

    [Fact]
    public async Task A_failed_statement_inside_a_savepoint_does_not_poison_the_cached_command()
    {
        using var lib = await TestLibrary.CreateAsync();
        var executor = lib.Get<SqliteExecutor>();
        await executor.WriteAsync((c, tx) => c.Execute(tx, "CREATE TABLE u (k INTEGER PRIMARY KEY)"), Ct);
        var inserted = await executor.WriteAsync((c, tx) =>
        {
            var ok = 0;
            foreach (var k in Keys)
            {
                c.Execute(tx, "SAVEPOINT op");
                try
                {
                    c.Execute(tx, "INSERT INTO u (k) VALUES ($k)", ("$k", k));
                    c.Execute(tx, "RELEASE op");
                    ok++;
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
                {
                    c.Execute(tx, "ROLLBACK TO op");
                    c.Execute(tx, "RELEASE op");
                }
            }

            return ok;
        }, Ct);

        Assert.Equal(4, inserted);
        Assert.Equal(4, await executor.ReadAsync(c => c.Scalar<long>(null, "SELECT count(*) FROM u"), Ct));
    }

    [Fact]
    public async Task A_write_that_throws_rolls_back_and_clears_the_cache()
    {
        using var lib = await TestLibrary.CreateAsync();
        var executor = lib.Get<SqliteExecutor>();
        await executor.WriteAsync((c, tx) => c.Execute(tx, "CREATE TABLE w (k INTEGER PRIMARY KEY)"), Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.WriteAsync((c, tx) =>
        {
            c.Execute(tx, "INSERT INTO w (k) VALUES (1)");
            throw new InvalidOperationException("boom");
        }, Ct));

        Assert.Equal(0, await executor.ReadAsync(c => c.Scalar<long>(null, "SELECT count(*) FROM w"), Ct));
        await executor.WriteAsync((c, tx) => c.Execute(tx, "INSERT INTO w (k) VALUES (1)"), Ct);
        Assert.Equal(1, await executor.ReadAsync(c => c.Scalar<long>(null, "SELECT count(*) FROM w"), Ct));
    }
}
