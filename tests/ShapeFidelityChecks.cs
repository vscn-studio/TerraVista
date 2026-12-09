using System.Numerics;
using TerraVista;
using Vintagestory.API.Client;

internal static class ShapeFidelityChecks
{
    private static void Check(bool condition,string message)
    { if(!condition) throw new Exception(message); }

    public static void Run()
    {
        CheckGrouping();
        CheckContours();
        CheckGroupedVisibility();
        Console.WriteLine("Exact cached terraces, overhangs, trees and ice survive retreat; equality groups preserve occupancy.");
    }

    private static void CheckGrouping()
    {
        var flat=SurveyVoxels.FromProfiles(1,64,Enumerable.Range(0,1024)
            .Select(_=>new[]{new FarSurface.Run(64,72,1)}).ToArray());
        Check(flat.ExactShape && flat.Footprint(1,1)==32,"equal exact profiles were not grouped");
        long start=GC.GetAllocatedBytesForCurrentThread();
        for(int n=0;n<4;n++) for(int z=0;z<32;z++) for(int x=0;x<32;x++)
            Check(flat.Footprint(x,z)==32,"cached equality group changed");
        Check(GC.GetAllocatedBytesForCurrentThread()-start<4096,"equality groups were allocated on every lookup");
        var profiles=Enumerable.Range(0,1024).Select(i=>i==17*32+19 ?
            new[]{new FarSurface.Run(64,72,1),new FarSurface.Run(84,85,2)} :
            new[]{new FarSurface.Run(64,72,1)}).ToArray();
        var outcrop=SurveyVoxels.FromProfiles(1,64,profiles);
        Check(outcrop.Footprint(19,17)==1 && outcrop.Footprint(0,0)==16,
            "isolated outcrop enlarged or distant equal terrain lost grouping");
        Check(!outcrop.Coarsen(16).ExactShape,"sampled heights were falsely certified as exact spatial shape");
        for(int z=0;z<32;z++) for(int x=0;x<32;x++)
        {
            int size=outcrop.Footprint(x,z),ox=x&-size,oz=z&-size;
            for(int dz=0;dz<size;dz++) for(int dx=0;dx<size;dx++)
                Check(outcrop.Ray((oz+dz)*32+ox+dx).SequenceEqual(outcrop.Ray(z*32+x)),
                    "equality group erased a measured air or material interval");
        }
    }

