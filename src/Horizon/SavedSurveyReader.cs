using System.Collections.Concurrent;
using System.Numerics;
using Microsoft.Data.Sqlite;
using ProtoBuf;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Common.Database;
using Vintagestory.Server;

namespace TerraVista;

// Indexed row ranges avoid issuing a voxel query for empty areas of the world.
// The worker holds at most one read transaction and one decoded section.
internal sealed class SavedSurveyReader : IDisposable
{
    // The native mapchunk contains several full height maps, snow, mod data
    // and scheduled updates. Only field 3 selects the physical survey rays.
    [ProtoContract]
    private sealed class RainSurface
    {
        [ProtoMember(3)] public ushort[] Heights { get; set; }=[];
    }
    private sealed record Job(SurveyRequest Request,byte[] Allowed,Action<SurveyReply> Done);
    private readonly BlockingCollection<Job> jobs=new(24);
    private readonly ICoreServerAPI api;
    private readonly ServerMain world;
    private readonly string path;
    private readonly int height;
    private readonly bool[] visible;
    private readonly byte[] priorities;
    public bool[] Visible=>visible;
    private readonly Thread thread;
    public SavedSurveyReader(ICoreServerAPI api)
    {
        this.api=api;
        world=(ServerMain)api.World; path=world.GetSaveFilepath(); height=world.BlockAccessor.MapSizeY;
        visible=WorldSurvey.VisibleBlocks(world.Blocks);
        priorities=SurveyVoxels.Priorities(world.Blocks);
        thread=new Thread(Run){Name="TerraVista saved horizon survey",IsBackground=true,Priority=ThreadPriority.BelowNormal};
        thread.Start();
    }

    public bool TryRead(SurveyRequest request,byte[] allowed,Action<SurveyReply> done)=>
        jobs.TryAdd(new(request,allowed,done));

