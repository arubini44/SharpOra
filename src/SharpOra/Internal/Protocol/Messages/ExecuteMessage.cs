// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/messages/base.pyx (MessageWithData)
//   src/oracledb/impl/thin/messages/execute.pyx, fetch.pyx
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Globalization;
using System.Numerics;
using System.Text;
using SharpOra.Internal.Protocol.Codecs;

namespace SharpOra.Internal.Protocol.Messages;

/// <summary>Base for messages that carry bind or row data (execute and fetch).</summary>
internal abstract class MessageWithData : Message
{
    private byte[]? _bitVector;
    private bool _hasBitVector;
    private bool _hasBitVectorAtSavePoint;
    private int _usedAtSavePoint;
    private int _rowIndexAtSavePoint;
    private bool _retryAtSavePoint;

    protected MessageWithData(OracleSession session, CursorState cursor)
        : base(session)
    {
        Cursor = cursor;
    }

    public CursorState Cursor { get; }
    public int NumExecs { get; set; } = 1;
    public bool InFetch { get; protected set; }
    public List<BindVar>? OutVars { get; set; }
    public int RowIndex { get; private set; }

    /// <summary>The fetch request size for this message (rows).</summary>
    public int FetchArraySize { get; protected set; }

    /// <summary>Prepares row storage before a response containing rows is processed.</summary>
    protected void PreprocessQuery()
    {
        InFetch = true;
        Cursor.MoreRowsToFetch = true;
        RowIndex = 0;
        if (Cursor.Statement.FetchVars is not null)
            Cursor.StartBatch();
    }

    public override void Process(ReadBuffer buf)
    {
        EndOfResponse = false;
        FlushOutBinds = false;
        while (!EndOfResponse)
        {
            buf.SavePoint();
            _retryAtSavePoint = Retry;
            byte messageType;
            if (InFetch)
            {
                _usedAtSavePoint = Cursor.Rows.Used;
                _rowIndexAtSavePoint = RowIndex;
                _hasBitVectorAtSavePoint = _hasBitVector;
                messageType = buf.ReadUInt8();
                if (messageType == MessageType.RowData)
                {
                    ProcessFetchedRow(buf);
                    continue;
                }
            }
            else
            {
                messageType = buf.ReadUInt8();
            }
            ProcessMessage(buf, messageType);
        }
    }

    public override void OnOutOfPackets()
    {
        // the partially processed message is parsed again from the save point
        if (InFetch)
        {
            Cursor.Rows.Used = _usedAtSavePoint;
            RowIndex = _rowIndexAtSavePoint;
            _hasBitVector = _hasBitVectorAtSavePoint;
        }
        Retry = _retryAtSavePoint; // ProcessErrorInfo toggles it: keep the restart idempotent
    }

    protected override void ProcessMessage(ReadBuffer buf, byte messageType)
    {
        switch (messageType)
        {
            case MessageType.RowHeader:
                ProcessRowHeader(buf);
                break;
            case MessageType.RowData:
                ProcessRowData(buf);
                break;
            case MessageType.FlushOutBinds:
                FlushOutBinds = true;
                EndOfResponse = true;
                break;
            case MessageType.DescribeInfo:
                buf.SkipBytes();
                ProcessDescribeInfo(buf, Cursor);
                break;
            case MessageType.Error:
                ProcessErrorInfo(buf);
                break;
            case MessageType.BitVector:
                ProcessBitVector(buf);
                break;
            case MessageType.IoVector:
                ProcessIoVector(buf);
                break;
            case MessageType.ImplicitResultset:
                ProcessImplicitResult(buf);
                break;
            default:
                base.ProcessMessage(buf, messageType);
                break;
        }
    }

    // ------------------------------------------------------------------
    // describe
    // ------------------------------------------------------------------

    private static ColumnMetadata ProcessMetadata(ReadBuffer buf)
    {
        var m = new ColumnMetadata();
        m.OraType = buf.ReadUInt8();
        buf.SkipUB1();                      // flags
        m.Precision = buf.ReadSB1();
        m.Scale = buf.ReadSB1();
        m.BufferSize = buf.ReadUB4();
        buf.SkipUB4();                      // max number of array elements
        buf.SkipUB8();                      // cont flags
        buf.SkipBytesWithLength();          // OID
        buf.SkipUB2();                      // version
        buf.SkipUB2();                      // character set id
        m.CsForm = buf.ReadUInt8();         // character set form
        m.MaxSize = buf.ReadUB4();
        if (m.OraType == OraType.Raw)
            m.MaxSize = m.BufferSize;
        if (buf.Caps.TtcFieldVersion >= CCap.FieldVersion12_2)
            buf.SkipUB4();                  // oaccolid
        m.Nullable = buf.ReadUInt8() != 0;
        buf.SkipUB1();                      // v7 length of name
        m.Name = buf.ReadStrWithLength() ?? "";
        m.SchemaName = buf.ReadStrWithLength();
        m.TypeName = buf.ReadStrWithLength();
        buf.SkipUB2();                      // column position
        uint udsFlags = buf.ReadUB4();
        m.IsJson = (udsFlags & TnsConst.UdsFlagsIsJson) != 0;
        if (buf.Caps.TtcFieldVersion >= CCap.FieldVersion23_1)
        {
            buf.ReadStrWithLength();        // domain schema
            buf.ReadStrWithLength();        // domain name
        }
        if (buf.Caps.TtcFieldVersion >= CCap.FieldVersion23_1Ext3)
        {
            uint numAnnotations = buf.ReadUB4();
            if (numAnnotations > 0)
            {
                buf.SkipUB1();
                numAnnotations = buf.ReadUB4();
                buf.SkipUB1();
                for (int i = 0; i < numAnnotations; i++)
                {
                    buf.ReadStrWithLength(); // key
                    buf.ReadStrWithLength(); // value
                    buf.SkipUB4();           // flags
                }
                buf.SkipUB4();              // flags
            }
        }
        if (buf.Caps.TtcFieldVersion >= CCap.FieldVersion23_4)
        {
            buf.SkipUB4();                  // vector dimensions
            buf.SkipUB1();                  // vector format
            buf.SkipUB1();                  // vector flags
        }
        // some metadata carries a character set form for types that do not
        // need one (python-oracledb falls back to csfrm 0); string types
        // without one are implicit (LONG metadata often omits it)
        if (m.OraType is OraType.Varchar or OraType.Char or OraType.Long or OraType.Clob)
        {
            if (m.CsForm == CsForm.None)
                m.CsForm = CsForm.Implicit;
        }
        else
        {
            m.CsForm = CsForm.None;
        }
        return m;
    }

