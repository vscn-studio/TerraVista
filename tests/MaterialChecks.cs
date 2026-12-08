using System.Diagnostics;
using System.Numerics;
using TerraVista;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

// CPU geometry measurements, deliberately separate from GPU/FPS claims.
internal static class MaterialChecks
{
    public static void Run(string output)
    {
        Directory.CreateDirectory(output);
        using var csv=File.CreateText(Path.Combine(output,"material-matrix.csv"));
        csv.WriteLine("scene,distance,yaw,pitch,fov,mesh_ms,allocated_bytes,quads,packed_bytes,faces_up,faces_west,faces_east,faces_north,faces_south,faces_down");
        VoxelModels.ModelVertex V(float x,float y,float z)=>new(new(x,y,z),new(x,z));
        var slab=new VoxelModels.Face([V(0,.5f,0),V(0,.5f,1),V(1,.5f,1),V(1,.5f,0)],VoxelModels.ModelFlag|VoxelModels.PackNormal(Vector3.UnitY),0);
        var leaf=slab with {Flags=slab.Flags|VoxelModels.CutoutFlag};
        var infos=new VoxelModels.BlockInfo[] {
            new(true,false,false,false,false,0),new(false,false,true,false,false,0x888888),
            new(false,false,false,false,false,0x416e88,LiquidInset:.125f,Water:true),
            new(false,true,false,true,false,0x446622,Collapse:EnumBlockMaterial.Leaves,Leaves:true),
            new(false,true,false,false,false,0xaabbdd,Ice:true,Transparent:true),
            new(false,true,false,false,false,0xffffff),new(false,true,false,true,false,0x448822),
            new(false,false,true,false,true,0x776644)
        };
        var models=new VoxelModels(infos,new(){[3]=[leaf],[4]=[slab],[5]=[slab],[6]=[leaf]});
        string[] scenes=["stone","water","leaves","ice","slab","plant","topsoil","coast","forest-slab-water"];
        foreach(string scene in scenes)
        {
            using var store=new SurfaceStore(null);
            var col=new SurfaceColumn(SurfaceSource.Observed);
            var ids=new int[32768];
            for(int z=0;z<32;z++) for(int x=0;x<32;x++)
            {
                int material=Array.IndexOf(scenes,scene)+1;
                if(scene=="coast") material=x<16?2:1;
                if(scene=="forest-slab-water") material=((x/8+z/8)%4) switch {0=>2,1=>3,2=>5,_=>7};
                int top=material==2?8:8+(x+z)%3;
                col.Set(z*32+x,64+top,infos[material].Color,material==2?-material:material);
                for(int y=0;y<top;y++) ids[(y*32+z)*32+x]=y==top-1?material:1;
            }
            col.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
            store.Put(new(1024,1024),col);
            var tile=new HorizonTile(32768,32768,32);
            foreach(int distance in new[]{64,256,1024,4096,16384})
            foreach(int yaw in new[]{0,90,180,270})
            foreach(int pitch in new[]{0,60})
            foreach(int fov in new[]{25,70,95})
            {
                double a=yaw*Math.PI/180, b=pitch*Math.PI/180;
                int x=32784+(int)(Math.Sin(a)*distance*Math.Cos(b));
                int z=32784+(int)(Math.Cos(a)*distance*Math.Cos(b));
                var view=new HorizonView(x,z,32768,128,-Math.Sin(a),-Math.Cos(a),65536,65536,false,
                    projectionScale:(int)(540/Math.Tan(fov*Math.PI/360)),cameraHeight:75+(int)(Math.Sin(b)*distance));
                // Prime JIT and cache on this fixture, then time meshing only.
                var warm=SurfaceMesher.Build(store,tile,65536,65536,view,models);
                using(var packedWarm=GpuGeometry.Pack(warm,models)) { }
                long allocated=GC.GetAllocatedBytesForCurrentThread(),start=Stopwatch.GetTimestamp();
                var geometry=SurfaceMesher.Build(store,tile,65536,65536,view,models);
                using var packed=GpuGeometry.Pack(geometry,models);
                double ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
                var axes=new int[6];
                for(int v=0;v<geometry.Mesh.VerticesCount;v+=4)
                    if((geometry.Mesh.Flags[v]&VoxelModels.ModelFlag)==0) axes[(int)geometry.Mesh.Uv[2*v+1]%6]++;
                csv.WriteLine(FormattableString.Invariant($"{scene},{distance},{yaw},{pitch},{fov},{ms:F4},{bytes},{geometry.Mesh.VerticesCount/4},{packed.Records*16},{string.Join(',',axes)}"));
            }
        }
        Console.WriteLine($"CPU material matrix: {Path.Combine(output,"material-matrix.csv")} (1080 cases, not GPU frame times).");
    }
}
