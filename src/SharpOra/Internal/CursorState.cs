using SharpOra.Internal.Protocol;

namespace SharpOra.Internal;

/// <summary>
/// Raw storage for a batch of fetched rows: each cell is a slice of a shared
/// byte arena (the value exactly as received), decoded only on access.
/// Cells that are not plain bytes (rowids, LOBs, nested cursors) are kept as
/// objects. Rows are written one at a time, in order; buffers are reused by the
/// cursors of a session. A query can return temporary LOBs, which the database
/// keeps until it is told that they are not needed any more.
/// </summary>
internal sealed class RowBuffer(OracleSession session)
{
    private const int NullCell = -1;
    private const int ObjectCell = -2;

    /// <summary>A slice of the arena, or a length that says where else the value is.</summary>
    private struct Cell
    {
        public int Offset;
        public int Length;
    }

    private byte[] _data = [];
    private int _used;
    private Cell[] _cells = [];
    private object?[] _objects = [];    // allocated only if needed, same indexes as _cells
    private int _columns;
    private int _rowStart;              // first cell of the row being written

    // the last row of the previous batch: values repeated by the server refer to it
    private byte[] _previousData = [];
    private Cell[] _previousCells = [];
    private object?[] _previousObjects = [];

    // per column, the last decoded value that is shared by several rows
    private (int Offset, object? Value)[] _shared = [];

    // temporary LOBs to free at the end
    private HashSet<LobLocator>? _heldLobs;

    /// <summary>The LOBs of the parameters of the command, if any.</summary>
    public BoundLobs? BoundLobs { get; set; }

    /// <summary>Some rows of this batch share a value: only then is <see cref="GetShared"/> worth a call.</summary>
    public bool HasRepeats { get; private set; }

    /// <summary>Bytes used in the arena.</summary>
    public int Used { get => _used; set => _used = value; }

    /// <summary>Memory held, in bytes (LOB data and other objects not included).</summary>
    public long Capacity => _data.Length + _previousData.Length + 8L * (_cells.Length + _objects.Length);

    /// <summary>Forgets all rows and prepares for rows with the given number of columns.</summary>
    public void Reset(int columns)
    {
        foreach (var value in _objects)
            FreeLob(value);
        StartRows(columns);
    }

    private void StartRows(int columns)
    {
        _columns = columns;
        _used = 0;
        _rowStart = 0;
        Array.Clear(_objects);
        Array.Clear(_shared);
        HasRepeats = false;
    }

    /// <summary>
    /// Frees the LOB of a row that has been left behind. "Abstract" LOBs, the
    /// usual result of an expression, are counted by the server: one request
    /// for each locator received, even if other rows have the same LOB (seen
    /// with 26ai; python-oracledb does the same). A plain temporary LOB is gone
    /// with the first request, although later rows may refer to it: it is
    /// freed once, when the cursor is closed.
    /// </summary>
    private void FreeLob(object? value)
    {
        if (value is not PrefetchedLob { Locator: var lob } || !LobOperations.IsTemp(lob))
            return;
        if (LobOperations.IsAbstract(lob))
            LobOperations.FreeTemp(session, lob);
        else if (BoundLobs?.Contains(lob) != true)
            (_heldLobs ??= new HashSet<LobLocator>(LobIdentity.Instance)).Add(lob);
    }

    /// <summary>Forgets all rows but keeps a copy of one, for <see cref="RepeatPrevious"/>.</summary>
    public void ResetKeeping(int row)
    {
        int start = row * _columns;
        if (_previousCells.Length < _columns)
            _previousCells = new Cell[_columns];
        int size = 0;
        bool hasObjects = false;
        for (int i = 0; i < _columns; i++)
        {
            var cell = _cells[start + i];
            hasObjects |= cell.Length == ObjectCell;
            size += Math.Max(0, cell.Length);
        }
        if (_previousData.Length < size)
            _previousData = new byte[Math.Max(size, 64)];
        if (hasObjects && _previousObjects.Length < _columns)
            _previousObjects = new object?[_columns];
        // rows with the same value share the object: the ones of the row that is kept stay
        for (int i = 0; i < _previousObjects.Length && i < _columns; i++)
        {
            if (_objects.Length == 0 || !ReferenceEquals(_previousObjects[i], _objects[start + i]))
                FreeLob(_previousObjects[i]);
            _previousObjects[i] = null;
        }
        for (int i = 0; i < _objects.Length; i++)
        {
            if (_objects[i] is PrefetchedLob && !ReferenceEquals(_objects[i], _objects[start + i % _columns]))
                FreeLob(_objects[i]);
        }
        size = 0;
        for (int i = 0; i < _columns; i++)
        {
            var cell = _cells[start + i];
            if (cell.Length >= 0)
            {
                _data.AsSpan(cell.Offset, cell.Length).CopyTo(_previousData.AsSpan(size));
                cell.Offset = size;
                size += cell.Length;
            }
            else if (cell.Length == ObjectCell)
            {
                _previousObjects[i] = _objects[start + i];
            }
            _previousCells[i] = cell;
        }
        StartRows(_columns);
    }

