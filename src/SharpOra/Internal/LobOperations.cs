// Behaviour ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/lob.pyx (create_temp, read, write, free_lob, _get_encoding)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Buffers;
using System.Text;
using SharpOra.Internal.Protocol;
using SharpOra.Internal.Protocol.Messages;

namespace SharpOra.Internal;

/// <summary>LOB round trips: temporary LOB creation, chunked reads and writes.</summary>
internal static class LobOperations
{
    /// <summary>Bytes per write round trip (CLOB: UTF-16 bytes, so half as many characters).</summary>
    internal const int WriteChunk = 1024 * 1024;

    /// <summary>Characters (CLOB) or bytes (BLOB) per read round trip.</summary>
    internal const int ReadChunk = 1024 * 1024;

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

    public static async ValueTask<LobLocator> CreateTempAsync(OracleSession session, byte oraType, byte csForm, bool async)
    {
        var lob = new LobLocator(oraType, csForm, new byte[40], 0, 0);
        var message = new LobOpMessage(session, LobOp.CreateTemp, lob)
        {
            DestLength = TnsConst.DurationSession,
            SourceOffset = csForm,
            DestOffset = oraType,
        };
        await session.ProcessMessageAsync(message, async).ConfigureAwait(false);
        return lob;
    }

    /// <summary>Creates a temporary LOB holding the given value (string for CLOB/NCLOB, bytes for BLOB).</summary>
    public static async ValueTask<LobLocator> CreateTempWithValueAsync(OracleSession session, byte oraType, byte csForm, object value, bool async)
    {
        var lob = await CreateTempAsync(session, oraType, csForm, async).ConfigureAwait(false);
        try
        {
            if (oraType == OraType.Blob)
                await WriteBytesAsync(session, lob, (byte[])value, async).ConfigureAwait(false);
            else
                await WriteStringAsync(session, lob, (string)value, async).ConfigureAwait(false);
        }
        catch
        {
            FreeTemp(session, lob);
            throw;
        }
        return lob;
    }

    public static async ValueTask WriteBytesAsync(OracleSession session, LobLocator lob, ReadOnlyMemory<byte> data, bool async)
    {
        ulong offset = 1;
        while (!data.IsEmpty)
        {
            var chunk = data[..Math.Min(WriteChunk, data.Length)];
            var message = new LobOpMessage(session, LobOp.Write, lob) { SourceOffset = offset, Data = chunk };
            await session.ProcessMessageAsync(message, async).ConfigureAwait(false);
            offset += (ulong)chunk.Length;
            data = data[chunk.Length..];
        }
    }

