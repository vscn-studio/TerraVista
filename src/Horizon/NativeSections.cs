using System.Linq.Expressions;
using System.Reflection;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista;

// The engine uploads and culls the one-block shell separately from the interior.
// Two rows of bitsets per column band preserve that distinction during edge rebuilds.
internal sealed class NativeSections : IDisposable
{
    private const BindingFlags InstanceMembers=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    private static readonly FieldInfo? CenterField=typeof(ClientChunk).GetField("centerModelPoolLocations",InstanceMembers);
    private static readonly FieldInfo? EdgeField=typeof(ClientChunk).GetField("edgeModelPoolLocations",InstanceMembers);
    private static readonly FieldInfo? ChunksField=typeof(ClientWorldMap).GetField("chunks",InstanceMembers);
    private static readonly FieldInfo? ChunksLockField=typeof(ClientWorldMap).GetField("chunksLock",InstanceMembers);
    private static readonly Func<ModelDataPoolLocation,bool>? ReadHidden = CreateMemberReader<bool>("Hide");
    private static readonly Func<ModelDataPoolLocation,bool>? ReadFrustumVisible = CreateMemberReader<bool>("FrustumVisible");
    private static readonly Func<ModelDataPoolLocation,bool>? ReadCullVisible = CreateCullVisibilityReader();
    private static readonly Func<ModelDataPoolLocation,int>? ReadLodLevel = CreateMemberReader<int>("LodLevel");
    private readonly Dictionary<(int X,int Y,int Z),ClientChunk> uploaded=[];
    private readonly ClientMain game;
    private readonly Action<ColumnPos>? uploadedColumn;
    private readonly int bands;
    private static NativeSections? active;
    private int span;
    private byte[] pixels=[], previous=[];
    public int X { get; private set; }
    public int Z { get; private set; }
    public int Count { get; private set; }
    public int Revision { get; private set; }
    public int Texture { get; }=GL.GenTexture();

    public bool Owns(HorizonTile tile,int low,int high)
    {
        int width=tile.Size>>5,x0=(tile.X>>5)-X,z0=(tile.Z>>5)-Z;
        if (width>8 || low<0 || high>=bands*1024 || x0<0 || z0<0 || x0+width>span || z0+width>span) return false;
        for (int y=low>>5;y<=high>>5;y++)
        for (int z=z0;z<z0+width;z++)
        for (int x=x0;x<x0+width;x++)
        {
            int i=(((y>>5)*2*span+z)*span+x)*4+((y>>3)&3);
            if ((previous[i] & previous[i+4*span*span] & (1<<(y&7)))==0) return false;
        }
        return true;
    }

    public NativeSections(ClientMain game,Action<ColumnPos>? uploadedColumn=null)
    {
        this.game=game;
        this.uploadedColumn=uploadedColumn;
        bands=Math.Max(1,(game.BlockAccessor.MapSizeY+1023)/1024);
        active=this;
        // After an atlas reload some native pools already exist.
        var world=game.WorldMap;
        var chunkLock=ReadField<object>(world,ChunksLockField);
        var chunks=ReadField<Dictionary<long,ClientChunk>>(world,ChunksField);
        if(chunkLock==null || chunks==null)
        {
            game.Logger.Warning("TerraVista native-section visibility is unavailable for this game build. Distant geometry will remain visible.");
            return;
        }
        if(CenterField==null || EdgeField==null || TessXField==null || TessYField==null || TessZField==null)
            game.Logger.Warning("TerraVista native-section tracking is incomplete for this game build. Distant geometry will remain visible where native ownership is uncertain.");
        lock (chunkLock)
            foreach (var (index,chunk) in chunks)
            {
                if (ReadField<ModelDataPoolLocation[]>(chunk,CenterField)==null &&
                    ReadField<ModelDataPoolLocation[]>(chunk,EdgeField)==null) continue;
                var p=world.ChunkPosFromChunkIndex3D(index);
                if (p.Dimension==0) uploaded[(p.X,p.Y,p.Z)]=chunk;
            }
    }

    public static void Uploaded(TesselatedChunk tesschunk,ClientChunk hostChunk)
    {
        if (active is not {} map) return;
        if(!TryReadInt(tesschunk,TessYField,out int y) ||
            !TryReadInt(tesschunk,TessXField,out int x) || !TryReadInt(tesschunk,TessZField,out int z)) return;
        if ((uint)y<map.game.BlockAccessor.MapSizeY)
        {
            map.uploaded[(x>>5,y>>5,z>>5)]=hostChunk;
            map.uploadedColumn?.Invoke(new(x>>5,z>>5));
        }
    }
    private static readonly FieldInfo? TessXField=typeof(TesselatedChunk).GetField("positionX",InstanceMembers);
    private static readonly FieldInfo? TessYField=typeof(TesselatedChunk).GetField("positionYAndDimension",InstanceMembers);
    private static readonly FieldInfo? TessZField=typeof(TesselatedChunk).GetField("positionZ",InstanceMembers);

    private bool OwnsPart(ModelDataPoolLocation[]? parts)
    {
        if (parts is not {Length:>0}) return false;
        bool visible=false;
        foreach (var p in parts)
        {
            // The engine exposes pool metadata as fields in older versions and
            // properties in 1.23, so read the LOD level through the adapter.
            if (ReadLodLevel?.Invoke(p)==3) continue;
            if (ReadHidden?.Invoke(p)!=false || ReadFrustumVisible?.Invoke(p)!=true ||
                ReadCullVisible?.Invoke(p)!=true) return false;
            visible=true;
        }
        return visible;
    }