    /// <summary>Drops references to objects before the buffer is kept for another cursor.</summary>
    public void Clear()
    {
        foreach (var value in _previousObjects)
            FreeLob(value);
        Array.Clear(_previousObjects);
        Reset(0);
        foreach (var lob in _heldLobs ?? [])
            LobOperations.FreeTemp(session, lob);
        _heldLobs = null;
        BoundLobs = null;
    }

    /// <summary>Starts writing a row.</summary>
    public void BeginRow(int row)
    {
        _rowStart = row * _columns;
        int needed = _rowStart + _columns;
        if (_cells.Length < needed)
        {
            Array.Resize(ref _cells, Math.Max(needed, _cells.Length * 2));
            if (_objects.Length > 0)
                Array.Resize(ref _objects, _cells.Length);
        }
    }

    public void SetBytes(int col, ReadOnlySpan<byte> value)
    {
        if (_data.Length - _used < value.Length)
            Array.Resize(ref _data, (int)Math.Min(Array.MaxLength, Math.Max(256, Math.Max((long)_used + value.Length, (long)_data.Length * 2))));
        value.CopyTo(_data.AsSpan(_used));
        _cells[_rowStart + col] = new Cell { Offset = _used, Length = value.Length };
        _used += value.Length;
    }

    public void SetNull(int col) => _cells[_rowStart + col].Length = NullCell;

    public void SetObject(int col, object? value) => SetObjectAt(_rowStart + col, value);

    /// <summary>Replaces the object of a cell that has already been written (a BFILE once it has been read).</summary>
    public void ReplaceObject(int row, int col, object value) => SetObjectAt(row * _columns + col, value);

    private void SetObjectAt(int cell, object? value)
    {
        if (value is null)
        {
            _cells[cell].Length = NullCell;
            return;
        }
        if (_objects.Length < _cells.Length)
            Array.Resize(ref _objects, _cells.Length);
        _objects[cell] = value;
        _cells[cell].Length = ObjectCell;
    }

    /// <summary>The column has the same value as in an earlier row of this batch: the cells share it.</summary>
    public void Repeat(int col, int sourceRow)
    {
        int source = sourceRow * _columns + col;
        if (_cells[source].Length == ObjectCell)
            SetObject(col, _objects[source]);
        else
            _cells[_rowStart + col] = _cells[source];
        HasRepeats = true;
    }

    /// <summary>The column has the same value as in the row kept by <see cref="ResetKeeping"/>.</summary>
    public void RepeatPrevious(int col)
    {
        if (col >= _previousCells.Length)
            throw new SharpOraException("The server repeated a value of a row that was not received.", SharpOraException.ErrorProtocol);
        var cell = _previousCells[col];
        if (cell.Length == ObjectCell)
            SetObject(col, _previousObjects[col]);
        else if (cell.Length == NullCell)
            SetNull(col);
        else
            SetBytes(col, _previousData.AsSpan(cell.Offset, cell.Length));
    }

    /// <summary>
    /// The value given to <see cref="Share"/> for the previous row when this
    /// cell repeats it. Sorted results are full of repeated values, and the
    /// server sends each of them once: there is no need to decode, and to
    /// allocate, a string or a boxed number for every row.
    /// </summary>
    public object? GetShared(int row, int col)
    {
        if (row == 0)
            return null;
        int cell = row * _columns + col;
        ref readonly var current = ref _cells[cell];
        // different values never have the same place in the arena
        return current.Length > 0 && IsSame(current, _cells[cell - _columns]) && col < _shared.Length && _shared[col].Offset == current.Offset
            ? _shared[col].Value
            : null;
    }

