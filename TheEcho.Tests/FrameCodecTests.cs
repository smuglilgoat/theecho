using System.Buffers.Binary;
using System.Text;
using TheEcho.Core.Sync;

namespace TheEcho.Tests;

public sealed class FrameCodecTests
{
    [Fact]
    public void EncodeDecode_RoundTripsMessage()
    {
        var original = new Message
        {
            Kind = MessageKind.SessionConfig,
            SenderCid = "leader",
            SessionId = "s1",
            CommandId = "config-1",
            Config = new SessionConfig
            {
                DutyTerritory = 1044,
                TargetRuns = 3,
                LeaderCid = "leader",
                ExpectedPartyCids = ["leader", "f1", "f2", "f3"],
                PathFileName = "(1044) The Praetorium.json",
                PathFileBase64 = Convert.ToBase64String(new byte[32 * 1024]),
                AutoDutyOverrides = new Dictionary<string, string> { ["Meta.LoopTimes"] = "1" },
            },
        };

        Message decoded = FrameCodec.Decode(FrameCodec.Encode(original));

        Assert.Equal(MessageKind.SessionConfig, decoded.Kind);
        Assert.Equal("leader", decoded.SenderCid);
        Assert.Equal("s1", decoded.SessionId);
        Assert.NotNull(decoded.Config);
        Assert.Equal(1044u, decoded.Config!.DutyTerritory);
        Assert.Equal(3, decoded.Config.TargetRuns);
        Assert.Equal(["leader", "f1", "f2", "f3"], decoded.Config.ExpectedPartyCids);
        Assert.Equal("1", decoded.Config.AutoDutyOverrides["Meta.LoopTimes"]);
        Assert.Equal(original.Config.PathFileBase64, decoded.Config.PathFileBase64);
    }

    [Fact]
    public void EncodeDecode_RoundTripsStateReportPreflightAndGear()
    {
        var original = new Message
        {
            Kind = MessageKind.StateReport,
            SenderCid = "f1",
            SessionId = "s1",
            State = new StateReport
            {
                Phase = LocalPhase.Armed,
                PreflightChecks =
                [
                    new PreflightCheck("character", "Character loaded", true, "Name"),
                    new PreflightCheck("vnavmesh", "vnavmesh loaded and mesh ready", false, "not ready"),
                ],
                LowestGearPercent = 42.5,
            },
        };

        Message decoded = FrameCodec.Decode(FrameCodec.Encode(original));

        Assert.NotNull(decoded.State);
        Assert.Equal(2, decoded.State!.PreflightChecks.Length);
        Assert.Equal("character", decoded.State.PreflightChecks[0].Id);
        Assert.True(decoded.State.PreflightChecks[0].Ok);
        Assert.False(decoded.State.PreflightChecks[1].Ok);
        Assert.Equal("not ready", decoded.State.PreflightChecks[1].Detail);
        Assert.Equal(42.5, decoded.State.LowestGearPercent);
    }

    [Fact]
    public async Task WriteReadAsync_StreamsMultipleFrames_ThenReturnsNullAtEof()
    {
        using var stream = new MemoryStream();
        await FrameCodec.WriteAsync(stream, new Message { Kind = MessageKind.Ping, SenderCid = "a" });
        await FrameCodec.WriteAsync(stream, new Message { Kind = MessageKind.Pong, SenderCid = "b", SessionId = "s" });
        stream.Position = 0;

        Message? first = await FrameCodec.ReadAsync(stream);
        Message? second = await FrameCodec.ReadAsync(stream);
        Message? end = await FrameCodec.ReadAsync(stream);

        Assert.Equal(MessageKind.Ping, first!.Kind);
        Assert.Equal("a", first.SenderCid);
        Assert.Equal(MessageKind.Pong, second!.Kind);
        Assert.Equal("s", second.SessionId);
        Assert.Null(end);
    }

    [Fact]
    public async Task ReadAsync_TruncatedHeader_ThrowsEndOfStream()
    {
        using var stream = new MemoryStream([1, 2]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => FrameCodec.ReadAsync(stream));
    }

    [Fact]
    public async Task ReadAsync_TruncatedPayload_ThrowsEndOfStream()
    {
        using var stream = new MemoryStream();
        await FrameCodec.WriteAsync(stream, new Message { Kind = MessageKind.Ping });
        byte[] bytes = stream.ToArray()[..^1];
        using var truncated = new MemoryStream(bytes);

        await Assert.ThrowsAsync<EndOfStreamException>(() => FrameCodec.ReadAsync(truncated));
    }

    [Fact]
    public async Task ReadAsync_InvalidLength_ThrowsInvalidData()
    {
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 0);
        using var stream = new MemoryStream(header);

        await Assert.ThrowsAsync<InvalidDataException>(() => FrameCodec.ReadAsync(stream));
    }

    [Fact]
    public void Decode_LengthMismatch_ThrowsInvalidData()
    {
        byte[] frame = FrameCodec.Encode(new Message { Kind = MessageKind.Ping });
        byte[] extended = [.. frame, 0];

        Assert.Throws<InvalidDataException>(() => FrameCodec.Decode(extended));
    }

    [Fact]
    public void Decode_InvalidJson_ThrowsInvalidData()
    {
        byte[] payload = Encoding.UTF8.GetBytes("not json");
        byte[] frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame, 4);

        Assert.Throws<InvalidDataException>(() => FrameCodec.Decode(frame));
    }

    [Fact]
    public void Encode_OversizedMessage_ThrowsArgumentException()
    {
        var message = new Message
        {
            Kind = MessageKind.StateReport,
            Error = new string('x', ProtocolConstants.MaxFrameBytes),
        };

        Assert.Throws<ArgumentException>(() => FrameCodec.Encode(message));
    }

    [Fact]
    public void Encode_Message_MaxLengthHeaderIsLittleEndian()
    {
        byte[] frame = FrameCodec.Encode(new Message { Kind = MessageKind.Ping });
        int length = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(0, 4));

        Assert.Equal(frame.Length - 4, length);
    }
}