    protected void ProcessDescribeInfo(ReadBuffer buf, CursorState cursor)
    {
        var stmt = cursor.Statement;
        buf.SkipUB4();                      // max row size
        uint numColumns = buf.ReadUB4();
        var previous = stmt.FetchVars;
        var vars = new FetchVar[numColumns];
        var metadata = new ColumnMetadata[numColumns];
        if (numColumns > 0)
            buf.SkipUB1();
        for (int i = 0; i < numColumns; i++)
        {
            var described = ProcessMetadata(buf);
            metadata[i] = described;
            var fetch = described.Clone();
            if (previous is not null && i < previous.Length)
                AdjustMetadata(previous[i], fetch);
            if (fetch.OraType is OraType.Blob or OraType.Clob or OraType.Json or OraType.Vector)
            {
                stmt.RequiresDefine = true;
                stmt.NoPrefetch = true;
            }
            ColumnMetadata define;
            if (fetch.OraType is OraType.Clob or OraType.Blob)
            {
                // LOBs are defined as LOB locators with inline prefetch: the
                // first LobPrefetchSize characters/bytes come with the row, the
                // rest (if any) is read with LOB read requests on access. Unlike
                // a LONG define (python-oracledb fetch_lobs=False) this keeps
                // empty LOBs distinct from NULL. Large prefetch sizes make the
                // server slow (a 1 GB prefetch took ~60 ms per row on 12.1).
                define = fetch.Clone();
                define.ContFlag = TnsConst.LobPrefetchFlag;
                define.BufferSize = LobPrefetchSize;
                define.LobPrefetchLength = LobPrefetchSize;
            }
            else
            {
                // LOBs are defined as LONG / LONG RAW so that the server sends the
                // whole value inline (python-oracledb's fetch_lobs=False)
                if (fetch.OraType == OraType.Clob)
                    fetch.OraType = OraType.Long;
                else if (fetch.OraType == OraType.Blob)
                    fetch.OraType = OraType.LongRaw;
                define = fetch.Clone();
                OraTypeInfo.FinalizeSizes(define);
            }
            vars[i] = new FetchVar(described, fetch, define);
        }
        buf.SkipBytesWithLength();          // current date
        buf.SkipUB4();                      // dcbflag
        buf.SkipUB4();                      // dcbmdbz
        buf.SkipUB4();                      // dcbmnpr
        buf.SkipUB4();                      // dcbmxpr
        buf.SkipBytesWithLength();          // dcbqcky
        stmt.FetchVars = vars;
        stmt.FetchMetadata = metadata;
        if (ReferenceEquals(cursor, Cursor))
        {
            // not a buffer swap: this may run again after an async restart
            InFetch = true;
            Cursor.MoreRowsToFetch = true;
            Cursor.ResetBatch();
            RowIndex = 0;
        }
    }

    /// <summary>Characters (CLOB/NCLOB) or bytes (BLOB) of each LOB value returned with the row.</summary>
    internal const uint LobPrefetchSize = 65536;

    /// <summary>
    /// Refuses a query with columns that need a define the driver cannot make.
    /// To be called between the describe and the define, when no response is
    /// being read, so that the session stays usable.
    /// </summary>
    public static void CheckFetchTypes(Statement stmt)
    {
        foreach (var v in stmt.FetchVars ?? [])
        {
            if (v.Fetch.OraType is OraType.Json or OraType.Vector)
                throw new SharpOraException($"Column '{v.Described.Name}': fetching values of type {v.Described.DataTypeName} is not supported. Convert it in the query, for example with JSON_SERIALIZE or FROM_VECTOR.", SharpOraException.ErrorNotSupported);
        }
    }

    /// <summary>
    /// When a re-executed query now returns CLOB/BLOB where it previously
    /// returned CHAR/VARCHAR/RAW, the server sends LONG / LONG RAW data.
    /// </summary>
    private static void AdjustMetadata(FetchVar previous, ColumnMetadata metadata)
    {
        byte prev = previous.Fetch.OraType;
        if (metadata.OraType == OraType.Clob && prev is OraType.Char or OraType.Long or OraType.Varchar)
        {
            metadata.OraType = OraType.Long;
            metadata.CsForm = previous.Fetch.CsForm;
        }
        else if (metadata.OraType == OraType.Blob && prev is OraType.Raw or OraType.LongRaw)
        {
            metadata.OraType = OraType.LongRaw;
        }
    }