    /// <summary>Keeps the decoded value (which must be immutable) of a cell if the next row repeats it.</summary>
    public void Share(int row, int col, object value)
    {
        int cell = row * _columns + col;
        int next = cell + _columns;
        ref readonly var current = ref _cells[cell];
        // cells after the last row have old content: at worst a value is kept for nothing
        if (current.Length <= 0 || next >= _cells.Length || !IsSame(current, _cells[next]))
            return;
        if (_shared.Length < _columns)
            Array.Resize(ref _shared, _columns);
        _shared[col] = (current.Offset, value);
    }

    private static bool IsSame(in Cell a, in Cell b) => a.Offset == b.Offset && a.Length == b.Length;

    public bool IsNull(int row, int col) => _cells[row * _columns + col].Length == NullCell;

    /// <summary>The object stored in a cell, or null when it holds bytes or is NULL.</summary>
    public object? GetObject(int row, int col)
    {
        int cell = row * _columns + col;
        return _cells[cell].Length == ObjectCell ? _objects[cell] : null;
    }

    /// <summary>Returns the bytes of a cell (empty for objects); false when it is NULL.</summary>
    public bool TryGetBytes(int row, int col, out ReadOnlySpan<byte> value)
    {
        var cell = _cells[row * _columns + col];
        if (cell.Length >= 0)
        {
            value = new ReadOnlySpan<byte>(_data, cell.Offset, cell.Length);
            return true;
        }
        value = default;
        return cell.Length == ObjectCell;
    }
}

/// <summary>A defined fetch variable: the column as described and the type used for the define.</summary>
internal sealed class FetchVar
{
    public FetchVar(ColumnMetadata described, ColumnMetadata fetch, ColumnMetadata define)
    {
        Described = described;
        Fetch = fetch;
        Define = define;
    }

    /// <summary>Metadata exactly as described by the server (type names, sizes for GetSchemaTable).</summary>
    public ColumnMetadata Described { get; }

    /// <summary>Metadata used to read row data (CLOB/BLOB replaced by LONG/LONG RAW).</summary>
    public ColumnMetadata Fetch { get; }

    /// <summary>Metadata sent in a define request (sizes finalized).</summary>
    public ColumnMetadata Define { get; }
}

/// <summary>Finds columns by name. It is kept with the statement, to be reused by its next executions.</summary>
internal sealed class ColumnNames(FetchVar[] columns)
{
    private Dictionary<string, int>? _ordinals;
    private int _searches;
    private bool _hasNamesThatDifferByCase;

    public FetchVar[] Columns => columns;

    /// <summary>
    /// The first column with this name, or else the first one with a name that
    /// differs by case only; -1 if there is none.
    /// </summary>
    public int Find(string name)
    {
        // a dictionary is worth its cost only for more than one row
        if (_ordinals is null && _searches++ >= columns.Length)
            BuildOrdinals();
        if (_ordinals is null || _hasNamesThatDifferByCase)
            return Search(name);
        return _ordinals.TryGetValue(name, out int ordinal) ? ordinal : -1;
    }

    private void BuildOrdinals()
    {
        _ordinals = new Dictionary<string, int>(columns.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < columns.Length; i++)
        {
            var name = columns[i].Described.Name;
            if (!_ordinals.TryAdd(name, i) && !string.Equals(columns[_ordinals[name]].Described.Name, name, StringComparison.Ordinal))
                _hasNamesThatDifferByCase = true;
        }
    }

