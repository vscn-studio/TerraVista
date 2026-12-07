using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace TerraVista;

internal sealed class HorizonMapLayer(ICoreAPI api, IWorldMapManager sink) : MapLayer(api,sink)
{
    private readonly ICoreClientAPI client=(ICoreClientAPI)api;
    private readonly WorldMapManager manager=(WorldMapManager)sink;
    private readonly Dictionary<ColumnPos,MultiChunkMapComponent> tiles=[];
    private static readonly MapPalette Accurate=new(null,0);
    private MapPalette? parchment, style;
    private MapArea area;
    private SurfaceMap? cache;
    private ChunkMapLayer? terrain;
    private TerraVistaSystem? system;
    public override string Title => "Terrain";
    public override string LayerGroupCode => "terrain";
    public override EnumMapAppSide DataSide => EnumMapAppSide.Client;
    public override bool RequireChunkLoaded => false;

    public override void OnLoaded()
    {
        system=client.ModLoader.GetModSystem<TerraVistaSystem>();
        terrain=manager.MapLayers.OfType<ChunkMapLayer>().FirstOrDefault();
    }

    public override void OnTick(float dt)
    {
        var next=system?.Stream?.Map;
        if (!manager.IsOpened || !Active || terrain?.Active!=true || next==null ||
            client.World.Player.Entity.Pos.Dimension!=0 || !manager.mapAllowedClient() ||
            manager.worldMapDlg.SingleComposer?.GetElement("mapElem") is not GuiElementMap map)
        {
            if (cache!=null) Clear();
            return;
        }
        bool accurate=client.World.Config.GetAsBool("colorAccurateWorldmap") ||
            Array.IndexOf(client.World.Player.Privileges,"colorAccurateWorldmap")>=0;
        var palette=accurate ? Accurate : parchment??=new(
            terrain.block2Color.Select(index=>terrain.colorsByCode.GetValueAtIndex(index)).ToArray(),terrain.colorsByCode["wateredge"]);
        if (cache!=next || style!=palette) { Clear(); cache=next; style=palette; }
        var bounds=map.CurrentBlockViewBounds;
        var world=client.World.BlockAccessor;
        int Page(double coordinate,int extent,bool end) => Math.Clamp(
            (int)(end ? Math.Ceiling(coordinate/SurfaceMap.Size) : Math.Floor(coordinate/SurfaceMap.Size)),0,(extent+SurfaceMap.Size-1)/SurfaceMap.Size);
        var visible=new MapArea(Page(bounds.X1,world.MapSizeX,false),Page(bounds.Z1,world.MapSizeZ,false),
            Page(bounds.X2,world.MapSizeX,true),Page(bounds.Z2,world.MapSizeZ,true));
        if (visible!=area)
        {
            foreach (var p in tiles.Keys.Where(p=>!visible.Contains(p)).ToArray()) Remove(p);
            area=visible;
            next.SetView(area,palette);
        }
        for (int i=0;i<4 && next.TryTake(out var page,out var pixels);i++)
        {
            if (pixels==null) { Remove(page); continue; }
            if (!tiles.TryGetValue(page,out var tile))
            {
                var origin=new FastVec2i(page.X*SurfaceMap.Columns,page.Z*SurfaceMap.Columns);
                tiles[page]=tile=new MultiChunkMapComponent(client,origin) {
                    Texture=new LoadedTexture(client,0,SurfaceMap.Size,SurfaceMap.Size)};
            }
            client.Render.LoadOrUpdateTextureFromRgba(pixels, false, 0, ref tile.Texture);
        }
    }

    public override void Render(GuiElementMap map,float dt)
    {
        if (Active && terrain?.Active==true && cache!=null && client.World.Player.Entity.Pos.Dimension==0)
            foreach (var tile in tiles.Values) tile.Render(map,dt);
    }

    private void Remove(ColumnPos page)
    {
        if (tiles.Remove(page,out var old)) old.ActuallyDispose();
    }

    private void Clear()
    {
        cache?.SetView(default,null);
        cache=null; area=default; style=null;
        foreach (var tile in tiles.Values) tile.ActuallyDispose();
        tiles.Clear();
    }
    public override void OnMapClosedClient() => Clear();
    public override void Dispose() => Clear();
}
