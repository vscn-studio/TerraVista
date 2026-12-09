using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Common;

namespace TerraVista;

internal static class SurfaceCapture
{
    // Sand and gravel use a JSON cube with quarter-turn texture variants.
    // A layer, offset, overlay or alternate silhouette needs its actual model.
    internal static bool UsesCubeFaces(Block block)
    {
        if (block.DrawType is EnumDrawType.Cube or EnumDrawType.TopSoil or EnumDrawType.Transparent or EnumDrawType.Liquid) return true;
        return block.BlockMaterial is EnumBlockMaterial.Sand or EnumBlockMaterial.Gravel && HasCubeShape(block,false);
    }
    // Glacier ice uses a six-sided model inset by 0.006/16 blocks. In the
    // subpixel LOD its exterior fits a terrain face. Detailed meshes keep the inset.
    internal static bool UsesFarIceFaces(Block block)=>block.BlockMaterial==EnumBlockMaterial.Ice && HasCubeShape(block,true);

    private static bool HasCubeShape(Block block,bool inset)
    {
        if (block.DrawType!=EnumDrawType.JSON || block.RandomDrawOffset!=0 || block.RandomSizeAdjust!=0 ||
            block.Shape is not {} shape || !UnitCube(shape)) return false;
        return shape.Alternates==null || Array.TrueForAll(shape.Alternates,UnitCube);

        bool UnitCube(CompositeShape s) => s.Base is {Domain:"game"} source &&
            (inset ? source.Path is "block/basic/cube-nozfight" or "shapes/block/basic/cube-nozfight.json" :
                source.Path is "block/basic/cube" or "shapes/block/basic/cube.json") &&
            s.Scale==1 && s.rotateX==0 && s.rotateY%90==0 && s.rotateZ==0 && s.offsetX==0 && s.offsetY==0 && s.offsetZ==0 &&
            !s.VoxelizeTexture && s.Overlays is not {Length:>0} && s.SelectiveElements is not {Length:>0} &&
            s.IgnoreElements is not {Length:>0};
    }
    private static bool Available(IWorldChunk? chunk) =>
        chunk != null && !chunk.Disposed && chunk is not IClientChunk { LoadedFromServer: false };

    // Rain and terrain heights are only hints. Use native solid AND liquid
    // occupancy to skip the sky. A missing section cannot certify empty sky.
    internal static int HighestSection(int mapHeight, int hint, System.Func<int,IWorldChunk?> getChunk,NativeCaptureAccess? access=null)
    {
        int floor=Math.Clamp(hint,0,mapHeight-1)>>5;
        for (int cy=(mapHeight-1)>>5;cy>floor;cy--)
        {
            var chunk=getChunk(cy);
            if (!Available(chunk)) return -1;
            if (chunk is WorldChunk { Empty:true, blocksCompressed:[0,0,0,0], fluidsCompressed:[0,0,0,0] } packed &&
                packed.IsPacked()) continue;
            if(!TryRead(chunk!,access,out var read)) return -2;
            using(read)
            {
                // Palette entry zero is air. A previously used non-air entry
                // can only cause an extra scan; the live Empty flag can be stale.
                if (!read.Empty) return cy;
            }
        }
        return floor;
    }

    private static bool AirPalette(IChunkBlocks blocks) => blocks is ChunkData data &&
        (data.blocksLayer?.paletteCount ?? 0)<=1 && (data.fluidsLayer?.paletteCount ?? 0)<=1;

    private readonly struct BlockRead(IWorldChunk? chunk,NativeCaptureAccess.Lease native) : IDisposable
    {
        public bool Empty=>chunk!=null ? AirPalette(chunk.Data) : native.Empty;
        public int Block(int index)=>chunk!=null ? chunk.Data is ChunkData data ?
            data.GetBlockIdUnsafe(index,BlockLayersAccess.Default) : chunk.Data[index] : native.Block(index);
        public void Copy(Span<int> target,int offset=0)
        { if(chunk!=null) CopyBlocks(chunk.Data,target,offset); else native.Copy(target,offset); }
        public void Dispose() { if(chunk!=null) chunk.ReleaseBlockReadLock(); else native.Dispose(); }
    }

