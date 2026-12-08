using ProtoBuf;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Server;

namespace TerraVista;

internal sealed class ServerPreload(ICoreServerAPI api,HorizonServerConfig config)
{
    private const string SaveKey="terravista-preload-v1";
    private PreloadArea? area;
    private sealed record Pending(ColumnPos Pos,long Sent);
    private readonly Dictionary<long,Pending> pending=[];
    private readonly HashSet<long> ready=[];
    private long next;
    private Task<bool[]>? saveCheck;
    private PreloadArea? checkedArea;
    private long firstChecked;
    private int checkCount;
    private bool checkFailed;

    public void Register()
    {
        api.Event.SaveGameLoaded+=Restore;
        api.Event.GameWorldSave+=Save;
        var commands=api.ChatCommands.Create("terravista").RequiresPrivilege(Privilege.controlserver)
            .WithDescription("Manage server terrain preloading.").BeginSubCommand("preload")
            .WithDescription("Preload real terrain from the map centre.");
        commands.HandleWith(_=>Status()).BeginSubCommand("start")
            .WithDescription("Start or resume the full map, or a square of the given radius in blocks.")
            .WithArgs(api.ChatCommands.Parsers.OptionalInt("radiusBlocks"))
            .HandleWith(args=>Start((int)args[0])).EndSubCommand()
            .BeginSubCommand("stop").WithDescription("Pause preloading at its current checkpoint.")
            .HandleWith(_=>Pause()).EndSubCommand()
            .BeginSubCommand("status").WithDescription("Show completed and in-flight columns.")
            .HandleWith(_=>Status()).EndSubCommand();
    }

    private void Restore()
    {
        area=api.WorldManager.SaveGame.GetData<PreloadArea?>(SaveKey,null);
        if (area==null) return;
        if (area.Width!=api.WorldManager.MapSizeX/32 || area.Length!=api.WorldManager.MapSizeZ/32 ||
            area.Radius<0 || area.Completed<0 || area.Completed>area.Total) { area=null; return; }
        if (!config.GenerateMissingColumns) area.Active=false;
        next=area.Completed;
    }
    private void Save()
    {
        if (area!=null) api.WorldManager.SaveGame.StoreData(SaveKey,area);
    }
    private TextCommandResult Start(int blocks)
    {
        if (!config.GenerateMissingColumns) return TextCommandResult.Error("Enable GenerateMissingColumns in terravista-server.json first.");
        if (blocks<0) return TextCommandResult.Error("Use a positive radius in blocks, or 0 for the full map.");
        int radius=(int)(((long)blocks+31)/32);
        if (area==null || area.Radius!=radius)
        {
            if (area?.Active==true) return TextCommandResult.Error("Stop the current preload before starting a different area.");
            area=new() { Width=api.WorldManager.MapSizeX/32,Length=api.WorldManager.MapSizeZ/32,Radius=radius };
            pending.Clear(); ready.Clear(); next=0;
        }
        area.Active=area.Completed<area.Total;
        Save();
        return Status();
    }
    private TextCommandResult Pause()
    {
        if (area!=null) { area.Active=false; Save(); }
        return Status();
    }
    private PreloadState State => area == null ? PreloadState.Idle : area.Completed == area.Total ? PreloadState.Complete :
        area.Active ? PreloadState.Running : PreloadState.Paused;

    private TextCommandResult Status() => TextCommandResult.Success(area==null ? "TerraVista preload idle." :
        $"TerraVista preload {State.ToString().ToLowerInvariant()}: {area.Completed}/{area.Total} columns, {pending.Count} in flight.");

    internal PreloadProgress Handle(PreloadAction action, int radiusBlocks, bool canManage)
    {
        string? error = null;
        if (action != PreloadAction.Status)
        {
            if (!canManage) error = "preload-denied";
            else if (action is not (PreloadAction.Start or PreloadAction.Pause)) error = "preload-unsupported";
            else if (action == PreloadAction.Start && !config.GenerateMissingColumns) error = "preload-disabled";
            else if (action == PreloadAction.Start && radiusBlocks < 0) error = "preload-invalid-radius";
            else if (action == PreloadAction.Start && area?.Active == true &&
                (long)((radiusBlocks + 31L) / 32) != area.Radius) error = "preload-busy";
            else if (action == PreloadAction.Start) Start(radiusBlocks);
            else Pause();
        }
        return new PreloadProgress
        {
            State = State, Completed = area?.Completed ?? 0,
            Total = area?.Total ?? (long)(api.WorldManager.MapSizeX / 32) * (api.WorldManager.MapSizeZ / 32),
            InFlight = pending.Count, RadiusBlocks = (int)Math.Min(int.MaxValue, (area?.Radius ?? 0) * 32L),
            GenerationEnabled = config.GenerateMissingColumns, Error = error
        };
    }

