namespace SharpOra;

/// <summary>Oracle data types for <see cref="SharpOraParameter.SharpOraDbType"/>.</summary>
public enum SharpOraDbType
{
    /// <summary>VARCHAR2 (database character set).</summary>
    Varchar2,

    /// <summary>NVARCHAR2 (national character set).</summary>
    NVarchar2,

    /// <summary>CHAR.</summary>
    Char,

    /// <summary>NCHAR.</summary>
    NChar,

    /// <summary>LONG.</summary>
    Long,

    /// <summary>NUMBER, as <see cref="decimal"/>.</summary>
    Decimal,

    /// <summary>NUMBER, as <see cref="short"/>.</summary>
    Int16,

    /// <summary>NUMBER, as <see cref="int"/>.</summary>
    Int32,

    /// <summary>NUMBER, as <see cref="long"/>.</summary>
    Int64,

    /// <summary>NUMBER, as <see cref="byte"/>.</summary>
    Byte,

    /// <summary>NUMBER, as <see cref="double"/>.</summary>
    Double,

    /// <summary>NUMBER, as <see cref="float"/>.</summary>
    Single,

    /// <summary>BINARY_DOUBLE.</summary>
    BinaryDouble,

    /// <summary>BINARY_FLOAT.</summary>
    BinaryFloat,

    /// <summary>DATE.</summary>
    Date,

    /// <summary>TIMESTAMP.</summary>
    TimeStamp,

    /// <summary>TIMESTAMP WITH TIME ZONE.</summary>
    TimeStampTZ,

    /// <summary>TIMESTAMP WITH LOCAL TIME ZONE.</summary>
    TimeStampLTZ,

    /// <summary>INTERVAL DAY TO SECOND, as <see cref="TimeSpan"/>.</summary>
    IntervalDS,

    /// <summary>RAW.</summary>
    Raw,

    /// <summary>LONG RAW.</summary>
    LongRaw,

    /// <summary>CLOB (bound through a temporary LOB, so any size is allowed).</summary>
    Clob,

    /// <summary>NCLOB (bound through a temporary LOB).</summary>
    NClob,

    /// <summary>BLOB (bound through a temporary LOB).</summary>
    Blob,

    /// <summary>REF CURSOR output parameter; the value is a <see cref="SharpOraDataReader"/>.</summary>
    RefCursor,

    /// <summary>PL/SQL BOOLEAN.</summary>
    Boolean,

    /// <summary>ROWID / UROWID (as a string).</summary>
    RowId,
}
