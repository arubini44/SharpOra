using System.Data;
using System.Text;
using SharpOra.FakeServer;

namespace SharpOra.Tests;

/// <summary>Reading and writing LOBs through the whole driver.</summary>
public class LobProtocolTests : FakeServerTest
{
    private const int Megabyte = 1024 * 1024;

    private static byte[] Pattern(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        return bytes;
    }

    /// <summary>Text with characters of 1 to 4 bytes; every third character is a surrogate pair, at odd and even positions.</summary>
    private static string MixedText(int length)
    {
        if (length == 0)
            return "";
        var sb = new StringBuilder(length + 8);
        for (int i = 0; sb.Length < length; i++)
            sb.Append("a\u00e8\u20ac"[i % 3]).Append(i % 5 == 0 ? "z" : "").Append("\U0001F600");
        while (sb.Length > length || char.IsHighSurrogate(sb[^1]))
            sb.Length--;
        return sb.Append('x', length - sb.Length).ToString();
    }

    public static TheoryData<int, int, bool> Sizes
    {
        get
        {
            var data = new TheoryData<int, int, bool>();
            foreach (var (size, prefetch) in (ReadOnlySpan<(int, int)>)[(0, 100), (1, 100), (99, 100), (100, 100), (101, 100), (40_000, 65536), (Megabyte + 100, 100), (Megabyte + 101, 100), (2 * Megabyte + 5000, 65536), (5000, 0)])
            {
                data.Add(size, prefetch, false);
                data.Add(size, prefetch, true);
            }
            return data;
        }
    }

    /// <summary>LOBs smaller and larger than the prefetched part and than a read chunk, with chunks that end inside a surrogate pair.</summary>
    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Lobs_are_read_completely(int size, int prefetch, bool async)
    {
        var text = MixedText(size);
        var bytes = Pattern(size);
        Server.LobPrefetch = prefetch;
        Server.Query("select lobs", FakeQuery.Create([new("C", FakeType.Clob), new("B", FakeType.Blob), new("N", FakeType.Clob)],
            [new FakeLob { Type = FakeType.Clob, Text = text }, new FakeLob { Type = FakeType.Blob, Bytes = bytes }, null]));
        using var conn = Open();
        using (var cmd = new SharpOraCommand("select lobs", conn))
        using (var reader = async ? await cmd.ExecuteReaderAsync(Token) : cmd.ExecuteReader())
        {
            Assert.True(reader.Read());
            for (int pass = 0; pass < 2; pass++) // the second time the value is already there
            {
                Assert.Equal(text, async ? await reader.GetFieldValueAsync<string>(0, Token) : reader.GetString(0));
                Assert.Equal(bytes, async ? await reader.GetFieldValueAsync<byte[]>(1, Token) : reader.GetValue(1));
            }
            Assert.True(reader.IsDBNull(2));
            Assert.Equal(size, reader.GetBytes(1, 0, null, 0, 0));
            Assert.Equal(text, reader.GetTextReader(0).ReadToEnd());
            using var copy = new MemoryStream();
            reader.GetStream(1).CopyTo(copy);
            Assert.Equal(bytes, copy.ToArray());
        }
        if (size <= prefetch)
            Assert.DoesNotContain("lob read", Server.Log);
        AssertUsable(conn);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(5000, true)]
    [InlineData(Megabyte / 2, false)]
    [InlineData(Megabyte + 1, true)]
    [InlineData(2 * Megabyte + 3, false)]
    public async Task Lobs_are_written_completely(int size, bool async)
    {
        var text = MixedText(size);
        var bytes = Pattern(size);
        FakeLob? clob = null, blob = null;
        Server.Statement("insert into t values (:c, :b, :n)", e =>
        {
            (clob, blob) = ((FakeLob?)e.Rows[0][0], (FakeLob?)e.Rows[0][1]);
            Assert.Null(e.Rows[0][2]);
            return new FakeResult { RowCount = 1 };
        });
        using var conn = Open();
        using (var cmd = new SharpOraCommand("insert into t values (:c, :b, :n)", conn))
        {
            cmd.Parameters.Add("c", SharpOraDbType.Clob, text, ParameterDirection.Input);
            cmd.Parameters.Add("b", SharpOraDbType.Blob, bytes, ParameterDirection.Input);
            cmd.Parameters.Add("n", SharpOraDbType.Clob, null, ParameterDirection.Input);
            Assert.Equal(1, async ? await cmd.ExecuteNonQueryAsync(Token) : cmd.ExecuteNonQuery());
        }
        Assert.Equal(text, clob!.Text);
        Assert.Equal(bytes, blob!.Bytes);
        AssertUsable(conn); // also frees the temporary LOBs
    }