    public static async ValueTask WriteStringAsync(OracleSession session, LobLocator lob, string value, bool async)
    {
        if (value.Length == 0)
            return;
        var encoding = GetEncoding(lob);
        int maxChars = WriteChunk / 2;
        int pos = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(encoding.GetMaxByteCount(Math.Min(maxChars, value.Length)));
        try
        {
            while (pos < value.Length)
            {
                int count = Math.Min(maxChars, value.Length - pos);
                // never split a surrogate pair across two writes
                if (count < value.Length - pos && char.IsHighSurrogate(value[pos + count - 1]))
                    count--;
                int bytes = encoding.GetBytes(value, pos, count, buffer, 0);
                // offsets are in UCS-2 code units, like .NET chars
                var message = new LobOpMessage(session, LobOp.Write, lob) { SourceOffset = (ulong)pos + 1, Data = buffer.AsMemory(0, bytes) };
                await session.ProcessMessageAsync(message, async).ConfigureAwait(false);
                pos += count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async ValueTask<long> GetLengthAsync(OracleSession session, LobLocator lob, bool async)
    {
        var message = new LobOpMessage(session, LobOp.GetLength, lob) { SendAmount = true };
        await session.ProcessMessageAsync(message, async).ConfigureAwait(false);
        return message.Amount;
    }

    /// <summary>Reads the whole LOB: string for CLOB/NCLOB, byte[] for BLOB/BFILE.</summary>
    public static async ValueTask<object> ReadAllAsync(OracleSession session, LobLocator lob, bool async)
    {
        // the size came with the locator, except for BFILEs
        long length = (long)lob.Size;
        if (length <= 0)
            length = await GetLengthAsync(session, lob, async).ConfigureAwait(false);
        if (lob.OraType is OraType.Blob or OraType.Bfile)
        {
            var bytes = length <= 0 ? [] : NewByteArray((ulong)length);
            await ReadBytesAsync(session, lob, bytes, 0, async).ConfigureAwait(false);
            return bytes;
        }
        return length <= 0 ? string.Empty : await ReadStringAsync(session, lob, string.Empty, (ulong)length, async).ConfigureAwait(false);
    }

    private static byte[] NewByteArray(ulong size)
    {
        if (size > (ulong)Array.MaxLength)
            throw new SharpOraException($"The BLOB is too large ({size} bytes) to be read into a byte array.", SharpOraException.ErrorNotSupported);
        return GC.AllocateUninitializedArray<byte>((int)size);
    }

    /// <summary>Reads the bytes of a BLOB from the given position to the end of the destination.</summary>
    private static async ValueTask ReadBytesAsync(OracleSession session, LobLocator lob, byte[] destination, int start, bool async)
    {
        int offset = start;
        while (offset < destination.Length)
        {
            int amount = Math.Min(ReadChunk, destination.Length - offset);
            var message = new LobOpMessage(session, LobOp.Read, lob)
            {
                SourceOffset = (ulong)offset + 1,
                Amount = amount,
                SendAmount = true,
                ByteDestination = destination.AsMemory(offset),
            };
            await session.ProcessMessageAsync(message, async).ConfigureAwait(false);
            if (message.ReadCount == 0)
                throw new SharpOraException("The BLOB ended before its reported size was read.", SharpOraException.ErrorProtocol);
            offset += message.ReadCount;
        }
    }

    /// <summary>Reads the rest of a CLOB of which the beginning is known.</summary>
    private static async ValueTask<string> ReadStringAsync(OracleSession session, LobLocator lob, string beginning, ulong size, bool async)
    {
        if (size > (ulong)Array.MaxLength / 2)
            throw new SharpOraException($"The CLOB is too large ({size} characters) to be read into a string.", SharpOraException.ErrorNotSupported);
        int length = (int)size;
        var encoding = GetEncoding(lob);
        var chars = ArrayPool<char>.Shared.Rent(length);
        try
        {
            beginning.CopyTo(chars);
            int offset = CompleteChars(beginning, length);
            while (offset < length)
            {
                int amount = Math.Min(ReadChunk, length - offset);
                var message = new LobOpMessage(session, LobOp.Read, lob)
                {
                    SourceOffset = (ulong)offset + 1,
                    Amount = amount,
                    SendAmount = true,
                    CharDestination = chars.AsMemory(offset, length - offset),
                    Encoding = encoding,
                };
                await session.ProcessMessageAsync(message, async).ConfigureAwait(false);
                if (message.ReadCount == 0)
                    throw new SharpOraException("The CLOB ended before its reported size was read.", SharpOraException.ErrorProtocol);
                offset += CompleteChars(chars.AsSpan(offset, message.ReadCount), length - offset);
            }
            return new string(chars, 0, length);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
        }
    }

    /// <summary>
    /// The number of characters of a chunk that can be kept. LOB positions
    /// count UTF-16 code units, so a chunk may end between the two halves of a
    /// surrogate pair; the lone half cannot be decoded (it becomes U+FFFD) and
    /// must be read again together with the other one.
    /// </summary>
    private static int CompleteChars(ReadOnlySpan<char> chunk, int remaining) =>
        chunk.Length < remaining && chunk.Length > 1 && (chunk[^1] == '\uFFFD' || char.IsHighSurrogate(chunk[^1]))
            ? chunk.Length - 1
            : chunk.Length;

    /// <summary>
    /// The value of a fetched LOB if the prefetched data holds all of it (no
    /// round trip needed), otherwise null.
    /// </summary>
    public static object? GetPrefetchedValue(PrefetchedLob lob, OracleSession session)
    {
        if (lob.Locator.OraType == OraType.Blob)
            return (ulong)lob.Data.Length >= lob.Locator.Size ? lob.Data : null;
        var text = DecodePrefetched(lob, session);
        return (ulong)text.Length >= lob.Locator.Size ? text : null;
    }

    /// <summary>Decodes the prefetched part of a CLOB/NCLOB.</summary>
    private static string DecodePrefetched(PrefetchedLob lob, OracleSession session)
    {
        if (lob.Text is { } text)
            return text;
        ushort charset = lob.CharsetId != 0
            ? lob.CharsetId
            : lob.Locator.CsForm == CsForm.NChar ? session.Caps.NCharsetId : TnsConst.CharsetAl32Utf8;
        return lob.Text = lob.Data.Length == 0 ? string.Empty : charset switch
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
    public static async ValueTask<object> GetFullValueAsync(OracleSession session, PrefetchedLob lob, bool async)
    {
        if (GetPrefetchedValue(lob, session) is { } complete)
            return complete;
        if (lob.Locator.OraType != OraType.Blob)
            return await ReadStringAsync(session, lob.Locator, DecodePrefetched(lob, session), lob.Locator.Size, async).ConfigureAwait(false);
        var result = NewByteArray(lob.Locator.Size);
        lob.Data.CopyTo(result, 0);
        await ReadBytesAsync(session, lob.Locator, result, lob.Data.Length, async).ConfigureAwait(false);
        return result;
    }

    /// <summary>True for a LOB that the database keeps until the client frees it.</summary>
    public static bool IsTemp(LobLocator lob) =>
        IsAbstract(lob) || (lob.Locator.Length > TnsConst.LobLocOffsetFlag4 && (lob.Locator[TnsConst.LobLocOffsetFlag4] & TnsConst.LobLocFlagsTemp) != 0);

    /// <summary>True for a temporary LOB that is the value of an expression.</summary>
    public static bool IsAbstract(LobLocator lob) =>
        lob.Locator.Length > TnsConst.LobLocOffsetFlag4 && (lob.Locator[TnsConst.LobLocOffsetFlag1] & TnsConst.LobLocFlagsAbstract) != 0;

    /// <summary>Queues a temporary LOB to be freed with the next round trip.</summary>
    public static void FreeTemp(OracleSession session, LobLocator lob)
    {
        if (lob.IsFreed || !IsTemp(lob))
            return;
        lob.IsFreed = true;
        session.AddTempLobToClose(lob.Locator);
    }
}
