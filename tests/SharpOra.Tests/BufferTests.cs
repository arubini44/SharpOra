using SharpOra.Internal.Protocol;

namespace SharpOra.Tests;

public class BufferTests
{
    private static (WriteBuffer Buffer, Capabilities Caps) NewWriter(uint sdu = 8192, ushort protocolVersion = 319)
    {
        var caps = new Capabilities { Sdu = sdu, ProtocolVersion = protocolVersion };
        return (new WriteBuffer(new Transport(), caps), caps);
    }

    [Theory]
    [InlineData(0u, "00")]
    [InlineData(1u, "0101")]
    [InlineData(255u, "01FF")]
    [InlineData(256u, "020100")]
    [InlineData(65535u, "02FFFF")]
    [InlineData(65536u, "0400010000")]
    [InlineData(uint.MaxValue, "04FFFFFFFF")]
    public void UB4_encoding(uint value, string hex)
    {
        var (w, _) = NewWriter();
        w.StartRequest(PacketType.Data);
        w.WriteUB4(value);
        w.EndRequest();
        Assert.Equal(hex, Convert.ToHexString(w.PendingBytes[TnsConst.DataPacketHeaderSize..]));
    }

    [Theory]
    [InlineData(0, "00")]
    [InlineData(-1, "8101")]
    [InlineData(300, "02012C")]
    [InlineData(-70000, "8400011170")]
    public void SB4_encoding(int value, string hex)
    {
        var (w, _) = NewWriter();
        w.StartRequest(PacketType.Data);
        w.WriteSB4(value);
        w.EndRequest();
        Assert.Equal(hex, Convert.ToHexString(w.PendingBytes[TnsConst.DataPacketHeaderSize..]));
    }

    [Fact]
    public void Packet_header_uses_32_bit_length_for_large_sdu_protocol()
    {
        var (w, _) = NewWriter();
        w.StartRequest(PacketType.Data, dataFlags: 0x40);
        w.WriteUInt8(9);
        w.EndRequest();
        Assert.Equal("0000000B06000000" + "0040" + "09", Convert.ToHexString(w.PendingBytes));
    }

    [Fact]
    public void Packet_header_uses_16_bit_length_before_accept()
    {
        var (w, _) = NewWriter(protocolVersion: 0);
        w.StartRequest(PacketType.Connect);
        w.WriteUInt16BE(0x013F);
        w.EndRequest();
        Assert.Equal("000A0000" + "01000000" + "013F", Convert.ToHexString(w.PendingBytes));
    }

    [Fact]
    public void Long_values_are_chunked_and_split_across_packets()
    {
        var (w, _) = NewWriter(sdu: 1024);
        var data = Enumerable.Range(0, 70000).Select(i => (byte)i).ToArray();
        w.StartRequest(PacketType.Data);
        w.WriteBytesWithLength(data);
        w.EndRequest();

        // parse the packets back with a ReadBuffer
        var caps = new Capabilities { ProtocolVersion = 319 };
        var transport = new Transport { FullPacketSize = true };
        var r = new ReadBuffer(transport, caps);
        var bytes = w.PendingBytes.ToArray();
        int pos = 0, packets = 0;
        while (pos < bytes.Length)
        {
            int len = (bytes[pos] << 24) | (bytes[pos + 1] << 16) | (bytes[pos + 2] << 8) | bytes[pos + 3];
            Assert.True(len <= 1024);
            r.AddPacket(new Packet(bytes.AsSpan(pos, len).ToArray(), len));
            pos += len;
            packets++;
        }
        Assert.True(packets > 60);
        r.MoveToNextPacket();
        Assert.True(r.ReadBytesSpan(out var back));
        Assert.Equal(data, back.ToArray());
    }

    [Fact]
    public void Out_of_band_breaks_are_requested_except_on_windows()
    {
        Assert.Equal(!OperatingSystem.IsWindows(), new Capabilities().SupportsOob);
    }

    [Theory]
    [InlineData(TnsConst.GsoCanRecvAttention | TnsConst.GsoDontCare, true)]
    [InlineData(TnsConst.GsoDontCare, false)]
    public void Out_of_band_breaks_need_server_attention_support(int protocolOptions, bool expected)
    {
        var caps = new Capabilities { SupportsOob = true };
        caps.AdjustForProtocol(319, (ushort)protocolOptions, 0);
        Assert.Equal(expected, caps.SupportsOob);
    }

    [Fact]
    public void Accept_flag_requests_the_out_of_band_check()
    {
        var caps = new Capabilities { SupportsOob = true };
        caps.AdjustForProtocol(319, TnsConst.GsoCanRecvAttention, TnsConst.AcceptFlagCheckOob);
        Assert.True(caps.SupportsOobCheck);
    }

