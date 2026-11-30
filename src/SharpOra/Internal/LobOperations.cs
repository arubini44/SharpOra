// Behaviour ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/lob.pyx (create_temp, read, write, free_lob, _get_encoding)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Text;
using SharpOra.Internal.Protocol;
using SharpOra.Internal.Protocol.Messages;

namespace SharpOra.Internal;

/// <summary>LOB round trips: temporary LOB creation, chunked reads and writes.</summary>
internal static class LobOperations
{
    /// <summary>Characters (CLOB) or bytes (BLOB) per write round trip.</summary>
    private const int WriteChunk = 32 * 1024;

    /// <summary>Characters (CLOB) or bytes (BLOB) per read round trip.</summary>
    private const int ReadChunk = 1024 * 1024;

    /// <summary>
    /// The encoding of CLOB data on the wire: NCLOB and CLOBs with a
    /// variable-length character set use UTF-16 (little endian for CLOBs
    /// created by Oracle 9i), every other CLOB uses the client character set.
    /// </summary>
    public static Encoding GetEncoding(LobLocator lob)
    {
        if (lob.CsForm == CsForm.NChar)
            return Encoding.BigEndianUnicode;
        var loc = lob.Locator;
        if (loc.Length > TnsConst.LobLocOffsetFlag4 && (loc[TnsConst.LobLocOffsetFlag3] & TnsConst.LobLocFlagsVarLengthCharset) != 0)
        {
            return (loc[TnsConst.LobLocOffsetFlag4] & TnsConst.LobLocFlagsLittleEndian) != 0
                ? Encoding.Unicode
                : Encoding.BigEndianUnicode;
        }
        return Encoding.UTF8;
    }

    public static async ValueTask<LobLocator> CreateTempAsync(OracleSession session, byte oraType, byte csForm, bool async, CancellationToken cancellationToken)
    {
        var lob = new LobLocator(oraType, csForm, new byte[40], 0, 0);
        var message = new LobOpMessage(session, LobOp.CreateTemp, lob)
        {
            DestLength = TnsConst.DurationSession,
            SourceOffset = csForm,
            DestOffset = oraType,
        };
        await session.ProcessMessageAsync(message, async, cancellationToken).ConfigureAwait(false);
        return lob;
    }

