namespace SharpOra.Internal;

/// <summary>A LOB locator received from the server (for OUT parameters or temp LOBs).</summary>
internal sealed class LobLocator
{
    public LobLocator(byte oraType, byte csForm, byte[] locator, ulong size, uint chunkSize)
    {
        OraType = oraType;
        CsForm = csForm;
        Locator = locator;
        Size = size;
        ChunkSize = chunkSize;
    }

    public byte OraType { get; }
    public byte CsForm { get; }
    public byte[] Locator { get; set; }
    public ulong Size { get; set; }
    public uint ChunkSize { get; set; }

    /// <summary>The request to free this temporary LOB has been queued: it must be sent only once.</summary>
    public bool IsFreed { get; set; }
}

/// <summary>
/// A LOB fetched with (the beginning of) its data prefetched inline.
/// <see cref="CharsetId"/> is 0 when the data is in the client character set
/// (CLOB) or the national character set (NCLOB).
/// </summary>
internal sealed class PrefetchedLob(LobLocator locator, byte[] data, ushort charsetId)
{
    public LobLocator Locator { get; } = locator;
    public byte[] Data { get; private set; } = data;
    public ushort CharsetId { get; } = charsetId;

    /// <summary>The prefetched characters of a CLOB, once decoded.</summary>
    public string? Text { get; set; }

    /// <summary>The whole value (string or byte[]), once it has been read.</summary>
    public object? Value { get; private set; }

    public void SetValue(object value)
    {
        Value = value;
        Data = [];
        Text = null;
    }
}

/// <summary>A value that is not NULL but of a type the driver cannot decode.</summary>
internal sealed record UnsupportedValue(ColumnMetadata Metadata);

/// <summary>
/// A bound variable: the metadata sent to the server, the input value and,
/// for output binds, the raw value received back.
/// </summary>
internal sealed class BindVar
{
    public BindVar(ColumnMetadata metadata)
    {
        Metadata = metadata;
    }

    public ColumnMetadata Metadata { get; }

    /// <summary>
    /// Input value converted to the CLR type matching <see cref="ColumnMetadata.OraType"/>
    /// (string, byte[], decimal/long/double/text for NUMBER, DateTime, DateTimeOffset,
    /// TimeSpan, bool, LobLocator) or null.
    /// </summary>
    public object? Value { get; set; }

    /// <summary>Array binding: the input values, one per iteration (<see cref="Value"/> is not used).</summary>
    public object?[]? Values { get; set; }

    public bool IsInput { get; set; } = true;
    public bool IsOutput { get; set; }

    /// <summary>
    /// Output value as received: null, a byte[] (raw wire value), a string
    /// (rowid), a <see cref="CursorState"/> (REF CURSOR), a <see cref="LobLocator"/>
    /// or a list of those (DML RETURNING with several rows).
    /// </summary>
    public object? OutValue { get; set; }

    public bool HasOutValue { get; set; }

    /// <summary>True when the server reported this bind as OUT or IN OUT (PL/SQL IO vector).</summary>
    public bool IsServerOut { get; set; }
}
