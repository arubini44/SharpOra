# SharpOra

SharpOra is a fully managed **thin ADO.NET driver for Oracle Database**, written in C#.

It speaks the Oracle Net (TNS/TTC) wire protocol directly over a socket. You do not need Oracle Client, native libraries or ODP.NET.

- **Standard ADO.NET.** Use it with plain `DbConnection`/`DbCommand`/`DbDataReader` code, with Dapper, and through `DbDataSource`/`DbProviderFactory`.
- **Native AOT and trimming.** No reflection and no dynamic code. The library is built with `IsAotCompatible=true` and produces no trim/AOT warnings.
- **Async first.** Socket I/O is really asynchronous and accepts a `CancellationToken`. Sync methods do not block on async code.
- **No dependencies.** It uses only the .NET base class library.

> **Status: early development (0.1.0, pre-release).** The API and behaviour may still change. Read [Limitations](#limitations) before using it with real data.

## Requirements

- .NET 10 or .NET 11.
- Oracle Database 12.1 or later. It is tested against 12c 12.1.0.1 and Oracle Database Free (23ai/26ai).
- An account with an `11G` or `12C` password verifier. Accounts that have only a `10G` verifier cannot log in.
- A plain TCP connection. Native Network Encryption (NNE) and TLS (TCPS) are not supported yet.

## Quick start

```csharp
using SharpOra;

await using var connection = new SharpOraConnection(
    "Data Source=dbhost:1521/ORCLPDB1;User Id=scott;Password=...");
await connection.OpenAsync();

await using var cmd = connection.CreateCommand();
cmd.CommandText = "select employee_id, last_name, hire_date from employees where department_id = :dept";
cmd.Parameters.Add("dept", 50);

await using var reader = await cmd.ExecuteReaderAsync();
while (await reader.ReadAsync())
    Console.WriteLine($"{reader.GetInt32(0)} {reader.GetString(1)} {reader.GetDateTime(2):d}");
```

With Dapper:

```csharp
var rows = await connection.QueryAsync<Employee>(
    "select employee_id as Id, last_name as Name from employees where department_id = :dept",
    new { dept = 50 });
```

PL/SQL with an output parameter:

```csharp
cmd.CommandText = "begin :result := my_pkg.do_work(:input); end;";
cmd.Parameters.Add("input", "hello");
cmd.Parameters.Add(new SharpOraParameter("result", SharpOraDbType.Varchar2)
{
    Direction = ParameterDirection.Output,
    Size = 4000,
});
await cmd.ExecuteNonQueryAsync();
var result = (string?)cmd.Parameters["result"].Value;
```

[samples/SharpOra.Sample](samples/SharpOra.Sample/Program.cs) has a complete console app: connect, query, PL/SQL and a CLOB round trip.

## Connection strings

SharpOra accepts the usual ODP.NET keywords:

| Keyword | Meaning |
|---|---|
| `Data Source` | EZConnect (`host[:port]/service_name`) or a full connect descriptor, e.g. `(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=dbhost)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=ORCLPDB1)))` |
| `User Id`, `Password` | Credentials |
| `Pooling` | Turns connection pooling on or off (default `true`) |
| `Min Pool Size`, `Max Pool Size` | Pool size limits |
| `Connection Timeout` | Seconds to wait when opening a connection, logon included, or for a free pooled connection (default 15) |
| `Connection Lifetime`, `Connection Idle Timeout` | When pooled connections are retired |
| `Statement Cache Size` | Number of parsed statements cached per connection |
| `Validate Connection` | Pings a pooled connection before handing it out. Without it, SharpOra still notices, with no round trip, a connection that the server has closed in the meantime |
| `DBA Privilege` | `SYSDBA` / `SYSOPER` logins |
| `Persist Security Info` | Whether `ConnectionString` still contains the password after the connection is opened |

`SharpOraConnectionStringBuilder` builds and parses these strings. SharpOra does not read `tnsnames.ora` yet. Passwords never appear in exception messages, logs or `ToString()` output.

If you move a lot of data, a connect descriptor with `(SDU=65535)` allows larger network packets when the server is configured for them.

## Type mapping

| Oracle | .NET (`GetValue`) | Also available |
|---|---|---|
| `NUMBER`, `FLOAT` | `decimal` | `int`, `long`, `short`, `byte`, `double`, `bool` through typed getters and `GetFieldValue<T>`. Overflow throws an exception. |
| `BINARY_FLOAT`, `BINARY_DOUBLE` | `float`, `double` | |
| `VARCHAR2`, `CHAR`, `NVARCHAR2`, `NCHAR`, `LONG` | `string` | |
| `DATE` | `DateTime` | `DateOnly` |
| `TIMESTAMP` | `DateTime` | |
| `TIMESTAMP WITH (LOCAL) TIME ZONE` | `DateTimeOffset` | |
| `INTERVAL DAY TO SECOND` | `TimeSpan` | |
| `RAW`, `LONG RAW`, `BLOB` | `byte[]` | `GetStream` |
| `CLOB`, `NCLOB` | `string` | `GetTextReader` |
| `ROWID`, `UROWID` | `string` | |
| `REF CURSOR` (output parameter) | `SharpOraDataReader` | |

Parameters bind by name (`:name`) by default. Set `SharpOraCommand.BindByName = false` to bind by position, as ODP.NET does by default: the n-th parameter fills the n-th placeholder and the parameter names are ignored. In SQL every occurrence of a placeholder is a separate position (`:a ... :a` takes two parameters); in PL/SQL a repeated name is one position. LOB parameters of any size are sent as temporary LOBs, so the 32 KB `VARCHAR2`/`RAW` limit does not apply to them.

## Features

- Connect and authenticate with O5LOGON using 11G and 12C verifiers. Connect redirects are followed.
- Queries with array fetch, column metadata and a minimal `GetSchemaTable`. By default the number of rows per round trip grows with the size of the result; set `FetchSize` to fix it. `CommandBehavior.SchemaOnly` describes a query without executing it.
- DML with affected row counts, `ExecuteScalar`, and transactions. Outside a transaction, statements autocommit, as in ODP.NET.
- [Array binding](#array-binding): one round trip for many rows.
- PL/SQL anonymous blocks and stored procedures, including `OUT`/`IN OUT` parameters and `REF CURSOR` outputs. Result sets returned with `DBMS_SQL.RETURN_RESULT` are read with `ExecuteReader` and `NextResult`.
- Oracle errors are raised as `SharpOraException`. `Number` holds the ORA code, and the error offset is included when the server sends one.
- CLOB/BLOB reads and writes of any size.
- Connection pool and statement cache.
- `CommandTimeout`, `Cancel()` and `CancellationToken`; see [Cancellation and timeouts](#cancellation-and-timeouts).

### Array binding

Set `ArrayBindCount` and give every parameter an array: the statement runs once per element, in a single round trip.

```csharp
await using var insert = new SharpOraCommand("insert into items (id, name) values (:id, :name)", connection)
{
    ArrayBindCount = ids.Length,
};
insert.Parameters.Add("id", ids);       // int[]
insert.Parameters.Add("name", names);   // string?[]; null elements are NULL
int inserted = await insert.ExecuteNonQueryAsync();
```

It works with `INSERT`, `UPDATE`, `DELETE` and `MERGE` and with input parameters only, not with PL/SQL or `RETURNING`. Execution stops at the first error. Outside a transaction the whole command is then rolled back; inside a transaction the rows already processed stay part of it, and you decide.

### Cancellation and timeouts

`Cancel()` interrupts its own command only. `CommandTimeout` and a `CancellationToken` cover the execution, later fetches and LOB reads. An interrupted call fails with ORA-01013 (`OperationCanceledException` for a token) and the connection stays usable.

Servers on Linux/Unix notice an interrupt immediately only through an out-of-band break (TCP urgent data). SharpOra uses one when the client is not on Windows and the server allows it, as python-oracledb does. Otherwise the server notices the interrupt only when the call completes. If it does not answer within 10 seconds, SharpOra gives up the connection and closes it, and the caller gets the cancellation or a timeout error. In that case the outcome of the statement is unknown: the server may still complete it, and commit it if it was running outside a transaction.

## Limitations

These are not supported yet:

- TLS (TCPS), wallets, Native Network Encryption, `tnsnames.ora`.
- Kerberos, RADIUS and OS authentication.
- Batching (`DbBatch`), and the JSON and VECTOR types: a query with such a column is refused with a clear error. Convert the column in SQL, for example with `JSON_SERIALIZE`.
- Object types/UDTs, collections, XMLType, Advanced Queuing, DRCP, sharding, Application Continuity. The other columns of a query with an object column can still be read.
- An Entity Framework Core provider.
- Servers older than 12.1 and accounts with only a 10G verifier.

The client character set is AL32UTF8, and the server converts character data to it.

## Building and testing

```powershell
dotnet build
dotnet test --project tests/SharpOra.Tests            # unit tests, no database needed
dotnet run -c Release --project benchmarks/SharpOra.Benchmarks    # client-side cost, no database needed
```

The unit tests and the benchmarks run the whole driver against a small fake server (`tests/SharpOra.FakeServer`) that speaks the protocol on a local socket. It checks what the driver sends and how it reacts to cancellation, lost connections and split packets. It does not replace the integration tests: only a real database shows that Oracle agrees.

Integration tests read their connection strings from environment variables. When a variable is not set, the tests for that target are skipped:

| Variable | Target |
|---|---|
| `SHARPORA_TEST_CONNECTION` | Oracle Database 12.1 (11G verifier) |
| `SHARPORA_TEST_CONNECTION_FREE` | Oracle Database Free, e.g. [`gvenzl/oracle-free`](https://hub.docker.com/r/gvenzl/oracle-free) (12C verifier) |

```powershell
$env:SHARPORA_TEST_CONNECTION_FREE = "Data Source=localhost:1521/FREEPDB1;User Id=test;Password=..."
dotnet test --project tests/SharpOra.IntegrationTests
```

The integration tests create and drop their own objects, all prefixed with `SHO_`. Never point them at a production database.

The integration suite also runs differential tests. They execute the same SQL with SharpOra and with ODP.NET (`Oracle.ManagedDataAccess.Core`) against the same database and check that both return identical values. ODP.NET and Dapper are referenced only by the test projects, never by the library.

## Acknowledgements

The Oracle wire protocol is not publicly documented. SharpOra ports its protocol behaviour from these open-source drivers:

- [python-oracledb](https://github.com/oracle/python-oracledb) (thin mode) by Oracle, the primary reference, dual-licensed under UPL-1.0 and Apache-2.0.
- [go-ora](https://github.com/sijms/go-ora) by Samy Sultan, a secondary reference, MIT-licensed.

[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) contains their copyright and license notices. SharpOra is not affiliated with or endorsed by Oracle. Oracle is a registered trademark of Oracle and/or its affiliates.

## License

SharpOra is licensed under the [Apache License 2.0](LICENSE.md).