    private static void CheckContours()
    {
        VoxelModels.Face Model(float width,float height)=>new([
            new(new(0.125f,height,0.125f),new(0,0)),new(new(0.125f,height,0.125f+width),new(0,1)),
            new(new(0.125f+width,height,0.125f+width),new(1,1)),new(new(0.125f+width,height,0.125f),new(1,0))],
            VoxelModels.ModelFlag|VoxelModels.PackNormal(Vector3.UnitY),-1);
        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,false,0x999999),
            new(false,true,false,true,false,0x447744,Leaves:true),
            new(false,true,false,false,false,0xaaddff,Ice:true,FarIceCube:true)],
            new(){[2]=[Model(.75f,.625f)],[3]=[Model(.5f,.375f)]});
        var tile=new HorizonTile(4096,4096,32);
        var col=new SurfaceColumn(SurfaceSource.Observed);
        var ids=new int[32768];
        for(int z=0;z<32;z++) for(int x=0;x<32;x++)
        {
            int height=4+(x%7==0?3:0)+(z%9==0?1:0);
            for(int y=0;y<height;y++) ids[(y*32+z)*32+x]=1;
            if(x is >=8 and <=20 && z is >=10 and <=14) ids[(16*32+z)*32+x]=1; // bridge above open air
            if(x==19 && z==17) ids[(24*32+z)*32+x]=1; // isolated one-block peak
            if(x is >=3 and <=6 && z is >=3 and <=6) ids[(19*32+z)*32+x]=2;
            if(x is >=24 and <=27 && z is >=24 and <=27) ids[(13*32+z)*32+x]=3;
            col.Set(z*32+x,64+height,0x999999,1);
        }
        col.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        using var store=new SurfaceStore(null,voxelPriorities:models.VoxelPriorities);
        store.Put(ColumnPos.At(tile.X,tile.Z),col);
        var reference=Snapshot(SurfaceMesher.Build(store,tile,32768,32768,null,models).Mesh);
        HorizonView View(int x,int z,int scale)=>new(x,z,32768,32,1,0,32768,32768,false,projectionScale:scale);
        foreach(var view in new[]{View(4112,4112,768),View(20000,20000,768),View(20000,20000,4096)})
        {
            int resolution=view.SurveyResolution(tile);
            var survey=SurveyMesher.Build(store.Survey,tile,32768,32768,models,false,128,resolution,view);
            if(resolution==1)
                Check(survey.ColumnCoverage is [2] && survey.SampleSteps is [1] && Snapshot(survey.Mesh).SetEquals(reference),
                    "near survey LOD changed exact terrace, bridge, peak or authored tree/ice shape");
            else
                Check(survey.ColumnCoverage is [1] && survey.SampleSteps is [var sampled] && sampled==resolution && survey.SurfaceTriangles<reference.Count,
                    $"subpixel survey LOD failed to reduce geometry while preserving terrain coverage: resolution={resolution}, coverage={survey.ColumnCoverage?[0]}, sample={survey.SampleSteps?[0]}, faces={survey.SurfaceTriangles}, fine={reference.Count}");
            var large=new HorizonTile(tile.X,tile.Z,512);
            var far=FarMesher.Build(store,large,32768,32768,view,models);
            Check(far.SampleSteps![0]==1 && Snapshot(far.Mesh).SetEquals(reference),
                "far profile simplification replaced exact contours or authored models with expanded boxes");
        }
        var flat=SurveyVoxels.FromProfiles(1,64,Enumerable.Range(0,1024)
            .Select(_=>new[]{new FarSurface.Run(64,72,1)}).ToArray());
        using var flatStore=new SurfaceStore(null,voxelPriorities:models.VoxelPriorities);
        var values=new SurveyVoxels?[WorldSurvey.Count]; values[0]=flat;
        var marked=new byte[WorldSurvey.Count/8]; WorldSurvey.Mark(marked,0);
        flatStore.Survey.Merge(new SurveyReply {X=0,Z=0,Step=1,Checked=marked,Voxels=SurveyVoxels.Encode(values,1)});
        var merged=SurveyMesher.Build(flatStore.Survey,new(0,0,32),32768,32768,models,false,128,16,View(20000,20000,768));
        Check(merged.SurfaceTriangles>0 && merged.SurfaceTriangles<=10 && merged.ColumnCoverage is [1] && merged.SampleSteps is [16],
            $"flat subpixel column failed to collapse to its five exposed rectangles at coarse LOD: faces={merged.SurfaceTriangles}, coverage={merged.ColumnCoverage?[0]}, sample={merged.SampleSteps?[0]}");
    }

    private static HashSet<(float X,float Y,float Z,int Side,int Material)> Snapshot(MeshData mesh)
    {
        var result=new HashSet<(float,float,float,int,int)>();
        for(int q=0;q<mesh.VerticesCount;q+=4)
        {
            if((mesh.Flags[q]&VoxelModels.ModelFlag)!=0)
            {
                for(int c=q;c<q+4;c++)
                    Check(result.Add((mesh.xyz[c*3],mesh.xyz[c*3+1],mesh.xyz[c*3+2],6,c-q)),"duplicate authored model vertex");
                continue;
            }
            int side=(int)mesh.Uv[q*2+1],material=(int)Math.Abs(mesh.Uv[q*2]);
            var vertices=Enumerable.Range(q,4);
            int x0=(int)vertices.Min(i=>mesh.xyz[i*3]),x1=(int)vertices.Max(i=>mesh.xyz[i*3]);
            int y0=(int)vertices.Min(i=>mesh.xyz[i*3+1]),y1=(int)vertices.Max(i=>mesh.xyz[i*3+1]);
            int z0=(int)vertices.Min(i=>mesh.xyz[i*3+2]),z1=(int)vertices.Max(i=>mesh.xyz[i*3+2]);
            if(side==2) x0--;
            if(side==0) y0--;
            if(side==4) z0--;
            for(int y=y0;y<Math.Max(y0+1,side==0?y1-1:y1);y++)
            for(int z=z0;z<Math.Max(z0+1,side==4?z1-1:z1);z++)
            for(int x=x0;x<Math.Max(x0+1,side==2?x1-1:x1);x++)
                Check(result.Add((x,y,z,side,material)),"duplicate terrain unit face");
        }
        return result;
    }

    private static void CheckGroupedVisibility()
    {
        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,false,0x999999)],[]);
        var ids=new int[32768];
        Array.Fill(ids,1);
        for(int y=8;y<16;y++) for(int z=0;z<32;z++) for(int x=0;x<32;x++)
        {
            bool sealedRoom=x>=8 && x<24 && z>=4 && z<12;
            bool openRoom=x>=8 && x<24 && z>=20 && z<28 || x<8 && z==24;
            if(sealedRoom || openRoom) ids[(y*32+z)*32+x]=0;
        }
        var column=new SurfaceColumn(SurfaceSource.Observed) {Volume=new(2,[VoxelVolume.Section.Pack(ids)])};
        for(int i=0;i<1024;i++) column.Set(i,96,0x999999,1);
        using var store=new SurfaceStore(null,voxelPriorities:models.VoxelPriorities);
        store.Put(new(0,0),column);
        var tile=new HorizonTile(0,0,32);
        var view=new HorizonView(512,512,4096,32,0,1,2048,2048,false,projectionScale:2000,cameraHeight:100);
        var exact=SurfaceMesher.Build(store,tile,2048,2048,view,models);
        var grouped=SurveyMesher.Build(store.Survey,tile,2048,2048,models,false,128,16,view);
        Check(Snapshot(grouped.Mesh).SetEquals(Snapshot(exact.Mesh)),
            "grouped face air test hid an open neighbouring room or retained a sealed one");
    }
}