    [Fact]
    public void Output_lobs_are_read_and_freed()
    {
        var text = MixedText(30_000);
        Server.Statement("begin :c := x; :e := empty_clob(); end;", _ => new FakeResult
        {
            Out = [(0, new FakeLob { Type = FakeType.Clob, Text = text, Temporary = true }, 0), (1, new FakeLob { Type = FakeType.Clob, Temporary = true }, 0)],
        });
        using var conn = Open();
        using (var cmd = new SharpOraCommand("begin :c := x; :e := empty_clob(); end;", conn))
        {
            var c = cmd.Parameters.Add("c", SharpOraDbType.Clob, null, ParameterDirection.Output);
            var e = cmd.Parameters.Add("e", SharpOraDbType.Clob, null, ParameterDirection.Output);
            cmd.ExecuteNonQuery();
            Assert.Equal(text, c.Value);
            Assert.Equal("", e.Value);
        }
        AssertUsable(conn);
    }

    public static TheoryData<bool, bool, bool, int, int> FetchedTemporaryLobs
    {
        get
        {
            var data = new TheoryData<bool, bool, bool, int, int>();
            foreach (bool async in (ReadOnlySpan<bool>)[false, true])
            {
                foreach (bool compress in (ReadOnlySpan<bool>)[false, true])
                {
                    foreach (int rowsToRead in (ReadOnlySpan<int>)[40, 17, 0])
                    {
                        data.Add(async, compress, true, rowsToRead, 0);
                        data.Add(async, compress, true, rowsToRead, 100);
                        data.Add(async, compress, false, rowsToRead, 0);
                    }
                }
            }
            return data;
        }
    }

    /// <summary>
    /// The LOBs returned by functions like to_clob are temporary: they fill
    /// the temporary tablespace until the client frees them, but not before
    /// the last row that uses them has been left behind.
    /// </summary>
    [Theory]
    [MemberData(nameof(FetchedTemporaryLobs))]
    public async Task Fetched_temporary_lobs_are_freed(bool async, bool compress, bool isAbstract, int rowsToRead, int pieceSize)
    {
        const int Rows = 40;
        Server.LobPrefetch = 10;
        Server.SendPieceSize = pieceSize; // rows are parsed again when the rest of them arrives
        // each value is repeated 5 times, also across the batches of 7 rows
        var temporary = Enumerable.Range(0, Rows / 5).Select(i => new FakeLob { Type = FakeType.Clob, Text = MixedText(50 + i), Temporary = !isAbstract, Abstract = isAbstract }).ToArray();
        var stored = new FakeLob { Type = FakeType.Blob, Bytes = Pattern(50) };
        Server.Query("select to_clob(x), b from t", new FakeQuery
        {
            Columns = [new("C", FakeType.Clob), new("B", FakeType.Blob)],
            RowCount = Rows,
            Row = i => [temporary[i / 5], stored],
            CompressDuplicates = compress,
        });
        using var conn = Open();
        using (var cmd = new SharpOraCommand("select to_clob(x), b from t", conn) { FetchSize = 7 })
        using (var reader = async ? await cmd.ExecuteReaderAsync(Token) : cmd.ExecuteReader())
        {
            for (int i = 0; i < rowsToRead; i++)
            {
                Assert.True(async ? await reader.ReadAsync(Token) : reader.Read());
                Assert.Equal(temporary[i / 5].Text, async ? await reader.GetFieldValueAsync<string>(0, Token) : reader.GetString(0));
                Assert.Equal(stored.Bytes, reader.GetValue(1));
            }
        }
        AssertUsable(conn); // carries the last requests to free
        Assert.Equal(0, Server.TemporaryLobs);
    }