    [Fact]
    public void Reset_oob_control_packet_turns_out_of_band_breaks_off()
    {
        var caps = new Capabilities { SupportsOob = true };
        var r = new ReadBuffer(new Transport { FullPacketSize = true }, caps);
        // the packet captured from Oracle Database Free: CONTROL, type RESET_OOB (9)
        byte[] bytes = [0x00, 0x00, 0x00, 0x0A, PacketType.Control, 0x20, 0x00, 0x00, 0x00, 0x09];
        r.AddPacket(new Packet(bytes, bytes.Length));
        Assert.False(caps.SupportsOob);
        Assert.False(r.HasUnreadPackets);
    }

    [Fact]
    public void Out_of_band_breaks_stay_off_when_the_client_does_not_ask()
    {
        var caps = new Capabilities { SupportsOob = false };
        caps.AdjustForProtocol(319, TnsConst.GsoCanRecvAttention, 0);
        Assert.False(caps.SupportsOob);
    }

    [Fact]
    public void Discarding_read_packets_keeps_a_queued_marker()
    {
        // An asynchronous receive queues every packet already available: the
        // response to a call and the marker answering a late break can arrive
        // together. Discarding the response must not lose the marker, or the
        // reset handshake waits forever for a packet that was already received.
        static Packet MakePacket(byte type, params byte[] payload)
        {
            var bytes = new byte[8 + payload.Length];
            bytes[3] = (byte)bytes.Length; // 32-bit length (FullPacketSize)
            bytes[4] = type;
            payload.CopyTo(bytes, 8);
            return new Packet(bytes, bytes.Length);
        }

        var r = new ReadBuffer(new Transport { FullPacketSize = true }, new Capabilities { ProtocolVersion = 319 });
        r.AddPacket(MakePacket(PacketType.Data, 0x20, 0x00, 0x09));
        r.AddPacket(MakePacket(PacketType.Marker, 1, 0, TnsConst.MarkerBreak));
        r.MoveToNextPacket();
        Assert.Equal(PacketType.Data, r.CurrentPacket.Type);

        r.DiscardReadPackets();

        Assert.True(r.HasUnreadPackets);
        r.MoveToNextPacket();
        Assert.Equal(PacketType.Marker, r.CurrentPacket.Type);
        Assert.False(r.HasUnreadPackets);
    }

    [Fact]
    public void Universal_integers_round_trip_across_packet_boundaries()
    {
        var (w, _) = NewWriter(sdu: 512);
        w.StartRequest(PacketType.Data);
        for (uint i = 0; i < 2000; i++)
            w.WriteUB4(i * 2654435761u);
        w.WriteSB4(-123456);
        w.WriteUB8(ulong.MaxValue);
        w.EndRequest();
        var r = Reader(w);
        for (uint i = 0; i < 2000; i++)
            Assert.Equal(i * 2654435761u, r.ReadUB4());
        Assert.Equal(-123456, r.ReadSB4());
        Assert.Equal(ulong.MaxValue, r.ReadUB8());
    }

    [Fact]
    public void Null_and_empty_byte_strings_read_as_null()
    {
        var (w, _) = NewWriter();
        w.StartRequest(PacketType.Data);
        w.WriteUInt8(0);
        w.WriteUInt8(TnsConst.NullLengthIndicator);
        w.EndRequest();
        var r = Reader(w);
        Assert.False(r.ReadBytesSpan(out _));
        Assert.False(r.ReadBytesSpan(out _));
    }

    [Fact]
    public void Async_mode_reports_missing_packets()
    {
        var (w, _) = NewWriter();
        w.StartRequest(PacketType.Data);
        w.WriteUB4(70000);
        w.EndRequest();
        var r = Reader(w);
        r.IsAsync = true;
        r.SavePoint();
        Assert.Equal(70000u, r.ReadUB4());
        Assert.Throws<OutOfPacketsException>(() => r.ReadUInt8());
        r.RestorePoint();
        Assert.Equal(70000u, r.ReadUB4());
    }

    private static ReadBuffer Reader(WriteBuffer w)
    {
        var caps = new Capabilities { ProtocolVersion = 319 };
        var r = new ReadBuffer(new Transport { FullPacketSize = true }, caps);
        var bytes = w.PendingBytes.ToArray();
        int pos = 0;
        while (pos < bytes.Length)
        {
            int len = (bytes[pos] << 24) | (bytes[pos + 1] << 16) | (bytes[pos + 2] << 8) | bytes[pos + 3];
            r.AddPacket(new Packet(bytes.AsSpan(pos, len).ToArray(), len));
            pos += len;
        }
        r.MoveToNextPacket();
        return r;
    }
}