    // ------------------------------------------------------------------
    // rows
    // ------------------------------------------------------------------

    private void ProcessRowHeader(ReadBuffer buf)
    {
        buf.SkipUB1();                      // flags
        buf.SkipUB2();                      // num requests
        buf.SkipUB4();                      // iteration number
        buf.SkipUB4();                      // num iters
        buf.SkipUB2();                      // buffer length
        uint numBytes = buf.ReadUB4();
        if (numBytes > 0)
        {
            buf.SkipUB1();                  // repeated length
            GetBitVector(buf, (int)numBytes);
        }
        buf.SkipBytesWithLength();          // rxhrid
    }

    private void ProcessBitVector(ReadBuffer buf)
    {
        buf.SkipUB2();                      // number of columns sent
        int numColumns = Cursor.NumColumns;
        int numBytes = numColumns / 8 + (numColumns % 8 > 0 ? 1 : 0);
        GetBitVector(buf, numBytes);
    }

    private void GetBitVector(ReadBuffer buf, int numBytes)
    {
        if (_bitVector is null || _bitVector.Length < numBytes)
            _bitVector = new byte[numBytes];
        buf.ReadRawInto(_bitVector.AsSpan(0, numBytes));
        _hasBitVector = true;
    }

    private bool IsDuplicateData(int column)
    {
        if (!_hasBitVector)
            return false;
        return (_bitVector![column / 8] & (1 << (column % 8))) == 0;
    }

    private void ProcessFetchedRow(ReadBuffer buf)
    {
        var vars = Cursor.Statement.FetchVars!;
        var rows = Cursor.Rows;
        rows.BeginRow(RowIndex);
        for (int i = 0; i < vars.Length; i++)
        {
            if (!IsDuplicateData(i))
                ProcessFetchColumn(buf, vars[i].Fetch, rows, i);
            else if (RowIndex == 0)
                rows.RepeatPrevious(i);
            else
                rows.Repeat(i, RowIndex - 1);
        }
        Cursor.LastRowIndex = RowIndex;
        RowIndex++;
        Cursor.BufferRowCount = RowIndex;
        _hasBitVector = false;
    }

    private void ProcessRowData(ReadBuffer buf)
    {
        if (InFetch)
        {
            ProcessFetchedRow(buf);
        }
        else if (OutVars is not null)
        {
            foreach (var v in OutVars)
            {
                if (Cursor.Statement.IsReturning)
                {
                    uint numRows = buf.ReadUB4();
                    var values = new List<object?>((int)numRows);
                    for (int j = 0; j < numRows; j++)
                        values.Add(ProcessOutColumn(buf, v));
                    v.OutValue = values;
                }
                else
                {
                    v.OutValue = ProcessOutColumn(buf, v);
                }
                v.HasOutValue = true;
            }
            RowIndex++;
        }
    }

    private void ProcessFetchColumn(ReadBuffer buf, ColumnMetadata m, RowBuffer rows, int col)
    {
        byte oraType = m.OraType;
        if (m.BufferSize == 0 && oraType is not (OraType.Long or OraType.LongRaw or OraType.Urowid))
        {
            rows.SetNull(col);              // column is null by describe
            return;
        }
        switch (oraType)
        {
            case OraType.Rowid:
            {
                byte numBytes = buf.ReadUInt8();
                if (numBytes == 0 || numBytes == TnsConst.NullLengthIndicator)
                    rows.SetNull(col);
                else
                    rows.SetObject(col, RowidCodec.Encode(buf.ReadRowid()));
                return;
            }
            case OraType.Urowid:
                rows.SetObject(col, ReadUrowid(buf));
                return;
            case OraType.Cursor:
            {
                buf.SkipUB1();              // length (fixed value)
                var child = CreateCursorFromDescribe(buf);
                child.Statement.CursorId = buf.ReadUB2();
                child.Statement.IsNested = true;
                rows.SetObject(col, child);
                return;
            }
            case OraType.Clob:
            case OraType.Blob:
                rows.SetObject(col, ReadPrefetchedLob(buf, m));
                return;
            case OraType.Bfile:
                rows.SetObject(col, ReadLobWithLength(buf, m));
                return;
            case OraType.Object:
                // object types and XMLTYPE: the other columns are still usable
                rows.SetObject(col, SkipObject(buf) ? new UnsupportedValue(m) : null);
                return;
            case OraType.Json:
            case OraType.Vector:
                // never defined, so the server does not send them (CheckFetchTypes)
                throw new SharpOraException($"Unexpected value of type {OraTypeInfo.Name(oraType, m.CsForm)} received.", SharpOraException.ErrorProtocol);
        }
        if (buf.ReadBytesSpan(out var data))
            rows.SetBytes(col, data);
        else
            rows.SetNull(col);
        if (oraType is OraType.Long or OraType.LongRaw)
        {
            buf.SkipSB4();                  // null indicator
            buf.SkipUB4();                  // return code
        }
    }