    /// <summary>A column can be the parameter itself: its temporary LOB is needed until the last row, and freed once.</summary>
    [Theory]
    [InlineData(false, 20)]
    [InlineData(true, 20)]
    [InlineData(false, 5)]
    [InlineData(true, 0)]
    public async Task Lob_parameters_live_as_long_as_the_reader(bool async, int rowsToRead)
    {
        const string Sql = "select :c from t";
        var text = MixedText(5000);
        Server.LobPrefetch = 100;
        Server.Query(Sql, new FakeQuery { Columns = [new("C", FakeType.Clob)], RowCount = 20, Row = _ => [Server.LastCreatedLob] });
        using var conn = Open();
        using (var cmd = new SharpOraCommand(Sql, conn) { FetchSize = 3 })
        {
            cmd.Parameters.Add("c", SharpOraDbType.Clob, text, ParameterDirection.Input);
            using var reader = async ? await cmd.ExecuteReaderAsync(Token) : cmd.ExecuteReader();
            for (int i = 0; i < rowsToRead; i++)
            {
                Assert.True(async ? await reader.ReadAsync(Token) : reader.Read());
                Assert.Equal(text, async ? await reader.GetFieldValueAsync<string>(0, Token) : reader.GetString(0));
                AssertUsable(conn); // other round trips do not free it either
                Assert.Equal(1, Server.TemporaryLobs);
            }
        }
        AssertUsable(conn);
        Assert.Equal(0, Server.TemporaryLobs);
    }

    [Fact]
    public void Lob_parameters_live_as_long_as_the_ref_cursors()
    {
        const string Sql = "begin open :r1 for select :c from t; open :r2 for select :c from t; end;";
        var text = MixedText(5000);
        Server.LobPrefetch = 100;
        FakeQuery Query() => new() { Columns = [new("C", FakeType.Clob)], RowCount = 4, Row = _ => [Server.LastCreatedLob] };
        Server.Statement(Sql, _ => new FakeResult { Out = [(0, Query(), 0), (2, Query(), 0)] });
        using var conn = Open();
        using var cmd = new SharpOraCommand(Sql, conn) { FetchSize = 3 };
        var r1 = cmd.Parameters.Add("r1", SharpOraDbType.RefCursor, null, ParameterDirection.Output);
        cmd.Parameters.Add("c", SharpOraDbType.Clob, text, ParameterDirection.Input);
        var r2 = cmd.Parameters.Add("r2", SharpOraDbType.RefCursor, null, ParameterDirection.Output);
        cmd.ExecuteNonQuery();
        foreach (var parameter in (SharpOraParameter[])[r1, r2])
        {
            AssertUsable(conn);
            Assert.Equal(1, Server.TemporaryLobs);
            using var reader = (SharpOraDataReader)parameter.Value!;
            for (int i = 0; i < 4; i++)
            {
                Assert.True(reader.Read());
                Assert.Equal(text, reader.GetString(0));
            }
        }
        AssertUsable(conn);
        Assert.Equal(0, Server.TemporaryLobs);
    }

    [Fact]
    public async Task Scalar_lob_is_read_with_asynchronous_calls()
    {
        Server.LobPrefetch = 10;
        var bytes = Pattern(100_000);
        Server.Query("select lob", FakeQuery.Create([new("B", FakeType.Blob)], [new FakeLob { Type = FakeType.Blob, Bytes = bytes }]));
        using var conn = Open();
        using var cmd = new SharpOraCommand("select lob", conn);
        Assert.Equal(bytes, await cmd.ExecuteScalarAsync(Token));
        AssertUsable(conn);
    }
}