    private void Run()
    {
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=path,Mode=SqliteOpenMode.ReadOnly,
            Pooling=false,DefaultTimeout=1}.ToString());
        var pool=new ChunkDataPool(32,world){CacheSize=64};
        var builders=Enumerable.Range(0,5).Select(_=>new SurveyVoxels.Builder?[WorldSurvey.Columns]).ToArray();
        bool reported=false;
        try
        {
            foreach (var job in jobs.GetConsumingEnumerable())
            {
                if (jobs.IsAddingCompleted) break;
                var r=job.Request;
                var reply=new SurveyReply {X=r.X,Z=r.Z,Ticket=r.Ticket,Step=r.Step};
                try
                {
                    if (db.State!=System.Data.ConnectionState.Open) db.Open();
                    using var tx=db.BeginTransaction(deferred:true);
                    byte[] absent=(byte[])job.Allowed.Clone();
                    reply.Samples=ReadPage(db,tx,pool,r.X/32,r.Z/32,job.Allowed,absent,r.Step,r.IncludeVoxels,
                        builders[BitOperations.Log2((uint)r.Step)],out var voxels);
                    reply.Voxels=voxels;
                    reply.Checked=job.Allowed;
                    if (absent.AsSpan().ContainsAnyExcept((byte)0)) reply.Missing=absent;
                }
                catch (Exception e)
                {
                    if (!reported) api.Logger.Warning("TerraVista could not survey the saved horizon: {0}",e.Message);
                    reported=true;
                }
                if (!jobs.IsAddingCompleted) api.Event.EnqueueMainThreadTask(()=>job.Done(reply),"terravista-survey-page");
            }
        }
        finally { pool.FreeAll(); }
    }

    private byte[]? ReadPage(SqliteConnection db,SqliteTransaction tx,ChunkDataPool pool,int cx,int cz,byte[] allowed,byte[] absent,int step,
        bool includeVoxels,SurveyVoxels.Builder?[] rowBuilders,out byte[]? voxels)
    {
        using var maps=Range(includeVoxels && step>1 ? "SELECT position,data FROM mapchunk WHERE position BETWEEN $a AND $b" :
            "SELECT position FROM mapchunk WHERE position BETWEEN $a AND $b");
        using var sections=Range("SELECT position,data FROM chunk WHERE position BETWEEN $a AND $b");
        byte[]? samples=null;
        voxels=null;
        var columns=includeVoxels ? new SurveyVoxels?[WorldSurvey.Count] : null;
        var builders=includeVoxels ? rowBuilders : null;
        var rays=new ulong[WorldSurvey.Columns];
        int columnBytes=WorldSurvey.ColumnSize(step), rayCount=WorldSurvey.Rays(step);
        for (int z=0;z<WorldSurvey.Columns && !jobs.IsAddingCompleted;z++)
        {
            int row=z*WorldSurvey.Columns;
            if (BitConverter.ToUInt32(allowed,row/8)==0) continue;
            SetRange(maps,0,z);
            uint remaining=0;
            using (var rows=maps.ExecuteReader())
                while (rows.Read())
                {
                    int x=(int)(rows.GetInt64(0)&(WorldSurvey.Columns-1));
                    absent[(row+x)>>3]&=(byte)~(1<<(x&7));
                    if (WorldSurvey.Has(allowed,row+x))
                    {
                        remaining|=1u<<x; rays[x]=rayCount>=64 ? ulong.MaxValue : (1UL<<rayCount)-1;
                        if (builders!=null)
                        {
                            if (builders[x]?.Step!=step) builders[x]=new(step);
                            else builders[x]!.Reset();
                            if (step>1)
                            {
                                using var data=rows.GetStream(1);
                                var heights=Serializer.Deserialize<RainSurface>(data).Heights;
                                if (heights.Length!=1024)
                                {
                                    remaining&=~(1u<<x);
                                    allowed[(row+x)>>3]&=(byte)~(1<<(x&7));
                                    continue;
                                }
                                builders[x]!.SelectProfiles(heights);
                            }
                        }
                    }
                }
            if (remaining==0) continue;
            uint present=remaining;
            if (!includeVoxels) samples??=new byte[WorldSurvey.PageSize(step)];
            for (int cy=(height-1)/32;cy>=0 && remaining!=0;cy--)
            {
                SetRange(sections,cy,z);
                uint missing=remaining;
                using var rows=sections.ExecuteReader();
                while (rows.Read())
                {
                    int x=(int)(rows.GetInt64(0)&(WorldSurvey.Columns-1));
                    uint bit=1u<<x;
                    if ((remaining&bit)==0) continue;
                    if (!SavedSurfaceReader.SampleSection(pool,(byte[])rows[1],cy,height,visible,
                            ref rays[x],samples==null ? Span<byte>.Empty : samples.AsSpan((row+x)*columnBytes),step,builders?[x],priorities)) continue;
                    missing&=~bit;
                    if (!includeVoxels && rays[x]==0) remaining&=~bit;
                }
                // A missing upper section cannot certify the surface below it.
                remaining&=~missing;
                while (missing!=0)
                {
                    int x=BitOperations.TrailingZeroCount(missing); missing&=missing-1;
                    int i=row+x;
                    allowed[i>>3]&=(byte)~(1<<(i&7));
                    samples?.AsSpan(i*columnBytes,columnBytes).Clear();
                }
            }
            if (columns!=null)
                for (int x=0;x<WorldSurvey.Columns;x++)
                {
                    if ((present&(1u<<x))!=0 && WorldSurvey.Has(allowed,row+x) && builders![x]!=null)
                    {
                        columns[row+x]=builders[x]!.Finish(maximum:height);
                    }
                }
        }
        if (columns!=null && Array.Exists(columns,c=>c!=null)) voxels=SurveyVoxels.Encode(columns,step);
        return samples!=null && samples.AsSpan().ContainsAnyExcept((byte)0) ? samples : null;

        SqliteCommand Range(string sql)
        {
            var cmd=db.CreateCommand(); cmd.Transaction=tx; cmd.CommandText=sql;
            cmd.Parameters.Add("$a",SqliteType.Integer); cmd.Parameters.Add("$b",SqliteType.Integer);
            cmd.Prepare(); return cmd;
        }
        void SetRange(SqliteCommand cmd,int y,int z)
        {
            uint mask=BitConverter.ToUInt32(allowed,z*WorldSurvey.Columns/8);
            int firstX=BitOperations.TrailingZeroCount(mask),lastX=31-BitOperations.LeadingZeroCount(mask);
            long first=unchecked((long)ChunkPos.ToChunkIndex(cx,y,cz+z));
            cmd.Parameters[0].Value=first+firstX; cmd.Parameters[1].Value=first+lastX;
        }
    }

    public void Dispose() { jobs.CompleteAdding(); thread.Join(); jobs.Dispose(); }
}
