// Client-side cost of the driver, measured against the fake server running in
// a separate process: wall time, CPU time and allocations are the client's.
//
//   dotnet run -c Release --project benchmarks/SharpOra.Benchmarks [filter]
//
// The numbers compare two versions of the driver on the same machine. They say
// nothing about a real database, where network latency and server time dominate.

using System.Diagnostics;
using System.Globalization;
using SharpOra;
using SharpOra.FakeServer;

const string Mixed = "select mixed";
const string Wide = "select wide";
const string Repeated = "select repeated";
const string Many = "select many columns";
const string Point = "select point where id = :id and name = :name";
const string Insert = "insert into t values (:id, :name, :amount, :created, :note)";
const string LobQuery = "select lob";
const string LobInsert = "insert into lobs values (:b)";

if (args is ["--server"])
{
    using var fake = new FakeOracleServer();
    using var distant = new FakeOracleServer { Latency = TimeSpan.FromMilliseconds(0.5) };
    Register(fake);
    Register(distant);
    Console.WriteLine(fake.ConnectionString);
    Console.WriteLine(distant.ConnectionString);
    Console.In.ReadLine(); // until the client exits
    return 0;
}

string filter = args.FirstOrDefault() ?? "";
using var server = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--server")
{
    RedirectStandardInput = true,
    RedirectStandardOutput = true,
})!;
string connectionString = server.StandardOutput.ReadLine()!;
string distantConnectionString = server.StandardOutput.ReadLine()!;
try
{
    Console.WriteLine($"{"scenario",-34}{"ops",10}{"wall ms",10}{"cpu ms",9}{"us/op",10}{"bytes/op",11}{"gen0",6}");
    await using var conn = new SharpOraConnection(connectionString);
    await conn.OpenAsync();

    Measure("rows: typed getters, sync", 300_000, () => ReadTyped(conn, Mixed, 1000));
    await MeasureAsync("rows: typed getters, async", 300_000, () => ReadTypedAsync(conn, Mixed, 1000));
    Measure("rows: GetFieldValue<T>, sync", 300_000, () => ReadGeneric(conn, Mixed, 1000));
    Measure("rows: GetValue (boxed), sync", 300_000, () => ReadBoxed(conn, Mixed, 1000));
    Measure("rows: default fetch size, sync", 300_000, () => ReadTyped(conn, Mixed, 0));
    Measure("wide rows (2 KB text), sync", 30_000, () => ReadWide(conn));
    await MeasureAsync("wide rows (2 KB text), async", 30_000, () => ReadWideAsync(conn));
    Measure("repeated values, typed getters", 300_000, () => ReadRepeated(conn, boxed: false));
    Measure("repeated values, boxed", 300_000, () => ReadRepeated(conn, boxed: true));
    Measure("40 columns by name", 30_000, () => ReadByName(conn));
    Measure("point query, 2 binds, sync", 20_000, () => PointQueries(conn, 20_000));
    await MeasureAsync("point query, 2 binds, async", 20_000, () => PointQueriesAsync(conn, 20_000));
    Measure("single-row insert, 5 binds", 20_000, () => Inserts(conn, 20_000));
    await MeasureAsync("BLOB read, 8 MB, async", 5, () => ReadLobs(conn, 5));
    await MeasureAsync("BLOB write, 8 MB, async", 5, () => WriteLobs(conn, 5));
    await using var far = new SharpOraConnection(distantConnectionString);
    await far.OpenAsync();
    Measure("0.5 ms away: default fetch size", 300_000, () => ReadTyped(far, Mixed, 0));
    await MeasureAsync("0.5 ms away: BLOB write, 8 MB", 5, () => WriteLobs(far, 5));
    Measure("0.5 ms away: single-row insert", 500, () => Inserts(far, 500));
    Measure("0.5 ms away: array insert, 1000", 100_000, () => ArrayInserts(far, 100));
    Measure("pooled open/close", 50_000, () => OpenClose(connectionString, 50_000));
}
finally
{
    server.StandardInput.Close();
    server.WaitForExit(5000);
}
return 0;

