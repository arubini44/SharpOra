// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/utils.pyx (_encode_rowid, _convert_base64)
//   src/oracledb/impl/thin/packet.pyx (read_urowid)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Buffers.Binary;

namespace SharpOra.Internal.Protocol.Codecs;

/// <summary>Converts rowids from their binary form to the familiar base64 text.</summary>
internal static class RowidCodec
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    public static string? Encode(in RowidValue rowid)
    {
        if (rowid.Rba == 0 && rowid.PartitionId == 0 && rowid.BlockNum == 0 && rowid.SlotNum == 0)
            return null;
        Span<char> buf = stackalloc char[TnsConst.MaxRowidLength];
        int offset = 0;
        offset = ConvertBase64(buf, rowid.Rba, 6, offset);
        offset = ConvertBase64(buf, rowid.PartitionId, 3, offset);
        offset = ConvertBase64(buf, rowid.BlockNum, 6, offset);
        ConvertBase64(buf, rowid.SlotNum, 3, offset);
        return new string(buf);
    }

    private static int ConvertBase64(Span<char> buf, uint value, int size, int offset)
    {
        for (int i = 0; i < size; i++)
        {
            buf[offset + size - i - 1] = Alphabet[(int)(value & 0x3f)];
            value >>= 6;
        }
        return offset + size;
    }

    /// <summary>Decodes the data portion of a UROWID (physical or logical).</summary>
    public static string DecodeUrowid(ReadOnlySpan<byte> input)
    {
        if (input.Length < 13)
            throw new SharpOraException("Invalid UROWID value received.", SharpOraException.ErrorProtocol);
        if (input[0] == 1)
        {
            var rowid = new RowidValue
            {
                Rba = BinaryPrimitives.ReadUInt32BigEndian(input[1..]),
                PartitionId = BinaryPrimitives.ReadUInt16BigEndian(input[5..]),
                BlockNum = BinaryPrimitives.ReadUInt32BigEndian(input[7..]),
                SlotNum = BinaryPrimitives.ReadUInt16BigEndian(input[11..]),
            };
            return Encode(rowid) ?? string.Empty;
        }

        // logical rowid: '*' followed by base64 of the bytes after the first
        int inputLen = input.Length;
        int outputLen = inputLen / 3 * 4;
        int remainder = inputLen % 3;
        if (remainder == 1)
            outputLen += 1;
        else if (remainder == 2)
            outputLen += 3;
        var output = new char[outputLen];
        int inputOffset = 1, outputOffset = 0;
        inputLen -= 1;
        output[outputOffset++] = '*';
        while (inputLen > 0)
        {
            int pos = input[inputOffset] >> 2;
            output[outputOffset++] = Alphabet[pos];
            pos = (input[inputOffset] & 0x3) << 4;
            if (inputLen == 1)
            {
                output[outputOffset++] = Alphabet[pos];
                break;
            }
            inputOffset++;
            pos |= (input[inputOffset] & 0xf0) >> 4;
            output[outputOffset++] = Alphabet[pos];
            pos = (input[inputOffset] & 0xf) << 2;
            if (inputLen == 2)
            {
                output[outputOffset++] = Alphabet[pos];
                break;
            }
            inputOffset++;
            pos |= (input[inputOffset] & 0xc0) >> 6;
            output[outputOffset++] = Alphabet[pos];
            pos = input[inputOffset] & 0x3f;
            output[outputOffset++] = Alphabet[pos];
            inputOffset++;
            inputLen -= 3;
        }
        return new string(output, 0, outputOffset);
    }
}