    /// <summary>Creates a temporary LOB holding the given value (string for CLOB/NCLOB, bytes for BLOB).</summary>
    public static async ValueTask<LobLocator> CreateTempWithValueAsync(OracleSession session, byte oraType, byte csForm, object value, bool async, CancellationToken cancellationToken)
    {
        var lob = await CreateTempAsync(session, oraType, csForm, async, cancellationToken).ConfigureAwait(false);
        try
        {
            if (oraType == OraType.Blob)
                await WriteBytesAsync(session, lob, (byte[])value, async, cancellationToken).ConfigureAwait(false);
            else
                await WriteStringAsync(session, lob, (string)value, async, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            FreeTemp(session, lob);
            throw;
        }
        return lob;
    }

    public static async ValueTask WriteBytesAsync(OracleSession session, LobLocator lob, ReadOnlyMemory<byte> data, bool async, CancellationToken cancellationToken)
    {
        ulong offset = 1;
        while (!data.IsEmpty)
        {
            var chunk = data[..Math.Min(WriteChunk, data.Length)];
            var message = new LobOpMessage(session, LobOp.Write, lob) { SourceOffset = offset, Data = chunk };
            await session.ProcessMessageAsync(message, async, cancellationToken).ConfigureAwait(false);
            offset += (ulong)chunk.Length;
            data = data[chunk.Length..];
        }
    }

    public static async ValueTask WriteStringAsync(OracleSession session, LobLocator lob, string value, bool async, CancellationToken cancellationToken)
    {
        var encoding = GetEncoding(lob);
        ulong offset = 1;
        int pos = 0;
        while (pos < value.Length)
        {
            int count = Math.Min(WriteChunk, value.Length - pos);
            // never split a surrogate pair across two writes
            if (count < value.Length - pos && char.IsHighSurrogate(value[pos + count - 1]))
                count--;
            var bytes = encoding.GetBytes(value, pos, count);
            var message = new LobOpMessage(session, LobOp.Write, lob) { SourceOffset = offset, Data = bytes };
            await session.ProcessMessageAsync(message, async, cancellationToken).ConfigureAwait(false);
            offset += (ulong)count; // offsets are in UCS-2 code units, like .NET chars
            pos += count;
        }
    }

    public static async ValueTask<long> GetLengthAsync(OracleSession session, LobLocator lob, bool async, CancellationToken cancellationToken)
    {
        var message = new LobOpMessage(session, LobOp.GetLength, lob) { SendAmount = true };
        await session.ProcessMessageAsync(message, async, cancellationToken).ConfigureAwait(false);
        return message.Amount;
    }

    /// <summary>Reads the whole LOB: string for CLOB/NCLOB, byte[] for BLOB/BFILE.</summary>
    public static async ValueTask<object> ReadAllAsync(OracleSession session, LobLocator lob, bool async, CancellationToken cancellationToken)
    {
        long length = await GetLengthAsync(session, lob, async, cancellationToken).ConfigureAwait(false);
        bool isBinary = lob.OraType is OraType.Blob or OraType.Bfile;
        if (length <= 0)
            return isBinary ? Array.Empty<byte>() : string.Empty;
        if (isBinary)
        {
            if (length > Array.MaxLength)
                throw new SharpOraException($"The BLOB is too large ({length} bytes) to be read into a byte array.", SharpOraException.ErrorNotSupported);
            var result = new byte[length];
            long offset = 0;
            while (offset < length)
            {
                var data = await ReadChunkAsync(session, lob, (ulong)offset + 1, Math.Min(ReadChunk, length - offset), async, cancellationToken).ConfigureAwait(false);
                if (data.Length == 0)
                    break;
                data.CopyTo(result, offset);
                offset += data.Length;
            }
            return offset == length ? result : result[..(int)offset];
        }
        var encoding = GetEncoding(lob);
        var sb = new StringBuilder((int)Math.Min(length, int.MaxValue));
        long charOffset = 0;
        while (charOffset < length)
        {
            var data = await ReadChunkAsync(session, lob, (ulong)charOffset + 1, Math.Min(ReadChunk, length - charOffset), async, cancellationToken).ConfigureAwait(false);
            if (data.Length == 0)
                break;
            var text = encoding.GetString(data);
            sb.Append(text);
            charOffset += text.Length;
        }
        return sb.ToString();
    }

    public static async ValueTask<byte[]> ReadChunkAsync(OracleSession session, LobLocator lob, ulong offset, long amount, bool async, CancellationToken cancellationToken)
    {
        var message = new LobOpMessage(session, LobOp.Read, lob) { SourceOffset = offset, Amount = amount, SendAmount = true };
        await session.ProcessMessageAsync(message, async, cancellationToken).ConfigureAwait(false);
        return message.ReadData ?? [];
    }

    /// <summary>True when the prefetched data already holds the whole LOB (no round trip needed).</summary>
    public static bool IsComplete(PrefetchedLob lob, OracleSession session) =>
        lob.Locator.OraType == OraType.Blob
            ? (ulong)lob.Data.Length >= lob.Locator.Size
            : (ulong)DecodePrefetched(lob, session).Length >= lob.Locator.Size;

    /// <summary>Decodes the prefetched part of a CLOB/NCLOB.</summary>
    public static string DecodePrefetched(PrefetchedLob lob, OracleSession session)
    {
        if (lob.Data.Length == 0)
            return string.Empty;
        ushort charset = lob.CharsetId != 0
            ? lob.CharsetId
            : lob.Locator.CsForm == CsForm.NChar ? session.Caps.NCharsetId : TnsConst.CharsetAl32Utf8;
        return charset switch
        {
            TnsConst.CharsetAl32Utf8 => Encoding.UTF8.GetString(lob.Data),
            TnsConst.CharsetAl16Utf16 => Encoding.BigEndianUnicode.GetString(lob.Data),
            _ => throw new NotSupportedException($"LOB data in character set id {charset} is not supported."),
        };
    }

    /// <summary>
    /// The full value of a fetched LOB (string for CLOB/NCLOB, byte[] for BLOB):
    /// the prefetched data plus, when the LOB is larger, the rest read from the server.
    /// </summary>
    public static async ValueTask<object> GetFullValueAsync(OracleSession session, PrefetchedLob lob, bool async, CancellationToken cancellationToken)
    {
        ulong size = lob.Locator.Size;
        if (lob.Locator.OraType == OraType.Blob)
        {
            if ((ulong)lob.Data.Length >= size)
                return lob.Data;
            if (size > (ulong)Array.MaxLength)
                throw new SharpOraException($"The BLOB is too large ({size} bytes) to be read into a byte array.", SharpOraException.ErrorNotSupported);
            var result = new byte[size];
            lob.Data.CopyTo(result, 0);
            long offset = lob.Data.Length;
            while ((ulong)offset < size)
            {
                var data = await ReadChunkAsync(session, lob.Locator, (ulong)offset + 1, (long)Math.Min(ReadChunk, size - (ulong)offset), async, cancellationToken).ConfigureAwait(false);
                if (data.Length == 0)
                    throw new SharpOraException("The BLOB ended before its reported size was read.", SharpOraException.ErrorProtocol);
                data.CopyTo(result, offset);
                offset += data.Length;
            }
            return result;
        }

        var text = DecodePrefetched(lob, session);
        if ((ulong)text.Length >= size)
            return text;
        var encoding = GetEncoding(lob.Locator);
        var sb = new StringBuilder(text, (int)Math.Min(size, int.MaxValue));
        while ((ulong)sb.Length < size)
        {
            var data = await ReadChunkAsync(session, lob.Locator, (ulong)sb.Length + 1, (long)Math.Min(ReadChunk, size - (ulong)sb.Length), async, cancellationToken).ConfigureAwait(false);
            if (data.Length == 0)
                throw new SharpOraException("The CLOB ended before its reported size was read.", SharpOraException.ErrorProtocol);
            sb.Append(encoding.GetString(data));
        }
        return sb.ToString();
    }

    /// <summary>Queues a temporary LOB to be freed with the next round trip.</summary>
    public static void FreeTemp(OracleSession session, LobLocator lob)
    {
        var loc = lob.Locator;
        if (loc.Length <= TnsConst.LobLocOffsetFlag4)
            return;
        if ((loc[TnsConst.LobLocOffsetFlag1] & TnsConst.LobLocFlagsAbstract) != 0
            || (loc[TnsConst.LobLocOffsetFlag4] & TnsConst.LobLocFlagsTemp) != 0)
        {
            session.AddTempLobToClose(loc);
        }
    }
}
