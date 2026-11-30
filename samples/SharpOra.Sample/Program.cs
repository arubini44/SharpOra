// SharpOra sample: connect, query, PL/SQL and a LOB round trip.
// Set SHARPORA_TEST_CONNECTION, e.g.
//   Data Source=dbhost:1521/ORCLPDB1;User Id=scott;Password=...
using System.Data;
using SharpOra;

var connectionString = Environment.GetEnvironmentVariable("SHARPORA_TEST_CONNECTION");
if (string.IsNullOrEmpty(connectionString))
{
    Console.Error.WriteLine("Set the SHARPORA_TEST_CONNECTION environment variable to a SharpOra connection string.");
    return 2;
}

await using var connection = new SharpOraConnection(connectionString);
await connection.OpenAsync();
Console.WriteLine($"Connected: Oracle {connection.ServerVersion}, session {connection.SessionId}");

// query
await using (var cmd = connection.CreateCommand())
{
    cmd.CommandText = "select level as n, 'row ' || level as text, sysdate as now from dual connect by level <= :count";
    cmd.Parameters.Add("count", 3);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync())
        Console.WriteLine($"  {reader.GetInt32(0)} {reader.GetString(1)} {reader.GetDateTime(2):O}");
}

// PL/SQL with an OUT parameter
await using (var cmd = connection.CreateCommand())
{
    cmd.CommandText = "begin :result := upper(:input) || ' / ' || to_char(:n * 2); end;";
    cmd.Parameters.Add("input", "hello");
    cmd.Parameters.Add("n", 21);
    cmd.Parameters.Add(new SharpOraParameter("result", SharpOraDbType.Varchar2) { Direction = ParameterDirection.Output, Size = 100 });
    await cmd.ExecuteNonQueryAsync();
    Console.WriteLine($"PL/SQL result: {cmd.Parameters["result"].Value}");
}

// LOB round trip through a temporary CLOB
await using (var cmd = connection.CreateCommand())
{
    var text = string.Concat(Enumerable.Repeat("SharpOra LOB round trip. ", 4000)); // ~100 KB
    cmd.CommandText = "select :c as c, dbms_lob.getlength(:c) as len from dual";
    cmd.Parameters.Add(new SharpOraParameter("c", SharpOraDbType.Clob) { Value = text });
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    var back = reader.GetString(0);
    Console.WriteLine($"CLOB round trip: sent {text.Length} chars, server length {reader.GetInt64(1)}, identical: {back == text}");
}

return 0;
