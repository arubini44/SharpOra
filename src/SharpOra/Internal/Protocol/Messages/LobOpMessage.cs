// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/messages/lob_op.pyx, src/oracledb/impl/thin/lob.pyx
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Text;

namespace SharpOra.Internal.Protocol.Messages;

/// <summary>A LOB operation (create temporary, read, write, get length, trim, free).</summary>
internal sealed class LobOpMessage : Message
{
    public LobOpMessage(OracleSession session, uint operation, LobLocator? source)
        : base(session)
    {
        FunctionCode = TtcFunction.LobOp;
        Operation = operation;
        Source = source;
    }

    public uint Operation { get; }
    public LobLocator? Source { get; }
    public ulong SourceOffset { get; set; }
    public ulong DestOffset { get; set; }
    public uint DestLength { get; set; }
    public long Amount { get; set; }
    public bool SendAmount { get; set; }

    /// <summary>Data to write (already encoded).</summary>
    public ReadOnlyMemory<byte>? Data { get; set; }

    /// <summary>Where a read stores the bytes of a BLOB.</summary>
    public Memory<byte> ByteDestination { get; init; }

    /// <summary>Where a read stores the characters of a CLOB, sent in the given encoding.</summary>
    public Memory<char> CharDestination { get; init; }

    public Encoding? Encoding { get; init; }

    /// <summary>Bytes or characters stored by a read.</summary>
    public int ReadCount { get; private set; }

    public bool BoolFlag { get; private set; }

    protected override void WriteMessage(WriteBuffer buf)
    {
        WriteFunctionCode(buf);
        if (Source is null)
        {
            buf.WriteUInt8(0);              // source pointer
            buf.WriteUB4(0);                // source length
        }
        else
        {
            buf.WriteUInt8(1);              // source pointer
            buf.WriteUB4((uint)Source.Locator.Length);
        }
        buf.WriteUInt8(0);                  // dest pointer
        buf.WriteUB4(DestLength);
        buf.WriteUB4(0);                    // short source offset
        buf.WriteUB4(0);                    // short dest offset
        buf.WriteUInt8(Operation == LobOp.CreateTemp ? (byte)1 : (byte)0); // pointer (character set)
        buf.WriteUInt8(0);                  // pointer (short amount)
        buf.WriteUInt8(Operation is LobOp.CreateTemp or LobOp.IsOpen ? (byte)1 : (byte)0); // pointer (NULL LOB)
        buf.WriteUB4(Operation);
        buf.WriteUInt8(0);                  // pointer (SCN array)
        buf.WriteUInt8(0);                  // SCN array length
        buf.WriteUB8(SourceOffset);
        buf.WriteUB8(DestOffset);
        buf.WriteUInt8(SendAmount ? (byte)1 : (byte)0); // pointer (amount)
        for (int i = 0; i < 3; i++)         // array LOB (not used)
            buf.WriteUInt16BE(0);
        if (Source is not null)
            buf.WriteRaw(Source.Locator);
        if (Operation == LobOp.CreateTemp)
            buf.WriteUB4(Source!.CsForm == CsForm.NChar ? buf.Caps.NCharsetId : TnsConst.CharsetAl32Utf8);
        if (Data is { } data)
        {
            buf.WriteUInt8(MessageType.LobData);
            buf.WriteBytesWithLength(data.Span);
        }
        if (SendAmount)
            buf.WriteUB8((ulong)Amount);    // LOB amount
    }

    protected override void ProcessMessage(ReadBuffer buf, byte messageType)
    {
        if (messageType == MessageType.LobData)
        {
            if (buf.ReadBytesSpan(out var data))
                Store(data);
            return;
        }
        base.ProcessMessage(buf, messageType);
    }

    private void Store(ReadOnlySpan<byte> data)
    {
        int count = data.Length;
        bool fits = Encoding is null
            ? data.TryCopyTo(ByteDestination.Span)
            : Encoding.TryGetChars(data, CharDestination.Span, out count);
        if (!fits)
            throw new SharpOraException("The server returned more LOB data than requested.", SharpOraException.ErrorProtocol);
        ReadCount = count;
    }

    protected override void ProcessReturnParameters(ReadBuffer buf)
    {
        if (Source is not null)
        {
            var locator = new byte[Source.Locator.Length];
            buf.ReadRawInto(locator);
            Source.Locator = locator;
        }
        if (Operation == LobOp.CreateTemp)
        {
            buf.SkipUB2();                  // character set
            buf.SkipUB1();                  // trailing flags
        }
        else if (SendAmount)
        {
            Amount = buf.ReadSB8();
        }
        if (Operation == LobOp.IsOpen)
            BoolFlag = buf.ReadUInt8() > 0;
    }
}
