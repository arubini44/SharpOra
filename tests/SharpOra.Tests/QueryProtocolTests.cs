using System.Buffers.Binary;
using System.Data;
using SharpOra.FakeServer;

namespace SharpOra.Tests;

/// <summary>Queries through the whole driver: fetching, buffering, and how responses are split into packets.</summary>
public class QueryProtocolTests : FakeServerTest
{
    private static readonly FakeColumn[] MixedColumns =
    [
        new("ID", FakeType.Number, Precision: 10), new("AMOUNT", FakeType.Number, Precision: 12, Scale: 2), new("NAME", FakeType.Varchar),
        new("CREATED", FakeType.Date), new("DATA", FakeType.Raw, 2000), new("RATIO", FakeType.BinaryDouble), new("NOTE", FakeType.Long, 0),
    ];

    private static string NameOf(int i) => $"riga \u00e8 {i} \U0001F600 " + new string((char)('a' + i % 26), i * 37 % 700);

    private static string NoteOf(int i) => new((char)('A' + i % 26), i % 50 == 49 ? 70_000 : i % 9);

    private static readonly DateTime Start = new(1899, 12, 30, 23, 59, 58);

    private static object?[] MixedRow(int i)
    {
        var ratio = new byte[8];
        // Oracle's sortable form: the sign bit of a positive number is set
        BinaryPrimitives.WriteInt64BigEndian(ratio, BitConverter.DoubleToInt64Bits(i / 8.0) ^ long.MinValue);
        return
        [
            Wire.Number(i - 100), Wire.Hundredths(i * 1234L - 5000), i % 7 == 3 ? null : Wire.Text(NameOf(i)),
            Wire.Date(Start.AddDays(i).AddSeconds(i)), i % 5 == 0 ? null : Enumerable.Range(0, i % 600 + 1).Select(b => (byte)b).ToArray(),
            ratio, NoteOf(i).Length == 0 ? null : Wire.Text(NoteOf(i)),
        ];
    }

    public static TheoryData<int, int, bool, bool> Splits
    {
        get
        {
            var data = new TheoryData<int, int, bool, bool>();
            foreach (int sdu in (int[])[512, 8192, 65535])
            {
                for (int i = 0; i < 8; i++)
                    data.Add(sdu, (i & 4) != 0 ? 1000 : 0, (i & 2) != 0, (i & 1) != 0);
            }
            return data;
        }
    }