    /// <summary>Skips an object value (packet.pyx read_dbobject); returns false when it is NULL.</summary>
    private static bool SkipObject(ReadBuffer buf)
    {
        buf.SkipBytesWithLength();          // type OID
        buf.SkipBytesWithLength();          // OID
        buf.SkipBytesWithLength();          // snapshot
        buf.SkipUB2();                      // version
        uint numBytes = buf.ReadUB4();      // length of data
        buf.SkipUB2();                      // flags
        if (numBytes == 0)
            return false;
        buf.SkipBytes();
        return true;
    }

    private static string? ReadUrowid(ReadBuffer buf)
    {
        // the first value is a length that can be ignored
        if (!buf.ReadBytesSpan(out _))
            return null;
        if (!buf.ReadBytesSpan(out var data))
            return null;
        return RowidCodec.DecodeUrowid(data);
    }

    private static LobLocator? ReadLobWithLength(ReadBuffer buf, ColumnMetadata m)
    {
        uint numBytes = buf.ReadUB4();
        if (numBytes == 0)
            return null;
        ulong size = 0;
        uint chunkSize = 0;
        if (m.OraType != OraType.Bfile)
        {
            size = buf.ReadUB8();
            chunkSize = buf.ReadUB4();
        }
        var locator = buf.ReadBytes() ?? [];
        return new LobLocator(m.OraType, m.CsForm, locator, size, chunkSize);
    }

    private static object? ReadPrefetchedLob(ReadBuffer buf, ColumnMetadata m)
    {
        uint numBytes = buf.ReadUB4();
        if (numBytes == 0)
            return null;
        // layout (as in go-ora's LOB prefetch): size, chunk size, for CLOBs an
        // optional character set id and the form, the prefetched data, the locator
        ulong size = buf.ReadUB8();
        uint chunkSize = buf.ReadUB4();
        byte csForm = m.CsForm;
        ushort charsetId = 0;
        if (m.OraType == OraType.Clob)
        {
            byte flag = buf.ReadUInt8();
            if (flag == 1)
                charsetId = buf.ReadUB2();
            csForm = buf.ReadUInt8();
        }
        var data = buf.ReadBytes() ?? [];
        var locator = buf.ReadBytes() ?? [];
        return new PrefetchedLob(new LobLocator(m.OraType, csForm, locator, size, chunkSize), data, charsetId);
    }

    private CursorState CreateCursorFromDescribe(ReadBuffer buf)
    {
        var child = new CursorState(Session, new Statement { IsQuery = true }, Cursor.RequestedFetchSize) { BoundLobs = Cursor.BoundLobs };
        ProcessDescribeInfo(buf, child);
        child.MoreRowsToFetch = true;
        return child;
    }

    private object? ProcessOutColumn(ReadBuffer buf, BindVar v)
    {
        var m = v.Metadata;
        object? value;
        switch (m.OraType)
        {
            case OraType.Rowid:
            case OraType.Urowid:
                value = buf.ReadStr(CsForm.Implicit);
                break;
            case OraType.Cursor:
            {
                buf.SkipUB1();
                var child = CreateCursorFromDescribe(buf);
                child.Statement.CursorId = buf.ReadUB2();
                value = child;
                break;
            }
            case OraType.Clob:
            case OraType.Blob:
            case OraType.Bfile:
                value = ReadLobWithLength(buf, m);
                break;
            case OraType.Object:
            case OraType.Json:
            case OraType.Vector:
                throw new SharpOraException($"Binding variables of type {OraTypeInfo.Name(m.OraType, m.CsForm)} is not supported.", SharpOraException.ErrorNotSupported);
            default:
                value = buf.ReadBytesSpan(out var data) ? data.ToArray() : null;
                break;
        }
        int actualNumBytes = buf.ReadSB4();
        if (actualNumBytes < 0 && m.OraType == OraType.Boolean)
            value = null;
        else if (actualNumBytes != 0 && value is not null)
            ValueError ??= new SharpOraException($"The value of an output parameter was truncated: {actualNumBytes} bytes or characters are needed. Increase the parameter Size.", 1406);
        return value;
    }

    // ------------------------------------------------------------------
    // other response items
    // ------------------------------------------------------------------

    private void ProcessIoVector(ReadBuffer buf)
    {
        buf.SkipUB1();                      // flag
        ushort temp16 = buf.ReadUB2();      // num requests
        uint temp32 = buf.ReadUB4();        // num iters
        int numBinds = (int)(temp32 * 256 + temp16);
        buf.SkipUB4();                      // num iters this time
        buf.SkipUB2();                      // uac buffer length
        ushort numBytes = buf.ReadUB2();    // bit vector for fast fetch
        if (numBytes > 0)
            buf.SkipRaw(numBytes);
        numBytes = buf.ReadUB2();           // rowid
        if (numBytes > 0)
            buf.SkipRaw(numBytes);
        OutVars = [];
        var binds = Cursor.Statement.Binds;
        for (int i = 0; i < numBinds; i++)
        {
            var info = binds[i];
            info.BindDir = buf.ReadUInt8();
            if (info.BindDir == TnsConst.BindDirInput)
                continue;
            if (info.BindDir == TnsConst.BindDirInputOutput)
                Cursor.Statement.HasInOutBinds = true;
            if (info.Var is not null)
            {
                info.Var.IsServerOut = true;
                OutVars.Add(info.Var);
            }
        }
    }

