using System.Numerics;
using TerraVista;
using Vintagestory.API.Client;

// CPU regression for the values actually submitted to the renderer. These
// checks exercise model append, cache paths and packed GPU attributes; they
// do not claim to validate the final framebuffer or shadow-map sampling.
internal static class LightingDataChecks
{
    private static void Require(bool condition,string message)
    {
        if(!condition) throw new InvalidOperationException(message);
    }

    public static void Run()
    {
        CheckConfiguredOpenSky();
        CheckShortCurves();
        CheckCubeSkylight();
        CheckMeshingPaths();
        CheckFaceSkylight();
        CheckUnshadedVertices();
        Console.WriteLine("Lighting data: configured sky level 22, sampled/fallback light, cached meshing and per-vertex unshaded markers passed.");
    }

    private static VoxelModels Models(bool rotate=false,bool unshaded=false,int lightSide=6)
    {
        int up=VoxelModels.PackNormal(Vector3.UnitY);
        var corners=new VoxelModels.ModelVertex[4];
        for(int c=0;c<4;c++)
            corners[c]=new(new(c>=2?1:0,.5f,c is 1 or 2?1:0),new(c*.25f,.5f),
                Normal:up,Wind:(byte)(3+c),Unshaded:unshaded && c==1);
        var face=new VoxelModels.Face(corners,VoxelModels.ModelFlag|up,-1,Tint:0x1234,LightSide:lightSide);
        return new([new(true,false,false,false,false,0),
            new(false,true,false,false,false,0xffffff,Rotate:rotate)],new(){[1]=[face]});
    }

    private static float[] Curve()
    {
        // The important regression is a world whose open-sky index is 22 and
        // is below the curve maximum at 31. Include an exactly half-lit sample.
        var result=Enumerable.Range(0,32).Select(i=>i<=22 ? .806f*i/22 : .806f+.194f*(i-22)/9).ToArray();
        result[11]=.403f;
        return result;
    }

    private static MeshData Append(VoxelModels models,int shade,byte? sampled=null,bool detail=true)
    {
        var mesh=new MeshData(4,6,withUv:true,withRgba:true,withFlags:true);
        byte[] light=sampled is {} b ? Enumerable.Repeat(b,7).ToArray() : [];
        Require(models.Append(mesh,new(1024,1024,32),1,16,80,16,0,detail,shade,0xffffff,light),
            "lighting fixture model did not append");
        Require(mesh.VerticesCount==4,"lighting fixture lost a model face");
        return mesh;
    }

    private static void RequireLight(MeshData mesh,int expected,string context)
    {
        int found=0;
        for(int v=0;v<mesh.VerticesCount;v++)
        {
            if((mesh.Flags[v]&VoxelModels.ModelFlag)==0) continue;
            Require(Math.Abs(mesh.Rgba[v*4]-expected)<=1,$"{context}: vertex {v} light was {mesh.Rgba[v*4]}, expected {expected}");
            found++;
        }
        Require(found==4,context+": expected exactly the fixture's four model vertices");
    }

    private static void CheckConfiguredOpenSky()
    {
        var models=Models();
        models.ConfigureSkylight(Curve(),22);
        Require(models.OpenSkyLevel==22 && models.OpenSky<models.Sunlight(31),"fixture lost its non-maximum open-sky reference");
        foreach(bool detail in new[]{false,true})
        {
            var sampled=Append(models,255,models.Sunlight(22),detail);
            var fallback=Append(models,255,detail:detail);
            RequireLight(sampled,255,"captured open sky must not be multiplied by the outdoor curve twice");
            RequireLight(fallback,255,"missing sky must use the same configured reference");
            var halfSampled=Append(models,255,models.Sunlight(11),detail);
            var halfFallback=Append(models,128,detail:detail);
            RequireLight(halfSampled,128,"sampled half-light");
            RequireLight(halfFallback,128,"fallback half-light");
            foreach(float daylight in new[]{.15f,.5f,1f})
            {
                float outdoor=models.OpenSky/255f*daylight;
                float full=sampled.Rgba[0]/255f*outdoor;
                float half=halfSampled.Rgba[0]/255f*outdoor;
                Require(Math.Abs(full-outdoor)<.00001f && Math.Abs(half-full*.5f)<.003f,
                    "baked vertex brightness no longer restores daytime/nighttime light once");
            }
            RequireLight(Append(models,255,models.Sunlight(31),detail),255,"above-reference light must saturate");
        }
    }