    private static bool TryRead(IWorldChunk chunk,NativeCaptureAccess? access,out BlockRead read)
    {
        if(access==null) { chunk.AcquireBlockReadLock(); read=new(chunk,default); return true; }
        access.Stage("chunk-read-lock");
        if(access.TryAcquire(chunk,out var native)) { read=new(null,native); return true; }
        read=default; return false;
    }

    // Called while the chunk's solid and fluid layers are read-locked.
    private static void CopyBlocks(IChunkBlocks data,Span<int> ids,int offset=0)
    {
        if (data is ChunkData native)
        {
            var solid=native.blocksLayer;
            var fluid=native.fluidsLayer;
            var single=(solid?.paletteCount??0)<=1 ? fluid : (fluid?.paletteCount??0)<=1 ? solid : null;
            if (single?.palette!=null)
            {
                for (int i=0;i<ids.Length;i++) ids[i]=single.GetUnsafe(offset+i);
                return;
            }
            for (int i=0;i<ids.Length;i++) ids[i]=native.GetBlockIdUnsafe(offset+i,BlockLayersAccess.Default);
        }
        else for (int i=0;i<ids.Length;i++) ids[i]=data[offset+i];
    }

    private static byte[] ReadSunlight(IChunkLight light)
    {
        var sky=new byte[32768];
        if (light is ChunkData {lightLayer:{} layer})
        {
            layer.readWriteLock.AcquireReadLock();
            try
            {
                if (layer.palette!=null)
                    for (int i=0;i<sky.Length;i++) sky[i]=(byte)(layer.GetUnsafe(i)&31);
            }
            finally { layer.readWriteLock.ReleaseReadLock(); }
        }
        else for (int i=0;i<sky.Length;i++) sky[i]=(byte)light.GetSunlight(i);
        return sky;
    }

    // Use a finished terrain pass's water voxels only in a wholly submerged
    // column. The height maps alone cannot distinguish a shoreline from a lake.
    internal static bool IsDeepSeaLevel(ushort[]? rain,ushort[]? terrain,int maxY,int seaLevel)
    {
        int surface=seaLevel-1;
        if (surface<4 || maxY!=surface || rain?.Length!=1024 || terrain?.Length!=1024) return false;
        for (int i=0;i<1024;i++)
            if (rain[i]!=surface || terrain[i]>surface-4) return false;
        return true;
    }

    internal static int UniformWater(int localY,System.Func<int,int,int> blockAt)
    {
        int start=localY<<10;
        int id=blockAt(start,BlockLayersAccess.Fluid);
        if (id<=0) return 0;
        for (int i=start;i<start+1024;i++)
            if (blockAt(i,BlockLayersAccess.Solid)!=0 || blockAt(i,BlockLayersAccess.Fluid)!=id) return 0;
        for (int i=start+1024;i<32768;i++)
            if (blockAt(i,BlockLayersAccess.Default)!=0) return 0;
        return id;
    }

    // Unknown cells are transparent until a later engine pass supplies their voxels.
    internal static int VerifyTerrain(SurfaceColumn column, ushort[]? rain, ushort[]? terrain,
        int seaLevel, System.Func<int,bool> fullWater, System.Func<int,bool> naturalGround,
        System.Func<int,bool> dryShoreCap)
    {
        if (rain?.Length != 1024 || terrain?.Length != 1024) return 0;
        int verified=0;
        for (int i = 0; i < 1024; i++)
        {
            var point = column.Sample(i & 31, i >> 5);
            int y = (int)point.Height - 1;
            bool matches;
            if (point.Material < 0)
                matches=point.Height==seaLevel && rain[i]==y && terrain[i]<y && fullWater(-point.Material);
            else
                matches=naturalGround(point.Material) &&
                    (y==terrain[i] && (y>=seaLevel-1 ? rain[i]>=y : rain[i]==y) ||
                     y==seaLevel-2 && terrain[i]==y+1 && rain[i]>=y+1 && dryShoreCap(i));
            if (matches) verified++;
            else column.ClearSample(i);
        }
        return verified;
    }

    public static SurfaceColumn? Read(IWorldAccessor world, ColumnPos pos, IMapChunk? map,
        System.Func<int, IWorldChunk?> getChunk, SurfaceSource source, ICoreClientAPI? client = null, bool includeVolume=true,bool privateChunks=false) =>
        Read(world.BlockAccessor.MapSizeY, world.Blocks, pos, map, getChunk, source, client, includeVolume, privateChunks);