    private void ProcessImplicitResult(ReadBuffer buf)
    {
        Cursor.ImplicitResults = [];
        uint numResults = buf.ReadUB4();
        for (int i = 0; i < numResults; i++)
        {
            byte numBytes = buf.ReadUInt8();
            buf.SkipRaw(numBytes);
            var child = CreateCursorFromDescribe(buf);
            child.Statement.CursorId = buf.ReadUB2();
            Cursor.ImplicitResults.Add(child);
        }
    }

    protected override void ProcessReturnParameters(ReadBuffer buf)
    {
        ushort numParams = buf.ReadUB2();   // al8o4l (ignored)
        for (int i = 0; i < numParams; i++)
            buf.SkipUB4();
        ushort numBytes = buf.ReadUB2();    // al8txl (ignored)
        if (numBytes > 0)
            buf.SkipRaw(numBytes);
        numParams = buf.ReadUB2();          // num key/value pairs
        ProcessKeywordValuePairs(buf, numParams);
        numBytes = buf.ReadUB2();           // registration info
        if (numBytes > 0)
            buf.SkipRaw(numBytes);
    }

    protected override void ProcessErrorInfo(ReadBuffer buf)
    {
        base.ProcessErrorInfo(buf);
        var stmt = Cursor.Statement;
        if (Error.CursorId != 0)
            stmt.CursorId = Error.CursorId;
        if (!stmt.IsPlsql && !InFetch)
            Cursor.RowCount = Error.RowCount;
        else if (InFetch && RowIndex > 0)
            stmt.RequiresDefine = false;
        Cursor.LastRowid = Error.Rowid;
        Cursor.BatchErrors = Error.BatchErrors;
        if (Error.Number == TnsConst.ErrNoDataFound && InFetch)
        {
            Error.Number = 0;
            Cursor.MoreRowsToFetch = false;
            Cursor.LastRowIndex = 0;
            stmt.RequiresDefine = false;
            ErrorOccurred = false;
        }
        else if (Error.Number == TnsConst.ErrArrayDmlErrors)
        {
            Error.Number = 0;
            ErrorOccurred = false;
        }
        else if (Retry)
        {
            Retry = false;
        }
        else if (stmt.IsQuery && Error.Number is TnsConst.ErrVarNotInSelectList or TnsConst.ErrInconsistentDataTypes)
        {
            // the query changed under a cached cursor: parse it again
            Retry = true;
            StatementCache.ClearCursor(stmt, Session);
        }
        else if (Error.Number != 0 && Error.CursorId != 0)
        {
            bool integrityError = Error.Number is 1 or 1400 or 1407 or 2290 or 2291 or 2292;
            if (!integrityError || (stmt.IsQuery && stmt.FetchVars is null))
                StatementCache.ClearCursor(stmt, Session);
        }
    }

    // ------------------------------------------------------------------
    // writing binds
    // ------------------------------------------------------------------

    protected static void WriteColumnMetadata(WriteBuffer buf, ColumnMetadata m)
    {
        byte oraType = m.OraType;
        uint bufferSize = m.BufferSize;
        if (oraType is OraType.Rowid or OraType.Urowid)
        {
            oraType = OraType.Varchar;
            bufferSize = TnsConst.MaxUrowidLength;
        }
        uint contFlag = oraType is OraType.Blob or OraType.Clob ? TnsConst.LobPrefetchFlag : 0;
        contFlag |= m.ContFlag;
        buf.WriteUInt8(oraType);
        buf.WriteUInt8(TnsConst.BindUseIndicators);
        // precision and scale are always written as zero as the server
        // expects that and complains if any other value is sent
        buf.WriteUInt8(0);
        buf.WriteUInt8(0);
        buf.WriteUB4(bufferSize);
        buf.WriteUB4(0);                    // max num elements
        buf.WriteUB8(contFlag);
        buf.WriteUB4(0);                    // OID
        buf.WriteUB2(0);                    // version
        byte csForm = oraType is OraType.Varchar or OraType.Char or OraType.Long or OraType.Clob ? m.CsForm : CsForm.None;
        buf.WriteUB2(csForm != 0 ? TnsConst.CharsetAl32Utf8 : (ushort)0);
        buf.WriteUInt8(csForm);
        buf.WriteUB4(m.LobPrefetchLength);  // max chars (LOB prefetch)
        if (buf.Caps.TtcFieldVersion >= CCap.FieldVersion12_2)
            buf.WriteUB4(0);                // oaccolid
    }

    /// <summary>Writes the values of all iterations; output-only binds have none when a cursor is re-executed.</summary>
    protected void WriteBindRows(WriteBuffer buf, List<BindInfo> binds, bool skipOutputBinds)
    {
        bool hasData = false, hasLong = false;
        foreach (var b in binds)
        {
            if (HasData(b, skipOutputBinds))
            {
                hasData = true;
                hasLong |= b.IsLong;
            }
        }
        if (!hasData)
            return;
        // in SQL the non-LONG values come first, then the LONG ones
        bool longLast = hasLong && !Cursor.Statement.IsPlsql;
        for (int i = 0; i < NumExecs; i++)
        {
            buf.WriteUInt8(MessageType.RowData);
            foreach (var b in binds)
            {
                if (HasData(b, skipOutputBinds) && !(longLast && b.IsLong))
                    WriteBindValue(buf, b.Var!, i);
            }
            if (!longLast)
                continue;
            foreach (var b in binds)
            {
                if (b.IsLong && HasData(b, skipOutputBinds))
                    WriteBindValue(buf, b.Var!, i);
            }
        }
    }