    private int Search(string name)
    {
        for (int i = 0; i < columns.Length; i++)
        {
            if (string.Equals(columns[i].Described.Name, name, StringComparison.Ordinal))
                return i;
        }
        for (int i = 0; i < columns.Length; i++)
        {
            if (string.Equals(columns[i].Described.Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }
}

/// <summary>The execution state of a statement: fetched rows and counters (python-oracledb's cursor impl).</summary>
internal sealed class CursorState
{
    /// <summary>Rows of the first batch, and of every batch when the size is not adapted.</summary>
    public const int DefaultFetchSize = 100;

    private const int MaxAutoFetchSize = 5000;
    private const int MaxAutoBatchBytes = 1024 * 1024;

    private readonly OracleSession _session;
    private readonly int _requestedFetchSize;
    private RowBuffer? _rows;
    private bool _usesBoundLobs;

    /// <param name="session">The session the cursor belongs to.</param>
    /// <param name="statement">The statement being executed.</param>
    /// <param name="fetchSize">Rows per round trip chosen by the application, or 0 to let the driver adapt it.</param>
    /// <param name="singleRow">The application expects one row.</param>
    public CursorState(OracleSession session, Statement statement, int fetchSize, bool singleRow = false)
    {
        _session = session;
        Statement = statement;
        _requestedFetchSize = fetchSize;
        FetchSize = fetchSize > 0 ? fetchSize : DefaultFetchSize;
        // Asking for a second row lets the server see that there is none and
        // finish the cursor. With FOR UPDATE SKIP LOCKED, however, rows are
        // locked as they are fetched: take only the one that is wanted.
        if (singleRow)
            FetchSize = Math.Min(FetchSize, statement.IsForUpdate ? 1 : 2);
    }

    public Statement Statement { get; }

    /// <summary>Number of rows asked by the next request.</summary>
    public int FetchSize { get; private set; }

    /// <summary>The fetch size chosen by the application (0 = adaptive), for the cursors returned by this one.</summary>
    public int RequestedFetchSize => _requestedFetchSize;

    public RowBuffer Rows
    {
        get
        {
            if (_rows is null)
            {
                _rows = _session.RentRowBuffer();
                _rows.BoundLobs = BoundLobs;
            }
            return _rows;
        }
    }

    /// <summary>The LOBs of the parameters of the command that opened the cursor. Set it before any row is read.</summary>
    public BoundLobs? BoundLobs { get; init; }

    /// <summary>The cursor stays open after the command: the LOBs of the parameters are needed until its rows are released.</summary>
    public void KeepBoundLobs()
    {
        if (BoundLobs is null || _usesBoundLobs)
            return;
        _usesBoundLobs = true;
        BoundLobs.AddUser();
    }

    /// <summary>Number of rows in <see cref="Rows"/> (current batch).</summary>
    public int BufferRowCount;
    public int BufferIndex;
    public int LastRowIndex;
    public bool MoreRowsToFetch;
    public ulong RowCount;
    public RowidValue LastRowid;
    public List<(int Code, uint Offset, string? Message)>? BatchErrors;
    public List<CursorState>? ImplicitResults;

    public int NumColumns => Statement.FetchVars?.Length ?? 0;

    /// <summary>Starts a new batch; the last row is kept for duplicate-column compression.</summary>
    public void StartBatch()
    {
        if (BufferRowCount > 0)
        {
            AdaptFetchSize();
            Rows.ResetKeeping(LastRowIndex);
        }
        else
        {
            Rows.Reset(NumColumns);
        }
        BufferRowCount = 0;
        BufferIndex = 0;
    }

    /// <summary>Clears the current batch (used when a describe arrives).</summary>
    public void ResetBatch()
    {
        Rows.Reset(NumColumns);
        BufferRowCount = 0;
        BufferIndex = 0;
    }

    /// <summary>
    /// A result that needs more than one round trip is likely to be a large
    /// one: ask for more rows each time, as long as a batch stays small in
    /// memory. A size chosen by the application is never changed.
    /// </summary>
    private void AdaptFetchSize()
    {
        if (_requestedFetchSize > 0)
        {
            FetchSize = _requestedFetchSize;
            return;
        }
        // Rows of a FOR UPDATE SKIP LOCKED query are locked when they are
        // fetched, each LOB brings its own prefetched data, and each nested
        // cursor stays open on the server.
        if (Statement.IsForUpdate || HasLobsOrCursors())
        {
            FetchSize = DefaultFetchSize;
            return;
        }
        long rowBytes = Math.Max(1, Rows.Used / BufferRowCount) + 8L * NumColumns;
        long rows = Math.Min(Math.Min(FetchSize * 4L, MaxAutoFetchSize), MaxAutoBatchBytes / rowBytes);
        FetchSize = (int)Math.Max(DefaultFetchSize, rows);
    }

    private bool HasLobsOrCursors()
    {
        foreach (var v in Statement.FetchVars ?? [])
        {
            if (v.Fetch.OraType is OraType.Clob or OraType.Blob or OraType.Bfile or OraType.Cursor)
                return true;
        }
        return false;
    }

    /// <summary>Gives the row storage back to the session. The cursor must not be read any more.</summary>
    public void ReleaseRows()
    {
        if (_rows is { } rows)
        {
            _rows = null;
            _session.ReturnRowBuffer(rows);
        }
        if (_usesBoundLobs)
        {
            _usesBoundLobs = false;
            BoundLobs!.RemoveUser();
        }
        BufferRowCount = 0;
        BufferIndex = 0;
        MoreRowsToFetch = false;
    }
}