    internal static SurfaceColumn? Read(int mapHeight, IList<Block> blocks, ColumnPos pos, IMapChunk? map,
        System.Func<int, IWorldChunk?> getChunk, SurfaceSource source, ICoreClientAPI? client = null, bool includeVolume=true,bool privateChunks=false)
        => ReadSteps(mapHeight,blocks,pos,map,getChunk,source,client,includeVolume,privateChunks,false).FirstOrDefault();

    // The client may pause between sections or rows. Only complete columns
    // are published, and every chunk read lock is released before yielding.
    internal static IEnumerable<SurfaceColumn?> ReadSteps(int mapHeight,IList<Block> blocks,ColumnPos pos,IMapChunk? map,
        System.Func<int,IWorldChunk?> getChunk,SurfaceSource source,ICoreClientAPI? client,bool includeVolume=true,bool privateChunks=false,bool sliced=true,
        NativeCaptureAccess? access=null)
    {
        if (map?.RainHeightMap is not { Length: 1024 } rain) yield break;
        access?.Stage("height-hints");
        var column = new SurfaceColumn(source);
        var chunks = new IWorldChunk?[(mapHeight + 31) / 32];
        var blockPos = new BlockPos(0);
        var palette = new Dictionary<int, int>();
        int minY = rain.Min();
        if (map.WorldGenTerrainHeightMap is { Length: 1024 } terrain) minY = Math.Min(minY,terrain.Min());
        int first = Math.Max(0,(minY - 24) >> 5);
        IWorldChunk? Layer(int cy)
        { if(chunks[cy]!=null) return chunks[cy]; access?.Stage("chunk-lookup"); return chunks[cy]=getChunk(cy); }
        int last;
        while((last=HighestSection(mapHeight,Math.Max((int)map.YMax,rain.Max()),Layer,access))==-2) yield return null;
        if (last<0) yield break;
        // The wire format holds sixteen sections. On the client a taller band
        // is a temporary snapshot for the cache worker, never a live chunk.
        bool tall=last-first>=VoxelVolume.MaxSections;
        if (last>=first && includeVolume && (!tall || sliced))
        {
            var sections = new VoxelVolume.Section[last-first+1];
            int[] ids = System.Buffers.ArrayPool<int>.Shared.Rent(32768);
            try
            {
                for (int cy = first; cy <= last; cy++)
                {
                    if (sliced) yield return null;
                    var c = Layer(cy);
                    if (!Available(c))
                    {
                        if (sliced && source==SurfaceSource.Observed) yield break;
                        break;
                    }
                    bool empty;
                    bool sliceCopy=sliced && (client!=null || access!=null);
                    BlockRead read;
                    while(!TryRead(c!,access,out read)) { if(!Available(c)) yield break; yield return null; }
                    using(read)
                    {
                        empty=read.Empty;
                        if(!sliceCopy && !empty) read.Copy(ids.AsSpan(0,32768));
                    }
                    if(empty) { sections[cy-first]=new([0],[],0); continue; }
                    if(sliceCopy)
                    {
                        // Never hold a native block lock while packing or across
                        // a yield. Client dirty events invalidate a sliced copy.
                        for(int offset=0;offset<32768;offset+=8192)
                        {
                            yield return null;
                            if(!Available(c)) yield break;
                            while(!TryRead(c!,access,out read)) { if(!Available(c)) yield break; yield return null; }
                            using(read) { access?.Stage("copy-blocks"); read.Copy(ids.AsSpan(offset,8192),offset); }
                        }
                        yield return null;
                    }
                    // Packing only touches the private snapshot; it must not
                    // make native chunk updates wait on palette construction.
                    if (tall && mapHeight-cy*32<32) Array.Clear(ids,(mapHeight-cy*32)*1024,((cy+1)*32-mapHeight)*1024);
                    access?.Stage("pack-section");
                    VoxelVolume.Section section;
                    if(sliced)
                    {
                        using var packing=new VoxelVolume.Section.Packing(ids.AsMemory(0,32768));
                        while(!packing.Step()) { yield return null; access?.Stage("pack-section"); }
                        section=packing.Result!;
                    }
                    else section=VoxelVolume.Section.Pack(ids.AsSpan(0,32768));
                    if(sliced) yield return null;
                    if (!tall && section.Palette.Any(id=>(uint)id<blocks.Count &&
                        blocks[id].BlockMaterial is EnumBlockMaterial.Leaves or EnumBlockMaterial.Plant) &&
                        c!.Lighting is {IsNull:false} light)
                    {
                        if(access==null) section.Sky=ReadSunlight(light);
                        else
                        {
                            var sky=new byte[32768];
                            for(int offset=0;offset<sky.Length;offset+=8192)
                            {
                                yield return null;
                                NativeCaptureAccess.Lease lighting;
                                while(!access.TryAcquire(c!,out lighting,true)) { if(!Available(c)) yield break; yield return null; }
                                using(lighting) { access.Stage("copy-sunlight"); lighting.CopyLight(sky.AsSpan(offset,8192),offset); }
                            }
                            section.Sky=sky;
                        }
                    }
                    sections[cy-first] = section;
                }
                if (sections[^1] != null) column.Volume = new(first,sections);
            }
            finally { System.Buffers.ArrayPool<int>.Shared.Return(ids); }
        }
        var layers=new IChunkBlocks?[chunks.Length];
        using var extra=access!=null ? new NativeCaptureAccess.ExtraSections(access) : null;
        int ReadId(int x,int y,int z)
        {
            if ((uint)y >= mapHeight) return -1;
            if (column.Volume is {} volume && y>=volume.Bottom && y<volume.Top) return volume.Get(x,y,z);
            var chunk=Layer(y>>5);
            if (chunk==null || chunk.Disposed || chunk is IClientChunk {LoadedFromServer:false}) return -1;
            if(extra!=null) return extra.TryBlock(chunk,((y&31)*32+z)*32+x,out int id) ? id : -2;
            if (privateChunks)
            {
                if (layers[y>>5]==null) { chunk.Unpack(); layers[y>>5]=chunk.Data; }
                if (layers[y>>5] is ChunkData data) return data.GetBlockIdUnsafe(((y&31)*32+z)*32+x,BlockLayersAccess.Default);
            }
            return chunk.UnpackAndReadBlock(((y&31)*32+z)*32+x,BlockLayersAccess.Default);
        }
        int Color(int id,int x,int y,int z)
        {
            if (palette.TryGetValue(id,out int rgb)) return rgb;
            var block=blocks[id];
            blockPos.Set(pos.X*32+x,y,pos.Z*32+z);
            access?.Stage("surface-color");
            rgb=client==null || block.BlockMaterial==EnumBlockMaterial.Water
                ? MaterialColor(block) : access!=null ? CachedColor(block,client.BlockTextureAtlas.Positions) :
                    ColorUtil.ReverseColorBytes(block.GetColor(client,blockPos));
            return palette[id]=rgb;
        }
        const int topCount=32*32;
        int[] tops=System.Buffers.ArrayPool<int>.Shared.Rent(topCount);
        try
        {
            Array.Fill(tops,-1,0,topCount);
            bool survey=source==SurfaceSource.TerrainSnapshot;
            int remaining=topCount;
            int[]? scanIds=sliced ? System.Buffers.ArrayPool<int>.Shared.Rent(32768) : null;
            try
            {
                for (int cy = last; cy >= 0 && remaining > 0; cy--)
                {
                    int high = Math.Min(31, mapHeight-1 - cy * 32);
                    if (column.Volume is {} volume && cy >= volume.First && cy < volume.First + volume.Sections.Length)
                    {
                        var section = volume.Sections[cy-volume.First];
                        if (section.Palette is [0]) continue;
                        access?.Stage("scan-tops");
                        if (!sliced) remaining-=FindTops(tops.AsSpan(0,topCount),cy,high,section.Get);
                        else
                        {
                            for(int scanStart=0;scanStart<topCount && remaining>0;scanStart+=128)
                            {
                                yield return null;
                                int count=Math.Min(128,topCount-scanStart);
                                remaining-=FindTopsBatch(tops,cy,high,section,scanStart,count);
                            }
                        }
                        continue;
                    }
                    var chunk = Layer(cy);
                    if (chunk == null || chunk.Disposed || chunk is IClientChunk { LoadedFromServer: false })
                    {
                        if (survey) break;
                        yield break;
                    }
                    BlockRead read;
                    while(!TryRead(chunk,access,out read)) { if(!Available(chunk)) yield break; yield return null; }
                    bool empty;
                    using(read)
                    {
                        empty=read.Empty;
                        if (!empty)
                        {
                            access?.Stage("scan-tops");
                            if(sliced) read.Copy(scanIds!.AsSpan(0,32768));
                            else remaining-=FindTops(tops.AsSpan(0,topCount),cy,high,read.Block);
                        }
                    }
                    if(empty) continue;
                    if(sliced)
                        for(int scanStart=0;scanStart<topCount && remaining>0;scanStart+=128)
                        {
                            yield return null;
                            int count=Math.Min(128,topCount-scanStart);
                            remaining-=FindTopsBatch(tops,cy,high,scanIds!,scanStart,count);
                        }
                }
            }
            finally { if(scanIds!=null) System.Buffers.ArrayPool<int>.Shared.Return(scanIds); }
            static bool Cover(Block block) => block.BlockMaterial is EnumBlockMaterial.Leaves or EnumBlockMaterial.Wood or EnumBlockMaterial.Plant ||
                block.DrawType!=EnumDrawType.Empty && !UsesCubeFaces(block);
            int i = 0;
            for (int z = 0; z < 32; z += SurfaceColumn.Step)
            for (int x = 0; x < 32; x += SurfaceColumn.Step, i++)
            {
                if (sliced && (i&127)==0) yield return null;
                access?.Stage("surface-scan");
                int y = tops[i];
                if (y < 0) continue;
                int id;
                while((id=ReadId(x,y,z))==-2) yield return null;
                if (id <= 0 || id >= blocks.Count)
                {
                    if (survey) continue;
                    yield break;
                }
                if (Cover(blocks[id]))
                {
                    int top=y+1, topId=id, bottom=y, ground=-1;
                    (int Id,int Top,int Length) wood=default,foliage=default;
                    int runId=0,runTop=0;
                    bool contiguous=true;
                    int scannedBelow=0;
                    for (int below=y-1;below>=0;below--)
                    {
                        if(sliced && (scannedBelow++&63)==0) yield return null;
                        int next;
                        while((next=ReadId(x,below,z))==-2) yield return null;
                        if (next<0)
                        {
                            if (!survey) yield break;
                            break;
                        }
                        if (next>0 && next<blocks.Count)
                        {
                            if (!Cover(blocks[next])) { ground=below; id=next; break; }
                            if (contiguous && next==topId) { bottom=below; continue; }
                            if (next!=runId) { runId=next; runTop=below+1; }
                            int length=runTop-below;
                            var material=blocks[next].BlockMaterial;
                            if (material==EnumBlockMaterial.Wood && length>wood.Length) wood=(next,runTop,length);
                            if (material is EnumBlockMaterial.Leaves or EnumBlockMaterial.Plant && length>foliage.Length)
                                foliage=(next,runTop,length);
                        }
                        else runId=0;
                        contiguous=false;
                    }
                    if (survey && ground<0) continue;
                    column.SetCover(i,top,bottom,Color(topId,x,y,z),topId);
                    if (wood.Length>0) column.SetCover(i,wood.Top,wood.Top-wood.Length,Color(wood.Id,x,wood.Top-1,z),wood.Id,CoverLayer.Wood);
                    if (foliage.Length>0) column.SetCover(i,foliage.Top,foliage.Top-foliage.Length,Color(foliage.Id,x,foliage.Top-1,z),foliage.Id,CoverLayer.Foliage);
                    if (ground<0) continue;
                    y=ground;
                }
                column.Set(i,y+1,Color(id,x,y,z),blocks[id].BlockMaterial==EnumBlockMaterial.Water ? -id : id);
            }
            if (source>=SurfaceSource.Saved && column.Volume==null && first<=last)
            {
                bool available=true;
                for (int cy=first;cy<=last;cy++) available &= Available(Layer(cy));
                if (available && last-first<VoxelVolume.MaxSections)
                {
                    // Copy native layers in their contiguous order under one read
                    // lock per section. Sampling every X/Z must not relock the
                    // live chunk for every block, or unpack a saved section twice.
                    var ids=System.Buffers.ArrayPool<int>.Shared.Rent((last-first+1)*32768);
                    try
                    {
                        for (int cy=first;cy<=last;cy++)
                        {
                            var chunk=chunks[cy]!;
                            BlockRead read;
                            while(!TryRead(chunk,access,out read)) { if(!Available(chunk)) yield break; yield return null; }
                            using(read)
                            {
                                int start=(cy-first)*32768;
                                if (read.Empty) Array.Clear(ids,start,32768);
                                else read.Copy(ids.AsSpan(start,32768));
                            }
                        }
                        int bottom=first*32;
                        column.FarVoxels=FarSurface.Capture(column,bottom,Math.Min(mapHeight,(last+1)*32),
                            (x,y,z)=>ids[((y-bottom)<<10)+(z<<5)+x]);
                    }
                    finally { System.Buffers.ArrayPool<int>.Shared.Return(ids); }
                }
                else if (available) column.FarVoxels=FarSurface.Capture(column,first*32,Math.Min(mapHeight,(last+1)*32),ReadId);
            }
            yield return column;
        }
        finally { System.Buffers.ArrayPool<int>.Shared.Return(tops); }
    }

