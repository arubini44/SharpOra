// Buffer size rules ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/base/types.pyx (DbType table) and metadata.pyx (_finalize_init)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Diagnostics.CodeAnalysis;
using SharpOra.Internal.Protocol;

namespace SharpOra.Internal;

/// <summary>Metadata of a column (from a describe) or of a bind/define variable.</summary>
internal sealed class ColumnMetadata
{
    public byte OraType;
    public byte CsForm;
    public sbyte Precision;
    public sbyte Scale;
    public uint BufferSize;
    public uint MaxSize;
    public bool Nullable = true;
    public string Name = "";
    public string? SchemaName;
    public string? TypeName;
    public bool IsJson;

    /// <summary>Define only: continuation flags (LOB prefetch) and number of characters/bytes to prefetch.</summary>
    public uint ContFlag;
    public uint LobPrefetchLength;

    public ColumnMetadata Clone() => (ColumnMetadata)MemberwiseClone();

    /// <summary>Oracle type name as shown by GetDataTypeName (e.g. "VARCHAR2", "NUMBER").</summary>
    public string DataTypeName => OraTypeInfo.Name(OraType, CsForm);
}

internal static class OraTypeInfo
{
    /// <summary>
    /// Default size and buffer size factor per type, as in python-oracledb's
    /// DbType table. Strings use 4 bytes per character (UTF-8 worst case).
    /// </summary>
    public static (uint DefaultSize, uint Factor) SizeInfo(byte oraType) => oraType switch
    {
        OraType.Varchar => (4000, 4),
        OraType.Char => (2000, 4),
        OraType.Raw => (4000, 1),
        OraType.Number or OraType.BinaryInteger => (0, 22),
        OraType.Long or OraType.LongRaw => (0, 2147483647),
        OraType.Rowid => (0, 18),
        OraType.Date => (0, 7),
        OraType.BinaryFloat => (0, 4),
        OraType.BinaryDouble => (0, 8),
        OraType.Cursor => (0, 4),
        OraType.Clob or OraType.Blob => (0, 112),
        OraType.Bfile => (0, 4000),
        OraType.Timestamp or OraType.TimestampLtz => (0, 11),
        OraType.TimestampTz => (0, 13),
        OraType.IntervalYm => (0, 5),
        OraType.IntervalDs => (0, 11),
        OraType.Boolean => (0, 4),
        _ => (0, 0),
    };

    /// <summary>Computes max size and buffer size like OracleMetadata._finalize_init.</summary>
    public static void FinalizeSizes(ColumnMetadata m)
    {
        var (defaultSize, factor) = SizeInfo(m.OraType);
        if (defaultSize == 0)
        {
            m.MaxSize = 0;
            m.BufferSize = factor;
        }
        else
        {
            if (m.MaxSize == 0)
                m.MaxSize = defaultSize;
            m.BufferSize = (uint)Math.Min((ulong)m.MaxSize * factor, uint.MaxValue);
        }
    }

    public static string Name(byte oraType, byte csForm) => oraType switch
    {
        OraType.Varchar => csForm == CsForm.NChar ? "NVARCHAR2" : "VARCHAR2",
        OraType.Char => csForm == CsForm.NChar ? "NCHAR" : "CHAR",
        OraType.Number => "NUMBER",
        OraType.BinaryInteger => "BINARY_INTEGER",
        OraType.Long => "LONG",
        OraType.Rowid => "ROWID",
        OraType.Date => "DATE",
        OraType.Raw => "RAW",
        OraType.LongRaw => "LONG RAW",
        OraType.BinaryFloat => "BINARY_FLOAT",
        OraType.BinaryDouble => "BINARY_DOUBLE",
        OraType.Cursor => "REF CURSOR",
        OraType.Object => "OBJECT",
        OraType.Clob => csForm == CsForm.NChar ? "NCLOB" : "CLOB",
        OraType.Blob => "BLOB",
        OraType.Bfile => "BFILE",
        OraType.Json => "JSON",
        OraType.Vector => "VECTOR",
        OraType.Timestamp => "TIMESTAMP",
        OraType.TimestampTz => "TIMESTAMP WITH TIME ZONE",
        OraType.TimestampLtz => "TIMESTAMP WITH LOCAL TIME ZONE",
        OraType.IntervalYm => "INTERVAL YEAR TO MONTH",
        OraType.IntervalDs => "INTERVAL DAY TO SECOND",
        OraType.Urowid => "UROWID",
        OraType.Boolean => "BOOLEAN",
        _ => $"TYPE {oraType}",
    };

    /// <summary>The CLR type returned by GetValue for a column.</summary>
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
    public static Type ClrType(byte oraType) => oraType switch
    {
        OraType.Varchar or OraType.Char or OraType.Long or OraType.Rowid or OraType.Urowid or OraType.Clob => typeof(string),
        OraType.Number or OraType.BinaryInteger => typeof(decimal),
        OraType.BinaryFloat => typeof(float),
        OraType.BinaryDouble => typeof(double),
        OraType.Date or OraType.Timestamp => typeof(DateTime),
        OraType.TimestampTz or OraType.TimestampLtz => typeof(DateTimeOffset),
        OraType.IntervalDs => typeof(TimeSpan),
        OraType.IntervalYm => typeof(int),
        OraType.Raw or OraType.LongRaw or OraType.Blob or OraType.Bfile => typeof(byte[]),
        OraType.Cursor => typeof(SharpOraDataReader),
        OraType.Boolean => typeof(bool),
        _ => typeof(object),
    };

    /// <summary>True for types whose fetched values are delivered as raw bytes (decoded on access).</summary>
    public static bool IsSupportedForFetch(byte oraType) => oraType switch
    {
        OraType.Object or OraType.Json or OraType.Vector => false,
        _ => true,
    };
}