    private static bool HasData(BindInfo b, bool skipOutputBinds) =>
        !b.IsReturnBind && !(skipOutputBinds && b.BindDir == TnsConst.BindDirOutput);

    private static void WriteBindValue(WriteBuffer buf, BindVar v, int iteration)
    {
        var m = v.Metadata;
        object? value = !v.IsInput ? null : v.Values is { } values ? values[iteration] : v.Value;
        if (value is null)
        {
            if (m.OraType == OraType.Boolean)
            {
                buf.WriteUInt8(TnsConst.EscapeChar);
                buf.WriteUInt8(1);
            }
            else if (m.OraType == OraType.Cursor)
            {
                buf.WriteUInt8(1);
                buf.WriteUInt8(0);
            }
            else
            {
                buf.WriteUInt8(0);
            }
            return;
        }
        Span<byte> tmp = stackalloc byte[24];
        switch (m.OraType)
        {
            case OraType.Varchar:
            case OraType.Char:
            case OraType.Long:
            case OraType.Rowid:
            case OraType.Urowid:
                buf.WriteStringWithLength((string)value, m.CsForm == CsForm.NChar ? Encoding.BigEndianUnicode : Encoding.UTF8);
                break;
            case OraType.Raw:
            case OraType.LongRaw:
                buf.WriteBytesWithLength((byte[])value);
                break;
            case OraType.Number:
            case OraType.BinaryInteger:
                buf.WriteBytesWithLength(tmp[..EncodeNumber(value, tmp)]);
                break;
            case OraType.Date:
                OracleDateCodec.EncodeDate((DateTime)value, tmp);
                buf.WriteBytesWithLength(tmp[..7]);
                break;
            case OraType.Timestamp:
            case OraType.TimestampLtz:
            {
                int n = value is DateTimeOffset dto
                    ? OracleDateCodec.EncodeTimestamp(dto.DateTime, tmp)
                    : OracleDateCodec.EncodeTimestamp((DateTime)value, tmp);
                buf.WriteBytesWithLength(tmp[..n]);
                break;
            }
            case OraType.TimestampTz:
            {
                var dto = value is DateTimeOffset d ? d : new DateTimeOffset(DateTime.SpecifyKind((DateTime)value, DateTimeKind.Unspecified), TimeSpan.Zero);
                int n = OracleDateCodec.EncodeTimestampTz(dto, tmp);
                buf.WriteBytesWithLength(tmp[..n]);
                break;
            }
            case OraType.BinaryDouble:
                OracleDateCodec.EncodeBinaryDouble(Convert.ToDouble(value, CultureInfo.InvariantCulture), tmp);
                buf.WriteBytesWithLength(tmp[..8]);
                break;
            case OraType.BinaryFloat:
                OracleDateCodec.EncodeBinaryFloat(Convert.ToSingle(value, CultureInfo.InvariantCulture), tmp);
                buf.WriteBytesWithLength(tmp[..4]);
                break;
            case OraType.IntervalDs:
                OracleDateCodec.EncodeIntervalDS((TimeSpan)value, tmp);
                buf.WriteBytesWithLength(tmp[..11]);
                break;
            case OraType.Boolean:
                if ((bool)value)
                {
                    tmp[0] = 1;
                    tmp[1] = 1;
                    buf.WriteBytesWithLength(tmp[..2]);
                }
                else
                {
                    tmp[0] = 0;
                    buf.WriteBytesWithLength(tmp[..1]);
                }
                break;
            case OraType.Clob:
            case OraType.Blob:
                buf.WriteBytesWithTwoLengths(((LobLocator)value).Locator);
                break;
            case OraType.Cursor:
                buf.WriteUInt8(1);
                buf.WriteUInt8(0);
                break;
            default:
                throw new SharpOraException($"Binding values of type {OraTypeInfo.Name(m.OraType, m.CsForm)} is not supported.", SharpOraException.ErrorNotSupported);
        }
    }

    private static int EncodeNumber(object value, Span<byte> buffer) => value switch
    {
        decimal d => OracleNumberCodec.Encode(d, buffer),
        long l => OracleNumberCodec.Encode(l, buffer),
        int i => OracleNumberCodec.Encode(i, buffer),
        short s => OracleNumberCodec.Encode(s, buffer),
        sbyte sb => OracleNumberCodec.Encode(sb, buffer),
        byte b => OracleNumberCodec.Encode(b, buffer),
        ushort us => OracleNumberCodec.Encode(us, buffer),
        uint ui => OracleNumberCodec.Encode(ui, buffer),
        ulong ul => OracleNumberCodec.Encode(ul, buffer),
        double dbl => OracleNumberCodec.Encode(dbl, buffer),
        float f => EncodeSingle(f, buffer),
        BigInteger bi => OracleNumberCodec.Encode(bi, buffer),
        bool flag => OracleNumberCodec.Encode(flag ? 1L : 0L, buffer),
        string text => OracleNumberCodec.Encode(text.AsSpan().Trim(), buffer),
        _ => throw new InvalidCastException($"A value of type {value.GetType()} cannot be bound as a NUMBER."),
    };

    private static int EncodeSingle(float value, Span<byte> buffer)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
            throw new ArgumentException("NaN and infinity cannot be stored in an Oracle NUMBER; use BINARY_FLOAT.");
        Span<char> text = stackalloc char[32];
        value.TryFormat(text, out int n, "R", CultureInfo.InvariantCulture);
        return OracleNumberCodec.Encode(text[..n], buffer);
    }
}