    // The atlas already owns these baked colors. Calling a block's virtual
    // map-color hook can synchronously look up/unpack arbitrary live chunks.
    // LOD shaders apply native climate/season maps independently per pixel.
    internal static int CachedColor(Block block,TextureAtlasPosition[] positions)
    {
        int sub=block.TextureSubIdForBlockColor;
        return (uint)sub<positions.Length && positions[sub] is {} p ?
            ColorUtil.ReverseColorBytes(p.AvgColor) : MaterialColor(block);
    }

    internal static int FindTops(Span<int> tops, int sectionY, int highest, System.Func<int,int> blockAt)
    {
        int found = 0;
        for (int i = 0; i < tops.Length; i++)
        {
            if (tops[i] >= 0) continue;
            for (int y = highest; y >= 0; y--)
            {
                if (blockAt((y << 10) + i) == 0) continue;
                tops[i] = sectionY * 32 + y;
                found++;
                break;
            }
        }
        return found;
    }

    internal static int FindTopsBatch(int[] tops,int sectionY,int highest,VoxelVolume.Section section,int first,int count)
    {
        int found=0;
        int end=first+count;
        for(int i=first;i<end;i++)
        {
            if(tops[i]>=0) continue;
            for(int y=highest;y>=0;y--)
                if(section.Get((y<<10)+i)!=0)
                { tops[i]=sectionY*32+y; found++; break; }
        }
        return found;
    }

