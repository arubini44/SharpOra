using SharpOra.Internal.Protocol;

namespace SharpOra.Internal;

/// <summary>
/// Raw storage for a batch of fetched rows: each cell is a slice of a shared
/// byte arena (the value exactly as received), decoded only on access.
/// Cells that are not plain bytes (rowids, nested cursors) are kept as objects.
/// </summary>
internal sealed class RowBuffer
{
    private byte[] _data = new byte[4096];
    private int _used;
    private int[] _offsets = [];
    private int[] _lengths = [];
    private object?[]? _objects;
    private int _columns;

    public int Columns => _columns;
    public int Used { get => _used; set => _used = value; }

    public void Reset(int columns, int rows)
    {
        _columns = columns;
        _used = 0;
        int cells = Math.Max(columns * Math.Max(rows, 1), 1);
        if (_offsets.Length < cells)
        {
            _offsets = new int[cells];
            _lengths = new int[cells];
        }
        if (_objects is not null)
            Array.Clear(_objects);
    }

    private void EnsureRows(int row)
    {
        int needed = (row + 1) * _columns;
        if (_offsets.Length < needed)
        {
            int size = Math.Max(needed, _offsets.Length * 2);
            Array.Resize(ref _offsets, size);
            Array.Resize(ref _lengths, size);
            if (_objects is not null)
                Array.Resize(ref _objects, size);
        }
    }

    public void SetBytes(int row, int col, ReadOnlySpan<byte> value)
    {
        EnsureRows(row);
        if (_data.Length - _used < value.Length)
            Array.Resize(ref _data, (int)Math.Min(Array.MaxLength, Math.Max((long)_used + value.Length, (long)_data.Length * 2)));
        value.CopyTo(_data.AsSpan(_used));
        int cell = row * _columns + col;
        _offsets[cell] = _used;
        _lengths[cell] = value.Length;
        _used += value.Length;
        if (_objects is not null)
            _objects[cell] = null;
    }

    public void SetNull(int row, int col)
    {
        EnsureRows(row);
        int cell = row * _columns + col;
        _lengths[cell] = -1;
        if (_objects is not null)
            _objects[cell] = null;
    }

    public void SetObject(int row, int col, object? value)
    {
        EnsureRows(row);
        int cell = row * _columns + col;
        _objects ??= new object?[_offsets.Length];
        if (_objects.Length < _offsets.Length)
            Array.Resize(ref _objects, _offsets.Length);
        _objects[cell] = value;
        _lengths[cell] = value is null ? -1 : -2;
    }

    public void CopyCell(RowBuffer source, int sourceRow, int col, int row)
    {
        int cell = sourceRow * source._columns + col;
        int length = source._lengths[cell];
        if (length == -1)
            SetNull(row, col);
        else if (length == -2)
            SetObject(row, col, source._objects![cell]);
        else
            SetBytes(row, col, source._data.AsSpan(source._offsets[cell], length));
    }

    public bool IsNull(int row, int col) => _lengths[row * _columns + col] == -1;

    public bool IsObject(int row, int col) => _lengths[row * _columns + col] == -2;

    public object? GetObject(int row, int col) => _objects?[row * _columns + col];

    public ReadOnlySpan<byte> GetBytes(int row, int col)
    {
        int cell = row * _columns + col;
        int length = _lengths[cell];
        return length < 0 ? default : _data.AsSpan(_offsets[cell], length);
    }

    public ReadOnlyMemory<byte> GetMemory(int row, int col)
    {
        int cell = row * _columns + col;
        int length = _lengths[cell];
        return length < 0 ? default : _data.AsMemory(_offsets[cell], length);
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

/// <summary>The execution state of a statement: fetched rows and counters (python-oracledb's cursor impl).</summary>
internal sealed class CursorState
{
    public CursorState(Statement statement, int fetchSize)
    {
        Statement = statement;
        FetchSize = Math.Max(1, fetchSize);
    }

    public Statement Statement { get; set; }
    public int FetchSize { get; set; }

    public RowBuffer Rows { get; private set; } = new();
    public RowBuffer PreviousRows { get; private set; } = new();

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

    /// <summary>Starts a new batch; the previous one is kept for duplicate-column compression.</summary>
    public void StartBatch()
    {
        (Rows, PreviousRows) = (PreviousRows, Rows);
        Rows.Reset(NumColumns, FetchSize);
        BufferRowCount = 0;
        BufferIndex = 0;
    }

    /// <summary>Clears the current batch without swapping (used when a describe arrives).</summary>
    public void ResetBatch()
    {
        Rows.Reset(NumColumns, FetchSize);
        BufferRowCount = 0;
        BufferIndex = 0;
    }
}
