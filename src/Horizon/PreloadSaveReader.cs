using Microsoft.Data.Sqlite;
using ProtoBuf;
using Vintagestory.API.Server;
using Vintagestory.Common.Database;

namespace TerraVista;

internal static class PreloadSaveReader
{
    [ProtoContract]
    private sealed class MapProgress
    {
        [ProtoMember(4)] public EnumWorldGenPass Pass { get; set; }
    }

    // A mapchunk can be saved before worldgen finishes, or survive the loss of
    // an interior section. Check both tables in the same committed snapshot.
    internal static bool[] Check(string path,PreloadArea area,long first,int count,int layers)
    {
        var complete=new bool[count];
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=1 }.ToString());
        db.Open();
        using var tx=db.BeginTransaction(deferred:true);
        using var map=db.CreateCommand();
        map.Transaction=tx;
        map.CommandText="SELECT data FROM mapchunk WHERE position=$pos";
        var pos=map.Parameters.Add("$pos",SqliteType.Integer);
        using var sections=db.CreateCommand();
        sections.Transaction=tx;
        var keys=new SqliteParameter[layers];
        for (int y=0;y<layers;y++) keys[y]=sections.Parameters.Add("$y"+y,SqliteType.Integer);
        sections.CommandText="SELECT count(*) FROM chunk WHERE position IN ("+
            string.Join(',',keys.Select(k=>k.ParameterName))+")";
        for (int i=0;i<count;i++)
        {
            var p=area.Column(first+i);
            pos.Value=unchecked((long)ChunkPos.ToChunkIndex(p.X,0,p.Z));
            using (var reader=map.ExecuteReader())
            {
                if (!reader.Read()) continue;
                using var data=reader.GetStream(0);
                if (Serializer.Deserialize<MapProgress>(data).Pass<EnumWorldGenPass.PreDone) continue;
            }
            for (int y=0;y<layers;y++) keys[y].Value=unchecked((long)ChunkPos.ToChunkIndex(p.X,y,p.Z));
            complete[i]=(long)sections.ExecuteScalar()! == layers;
        }
        return complete;
    }
}