    private static int FindTopsBatch(int[] tops,int sectionY,int highest,int[] blocks,int first,int count)
    {
        int found=0;
        int end=first+count;
        for(int i=first;i<end;i++)
        {
            if(tops[i]>=0) continue;
            for(int y=highest;y>=0;y--)
                if(blocks[(y<<10)+i]!=0)
                { tops[i]=sectionY*32+y; found++; break; }
        }
        return found;
    }

    // The server has no texture atlas. Use stable surface material colors for its previews.
    internal static int MaterialColor(Block b) => b.BlockMaterial switch
    {
        EnumBlockMaterial.Water => 0x416e88,
        EnumBlockMaterial.Snow => 0xdce5e8,
        EnumBlockMaterial.Ice => 0x9cbcc8,
        EnumBlockMaterial.Leaves => 0x4e693a,
        EnumBlockMaterial.Plant => 0x738449,
        EnumBlockMaterial.Soil => b.DrawType == EnumDrawType.TopSoil ? 0x849150 : 0x806848,
        EnumBlockMaterial.Wood => 0x75604b, EnumBlockMaterial.Sand => 0xc3ad83,
        EnumBlockMaterial.Gravel => 0x938d7f, EnumBlockMaterial.Brick => 0x977d69,
        EnumBlockMaterial.Lava => 0xc95c29, EnumBlockMaterial.Stone => 0x888781,
        _ => 0x8b8374
    };
}