    private static T? ReadField<T>(object owner,FieldInfo? field) where T:class
    {
        try { return field?.GetValue(owner) as T; }
        catch { return null; }
    }

    private static bool TryReadInt(object owner,FieldInfo? field,out int value)
    {
        try
        {
            if(field?.GetValue(owner) is int result) { value=result; return true; }
        }
        catch { }
        value=0;
        return false;
    }

    private static Func<ModelDataPoolLocation,T>? CreateMemberReader<T>(string name)
    {
        try
        {
            var parameter=Expression.Parameter(typeof(ModelDataPoolLocation),"location");
            Expression? value=ReadMember(parameter,name,InstanceMembers);
            return value==null ? null : Expression.Lambda<Func<ModelDataPoolLocation,T>>(
                Expression.Convert(value,typeof(T)),parameter).Compile();
        }
        catch { return null; }
    }

    private static Func<ModelDataPoolLocation,bool>? CreateCullVisibilityReader()
    {
        try
        {
            var parameter=Expression.Parameter(typeof(ModelDataPoolLocation),"location");
            var cull=ReadMember(parameter,"CullVisible",InstanceMembers);
            var indexField=typeof(ModelDataPoolLocation).GetField("VisibleBufIndex",BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic);
            Expression? index=indexField?.FieldType==typeof(int) ? Expression.Field(null,indexField) : null;
            if (cull==null || index==null) return null;
            var item=cull.Type.GetProperty("Item",InstanceMembers);
            if (item==null || item.PropertyType!=typeof(bool) || item.GetIndexParameters().Length!=1) return null;
            // The engine rotates this buffer. Capturing its initial value hides
            // currently visible sections using a stale occlusion result.
            var value=Expression.Property(cull,item,index);
            return Expression.Lambda<Func<ModelDataPoolLocation,bool>>(value,parameter).Compile();
        }
        catch { return null; }
    }

    private static Expression? ReadMember(Expression instance,string name,BindingFlags flags)
    {
        var type=instance.Type;
        if (type.GetField(name,flags) is {} field) return Expression.Field(instance,field);
        return type.GetProperty(name,flags) is {} property ? Expression.Property(instance,property) : null;
    }

    public void Update(double x,double y,double z,int native,float farPlane)
    {
        int half=(native+31)/32+2, size=half*2+1;
        bool resized=size!=span;
        if (resized)
        {
            span=size;
            pixels=new byte[size*size*8*bands];
            previous=new byte[pixels.Length];
        }
        else Array.Clear(pixels);
        int nextX=((int)Math.Floor(x)>>5)-half, nextZ=((int)Math.Floor(z)>>5)-half;
        if (nextX!=X || nextZ!=Z) Revision++;
        X=nextX; Z=nextZ;
        Count=0;
        foreach (var (key,chunk) in uploaded)
        {
            var center=ReadField<ModelDataPoolLocation[]>(chunk,CenterField);
            var edge=ReadField<ModelDataPoolLocation[]>(chunk,EdgeField);
            if (chunk.Disposed || center==null && edge==null) { uploaded.Remove(key); continue; }
            int cx=key.X-X,cz=key.Z-Z,cy=key.Y;
            if ((uint)cx>=span || (uint)cz>=span || (uint)cy>=32*bands || !chunk.LoadedFromServer) continue;
            double dx=Math.Abs(key.X*32+16-x)+16,dz=Math.Abs(key.Z*32+16-z)+16;
            if (dx*dx+dz*dz>game.frustumCuller.lod2BiasSq ||
                !HorizonOwnership.InsideNativeRange(dx,Math.Abs(cy*32+16-y)+16,dz,native,farPlane)) continue;
            bool interior=OwnsPart(center), shell=OwnsPart(edge);
            if (!interior && !shell) continue;
            int i=(((cy>>5)*2*span+cz)*span+cx)*4+((cy>>3)&3);
            byte bit=(byte)(1<<(cy&7));
            if (interior) pixels[i]|=bit;
            if (shell) pixels[i+4*span*span]|=bit;
            Count++;
        }
        if (!resized && pixels.AsSpan().SequenceEqual(previous)) return;
        Revision++;
        int old=GL.GetInteger(GetPName.TextureBinding2D);
        GL.BindTexture(TextureTarget.Texture2D,Texture);
        if (resized)
        {
            GL.TexImage2D(TextureTarget.Texture2D,0,PixelInternalFormat.Rgba8,span,2*span*bands,0,PixelFormat.Rgba,PixelType.UnsignedByte,pixels);
            GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMinFilter,(int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMagFilter,(int)TextureMagFilter.Nearest);
        }
        else GL.TexSubImage2D(TextureTarget.Texture2D,0,0,0,span,2*span*bands,PixelFormat.Rgba,PixelType.UnsignedByte,pixels);
        GL.BindTexture(TextureTarget.Texture2D,old);
        (pixels,previous)=(previous,pixels);
    }

    public void Dispose()
    {
        if (active==this) active=null;
        GL.DeleteTexture(Texture);
    }
}