/// <summary>Executes a statement (parse, bind, execute, define, prefetch).</summary>
internal sealed class ExecuteMessage : MessageWithData
{
    public ExecuteMessage(OracleSession session, CursorState cursor)
        : base(session, cursor)
    {
    }

    public bool ParseOnly { get; set; }
    public bool AutoCommit { get; set; }

    /// <summary>Prepares out-bind and fetch bookkeeping before the request is sent.</summary>
    public void Preprocess()
    {
        var stmt = Cursor.Statement;
        if (stmt.IsReturning && !ParseOnly)
        {
            OutVars = [];
            foreach (var b in stmt.Binds)
            {
                if (b.IsReturnBind)
                    OutVars.Add(b.Var!);
            }
        }
        else if (stmt.IsQuery)
        {
            PreprocessQuery();
        }
    }

    protected override void WriteMessage(WriteBuffer buf)
    {
        var stmt = Cursor.Statement;
        if (stmt.CursorId == 0 || !stmt.Executed || stmt.NoPrefetch || stmt.BindsChanged
            || ParseOnly || stmt.RequiresDefine || stmt.IsDdl)
        {
            FunctionCode = TtcFunction.Execute;
            WriteExecuteMessage(buf);
        }
        else if (stmt.IsQuery)
        {
            FunctionCode = TtcFunction.ReExecuteAndFetch;
            WriteReExecuteMessage(buf);
        }
        else
        {
            FunctionCode = TtcFunction.ReExecute;
            WriteReExecuteMessage(buf);
        }
        stmt.BindsChanged = false;
    }

    private void WriteExecuteMessage(WriteBuffer buf)
    {
        var stmt = Cursor.Statement;
        uint options = 0, execFlags = 0, numParams = 0, numIters = 1;
        var binds = stmt.Binds;

        if (!stmt.RequiresDefine && !ParseOnly && binds.Count > 0)
            numParams = (uint)binds.Count;
        if (stmt.RequiresDefine)
        {
            options |= ExecOption.Define;
        }
        else if (!ParseOnly && stmt.Sql.Length > 0)
        {
            // a REF CURSOR (no SQL text) is already executed: only fetch
            execFlags |= ExecOption.FlagsImplicitResultset;
            options |= ExecOption.Execute;
        }
        if (stmt.CursorId == 0 || stmt.IsDdl)
            options |= ExecOption.Parse;
        if (stmt.IsQuery)
        {
            if (ParseOnly)
            {
                options |= ExecOption.Describe;
            }
            else
            {
                numIters = (uint)Cursor.FetchSize;
                FetchArraySize = (int)numIters;
                if (numIters > 0 && !stmt.NoPrefetch)
                    options |= ExecOption.Fetch;
            }
        }
        if (!stmt.IsPlsql && !ParseOnly)
            options |= ExecOption.NotPlsql;
        else if (stmt.IsPlsql && numParams > 0)
            options |= ExecOption.PlsqlBind;
        if (numParams > 0)
            options |= ExecOption.Bind;
        if (AutoCommit && !ParseOnly)
            options |= ExecOption.Commit;

        WriteFunctionCode(buf);
        buf.WriteUB4(options);              // execute options
        buf.WriteUB4(stmt.CursorId);        // cursor id
        if (stmt.CursorId == 0 || stmt.IsDdl)
        {
            buf.WriteUInt8(1);              // pointer (cursor id)
            buf.WriteUB4((uint)stmt.SqlBytes.Length);
        }
        else
        {
            buf.WriteUInt8(0);              // pointer (cursor id)
            buf.WriteUB4(0);
        }
        buf.WriteUInt8(1);                  // pointer (vector)
        buf.WriteUB4(13);                   // al8i4 array length
        buf.WriteUInt8(0);                  // pointer (al8o4)
        buf.WriteUInt8(0);                  // pointer (al8o4l)
        buf.WriteUB4(0);                    // prefetch buffer size
        buf.WriteUB4(numIters);             // prefetch number of rows
        buf.WriteUB4(TnsConst.MaxLongLength); // maximum long size
        if (numParams == 0)
        {
            buf.WriteUInt8(0);              // pointer (binds)
            buf.WriteUB4(0);                // number of binds
        }
        else
        {
            buf.WriteUInt8(1);              // pointer (binds)
            buf.WriteUB4(numParams);        // number of binds
        }
        buf.WriteUInt8(0);                  // pointer (al8app)
        buf.WriteUInt8(0);                  // pointer (al8txn)
        buf.WriteUInt8(0);                  // pointer (al8txl)
        buf.WriteUInt8(0);                  // pointer (al8kv)
        buf.WriteUInt8(0);                  // pointer (al8kvl)
        if (stmt.RequiresDefine)
        {
            buf.WriteUInt8(1);              // pointer (al8doac)
            buf.WriteUB4((uint)stmt.FetchVars!.Length); // number of defines
        }
        else
        {
            buf.WriteUInt8(0);
            buf.WriteUB4(0);
        }
        buf.WriteUB4(0);                    // registration id (lsb)
        buf.WriteUInt8(0);                  // pointer (al8objlist)
        buf.WriteUInt8(1);                  // pointer (al8objlen)
        buf.WriteUInt8(0);                  // pointer (al8blv)
        buf.WriteUB4(0);                    // al8blvl
        buf.WriteUInt8(0);                  // pointer (al8dnam)
        buf.WriteUB4(0);                    // al8dnaml
        buf.WriteUB4(0);                    // registration id (msb)
        buf.WriteUInt8(0);                  // pointer (al8pidmlrc)
        buf.WriteUB4(0);                    // al8pidmlrcbl
        buf.WriteUInt8(0);                  // pointer (al8pidmlrcl)
        if (buf.Caps.TtcFieldVersion >= CCap.FieldVersion12_2)
        {
            buf.WriteUInt8(0);              // pointer (al8sqlsig)
            buf.WriteUB4(0);                // SQL signature length
            buf.WriteUInt8(0);              // pointer (SQL ID)
            buf.WriteUB4(0);                // allocated size of SQL ID
            buf.WriteUInt8(0);              // pointer (length of SQL ID)
            if (buf.Caps.TtcFieldVersion >= CCap.FieldVersion12_2Ext1)
            {
                buf.WriteUInt8(0);          // pointer (chunk ids)
                buf.WriteUB4(0);            // number of chunk ids
            }
        }
        if (stmt.CursorId == 0 || stmt.IsDdl)
        {
            buf.WriteBytesWithLength(stmt.SqlBytes);
            buf.WriteUB4(1);                // al8i4[0] parse
        }
        else
        {
            buf.WriteUB4(0);                // al8i4[0] parse
        }
        if (stmt.IsQuery)
            buf.WriteUB4(stmt.CursorId == 0 ? 0 : numIters); // al8i4[1] execution count
        else
            buf.WriteUB4((uint)NumExecs);   // al8i4[1] execution count
        buf.WriteUB4(0);                    // al8i4[2]
        buf.WriteUB4(0);                    // al8i4[3]
        buf.WriteUB4(0);                    // al8i4[4]
        buf.WriteUB4(0);                    // al8i4[5] SCN (part 1)
        buf.WriteUB4(0);                    // al8i4[6] SCN (part 2)
        buf.WriteUB4(stmt.IsQuery ? 1u : 0u); // al8i4[7] is query
        buf.WriteUB4(0);                    // al8i4[8]
        buf.WriteUB4(execFlags);            // al8i4[9] execute flags
        buf.WriteUB4(0);                    // al8i4[10] fetch orientation
        buf.WriteUB4(0);                    // al8i4[11] fetch pos
        buf.WriteUB4(0);                    // al8i4[12]
        if (stmt.RequiresDefine)
        {
            foreach (var v in stmt.FetchVars!)
                WriteColumnMetadata(buf, v.Define);
        }
        else if (numParams > 0)
        {
            foreach (var b in binds)
                WriteColumnMetadata(buf, b.Var!.Metadata);
            WriteBindRows(buf, binds, skipOutputBinds: false);
        }
    }