void Measure(string name, int ops, Action action)
{
    if (!name.Contains(filter, StringComparison.OrdinalIgnoreCase))
        return;
    action();
    action(); // let tiered compilation settle
    Thread.Sleep(150);
    action();
    var start = Snapshot.Take();
    action();
    start.Report(name, ops);
}

async Task MeasureAsync(string name, int ops, Func<Task> action)
{
    if (!name.Contains(filter, StringComparison.OrdinalIgnoreCase))
        return;
    await action();
    await action();
    await Task.Delay(150);
    await action();
    var start = Snapshot.Take();
    await action();
    start.Report(name, ops);
}

static void ReadTyped(SharpOraConnection conn, string sql, int fetchSize)
{
    using var cmd = new SharpOraCommand(sql, conn);
    if (fetchSize > 0)
        cmd.FetchSize = fetchSize;
    using var r = cmd.ExecuteReader();
    long check = 0;
    while (r.Read())
    {
        check += r.GetInt32(0);
        check += (long)r.GetDecimal(1);
        check += r.GetString(2).Length;
        check += r.GetDateTime(3).Day;
        if (!r.IsDBNull(4))
            check += r.GetInt64(4);
        check += (long)r.GetDouble(5);
    }
    Check(check);
}

static async Task ReadTypedAsync(SharpOraConnection conn, string sql, int fetchSize)
{
    await using var cmd = new SharpOraCommand(sql, conn);
    cmd.FetchSize = fetchSize;
    await using var r = await cmd.ExecuteReaderAsync();
    long check = 0;
    while (await r.ReadAsync())
    {
        check += r.GetInt32(0);
        check += (long)r.GetDecimal(1);
        check += r.GetString(2).Length;
        check += r.GetDateTime(3).Day;
        if (!r.IsDBNull(4))
            check += r.GetInt64(4);
        check += (long)r.GetDouble(5);
    }
    Check(check);
}

static void ReadGeneric(SharpOraConnection conn, string sql, int fetchSize)
{
    using var cmd = new SharpOraCommand(sql, conn);
    cmd.FetchSize = fetchSize;
    using var r = cmd.ExecuteReader();
    long check = 0;
    while (r.Read())
    {
        check += r.GetFieldValue<int>(0);
        check += (long)r.GetFieldValue<decimal>(1);
        check += r.GetFieldValue<string>(2).Length;
        check += r.GetFieldValue<DateTime>(3).Day;
        check += r.GetFieldValue<long?>(4) ?? 0;
        check += (long)r.GetFieldValue<double>(5);
    }
    Check(check);
}

static void ReadBoxed(SharpOraConnection conn, string sql, int fetchSize)
{
    using var cmd = new SharpOraCommand(sql, conn);
    cmd.FetchSize = fetchSize;
    using var r = cmd.ExecuteReader();
    long check = 0;
    var values = new object[r.FieldCount];
    while (r.Read())
        check += r.GetValues(values);
    Check(check);
}

static void ReadWide(SharpOraConnection conn)
{
    using var cmd = new SharpOraCommand(Wide, conn) { FetchSize = 200 };
    using var r = cmd.ExecuteReader();
    long check = 0;
    while (r.Read())
        check += r.GetInt32(0) + r.GetString(1).Length;
    Check(check);
}

static void ReadRepeated(SharpOraConnection conn, bool boxed)
{
    using var cmd = new SharpOraCommand(Repeated, conn) { FetchSize = 1000 };
    using var r = cmd.ExecuteReader();
    long check = 0;
    var values = new object[r.FieldCount];
    while (r.Read())
    {
        if (boxed)
            check += r.GetValues(values);
        else
            check += r.GetInt32(0) + r.GetString(1).Length + r.GetString(2).Length + r.GetDateTime(3).Day + r.GetInt32(4);
    }
    Check(check);
}

static void ReadByName(SharpOraConnection conn)
{
    using var cmd = new SharpOraCommand(Many, conn) { FetchSize = 1000 };
    using var r = cmd.ExecuteReader();
    var names = Enumerable.Range(0, r.FieldCount).Select(i => r.GetName(i).ToLowerInvariant()).ToArray();
    long check = 0;
    while (r.Read())
    {
        foreach (var name in names)
            check += r.GetOrdinal(name);
    }
    Check(check);
}

