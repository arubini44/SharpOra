using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SharpOra.FakeServer;

/// <summary>The server side of one connection.</summary>
internal sealed class FakeConnection(FakeOracleServer server, Socket socket)
{
    private sealed class Cursor
    {
        public string Sql = "";
        public FakeQuery? Query;
        public Func<FakeExecution, FakeResult>? Handler;
        public int Position;
        public FakeBind[] Binds = [];
        public HashSet<int> OutputBinds = [];
        public object?[]? LastRow;
    }

    private const int EndOfFetch = 1403;

    private readonly ClientStream _in = new(socket);
    private readonly Dictionary<int, Cursor> _cursors = [];
    private int _nextCursor;
    private bool _large;
    private bool _transaction;
    private bool _endOfResponse;

    private int Version => server.FieldVersion;

    // ------------------------------------------------------------------
    // packets
    // ------------------------------------------------------------------

    private void SendPacket(byte type, ReadOnlySpan<byte> body)
    {
        var packet = new byte[8 + body.Length];
        WriteHeader(packet, packet.Length, type);
        body.CopyTo(packet.AsSpan(8));
        SendRaw(packet);
    }

    private void WriteHeader(Span<byte> header, int size, byte type)
    {
        header[..8].Clear();
        if (_large)
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)size);
        else
            BinaryPrimitives.WriteUInt16BigEndian(header, (ushort)size);
        header[4] = type;
    }

    private byte[] ToPackets(ReadOnlySpan<byte> payload)
    {
        int room = server.Sdu - 10;
        int count = Math.Max(1, (payload.Length + room - 1) / room);
        var result = new byte[payload.Length + count * 10];
        int pos = 0;
        do
        {
            int n = Math.Min(room, payload.Length);
            WriteHeader(result.AsSpan(pos), n + 10, 6);
            payload[..n].CopyTo(result.AsSpan(pos + 10));
            payload = payload[n..];
            if (payload.IsEmpty && _endOfResponse)
                BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(pos + 8), 0x2000);
            pos += n + 10;
        }
        while (!payload.IsEmpty);
        return result;
    }

    private void SendRaw(ReadOnlySpan<byte> bytes)
    {
        if (server.Latency > TimeSpan.Zero)
        {
            // sleeping is far too coarse for sub-millisecond delays
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < server.Latency)
                Thread.SpinWait(20);
        }
        int piece = server.SendPieceSize > 0 ? server.SendPieceSize : int.MaxValue;
        while (!bytes.IsEmpty)
        {
            int n = socket.Send(bytes[..Math.Min(piece, bytes.Length)]);
            bytes = bytes[n..];
            if (piece != int.MaxValue)
            {
                // lets the client see a partial response (Thread.Sleep would take 15 ms)
                long sent = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(sent) < TimeSpan.FromMicroseconds(50))
                    Thread.SpinWait(20);
            }
        }
    }

    /// <summary>Sends a response; 23ai servers end it with an END_OF_RESPONSE message and flag its last packet.</summary>
    private void Send(TtcWriter w) => SendRaw(Finish(w));

    private byte[] Finish(TtcWriter w) => ToPackets(_endOfResponse ? w.U8(29).Written : w.Written);

    private void SendMarker(byte type) => SendPacket(12, [1, 0, type]);

    // ------------------------------------------------------------------
    // logon
    // ------------------------------------------------------------------

    public void Run()
    {
        if (!Logon())
            return;
        while (_in.NextPacket())
        {
            if (_in.PacketType == 12)
            {
                // a break with no call running: a real server answers it, and
                // that answer then hits the next, unrelated call
                server.Log.Enqueue("break while idle");
                Reset();
                continue;
            }
            if (!Request())
                return;
            if (_in.Remaining != 0)
                throw new FakeProtocolException($"{_in.Remaining} unread bytes after the request.");
        }
    }

    private bool Logon()
    {
        if (!_in.NextPacket())
            return false;
        if (_in.PacketType != 1)
            throw new FakeProtocolException($"CONNECT expected, got packet type {_in.PacketType}.");
        var body = _in.Raw(66);
        int connectDataLength = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(16));
        if (connectDataLength > 230 && !_in.NextPacket())
            return false;
        if (server.HangDuringLogon)
        {
            while (_in.NextPacket())
            {
            }
            return false;
        }

        var accept = new TtcWriter().BE16(319).BE16(0).Raw(new byte[10]).U8(0).Raw(new byte[9]).BE32((uint)server.Sdu)
            .Raw(new byte[5]).BE32(server.EndOfResponse ? 0x02000000u : 0);
        SendPacket(2, accept.Written);
        _large = true;
        _in.LargePackets = true;
        _in.Sdu = server.Sdu;

        // protocol negotiation
        _in.NextPacket();
        _in.Expect(1, "protocol message");
        _in.RestAsText();
        var compile = new byte[55];
        compile[7] = (byte)Version;
        var runtime = new byte[13];
        runtime[6] = (byte)(server.MaxStringSize > 4000 ? 4 : 0);
        var fdo = new byte[11];
        BinaryPrimitives.WriteUInt16BigEndian(fdo.AsSpan(9), 2000); // AL16UTF16
        Send(new TtcWriter().U8(1).U8(6).U8(0).Raw("Fake Oracle\0"u8).LE16(873).U8(0).LE16(0).BE16(fdo.Length).Raw(fdo)
            .Bytes(compile).Bytes(runtime));

        // data types
        _in.NextPacket();
        _in.Expect(2, "data types message");
        _in.RestAsText();
        Send(new TtcWriter().U8(2).BE16(0));

        // authentication phase one
        _endOfResponse = server.EndOfResponse;
        _in.NextPacket();
        _in.RestAsText();
        var passwordKey = FakeOracleServer.PasswordKey();
        var serverPart = RandomNumberGenerator.GetBytes(48);
        var phaseOne = new TtcWriter().U8(8).Int(2);
        Pair(phaseOne, "AUTH_SESSKEY", Convert.ToHexString(FakeOracleServer.Encrypt(passwordKey, serverPart)));
        Pair(phaseOne, "AUTH_VFR_DATA", Convert.ToHexString(FakeOracleServer.VerifierData), 0x1b25);
        Send(phaseOne.U8(9).Int(0).Int(0));

        // authentication phase two
        _in.NextPacket();
        var text = _in.RestAsText();
        var clientPart = FakeOracleServer.Decrypt(passwordKey, Convert.FromHexString(Value(text, "AUTH_SESSKEY")));
        var combo = FakeOracleServer.ComboKey(serverPart, clientPart);
        var sent = FakeOracleServer.Decrypt(combo, Convert.FromHexString(Value(text, "AUTH_PASSWORD")));
        if (!sent.AsSpan(16).StartsWith(Encoding.UTF8.GetBytes(FakeOracleServer.Password)))
        {
            var denied = new TtcWriter();
            End(denied, 0, 1017, "ORA-01017: invalid username/password; logon denied", 0, 0);
            Send(denied);
            return false;
        }
        var ok = new TtcWriter().U8(8).Int(5);
        Pair(ok, "AUTH_SESSION_ID", "42");
        Pair(ok, "AUTH_SERIAL_NUM", "7");
        Pair(ok, "AUTH_VERSION_NO", (12u << 24 | 1u << 20 | 1u << 8).ToString(CultureInfo.InvariantCulture));
        Pair(ok, "AUTH_SC_SERVICE_NAME", "FAKE");
        Pair(ok, "AUTH_SVR_RESPONSE", Convert.ToHexString(FakeOracleServer.Encrypt(combo, [.. new byte[16], .. "SERVER_TO_CLIENT"u8])));
        Interlocked.Increment(ref server.Logons); // before the client knows
        Send(ok.U8(9).Int(0).Int(0));
        return true;

        static void Pair(TtcWriter w, string key, string value, int flags = 0) => w.Str2(key).Str2(value).Int(flags);

        // key, then ub4 length, length byte and the hex text
        static string Value(string request, string key)
        {
            int pos = request.IndexOf(key, StringComparison.Ordinal) + key.Length;
            pos += 1 + request[pos];
            return request.Substring(pos + 1, request[pos]);
        }
    }

    // ------------------------------------------------------------------
    // requests
    // ------------------------------------------------------------------

    private void Header()
    {
        _in.U8(); // sequence number
        if (Version >= 18)
            _in.Int(); // token
    }

    private bool Request()
    {
        int type = _in.U8();
        while (type == 17)
        {
            int piggyback = _in.U8();
            Header();
            if (piggyback == 105)
            {
                _in.Expect(1, "close cursors pointer");
                for (long n = _in.Int(); n > 0; n--)
                {
                    int id = (int)_in.Int();
                    if (!_cursors.Remove(id))
                        server.Errors.Enqueue($"The client closed the unknown cursor {id}.");
                    server.ClosedCursors.Enqueue(id);
                }
            }
            else if (piggyback == 96)
            {
                FreeTempLobs();
            }
            else
            {
                throw new FakeProtocolException($"Unknown piggyback {piggyback}.");
            }
            type = _in.U8();
        }
        if (type != 3)
            throw new FakeProtocolException($"Unexpected message type {type}.");
        int function = _in.U8();
        Header();
        switch (function)
        {
            case 94:
                Execute();
                return true;
            case 4:
            case 78:
                ReExecute(function);
                return true;
            case 5:
            {
                int cursor = (int)_in.Int();
                int rows = (int)_in.Int();
                server.Log.Enqueue($"fetch {rows}");
                Fetch(cursor, rows);
                return true;
            }
            case 96:
                Lob();
                return true;
            case 14:
            case 15:
                server.Log.Enqueue(function == 14 ? "commit" : "rollback");
                _transaction = false;
                Done();
                return true;
            case 147:
                server.Log.Enqueue("ping");
                Done();
                return true;
            case 9:
                Done();
                return false;
            default:
                throw new FakeProtocolException($"Unknown function {function}.");
        }
    }

    private void Done()
    {
        var w = new TtcWriter();
        End(w, 0, 0, null, 0, 0);
        Send(w);
    }

    /// <summary>The ERROR message that ends every response.</summary>
    private void End(TtcWriter w, int cursor, int error, string? message, long rowCount, int position)
    {
        w.U8(4).Int(_transaction ? 2 : 0).Int(0).Int(0).Int(0).Int(0).Int(0).Int(cursor).Int(position);
        w.U8(0).U8(0).U8(0).U8(0).U8(0).U8(0);
        w.Int(0).Int(0).U8(0).Int(0).Int(0);    // rowid
        w.Int(0).U8(0).U8(0).Int(0).Int(0).Int(0);
        w.Int(0).Int(0).Int(0);                 // batch errors
        w.Int(error).Int(rowCount);
        if (Version >= 14)
            w.Int(0).Int(0);
        if (error != 0)
            w.Bytes(Encoding.UTF8.GetBytes(message ?? $"ORA-{error:D5}: error"));
    }

    /// <summary>The break/reset handshake: RESET from the client, RESET back, then the error.</summary>
    private void Reset()
    {
        SendMarker(1);
        while (_in.NextPacket())
        {
            if (_in.PacketType == 12 && _in.MarkerType == 2)
            {
                SendMarker(2);
                var w = new TtcWriter();
                End(w, 0, 1013, "ORA-01013: user requested cancel of current operation", 0, 0);
                Send(w);
                return;
            }
        }
    }

    // ------------------------------------------------------------------
    // execute and fetch
    // ------------------------------------------------------------------

    private void Execute()
    {
        uint options = (uint)_in.Int();
        int cursorId = (int)_in.Int();
        bool hasSql = _in.U8() != 0;
        int sqlLength = (int)_in.Int();
        _in.Expect(1, "al8i4 pointer");
        if (_in.Int() != 13)
            throw new FakeProtocolException("al8i4 must have 13 elements.");
        _in.U8();
        _in.U8();
        _in.Int();
        int prefetch = (int)_in.Int();
        _in.Int();
        _in.U8();
        int bindCount = (int)_in.Int();
        for (int i = 0; i < 5; i++)
            _in.U8();
        _in.U8();
        int defineCount = (int)_in.Int();
        _in.Int();
        _in.U8();
        _in.U8();
        _in.U8();
        _in.Int();
        _in.U8();
        _in.Int();
        _in.Int();
        _in.U8();
        _in.Int();
        _in.U8();
        if (Version >= 8)
        {
            _in.U8();
            _in.Int();
            _in.U8();
            _in.Int();
            _in.U8();
            if (Version >= 9)
            {
                _in.U8();
                _in.Int();
            }
        }
        string sql = "";
        if (hasSql)
        {
            var bytes = _in.Bytes() ?? [];
            if (bytes.Length != sqlLength)
                throw new FakeProtocolException("SQL length mismatch.");
            sql = Encoding.UTF8.GetString(bytes);
        }
        _in.Int(); // parse
        int iterations = (int)_in.Int();
        for (int i = 0; i < 11; i++)
            _in.Int();

        Cursor cursor;
        if (cursorId == 0)
        {
            cursorId = ++_nextCursor;
            cursor = new Cursor { Sql = sql, Handler = server.GetStatement(sql) };
            server.TryGetQuery(sql, out cursor.Query);
            _cursors[cursorId] = cursor;
        }
        else if (!_cursors.TryGetValue(cursorId, out cursor!))
        {
            throw new FakeProtocolException($"Execute of the unknown cursor {cursorId}.");
        }
        if (defineCount > 0)
            ReadMetadata(defineCount);
        if (bindCount > 0)
            cursor.Binds = ReadMetadata(bindCount);
        bool isQuery = cursor.Query is not null;
        var rows = bindCount > 0 ? ReadBindRows(cursor, isQuery ? 1 : iterations) : [];
        bool describeOnly = (options & 0x20000) != 0;
        server.Log.Enqueue(describeOnly ? "describe" : iterations > 1 && !isQuery ? $"execute x{iterations}" : "execute");

        if (cursor.Query is { } query)
        {
            if ((options & 0x20) != 0)
                cursor.Position = 0;
            var w = new TtcWriter();
            if (hasSql)
            {
                w.U8(16).U8(0);
                Describe(w, query);
            }
            bool nested = cursor.Sql.Length == 0;
            if (((options & 0x40) != 0 && !query.Columns.Any(c => c.IsDefineOnly)) || (nested && defineCount > 0 && server.FetchOnDefine))
            {
                RowsAndEnd(w, cursor, cursorId, prefetch);
                return;
            }
            End(w, cursorId, 0, null, 0, 0);
            Send(w);
            return;
        }
        Run(cursor, cursorId, 94, options, iterations, (options & 0x100) != 0, rows);
    }

    private void ReExecute(int function)
    {
        int cursorId = (int)_in.Int();
        int iterations = (int)_in.Int();
        uint options1 = (uint)_in.Int();
        uint options2 = (uint)_in.Int();
        if (!_cursors.TryGetValue(cursorId, out var cursor))
            throw new FakeProtocolException($"Re-execute of the unknown cursor {cursorId}.");
        bool isQuery = cursor.Query is not null;
        // the client leaves out the binds that the first execution reported as output only
        var rows = cursor.Binds.Length > cursor.OutputBinds.Count ? ReadBindRows(cursor, isQuery ? 1 : iterations, cursor.OutputBinds) : [];
        server.Log.Enqueue(!isQuery && iterations > 1 ? $"reexecute x{iterations}" : "reexecute");
        if (isQuery)
        {
            cursor.Position = 0;
            RowsAndEnd(new TtcWriter(), cursor, cursorId, iterations);
            return;
        }
        Run(cursor, cursorId, function, options1, iterations, (options2 & 1) != 0, rows);
    }

    private FakeBind[] ReadMetadata(int count)
    {
        var result = new FakeBind[count];
        for (int i = 0; i < count; i++)
        {
            byte type = _in.U8();
            _in.Expect(1, "bind flags");
            _in.Expect(0, "bind precision");
            _in.Expect(0, "bind scale");
            int size = (int)_in.Int();
            _in.Int();
            _in.Int();
            _in.Int();
            _in.Int();
            _in.Int();
            byte form = _in.U8();
            _in.Int();
            if (Version >= 8)
                _in.Int();
            result[i] = new FakeBind(type, size, form);
        }
        return result;
    }

    private List<object?[]> ReadBindRows(Cursor cursor, int count, HashSet<int>? skip = null)
    {
        bool plsql = cursor.Sql.StartsWith("begin", StringComparison.OrdinalIgnoreCase);
        var result = new List<object?[]>(count);
        for (int row = 0; row < count; row++)
        {
            _in.Expect(7, "row data message");
            var values = new object?[cursor.Binds.Length];
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < values.Length; i++)
                {
                    var bind = cursor.Binds[i];
                    bool isLong = !plsql && bind.BufferSize > server.MaxStringSize;
                    if (isLong != (pass == 1) || skip?.Contains(i) == true)
                        continue; // LONG values follow the others in SQL
                    if (bind.Type is FakeType.Clob or FakeType.Blob)
                        values[i] = _in.Int() == 0 ? null : server.Lobs[LobId(_in.Bytes()!)];
                    else
                        values[i] = _in.Bytes();
                    if (values[i] is byte[] bytes && bytes.Length > bind.BufferSize)
                        server.Errors.Enqueue($"Bind {i} has {bytes.Length} bytes but its buffer was declared with {bind.BufferSize}.");
                }
            }
            result.Add(values);
        }
        return result;
    }

    private void Run(Cursor cursor, int cursorId, int function, uint options, int iterations, bool commit, List<object?[]> rows)
    {
        if (cursor.Handler is null)
        {
            _cursors.Remove(cursorId);
            var failed = new TtcWriter();
            End(failed, 0, 942, "ORA-00942: table or view does not exist", 0, 14);
            Send(failed);
            return;
        }
        var result = cursor.Handler(new FakeExecution
        {
            Sql = cursor.Sql,
            FunctionCode = function,
            Options = options,
            Iterations = iterations,
            Commit = commit,
            Binds = cursor.Binds,
            Rows = rows,
        });
        if (result.WaitForBreak)
        {
            if (_in.NextPacket() && _in.PacketType == 12)
                Reset();
            return;
        }
        _transaction = result.TransactionOpen;
        var w = new TtcWriter();
        cursor.OutputBinds = [.. result.Out.Select(o => o.Index)];
        if (result.Out.Count > 0)
        {
            w.U8(11).U8(0).Int(cursor.Binds.Length).Int(0).Int(0).Int(0).Int(0).Int(0);
            for (int i = 0; i < cursor.Binds.Length; i++)
                w.U8(result.Out.Any(o => o.Index == i) ? 16 : 32);
            w.U8(7);
            foreach (var (_, value, actual) in result.Out)
            {
                switch (value)
                {
                    case FakeQuery query:
                        Nested(w, query);
                        break;
                    case FakeLob lob:
                        w.Int(100).Int(lob.Size).Int(8132).Bytes(Locator(lob));
                        break;
                    default:
                        w.Bytes((byte[]?)value ?? []);
                        break;
                }
                w.Int(actual);
            }
        }
        if (result.ImplicitResults.Count > 0)
        {
            w.U8(27).Int(result.ImplicitResults.Count);
            foreach (var query in result.ImplicitResults)
                Nested(w, query);
        }
        if (result.Padding > 0)
            w.U8(8).Int(0).Int(result.Padding).Raw(new byte[result.Padding]).Int(0).Int(0);
        End(w, cursorId, result.Error, result.ErrorMessage, result.RowCount, result.ErrorPosition);
        Send(w);
    }

    /// <summary>A cursor returned as a value: a length byte, its description and its number.</summary>
    private void Nested(TtcWriter w, FakeQuery query)
    {
        int child = ++_nextCursor;
        _cursors[child] = new Cursor { Query = query };
        w.U8(0);
        Describe(w, query);
        w.Int(child);
    }

    private void Describe(TtcWriter w, FakeQuery query)
    {
        w.Int(100).Int(query.Columns.Count);
        if (query.Columns.Count > 0)
            w.U8(0);
        foreach (var c in query.Columns)
        {
            bool text = c.Type is FakeType.Varchar or FakeType.Char or FakeType.Long or FakeType.Clob;
            int size = c.Type switch { FakeType.Number => 22, FakeType.Date => 7, FakeType.Timestamp => 11, FakeType.BinaryDouble => 8, _ => c.Size };
            w.U8(c.Type).U8(0).U8(c.Precision).U8(c.Scale).Int(size).Int(0).Int(0).Int(0).Int(0).Int(text ? 873 : 0)
                .U8(text ? 1 : 0).Int(size);
            if (Version >= 8)
                w.Int(0);
            w.U8(1).U8(0).Str2(c.Name).Int(0).Int(0).Int(0).Int(0);
            if (Version >= 17)
                w.Int(0).Int(0);
            if (Version >= 20)
                w.Int(0);
            if (Version >= 24)
                w.Int(0).U8(0).U8(0);
        }
        w.Int(0).Int(0).Int(0).Int(0).Int(0).Int(0);
    }

    private void Fetch(int cursorId, int count)
    {
        if (!_cursors.TryGetValue(cursorId, out var cursor) || cursor.Query is null)
            throw new FakeProtocolException($"Fetch from the unknown cursor {cursorId}.");
        RowsAndEnd(new TtcWriter(), cursor, cursorId, count);
    }

    private void RowsAndEnd(TtcWriter w, Cursor cursor, int cursorId, int count)
    {
        var query = cursor.Query!;
        if (query.CachePeriod == 0) // not in benchmarks
            server.FetchSizes.Enqueue(count);
        int start = cursor.Position;
        int available = Math.Min(count, query.RowCount - start);
        bool exhausted = available < count;
        if (query.CachePeriod > 0 && !exhausted && w.Length == 0)
        {
            var key = (start % query.CachePeriod, count, cursorId);
            byte[]? cached;
            lock (query.Cache)
                query.Cache.TryGetValue(key, out cached);
            if (cached is null)
            {
                WriteRows(w, cursor, start, available);
                End(w, cursorId, 0, null, start + available, 0);
                cached = Finish(w);
                lock (query.Cache)
                    query.Cache[key] = cached;
            }
            cursor.Position += available;
            SendRaw(cached);
            return;
        }
        if (query.FailAtRow > 0 && start + available >= query.FailAtRow)
        {
            WriteRows(w, cursor, start, query.FailAtRow - start);
            End(w, cursorId, 1476, "ORA-01476: divisor is equal to zero", query.FailAtRow, 0);
            Send(w);
            return;
        }
        WriteRows(w, cursor, start, available);
        cursor.Position += available;
        End(w, cursorId, exhausted ? EndOfFetch : 0, exhausted ? "ORA-01403: no data found" : null, cursor.Position, 0);
        Send(w);
    }

    private void WriteRows(TtcWriter w, Cursor cursor, int start, int count)
    {
        if (count <= 0)
            return;
        var query = cursor.Query!;
        w.U8(6).U8(0).Int(1).Int(0).Int(count).Int(0).Int(0).Int(0);
        for (int r = 0; r < count; r++)
        {
            var row = query.Row(start + r);
            var last = query.CompressDuplicates && start + r > 0 ? cursor.LastRow : null;
            if (last is not null)
            {
                var bits = new byte[(row.Length + 7) / 8];
                int sent = 0;
                for (int c = 0; c < row.Length; c++)
                {
                    if (Same(row[c], last[c]))
                        continue;
                    bits[c / 8] |= (byte)(1 << (c % 8));
                    sent++;
                }
                w.U8(21).Int(sent).Raw(bits);
            }
            w.U8(7);
            for (int c = 0; c < row.Length; c++)
            {
                if (last is null || !Same(row[c], last[c]))
                    WriteValue(w, query.Columns[c], row[c]);
            }
            cursor.LastRow = row;
        }

        static bool Same(object? a, object? b) =>
            a is byte[] x && b is byte[] y ? x.AsSpan().SequenceEqual(y) : a is null or FakeLob && ReferenceEquals(a, b);
    }

    private void WriteValue(TtcWriter w, FakeColumn column, object? value)
    {
        switch (value)
        {
            case FakeLob lob:
            {
                w.Int(100).Int(lob.Size).Int(8132);
                byte[] data;
                if (lob.Type == FakeType.Clob)
                {
                    w.U8(0).U8(1);
                    data = Encoding.UTF8.GetBytes(lob.TextSlice(0, (int)Math.Min(lob.Size, server.LobPrefetch)));
                }
                else
                {
                    data = lob.Slice(0, (int)Math.Min(lob.Size, server.LobPrefetch)).ToArray();
                }
                w.Bytes(data).Bytes(Locator(lob));
                return;
            }
            case FakeQuery nested:
                Nested(w, nested);
                return;
            case null when column.Type is FakeType.Object:
                w.Int(0).Int(0).Int(0).Int(0).Int(0).Int(0);
                return;
            case byte[] bytes when column.Type is FakeType.Object:
                w.Bytes2(new byte[16]).Int(0).Int(0).Int(1).Int(bytes.Length).Int(1).Bytes(bytes);
                return;
            case null:
                w.U8(0);
                break;
            case byte[] bytes:
                w.Bytes(bytes);
                break;
            default:
                throw new InvalidOperationException($"Unsupported fake value {value.GetType()}.");
        }
        if (column.Type is FakeType.Long or FakeType.LongRaw)
            w.Int(0).Int(0);
    }

    // ------------------------------------------------------------------
    // LOBs
    // ------------------------------------------------------------------

    private byte[] Locator(FakeLob lob)
    {
        var locator = new byte[40];
        BinaryPrimitives.WriteInt32BigEndian(locator.AsSpan(20), server.Register(lob));
        if (lob.Abstract)
        {
            locator[4] |= 0x40;
            Interlocked.Increment(ref lob.References);
        }
        else if (lob.Temporary)
        {
            locator[7] |= 1;
        }
        return locator;
    }

    private static int LobId(byte[] locator) => BinaryPrimitives.ReadInt32BigEndian(locator.AsSpan(20));

    private void FreeTempLobs()
    {
        _in.U8();
        int size = (int)_in.Int();
        _in.U8();
        for (int i = 0; i < 3; i++)
            _in.Int();
        _in.U8();
        _in.U8();
        _in.U8();
        _in.Int();
        _in.U8();
        _in.Int();
        _in.Int();
        _in.Int();
        _in.U8();
        for (int i = 0; i < 3; i++)
        {
            _in.U8();
            _in.Int();
        }
        for (; size > 0; size -= 40)
        {
            int id = LobId(_in.Raw(40));
            if (!server.Lobs.TryGetValue(id, out var lob) || !(lob.Temporary || lob.Abstract))
                server.Errors.Enqueue($"The client freed LOB {id}, which is not a temporary LOB (any more).");
            else if (!lob.Abstract || Interlocked.Decrement(ref lob.References) == 0)
                server.Lobs.TryRemove(id, out _);
        }
    }

    private void Lob()
    {
        _in.U8();
        int locatorLength = (int)_in.Int();
        _in.U8();
        _in.Int();
        _in.Int();
        _in.Int();
        _in.U8();
        _in.U8();
        _in.U8();
        int operation = (int)_in.Int();
        _in.U8();
        _in.U8();
        long offset = _in.Int();
        long destOffset = _in.Int();
        bool hasAmount = _in.U8() != 0;
        for (int i = 0; i < 3; i++)
            _in.BE16();
        var locator = _in.Raw(locatorLength);
        if (operation == 0x110)
            _in.Int(); // character set
        byte[] data = [];
        if (operation == 0x40)
        {
            _in.Expect(14, "LOB data message");
            data = _in.Bytes() ?? [];
        }
        long amount = hasAmount ? _in.Int() : 0;

        var w = new TtcWriter();
        switch (operation)
        {
            case 0x110:
            {
                server.Log.Enqueue("lob create");
                w.U8(8).Raw(Locator(server.LastCreatedLob = new FakeLob { Type = (byte)destOffset, Temporary = true })).Int(873).U8(0);
                break;
            }
            case 0x40:
            {
                server.Log.Enqueue("lob write");
                var lob = server.Lobs[LobId(locator)];
                if (offset != lob.Size + 1)
                    server.Errors.Enqueue($"LOB write at offset {offset}, expected {lob.Size + 1}.");
                if (lob.Type == FakeType.Clob)
                    lob.Append(Encoding.UTF8.GetString(data));
                else
                    lob.Append(data);
                w.U8(8).Raw(locator);
                break;
            }
            case 0x2:
            {
                server.Log.Enqueue("lob read");
                if (server.HangLobReads)
                {
                    if (_in.NextPacket() && _in.PacketType == 12)
                        Reset();
                    return;
                }
                var lob = server.Lobs[LobId(locator)];
                int from = (int)offset - 1;
                int count = (int)Math.Min(amount, lob.Size - from);
                var bytes = lob.Type == FakeType.Clob ? Encoding.UTF8.GetBytes(lob.TextSlice(from, count)) : lob.Slice(from, count).ToArray();
                w.U8(14).Bytes(bytes).U8(8).Raw(locator).Int(count);
                break;
            }
            case 0x1:
                server.Log.Enqueue("lob length");
                w.U8(8).Raw(locator).Int(server.Lobs[LobId(locator)].Size);
                break;
            default:
                throw new FakeProtocolException($"Unknown LOB operation {operation:x}.");
        }
        End(w, 0, 0, null, 0, 0);
        Send(w);
    }
}