    /// <summary>
    /// All combinations of how a response can be cut: the packet size, the size
    /// of the pieces in which it arrives, with and without the end-of-response
    /// marks of 23ai, synchronously and asynchronously.
    /// </summary>
    [Theory]
    [MemberData(nameof(Splits))]
    public async Task Rows_are_read_correctly_however_the_response_is_split(int sdu, int pieceSize, bool endOfResponse, bool async)
    {
        const int Rows = 230;
        using var server = new FakeOracleServer(fieldVersion: endOfResponse ? 24 : 7, sdu: sdu) { EndOfResponse = endOfResponse };
        server.Query("select mixed", new FakeQuery { Columns = MixedColumns, RowCount = Rows, Row = MixedRow });
        SharpOraConnection conn;
        try
        {
            conn = Open(server);
        }
        catch (SharpOraException)
        {
            Assert.Empty(server.Errors); // says why the server hung up
            throw;
        }
        using (conn)
        {
            server.SendPieceSize = pieceSize;
            for (int pass = 0; pass < 2; pass++)
            {
                using var cmd = new SharpOraCommand("select mixed", conn);
                using var reader = async ? await cmd.ExecuteReaderAsync(Token) : cmd.ExecuteReader();
                int i = 0;
                for (; async ? await reader.ReadAsync(Token) : reader.Read(); i++)
                {
                    Assert.Equal(i - 100, reader.GetInt32(0));
                    Assert.Equal((i * 1234L - 5000) / 100m, reader.GetDecimal(1));
                    Assert.Equal(i % 7 == 3 ? null : NameOf(i), reader.GetFieldValue<string?>(2));
                    Assert.Equal(Start.AddDays(i).AddSeconds(i), reader.GetDateTime(3));
                    Assert.Equal(i % 5 == 0 ? 0 : i % 600 + 1, reader.IsDBNull(4) ? 0 : reader.GetFieldValue<byte[]>(4).Length);
                    Assert.Equal(i / 8.0, reader.GetDouble(5));
                    Assert.Equal(NoteOf(i), reader.IsDBNull(6) ? "" : reader.GetString(6));
                }
                Assert.Equal(Rows, i);
            }
            AssertUsable(conn, server);
        }
        Assert.Empty(server.Errors);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 37)]
    public async Task Repeated_values_are_restored(bool async, int fetchSize)
    {
        // columns that repeat with different periods, across batches as well
        static object?[] Row(int i) =>
        [
            Wire.Number(i / 90), i / 7 % 2 == 0 ? null : Wire.Text("text " + i / 7), Wire.Number(i), i / 130 % 2 == 0 ? Wire.Text("same") : null,
            Wire.Text("constant"),
        ];
        Server.Query("select repeated", new FakeQuery
        {
            Columns = [new("A", FakeType.Number), new("B", FakeType.Varchar), new("C", FakeType.Number), new("D", FakeType.Varchar), new("E", FakeType.Varchar)],
            RowCount = 1000,
            Row = Row,
            CompressDuplicates = true,
        });
        using var conn = Open();
        using var cmd = new SharpOraCommand("select repeated", conn);
        if (fetchSize > 0)
            cmd.FetchSize = fetchSize;
        using var reader = async ? await cmd.ExecuteReaderAsync(Token) : cmd.ExecuteReader();
        int n = 0;
        for (; async ? await reader.ReadAsync(Token) : reader.Read(); n++)
        {
            Assert.Equal(n / 90, reader.GetInt32(0));
            Assert.Equal(n / 7 % 2 == 0 ? null : "text " + n / 7, reader.GetFieldValue<string?>(1));
            Assert.Equal(n, reader.GetInt32(2));
            Assert.Equal(n / 130 % 2 == 0 ? "same" : null, reader.GetFieldValue<string?>(3));
            Assert.Equal("constant", reader.GetString(4));
        }
        Assert.Equal(1000, n);
    }

    /// <summary>Rows that repeat a value share the decoded object, whatever is read of the other rows and with which method.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Shared_values_are_the_ones_of_the_row(int seed)
    {
        var random = new Random(seed);
        // runs of random length; a value often comes back after another one
        var expected = new (int? Number, string? Text, DateTime Date, byte[] Raw)[2000];
        for (int i = 0; i < expected.Length; i++)
        {
            var (number, text, date, raw) = i == 0 ? (0, "", default, []) : expected[i - 1];
            expected[i] = (
                i == 0 || random.Next(4) == 0 ? random.Next(5) == 0 ? null : random.Next(100) : number,
                i == 0 || random.Next(4) == 0 ? random.Next(5) == 0 ? null : "text " + random.Next(100) : text,
                i == 0 || random.Next(4) == 0 ? new DateTime(2024, 1, 1).AddHours(random.Next(100)) : date,
                i == 0 || random.Next(4) == 0 ? [1, (byte)random.Next(3)] : raw);
        }
        Server.Query("select shared", new FakeQuery
        {
            Columns = [new("N", FakeType.Number), new("T", FakeType.Varchar), new("D", FakeType.Date), new("R", FakeType.Raw)],
            RowCount = expected.Length,
            Row = i => [expected[i].Number is { } n ? Wire.Number(n) : null, expected[i].Text is { } t ? Wire.Text(t) : null, Wire.Date(expected[i].Date), expected[i].Raw],
            CompressDuplicates = true,
        });
        using var conn = Open();
        using var cmd = new SharpOraCommand("select shared", conn) { FetchSize = 150 };
        using var reader = cmd.ExecuteReader();
        int shared = 0;
        object? previous = null;
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.True(reader.Read());
            var (number, text, date, raw) = expected[i];
            if (random.Next(3) > 0)
                Assert.Equal(number is null ? DBNull.Value : (decimal)number, reader.GetValue(0));
            if (random.Next(3) > 0 && number is not null)
                Assert.Equal(number, reader.GetInt32(0));
            object? current = random.Next(4) switch
            {
                0 => null,
                1 when text is not null => reader.GetString(1),
                2 => reader.GetFieldValue<string?>(1),
                _ => reader.GetValue(1),
            };
            if (current is not null and not DBNull)
                Assert.Equal(text, current);
            if (current is string && ReferenceEquals(previous, current))
                shared++;
            previous = current;
            if (random.Next(3) > 0)
                Assert.Equal(date, reader.GetValue(2));
            // arrays can be changed by the application: never shared
            var bytes = (byte[])reader.GetValue(3);
            Assert.Equal(raw, bytes);
            bytes[1] = 99;
        }
        Assert.False(reader.Read());
        Assert.InRange(shared, 100, expected.Length);
    }

    [Fact]
    public void Columns_are_found_by_name()
    {
        string[] names = ["ID", "NAME", "Id", "ID", "Mixed", "name", "LAST"];
        Server.Query("select names", new FakeQuery
        {
            Columns = [.. names.Select(n => new FakeColumn(n, FakeType.Number))],
            RowCount = 1,
            Row = _ => [.. Enumerable.Range(0, names.Length).Select(i => Wire.Number(i))],
        });
        // no names that differ by case only
        Server.Query("select simple names", FakeQuery.Create([new("ID", FakeType.Number), new("NAME", FakeType.Number), new("ID", FakeType.Number)], [Wire.Number(0), Wire.Number(1), Wire.Number(2)]));
        using var conn = Open();
        for (int execution = 0; execution < 3; execution++)
        {
            using (var cmd = new SharpOraCommand("select names", conn))
            using (var reader = cmd.ExecuteReader())
            {
                Assert.True(reader.Read());
                for (int pass = 0; pass < 4; pass++)
                {
                    Assert.Equal(0, reader.GetOrdinal("ID"));       // the first one with exactly this name
                    Assert.Equal(2, reader.GetOrdinal("Id"));
                    Assert.Equal(0, reader.GetOrdinal("id"));       // or else the first one that differs by case
                    Assert.Equal(5, reader.GetOrdinal("name"));
                    Assert.Equal(1, reader.GetOrdinal("Name"));
                    Assert.Equal(4m, reader["MIXED"]);
                    Assert.Equal(6m, reader["last"]);
                    Assert.Throws<IndexOutOfRangeException>(() => reader.GetOrdinal("missing"));
                }
            }
            using (var cmd = new SharpOraCommand("select simple names", conn))
            using (var reader = cmd.ExecuteReader())
            {
                for (int pass = 0; pass < 4; pass++)
                {
                    Assert.Equal(0, reader.GetOrdinal("id"));
                    Assert.Equal(1, reader.GetOrdinal("NAME"));
                    Assert.Equal(1, reader.GetOrdinal("name"));
                    Assert.Throws<IndexOutOfRangeException>(() => reader.GetOrdinal("i"));
                }
            }
        }
    }

    private void Numbers(string sql, int count, int textSize = 0) => Server.Query(sql, new FakeQuery
    {
        Columns = [new("N", FakeType.Number), new("T", FakeType.Varchar)],
        RowCount = count,
        Row = i => [Wire.Number(i), textSize == 0 ? null : Wire.Text(new string('x', textSize))],
    });

    private int[] ReadAll(SharpOraCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        int n = 0;
        while (reader.Read())
            Assert.Equal(n++, reader.GetInt32(0));
        return [.. Server.FetchSizes];
    }

    [Fact]
    public void Fetch_size_grows_with_the_result()
    {
        Numbers("select numbers", 20_000);
        using var conn = Open();
        using var cmd = new SharpOraCommand("select numbers", conn);
        Assert.Equal(100, cmd.FetchSize);
        Assert.Equal([100, 400, 1600, 5000, 5000, 5000, 5000], ReadAll(cmd));
    }

    [Fact]
    public void Fetch_size_is_limited_by_the_size_of_the_rows()
    {
        Numbers("select numbers", 2_000, textSize: 4000);
        using var conn = Open();
        using var cmd = new SharpOraCommand("select numbers", conn);
        var sizes = ReadAll(cmd);
        Assert.Equal(100, sizes[0]);
        Assert.All(sizes[1..], s => Assert.InRange(s, 200, 262)); // 1 MB
    }

    [Theory]
    [InlineData("select numbers", 100)]
    [InlineData("select numbers", 7)]
    [InlineData("select numbers for update skip locked", 0)]
    [InlineData("select numbers For Update", 0)]
    public void Fetch_size_stays_fixed_when_set_or_when_rows_get_locked(string sql, int fetchSize)
    {
        Numbers(sql, 450);
        using var conn = Open();
        using var cmd = new SharpOraCommand(sql, conn);
        if (fetchSize > 0)
            cmd.FetchSize = fetchSize;
        Assert.All(ReadAll(cmd), s => Assert.Equal(fetchSize > 0 ? fetchSize : 100, s));
    }

    [Fact]
    public void Single_row_commands_do_not_fetch_a_whole_batch()
    {
        Numbers("select numbers", 450);
        Numbers("select numbers for update skip locked", 450);
        using var conn = Open();
        using (var cmd = new SharpOraCommand("select numbers", conn))
            Assert.Equal(0m, cmd.ExecuteScalar());
        using (var cmd = new SharpOraCommand("select numbers for update skip locked", conn))
            Assert.Equal(0m, cmd.ExecuteScalar()); // must not lock a second row
        Assert.Equal([2, 1], Server.FetchSizes);
        AssertUsable(conn);
    }

    [Fact]
    public void Errors_during_a_fetch_are_raised_and_leave_the_connection_usable()
    {
        Server.Query("select 1/0", new FakeQuery { Columns = [new("N", FakeType.Number)], RowCount = 500, Row = i => [Wire.Number(i)], FailAtRow = 250 });
        using var conn = Open();
        using (var cmd = new SharpOraCommand("select 1/0", conn))
        using (var reader = cmd.ExecuteReader())
        {
            var e = Assert.Throws<SharpOraException>(() =>
            {
                while (reader.Read())
                {
                }
            });
            Assert.Equal(1476, e.Number);
        }
        AssertUsable(conn);
    }

    [Fact]
    public void Schema_only_describes_without_executing()
    {
        Server.Query("select id, name from t where id = :id", new FakeQuery
        {
            Columns = [new("ID", FakeType.Number, Precision: 9), new("NAME", FakeType.Varchar, 30), new("BODY", FakeType.Clob)],
            RowCount = 1,
            Row = _ => [Wire.Number(1), Wire.Text("x"), null],
        });
        Server.Statement("delete from t", _ => throw new InvalidOperationException("must not be executed"));
        using var conn = Open();
        using (var cmd = new SharpOraCommand("select id, name from t where id = :id", conn))
        {
            using (var reader = cmd.ExecuteReader(CommandBehavior.SchemaOnly))
            {
                Assert.Equal(3, reader.FieldCount);
                Assert.Equal("NAME", reader.GetName(1));
                Assert.Equal(typeof(string), reader.GetFieldType(2));
                Assert.Equal(3, reader.GetSchemaTable()!.Rows.Count);
                Assert.False(reader.HasRows);
                Assert.False(reader.Read());
            }
            Assert.Equal(["describe"], Server.Log);
            // the same command then runs normally
            cmd.Parameters.Add("id", 1);
            using var data = cmd.ExecuteReader();
            Assert.True(data.Read());
            Assert.Equal("x", data.GetString(1));
        }
        using (var cmd = new SharpOraCommand("delete from t", conn))
        using (var reader = cmd.ExecuteReader(CommandBehavior.SchemaOnly))
            Assert.Equal(0, reader.FieldCount);
        AssertUsable(conn);
    }

    [Fact]
    public void A_cursor_is_reused_when_the_statement_runs_again()
    {
        Numbers("select numbers", 3);
        using var conn = Open();
        for (int i = 0; i < 3; i++)
        {
            using var cmd = new SharpOraCommand("select numbers", conn);
            ReadAll(cmd);
        }
        Assert.Equal(["execute", "reexecute", "reexecute"], Server.Log);
    }

    [Fact]
    public void Values_read_earlier_stay_valid_after_the_next_fetch()
    {
        Server.Query("select raw", new FakeQuery { Columns = [new("R", FakeType.Raw, 100)], RowCount = 300, Row = i => [new byte[] { (byte)i, 1, 2 }] });
        using var conn = Open();
        using var cmd = new SharpOraCommand("select raw", conn);
        using var reader = cmd.ExecuteReader();
        var values = new List<byte[]>();
        var streams = new List<Stream>();
        while (reader.Read())
        {
            values.Add(reader.GetFieldValue<byte[]>(0));
            streams.Add(reader.GetStream(0));
        }
        for (int i = 0; i < 300; i++)
        {
            Assert.Equal((byte)i, values[i][0]);
            Assert.Equal((byte)i, streams[i].ReadByte());
        }
    }

    [Fact]
    public void Misuse_of_a_reader_is_reported()
    {
        Numbers("select numbers", 2);
        using var conn = Open();
        using var cmd = new SharpOraCommand("select numbers", conn);
        var reader = cmd.ExecuteReader();
        Assert.Throws<InvalidOperationException>(() => reader.GetInt32(0));         // before Read
        Assert.True(reader.Read());
        Assert.Throws<IndexOutOfRangeException>(() => reader.GetInt32(2));
        Assert.Throws<IndexOutOfRangeException>(() => reader.IsDBNull(-1));
        Assert.Throws<InvalidCastException>(() => reader.GetString(1));             // NULL
        Assert.Throws<InvalidCastException>(() => reader.GetFieldValue<int>(1));
        Assert.Null(reader.GetFieldValue<int?>(1));
        Assert.Throws<InvalidCastException>(() => reader.GetDateTime(0));
        Assert.True(reader.Read());
        Assert.False(reader.Read());
        Assert.False(reader.Read());
        Assert.Throws<InvalidOperationException>(() => reader.GetInt32(0));         // after the end
        reader.Close();
        Assert.Throws<ObjectDisposedException>(() => reader.Read());
        Assert.Throws<ObjectDisposedException>(() => reader.GetInt32(0));
        AssertUsable(conn);
    }

    [Fact]
    public async Task Cancelled_token_stops_reading_even_when_rows_are_buffered()
    {
        Numbers("select numbers", 50);
        using var conn = Open();
        using var cmd = new SharpOraCommand("select numbers", conn);
        using var reader = await cmd.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(new CancellationToken(canceled: true)));
        Assert.Equal(0, reader.GetInt32(0)); // still on the same row
        Assert.True(await reader.ReadAsync(Token));
        Assert.Equal(1, reader.GetInt32(0));
    }
}