    private static void CheckShortCurves()
    {
        var curve=Curve()[..23];
        var models=Models();
        models.ConfigureSkylight(curve,22);
        RequireLight(Append(models,255,models.Sunlight(22)),255,"23-level curve open sky");
        RequireLight(Append(models,128),128,"23-level curve fallback");
        curve[0]=-.25f; curve[22]=1.75f;
        models.ConfigureSkylight(curve,22);
        Require(models.Sunlight(0)==0 && models.Sunlight(22)==255,"out-of-range curve entries were not clamped");
        RequireLight(Append(models,255,255),255,"clamped curve output");
        models.ConfigureSkylight(curve,-7);
        Require(models.OpenSkyLevel==0,"negative configured sky index was not clamped");
        RequireLight(Append(models,255,0),255,"zero reference must remain a finite normalized value");
        models.ConfigureSkylight(curve,999);
        Require(models.OpenSkyLevel==31,"oversized configured sky index was not clamped");
        RequireLight(Append(models,255,models.Sunlight(31)),255,"short curve with a clamped index");
        models=Models();
        models.ConfigureSkylight([],22);
        RequireLight(Append(models,255,models.Sunlight(22)),255,"empty curve fallback");
    }

    private static void CheckCubeSkylight()
    {
        var infos=new VoxelModels.BlockInfo[3];
        infos[1]=new(false,true,false,false,false,0xffffff);
        infos[2]=new(false,false,true,false,false,0x806040);
        var models=new VoxelModels(infos,new());
        models.ConfigureSkylight(Curve(),22);
        const int origin=1024;
        var key=ColumnPos.At(origin,origin);
        var ids=new int[32768];
        ids[(16<<10)+(16<<5)+16]=2;
        var section=VoxelVolume.Section.Pack(ids);
        section.Sky=Enumerable.Repeat((byte)11,32768).ToArray();
        var source=new SurfaceColumn(SurfaceSource.Observed) {Volume=new(2,[section])};
        source.Set(16*32+16,81,0xffffff,2);
        using var store=new SurfaceStore(null);
        store.Put(key,source);
        var mesh=VoxelMesher.TryBuild(store,new(origin,origin,32),models,4096,4096,null,[false])?.Mesh;
        Require(mesh is {VerticesCount:>0},"cube fixture did not create terrain geometry");
        for(int vertex=0;vertex<mesh!.VerticesCount;vertex++)
            Require(mesh.Rgba[vertex*4+3]==128,
                $"cube face {vertex} did not carry measured normalized skylight to the native shader");
        Console.WriteLine("Voxel terrain skylight: sampled brightness is preserved in ordinary face attributes.");
    }

    private static void CheckMeshingPaths()
    {
        var models=Models();
        models.ConfigureSkylight(Curve(),22);
        const int origin=1024;
        var key=ColumnPos.At(origin,origin);
        var ids=new int[32768];
        ids[(16<<10)+(16<<5)+16]=1;
        var section=VoxelVolume.Section.Pack(ids);
        section.Sky=Enumerable.Repeat((byte)22,32768).ToArray();
        var source=new SurfaceColumn(SurfaceSource.Observed) {Volume=new(2,[section])};
        source.Set(16*32+16,81,0xffffff,1);
        foreach(bool captured in new[]{true,false})
        {
            using var store=new SurfaceStore(null);
            store.Put(key,SurfaceColumn.Decode(source.Source,source.Encode(captured)));
            foreach(int size in new[]{32,128})
            {
                var mesh=VoxelMesher.TryBuild(store,new(origin,origin,size),models,4096,4096,null,
                    new bool[size/32*size/32])?.Mesh;
                Require(mesh!=null,"cached volume did not produce model geometry");
                RequireLight(mesh!,255,$"cached volume captured={captured} tile={size}");
            }
        }
        using var farStore=new SurfaceStore(null);
        var summarized=SurfaceColumn.Decode(source.Source,source.Encode());
        summarized.FarVoxels=FarSurface.From(summarized);
        summarized.Volume=null;
        farStore.Put(key,summarized);
        var view=new HorizonView(0,0,8192,128,1,1,4096,4096,false,projectionScale:800,cameraHeight:90);
        RequireLight(FarMesher.Build(farStore,new(origin,origin,32),4096,4096,view,models).Mesh,255,
            "far cached model fallback");
        var rays=new FarSurface.Run[1024][];
        for(int i=0;i<rays.Length;i++) rays[i]=i==16*32+16 ? [new(80,81,1)] : [];
        var columns=new SurveyVoxels?[WorldSurvey.Count];
        int index=WorldSurvey.Index(key);
        columns[index]=SurveyVoxels.FromProfiles(1,64,rays);
        var marked=new byte[WorldSurvey.Count/8];
        WorldSurvey.Mark(marked,index);
        var page=WorldSurvey.Tile(key);
        farStore.Survey.Merge(new SurveyReply {X=page.X,Z=page.Z,Step=1,Checked=marked,Voxels=SurveyVoxels.Encode(columns,1)});
        RequireLight(SurveyMesher.Build(farStore.Survey,new(origin,origin,32),4096,4096,models,false,1,1).Mesh,255,
            "server survey model fallback");
    }