    public void Tick(long now,int available)
    {
        if (area==null || !area.Active && pending.Count==0) return;
        var world=api.WorldManager;
        int slots=Math.Min(available,config.ConcurrentColumns);
        int queueLimit=api.World.AllOnlinePlayers.Length==0 ? 96 : Math.Max(4,config.ConcurrentColumns*8);
        int layers=(world.MapSizeY+31)/32;
        bool Loaded(ColumnPos p)
        {
            if (world.GetMapChunk(p.X,p.Z) is not {CurrentPass:>=EnumWorldGenPass.PreDone}) return false;
            for (int y=0;y<layers;y++) if (world.GetChunk(p.X,y,p.Z)==null) return false;
            return true;
        }
        foreach (var (index,job) in pending.ToArray())
        {
            var p=job.Pos;
            if (Loaded(p))
            {
                pending.Remove(index); ready.Add(index);
            }
            else if (area.Active && available>0 && now-job.Sent>=60000 && world.CurrentGeneratingChunkCount<queueLimit)
            {
                world.LoadChunkColumn(p.X,p.Z,false);
                pending[index]=job with {Sent=now};
            }
        }
        while (ready.Remove(area.Completed)) area.Completed++;
        // Saved columns use no worldgen slots. Bound both the save work and the
        // server-thread bookkeeping, even when the entire map is already on disk.
        if (area.Active && next<area.Total)
        {
            if (saveCheck is {IsCompleted:false}) return;
            if (saveCheck?.IsFaulted==true)
            {
                api.Logger.Warning("TerraVista preload will verify columns through the world loader: {0}",
                    saveCheck.Exception!.GetBaseException().Message);
                checkFailed=true;
                saveCheck=null;
                checkedArea=null;
                firstChecked=0;
                checkCount=0;
            }
            if (!checkFailed && (checkedArea!=area || next>=firstChecked+checkCount))
            {
                var region=area;
                long first=next;
                int count=(int)Math.Min(128,area.Total-next);
                string path=((ServerMain)api.World).GetSaveFilepath();
                checkedArea=region; firstChecked=first; checkCount=count;
                saveCheck=Task.Run(()=>PreloadSaveReader.Check(path,region,first,count,layers));
                return;
            }
            long until=checkFailed ? Math.Min(area.Total,next+128) : firstChecked+checkCount;
            var saved=saveCheck?.Result;
            while (next<until && next-area.Completed<128)
            {
                var p=area.Column(next);
                if (saved?[(int)(next-firstChecked)]==true || Loaded(p))
                {
                    ready.Add(next++);
                    while (ready.Remove(area.Completed)) area.Completed++;
                    continue;
                }
                if (pending.Count>=slots || world.CurrentGeneratingChunkCount>=queueLimit) break;
                pending.Add(next++,new(p,now));
                world.LoadChunkColumn(p.X,p.Z,false);
            }
        }
        if (area.Active && area.Completed==area.Total)
        {
            area.Active=false; saveCheck=null; checkedArea=null; firstChecked=0; checkCount=0; Save();
            api.Logger.Notification("TerraVista preload complete: {0} columns.",area.Total);
        }
    }
}

internal enum PreloadAction { Status, Start, Pause }
internal enum PreloadState { Idle, Running, Paused, Complete }

[ProtoContract]
internal sealed class PreloadProgress
{
    [ProtoMember(1)] public PreloadState State { get; set; }
    [ProtoMember(2)] public long Completed { get; set; }
    [ProtoMember(3)] public long Total { get; set; }
    [ProtoMember(4)] public int InFlight { get; set; }
    [ProtoMember(5)] public int RadiusBlocks { get; set; }
    [ProtoMember(6)] public bool GenerationEnabled { get; set; }
    [ProtoMember(7)] public string? Error { get; set; }
}