    private void WriteReExecuteMessage(WriteBuffer buf)
    {
        var stmt = Cursor.Statement;
        var binds = stmt.Binds;
        if (binds.Count > 0 && !stmt.IsQuery && !stmt.IsReturning)
        {
            OutVars = [];
            foreach (var b in binds)
            {
                if (b.BindDir != TnsConst.BindDirInput && b.Var is not null)
                    OutVars.Add(b.Var);
            }
        }
        uint options1 = 0, options2 = 0, numIters;
        if (FunctionCode == TtcFunction.ReExecuteAndFetch)
        {
            options1 |= ExecOption.Execute;
            numIters = (uint)Cursor.FetchSize;
            FetchArraySize = (int)numIters;
        }
        else
        {
            if (AutoCommit)
                options2 |= ExecOption.CommitReExecute;
            numIters = (uint)NumExecs;
        }
        WriteFunctionCode(buf);
        buf.WriteUB4(stmt.CursorId);
        buf.WriteUB4(numIters);
        buf.WriteUB4(options1);
        buf.WriteUB4(options2);
        WriteBindRows(buf, binds, skipOutputBinds: true);
    }

    public override void Process(ReadBuffer buf)
    {
        var stmt = Cursor.Statement;
        base.Process(buf);
        if (ErrorOccurred && Error.Position == 0 && stmt.IsPlsql)
            Error.Position = (int)Math.Min(Error.RowCount, int.MaxValue);
        if (!ParseOnly)
            stmt.Executed = true;
        if (stmt.RequiresDefine && !ParseOnly)
        {
            if (stmt.Sql.Length == 0 || Resend)
                stmt.RequiresDefine = false; // REF CURSOR: the define round trip also fetched
            else
                Resend = true;
        }
    }
}

/// <summary>Fetches the next batch of rows of an open cursor.</summary>
internal sealed class FetchMessage : MessageWithData
{
    public FetchMessage(OracleSession session, CursorState cursor)
        : base(session, cursor)
    {
        FunctionCode = TtcFunction.Fetch;
        PreprocessQuery();
    }

    protected override void WriteMessage(WriteBuffer buf)
    {
        if (Cursor.Statement.CursorId == 0)
            throw new SharpOraException("The cursor has been closed by the database.", SharpOraException.ErrorProtocol);
        FetchArraySize = Cursor.FetchSize;
        WriteFunctionCode(buf);
        buf.WriteUB4(Cursor.Statement.CursorId);
        buf.WriteUB4((uint)Cursor.FetchSize);
    }
}