static async Task ReadWideAsync(SharpOraConnection conn)
{
    await using var cmd = new SharpOraCommand(Wide, conn) { FetchSize = 200 };
    await using var r = await cmd.ExecuteReaderAsync();
    long check = 0;
    while (await r.ReadAsync())
        check += r.GetInt32(0) + r.GetString(1).Length;
    Check(check);
}

static void PointQueries(SharpOraConnection conn, int count)
{
    for (int i = 0; i < count; i++)
    {
        using var cmd = new SharpOraCommand(Point, conn);
        cmd.Parameters.Add("id", i);
        cmd.Parameters.Add("name", "customer " + (i % 1000).ToString(CultureInfo.InvariantCulture));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            Check(r.GetInt32(0) + r.GetString(2).Length);
    }
}

static async Task PointQueriesAsync(SharpOraConnection conn, int count)
{
    for (int i = 0; i < count; i++)
    {
        await using var cmd = new SharpOraCommand(Point, conn);
        cmd.Parameters.Add("id", i);
        cmd.Parameters.Add("name", "customer " + (i % 1000).ToString(CultureInfo.InvariantCulture));
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            Check(r.GetInt32(0) + r.GetString(2).Length);
    }
}

static void Inserts(SharpOraConnection conn, int count)
{
    var created = new DateTime(2024, 1, 2, 3, 4, 5);
    for (int i = 0; i < count; i++)
    {
        using var cmd = new SharpOraCommand(Insert, conn);
        cmd.Parameters.Add("id", i);
        cmd.Parameters.Add("name", "customer " + i.ToString(CultureInfo.InvariantCulture));
        cmd.Parameters.Add("amount", i * 1.25m);
        cmd.Parameters.Add("created", created);
        cmd.Parameters.Add("note", new string('n', i % 100 + 1));
        cmd.ExecuteNonQuery();
    }
}

static void ArrayInserts(SharpOraConnection conn, int count)
{
    var ids = Enumerable.Range(0, 1000).ToArray();
    using var cmd = new SharpOraCommand(Insert, conn) { ArrayBindCount = ids.Length };
    cmd.Parameters.Add("id", ids);
    cmd.Parameters.Add("name", ids.Select(i => "customer " + i.ToString(CultureInfo.InvariantCulture)).ToArray());
    cmd.Parameters.Add("amount", ids.Select(i => i * 1.25m).ToArray());
    cmd.Parameters.Add("created", ids.Select(i => new DateTime(2024, 1, 2, 3, 4, 5).AddSeconds(i)).ToArray());
    cmd.Parameters.Add("note", ids.Select(i => new string('n', i % 100 + 1)).ToArray());
    for (int i = 0; i < count; i++)
        cmd.ExecuteNonQuery();
}

static async Task ReadLobs(SharpOraConnection conn, int count)
{
    for (int i = 0; i < count; i++)
    {
        await using var cmd = new SharpOraCommand(LobQuery, conn);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        Check((await r.GetFieldValueAsync<byte[]>(0)).Length);
    }
}

static async Task WriteLobs(SharpOraConnection conn, int count)
{
    var data = new byte[8 * 1024 * 1024];
    for (int i = 0; i < count; i++)
    {
        await using var cmd = new SharpOraCommand(LobInsert, conn);
        cmd.Parameters.Add(new SharpOraParameter("b", SharpOraDbType.Blob) { Value = data });
        await cmd.ExecuteNonQueryAsync();
    }
}

static void OpenClose(string connectionString, int count)
{
    for (int i = 0; i < count; i++)
    {
        using var conn = new SharpOraConnection(connectionString);
        conn.Open();
    }
}

static void Check(long value)
{
    if (value == long.MinValue)
        throw new InvalidOperationException();
}

