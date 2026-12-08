using ProtoBuf;

namespace TerraVista;

[ProtoContract]
internal sealed class SurfaceRequest
{
    [ProtoMember(1)] public int X { get; set; }
    [ProtoMember(2)] public int Z { get; set; }
    [ProtoMember(3)] public bool Detailed { get; set; }
    [ProtoMember(4)] public int RayVersion { get; set; }
    [ProtoMember(5)] public bool Background { get; set; }
}

[ProtoContract]
internal sealed class SurfaceReply
{
    [ProtoMember(1)] public int X { get; set; }
    [ProtoMember(2)] public int Z { get; set; }
    [ProtoMember(3)] public int Source { get; set; }
    [ProtoMember(4)] public byte[]? Samples { get; set; }
    [ProtoMember(5)] public int Limit { get; set; }
    [ProtoMember(6)] public byte[]? Climate { get; set; }
    [ProtoMember(7)] public byte[]? Skylight { get; set; }
    [ProtoMember(8)] public byte[]? Coarse { get; set; }
}

[ProtoContract]
internal sealed class SurfacePatchRequest
{
    [ProtoMember(1)] public int X { get; set; }
    [ProtoMember(2)] public int Z { get; set; }
    [ProtoMember(3)] public ulong DetailMask { get; set; }
    [ProtoMember(4)] public long Ticket { get; set; }
    [ProtoMember(5)] public int RayVersion { get; set; }
    [ProtoMember(6)] public ulong SkipMask { get; set; }
}

[ProtoContract]
internal sealed class OceanSurface
{
    [ProtoMember(1)] public int Offset { get; set; }
    [ProtoMember(2)] public int Top { get; set; }
    [ProtoMember(3)] public int Block { get; set; }
}

[ProtoContract]
internal sealed class SurfacePatchReply
{
    [ProtoMember(1)] public int X { get; set; }
    [ProtoMember(2)] public int Z { get; set; }
    [ProtoMember(3)] public int Limit { get; set; }
    [ProtoMember(4)] public List<SurfaceReply> Columns { get; set; }=[];
    [ProtoMember(5)] public bool More { get; set; }
    // Set on the last packet. These columns exist on disk and still need the
    // engine to complete generation before we can send their surface.
    [ProtoMember(6)] public ulong IncompleteMask { get; set; }
    [ProtoMember(7)] public List<OceanSurface> Oceans { get; set; }=[];
    [ProtoMember(8)] public bool OceanSurvey { get; set; }
    [ProtoMember(9)] public ulong TerrainMask { get; set; }
    [ProtoMember(10)] public byte[]? Climate { get; set; }
    [ProtoMember(11)] public ulong UnreadMask { get; set; }
    [ProtoMember(12)] public long Ticket { get; set; }
    [ProtoMember(13)] public ulong AbsentMask { get; set; }
    [ProtoMember(14)] public bool GeneratesMissing { get; set; }
}

