using System.Collections.Concurrent;
using SharpOra.FakeServer;

namespace SharpOra.Tests;

public class SavepointTests : FakeServerTest
{
    private readonly ConcurrentQueue<string> _executed = new();

    private void Accept(params string[] statements)
    {
        foreach (var sql in statements)
        {
            Server.Statement(sql, e =>
            {
                _executed.Enqueue(e.Sql);
                Assert.False(e.Commit);
                return new FakeResult { TransactionOpen = true };
            });
        }
    }

    [Theory]
    [InlineData("sp1", "SP1")]
    [InlineData("Before_Update$#", "BEFORE_UPDATE$#")]
    [InlineData("select", "SELECT")]
    [InlineData("__EFSavePoint", "__EFSavePoint")]
    [InlineData("due parole :x", "due parole :x")]
    public async Task Savepoints_are_sent_as_quoted_names(string name, string expected)
    {
        Accept($"savepoint \"{expected}\"", $"rollback to savepoint \"{expected}\"");
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        Assert.True(tx.SupportsSavepoints);
        tx.Save(name);
        await tx.SaveAsync(name, Token);
        tx.Rollback(name);
        await tx.RollbackAsync(name, Token);
        tx.Release(name);
        await tx.ReleaseAsync(name, Token);
        Assert.Equal([$"savepoint \"{expected}\"", $"savepoint \"{expected}\"", $"rollback to savepoint \"{expected}\"", $"rollback to savepoint \"{expected}\""], _executed);
        Assert.False(tx.IsCompleted);
        tx.Commit();
        Assert.Throws<InvalidOperationException>(() => tx.Save(name));
        Assert.Throws<InvalidOperationException>(() => tx.Rollback(name));
        Assert.Throws<InvalidOperationException>(() => tx.Release(name));
    }

    [Fact]
    public async Task Invalid_names_and_cancelled_tokens_send_nothing()
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        Assert.Throws<ArgumentException>(() => tx.Save("a\"; drop table t; --"));
        Assert.Throws<ArgumentException>(() => tx.Rollback(" "));
        Assert.Throws<ArgumentNullException>(() => tx.Release(null!));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tx.SaveAsync("sp", new CancellationToken(canceled: true)));
        Assert.DoesNotContain("execute", Server.Log);
        AssertUsable(conn);
    }
}