static void Register(FakeOracleServer fake)
{
    var words = "lorem ipsum dolor sit amet consectetur adipiscing elit".Split(' ');
    var templates = new object?[2000][];
    for (int i = 0; i < templates.Length; i++)
    {
        templates[i] =
        [
            Wire.Number(i + 100_000), Wire.Hundredths(i * 7919L + 1), Wire.Text(words[i % 8] + " " + words[i / 8 % 8] + " " + i),
            Wire.Date(new DateTime(2020, 1, 1).AddMinutes(i * 97)), i % 5 == 0 ? null : Wire.Number(i * 1_000_003L), Wire.Hundredths(i * 31 + 5),
        ];
    }
    FakeColumn[] columns =
    [
        new("ID", FakeType.Number, Precision: 10), new("AMOUNT", FakeType.Number, Precision: 12, Scale: 2), new("NAME", FakeType.Varchar, 100),
        new("CREATED", FakeType.Date), new("REF_ID", FakeType.Number), new("RATIO", FakeType.Number),
    ];
    fake.Query(Mixed, new FakeQuery { Columns = columns, RowCount = 300_000, Row = i => templates[i % templates.Length], CachePeriod = templates.Length });
    fake.Query(Point, new FakeQuery { Columns = columns, RowCount = 1, Row = i => templates[1] });

    var wide = new object?[200][];
    for (int i = 0; i < wide.Length; i++)
        wide[i] = [Wire.Number(i), Wire.Text(new string((char)('a' + i % 26), 2000))];
    fake.Query(Wide, new FakeQuery
    {
        Columns = [new("ID", FakeType.Number), new("BODY", FakeType.Varchar, 4000)],
        RowCount = 30_000,
        Row = i => wide[i % wide.Length],
        CachePeriod = wide.Length,
    });

    // rows sorted by customer: a server sends the values that change only
    var repeated = new object?[2000][];
    for (int i = 0; i < repeated.Length; i++)
    {
        repeated[i] =
        [
            Wire.Number(i), Wire.Text("Customer number " + (i / 20)), Wire.Text(i / 50 % 2 == 0 ? "Delivered to the customer" : "Waiting for payment"),
            Wire.Date(new DateTime(2020, 1, 1).AddDays(i / 20)), Wire.Number(i / 100),
        ];
    }
    fake.Query(Repeated, new FakeQuery
    {
        Columns = [new("ID", FakeType.Number), new("CUSTOMER", FakeType.Varchar, 100), new("STATUS", FakeType.Varchar, 100), new("ORDER_DATE", FakeType.Date), new("AGENT", FakeType.Number)],
        RowCount = 300_000,
        Row = i => repeated[i % repeated.Length],
        CachePeriod = repeated.Length,
        CompressDuplicates = true,
    });
    var many = Enumerable.Range(0, 40).Select(i => (object?)Wire.Number(i)).ToArray();
    fake.Query(Many, new FakeQuery
    {
        Columns = [.. Enumerable.Range(0, 40).Select(i => new FakeColumn($"SOME_COLUMN_{i}", FakeType.Number))],
        RowCount = 30_000,
        Row = _ => many,
        CachePeriod = 1000,
    });

    fake.Query(LobQuery, FakeQuery.Create([new("B", FakeType.Blob)], [new FakeLob { Type = FakeType.Blob, Bytes = new byte[8 * 1024 * 1024] }]));
    fake.Statement(Insert, e => new FakeResult { RowCount = e.Iterations });
    fake.Statement(LobInsert, _ => new FakeResult { RowCount = 1 });
}

internal readonly record struct Snapshot(long Time, TimeSpan Cpu, long Bytes, int Gen0)
{
    public static Snapshot Take()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return new(Stopwatch.GetTimestamp(), Environment.CpuUsage.TotalTime, GC.GetTotalAllocatedBytes(precise: true), GC.CollectionCount(0));
    }

    public void Report(string name, int ops)
    {
        double wall = Stopwatch.GetElapsedTime(Time).TotalMilliseconds;
        double cpu = (Environment.CpuUsage.TotalTime - Cpu).TotalMilliseconds;
        long bytes = GC.GetTotalAllocatedBytes(precise: true) - Bytes;
        int gen0 = GC.CollectionCount(0) - Gen0;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{name,-34}{ops,10}{wall,10:F0}{cpu,9:F0}{wall * 1000 / ops,10:F2}{(double)bytes / ops,11:F0}{gen0,6}"));
    }
}