    private static void CheckUnshadedVertices()
    {
        foreach(bool rotate in new[]{false,true})
        foreach(int copies in new[]{1,80})
        {
            var models=Models(rotate,unshaded:true);
            models.ConfigureSkylight(Curve(),22);
            var tile=new HorizonTile(1024,1024,128);
            var mesh=new MeshData(4*copies,6*copies,withUv:true,withRgba:true,withFlags:true);
            for(int q=0;q<copies;q++)
                Require(models.Append(mesh,tile,1,2+(q%10)*8,80,2+(q/10)*8,0,true,255,0xffffff),
                    "unshaded model did not append");
            for(int v=0;v<mesh.VerticesCount;v++) Check(mesh.Uv[v*2],mesh.Flags[v],BitConverter.ToInt32(mesh.Rgba,v*4));
            using var packed=GpuGeometry.Pack(new(tile,mesh,80,81,copies*2,new(32,32),81),models);
            int count=0;
            foreach(var cluster in packed.Clusters)
            {
                Require(cluster.FirstRecord<0,"model entered cube encoding");
                bool shared=((~cluster.FirstRecord)&GpuGeometry.TemplateFlag)!=0;
                // Native random rotations may legitimately defeat template
                // sharing. The unrotated batch must exercise that encoding.
                Require(copies==1 ? !shared : rotate || shared,
                    $"fixture did not exercise both model encodings: rotate={rotate}, copies={copies}");
                int start=GpuGeometry.ModelStart(cluster.FirstRecord);
                for(int q=0;q<cluster.Count/6;q++)
                for(int corner=0;corner<4;corner++)
                {
                    int at=start+q*(shared?2:4)+(shared?1:corner);
                    var record=packed.Geometry[at];
                    int encoded=shared ? corner switch {0=>record.A,1=>record.B,2=>record.C,_=>record.D} : record.D;
                    var attribute=packed.Attributes[at+(encoded>>5)-packed.Geometry.Length];
                    Check(BitConverter.Int32BitsToSingle(attribute.A),attribute.D,attribute.C);
                    count++;
                }
            }
            Require(count==mesh.VerticesCount,"GPU packing dropped model light attributes");
        }
        static void Check(float uv,int flags,int color)
        {
            int corner=(int)MathF.Round(uv*4);
            Require(((flags&VoxelModels.UnshadedModelFlag)!=0)==(corner==1),
                "unshaded vertex marker was lost or leaked to a normal upward-facing corner");
            Require((flags&4095)==VoxelModels.PackNormal(Vector3.UnitY),"unshaded marker damaged the normal during rotation/packing");
            Require((color&255)==255 && ((color>>8)&65535)==0x1234 && ((uint)color>>24)==3+corner,
                "unshaded marker damaged skylight, tint or wind attributes");
        }
    }

    private static void CheckFaceSkylight()
    {
        var models=Models(lightSide:0);
        models.ConfigureSkylight(Curve(),22);
        foreach(int level in new[]{0,11,22})
        foreach(int occluded in new[]{0,1<<1,63})
        {
            byte[] sunlight=Enumerable.Repeat(models.Sunlight(level),7).ToArray();
            var mesh=new MeshData(4,6,withUv:true,withRgba:true,withFlags:true);
            Require(models.Append(mesh,new(1024,1024,32),1,16,80,16,occluded,true,255,0xffffff,
                sunlight),"sampled skylight fixture did not append");
            RequireLight(mesh,VoxelModels.NormalizeSkylight(models.Sunlight(level),models.OpenSky),
                "sampled skylight must reach every corner unchanged; occlusion belongs to the native pipeline");
        }
    }
}
