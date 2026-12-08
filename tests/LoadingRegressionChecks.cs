using System.Numerics;
using TerraVista;

internal static class LoadingRegressionChecks
{
    private static void Check(bool value,string message) { if(!value) throw new Exception(message); }
    public static void Run()
    {
        RetreatChecks.Run();
        var models=new VoxelModels([new(true,false,false,false,false,0),
            new(false,false,false,false,false,0x416e88,LiquidInset:.125f,Water:true),
            new(false,false,false,false,false,0x416e88,LiquidInset:.625f,Water:true)],[]);
        using var db=new SurfaceStore(null,voxelPriorities:models.VoxelPriorities);
        var columns=new SurveyVoxels?[WorldSurvey.Count];
        SurveyVoxels Ocean(int top)=>SurveyVoxels.FromProfiles(1,64,
            Enumerable.Range(0,1024).Select(_=>new[]{new FarSurface.Run(64,top,1)}).ToArray());
        var mask=new byte[WorldSurvey.Count/8]; WorldSurvey.Mark(mask,0); WorldSurvey.Mark(mask,1);
        void Publish()=>db.Survey.Merge(new SurveyReply {X=0,Z=0,Step=1,Checked=mask,Voxels=SurveyVoxels.Encode(columns,1)});
        columns[0]=Ocean(72); columns[1]=Ocean(74); Publish();
        var mesh=SurveyMesher.Build(db.Survey,new(0,0,64),64,32,models,false,2,1).Mesh;
        double wallArea=0; int walls=0;
        for(int v=0;v<mesh.VerticesCount;v+=4)
        {
            int axis=(int)mesh.Uv[v*2+1];
            if(axis is not (1 or 2) || mesh.xyz[v*3]!=32) continue;
            float min=float.MaxValue,max=float.MinValue,z0=float.MaxValue,z1=float.MinValue;
            for(int c=v;c<v+4;c++) { min=Math.Min(min,mesh.xyz[c*3+1]); max=Math.Max(max,mesh.xyz[c*3+1]); z0=Math.Min(z0,mesh.xyz[c*3+2]); z1=Math.Max(z1,mesh.xyz[c*3+2]); }
            Check(min==71.875f && max==73.875f,"liquid seam lost its fractional water level");
            wallArea+=(max-min)*(z1-z0); walls++;
        }
        Check(walls==1 && wallArea==64,"liquid seam was missing or rendered more than once");
        columns[1]=Ocean(72); Publish();
        mesh=SurveyMesher.Build(db.Survey,new(0,0,64),64,32,models,false,2,1).Mesh;
        Check(!Enumerable.Range(0,mesh.VerticesCount/4).Any(q=>mesh.Uv[q*8+1] is 1 or 2 && mesh.xyz[q*12]==32),
            "flat water kept an internal boundary wall");
        columns[1]=SurveyVoxels.FromProfiles(1,64,
            Enumerable.Range(0,1024).Select(_=>new[]{new FarSurface.Run(64,72,2)}).ToArray()); Publish();
        mesh=SurveyMesher.Build(db.Survey,new(0,0,64),64,32,models,false,2,1).Mesh;
        var seam=Enumerable.Range(0,mesh.VerticesCount/4).Where(q=>mesh.Uv[q*8+1] is 1 or 2 && mesh.xyz[q*12]==32).ToArray();
        Check(seam.Length==1,"two flow levels in one block lost their boundary");
        var ys=Enumerable.Range(seam[0]*4,4).Select(v=>mesh.xyz[v*3+1]).ToArray();
        Check(ys.Min()==71.375f && ys.Max()==71.875f,"flow-level seam did not reach both water surfaces");

        VoxelModels.ModelVertex V(float x,float z)=>new(new(x,.5f,z),new(x,z));
        var shape=new VoxelModels.Face([V(0,0),V(0,1),V(1,1),V(1,0)],VoxelModels.ModelFlag|VoxelModels.PackNormal(Vector3.UnitY),-1);
        var body=shape with {Detail=true,Flags=shape.Flags|VoxelModels.DetailFlag};
        var native=new VoxelModels([new(true,false,false,false,false,0),new(false,true,false,false,false,0xffffff)],new(){[1]=[shape,body]});
        using var store=new SurfaceStore(null);
        var col=new SurfaceColumn(SurfaceSource.Observed);
        var ids=new int[32768]; ids[9*1024+16*32+16]=1;
        col.Volume=new(2,[VoxelVolume.Section.Pack(ids)]); col.Set(16*32+16,74,0xffffff,1);
        store.Put(new(8,8),col);
        var tile=new HorizonTile(256,256,128);
        var view=new HorizonView(384,272,4096,128,-1,0,8192,8192,false,projectionScale:1536,cameraHeight:80);
        var detail=SurfaceMesher.Build(store,tile,8192,8192,view,native);
        Check(Enumerable.Range(0,detail.Mesh.VerticesCount).Any(i=>(detail.Mesh.Flags[i]&VoxelModels.DetailFlag)!=0),
            "a large tile suppressed projected model detail");
        using(var first=GpuGeometry.Pack(detail,native)) { }
        using(var reused=GpuGeometry.Pack(detail,native))
            Check(reused.Records>0 && reused.Clusters.Sum(c=>c.Count)==detail.Mesh.IndicesCount,"reused packing buffer changed mesh indices");
        GpuGeometry Large(int material)
        {
            using var faces=new GpuGeometry.Rectangles(tile,native);
            for(int i=0;i<2048;i++) faces.Add(i%128,74,i/128,i%128+1,74,i/128+1,material,0,0xffffff);
            return faces.Finish(detail);
        }
        var original=Large(1);
        var expected=original.Geometry.ToArray();
        var allocation=original.Geometry;
        original.Dispose(); original.Dispose();
        using var recycled=Large(1);
        Check(ReferenceEquals(allocation,recycled.Geometry),"large geometry buffer was not recycled");
        Check(recycled.Geometry.SequenceEqual(expected),"recycled geometry retained stale rectangle addresses");
        using var concurrent=Large(1);
        Check(!ReferenceEquals(concurrent.Geometry,recycled.Geometry),"buffer was rented to two live meshes");
        Console.WriteLine("Liquid seam and projected model regression checks passed.");
    }
}
