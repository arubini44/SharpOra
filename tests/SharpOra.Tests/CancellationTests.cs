using System.Data;
using System.Diagnostics;
using SharpOra.FakeServer;

namespace SharpOra.Tests;

/// <summary>Cancellation, timeouts and lost connections, against the fake server.</summary>
public class CancellationTests : FakeServerTest
{
    private const string Sleep = "begin dbms_lock.sleep(60); end;";
    private const string Quick = "begin null; end;";

    public CancellationTests()
    {
        Server.Statement(Sleep, _ => new FakeResult { WaitForBreak = true });
        Server.Statement(Quick, _ => new FakeResult());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Command_timeout_interrupts_the_call_and_keeps_the_connection(bool async)
    {
        using var conn = Open();
        using var cmd = new SharpOraCommand(Sleep, conn) { CommandTimeout = 1 };
        var e = async
            ? await Assert.ThrowsAsync<SharpOraException>(() => cmd.ExecuteNonQueryAsync(Token))
            : Assert.Throws<SharpOraException>(() => cmd.ExecuteNonQuery());
        Assert.Equal(1013, e.Number);
        AssertUsable(conn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Token_interrupts_the_call_and_keeps_the_connection(bool pooled)
    {
        using var conn = Open(pooled ? "Pooling=true" : "Pooling=false");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var cmd = new SharpOraCommand(Sleep, conn);
        cts.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cmd.ExecuteNonQueryAsync(cts.Token));
        AssertUsable(conn);
    }

    [Fact]
    public async Task Cancel_interrupts_a_running_synchronous_call()
    {
        using var conn = Open();
        using var cmd = new SharpOraCommand(Sleep, conn);
        var running = Task.Run(() => Assert.Throws<SharpOraException>(() => cmd.ExecuteNonQuery()), Token);
        while (!Server.Log.Contains("execute"))
            await Task.Delay(5, Token);
        cmd.Cancel();
        Assert.Equal(1013, (await running).Number);
        AssertUsable(conn);
    }

    [Fact]
    public void Cancel_with_nothing_running_does_not_disturb_the_next_command()
    {
        using var conn = Open();
        using var cmd = new SharpOraCommand(Quick, conn);
        cmd.ExecuteNonQuery();
        cmd.Cancel();
        AssertUsable(conn);
        Assert.DoesNotContain("break while idle", Server.Log);
    }

    [Fact]
    public void Cancel_of_another_command_does_not_interrupt_the_running_one()
    {
        using var conn = Open();
        using var other = new SharpOraCommand(Quick, conn);
        Server.Statement("begin other_cancel; end;", _ =>
        {
            other.Cancel(); // while the first command runs
            return new FakeResult();
        });
        using var cmd = new SharpOraCommand("begin other_cancel; end;", conn);
        cmd.ExecuteNonQuery();
        AssertUsable(conn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_cancellation_never_hits_the_following_command(bool endOfResponse)
    {
        Server.EndOfResponse = endOfResponse;
        using var conn = Open();
        var random = new Random(1);
        int cancelled = 0;
        for (int i = 0; i < 400; i++)
        {
            using var cts = new CancellationTokenSource();
            using var cmd = new SharpOraCommand(Quick, conn);
            int spins = random.Next(4000);
            var canceller = Task.Run(() =>
            {
                Thread.SpinWait(spins);
                cts.Cancel();
            }, Token);
            try
            {
                await cmd.ExecuteNonQueryAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled++;
            }
            using var next = new SharpOraCommand(Quick, conn);
            await next.ExecuteNonQueryAsync(Token); // must never see the break
            await canceller;
        }
        TestContext.Current.SendDiagnosticMessage($"{cancelled} of 400 calls were cancelled");
        AssertUsable(conn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Connection_is_given_up_when_the_break_is_not_answered(bool byToken)
    {
        // the network is dead: neither the command nor the break get an answer
        using var released = new ManualResetEventSlim();
        Server.Statement("begin hang; end;", _ =>
        {
            released.Wait(TimeSpan.FromSeconds(20));
            return new FakeResult();
        });
        using var conn = Open("Pooling=true;Max Pool Size=1");
        conn.Session.BreakResponseTimeout = TimeSpan.FromMilliseconds(200);
        using var cts = new CancellationTokenSource();
        using (var cmd = new SharpOraCommand("begin hang; end;", conn))
        {
            if (byToken)
            {
                cts.CancelAfter(100);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cmd.ExecuteNonQueryAsync(cts.Token));
            }
            else
            {
                cmd.CommandTimeout = 1;
                var e = await Assert.ThrowsAsync<SharpOraException>(() => cmd.ExecuteNonQueryAsync(Token));
                Assert.Contains("timed out after 1 seconds", e.Message, StringComparison.Ordinal);
                Assert.True(e.IsSessionDead);
            }
        }
        released.Set();
        conn.Close();
        conn.Open(); // a new session, not the broken one
        Assert.Equal(2, Server.Logons);
        AssertUsable(conn);
    }

    /// <summary>
    /// Many tasks share a few pooled connections and cancel at random moments:
    /// every command must get its own answer or be cancelled, and every
    /// cancellation must be its own.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_commands_with_random_cancellation_get_their_own_answers(bool endOfResponse)
    {
        Server.EndOfResponse = endOfResponse;
        Server.Statement("begin :o := :i; end;", e => new FakeResult { Out = [(0, e.Rows[0][^1], 0)], Padding = e.Rows[0][^1] is byte[] { Length: > 2 } ? 20_000 : 0 });
        await using var dataSource = new SharpOraDataSource(Server.ConnectionString + ";Max Pool Size=4");
        int cancelled = 0, completed = 0;
        await Task.WhenAll(Enumerable.Range(0, 12).Select(worker => Task.Run(async () =>
        {
            var random = new Random(worker);
            for (int i = 0; i < 250; i++)
            {
                int value = worker * 1000 + i;
                using var cts = new CancellationTokenSource();
                await using var conn = await dataSource.OpenConnectionAsync(Token);
                await using var cmd = new SharpOraCommand("begin :o := :i; end;", conn);
                var output = cmd.Parameters.Add("o", SharpOraDbType.Int32, null, ParameterDirection.Output);
                cmd.Parameters.Add("i", value);
                bool cancels = random.Next(3) == 0;
                int spins = random.Next(3000);
                var canceller = !cancels ? Task.CompletedTask : Task.Run(() =>
                {
                    Thread.SpinWait(spins);
                    cts.Cancel();
                }, Token);
                try
                {
                    if (random.Next(2) == 0)
                        await cmd.ExecuteNonQueryAsync(cts.Token);
                    else
                        await Task.Run(cmd.ExecuteNonQuery, Token); // cannot be cancelled by the token
                    Assert.Equal(value, output.Value);
                    Interlocked.Increment(ref completed);
                }
                catch (OperationCanceledException) when (cancels)
                {
                    Interlocked.Increment(ref cancelled);
                }
                await canceller;
            }
        }, Token)));
        Assert.Equal(12 * 250, cancelled + completed);
        Assert.InRange(Server.Logons, 1, 4); // no connection was lost
        TestContext.Current.SendDiagnosticMessage($"{cancelled} cancelled, {completed} completed");
    }

    [Fact]
    public async Task Lob_reads_can_be_cancelled()
    {
        Server.LobPrefetch = 10;
        Server.Query("select lob", FakeQuery.Create([new("B", FakeType.Blob)], [new FakeLob { Type = FakeType.Blob, Bytes = new byte[1000] }]));
        Server.HangLobReads = true;
        using var conn = Open();
        using (var cmd = new SharpOraCommand("select lob", conn))
        {
            await using var reader = await cmd.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
            cts.CancelAfter(100);
            var read = reader.GetFieldValueAsync<byte[]>(0, cts.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5), Token));
        }
        AssertUsable(conn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Connection_timeout_covers_the_logon(bool async)
    {
        Server.HangDuringLogon = true;
        using var conn = new SharpOraConnection(Server.ConnectionString + ";Pooling=false;Connection Timeout=1");
        var watch = Stopwatch.StartNew();
        var open = async ? conn.OpenAsync(Token) : Task.Run(conn.Open, Token);
        var e = await Assert.ThrowsAsync<SharpOraException>(() => open.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Contains("Timed out", e.Message, StringComparison.Ordinal);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.9, 8);
        Assert.Equal(System.Data.ConnectionState.Closed, conn.State);
    }

    [Fact]
    public async Task Logon_can_be_cancelled()
    {
        Server.HangDuringLogon = true;
        using var conn = new SharpOraConnection(Server.ConnectionString + ";Pooling=false");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cts.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => conn.OpenAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5), Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pooled_connections_closed_by_the_server_are_replaced(bool async)
    {
        using (Open("Pooling=true"))
        {
        }
        Server.DropClients();
        await Task.Delay(50, Token);
        using var conn = new SharpOraConnection(Server.ConnectionString + ";Pooling=true");
        if (async)
            await conn.OpenAsync(Token);
        else
            conn.Open();
        AssertUsable(conn);
        Assert.Equal(2, Server.Logons);
    }
}
