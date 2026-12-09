using System.Collections;
using System.Reflection;
using System.Text.Json;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista.Tests;

internal static class ChiselMeshDiagnostics
{
    private const BindingFlags Members=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;

    public static void Run(ICoreClientAPI api,string output)
    {
        var survival=AppDomain.CurrentDomain.GetAssemblies().First(a=>a.GetName().Name=="VSSurvivalMod");
        var type=survival.GetType("Vintagestory.GameContent.BlockEntityMicroBlock",true)!;
        var toUint=type.GetMethod("ToUint",BindingFlags.Public|BindingFlags.Static,null,
            [typeof(int),typeof(int),typeof(int),typeof(int),typeof(int),typeof(int),typeof(int)],null)!;
        var create=type.GetMethods(BindingFlags.Public|BindingFlags.Static).Single(m=>m.Name=="CreateMesh" &&
            m.GetParameters().Length==7 && m.GetParameters()[4].ParameterType==typeof(int));
        var chiseled=api.World.Blocks.First(b=>b!=null && b.Code.Path=="chiseledblock");
        var stones=api.World.Blocks.Where(b=>b!=null && b.BlockMaterial==EnumBlockMaterial.Stone).ToArray();
        var soils=api.World.Blocks.Where(b=>b!=null && b.BlockMaterial==EnumBlockMaterial.Soil).ToArray();
        if(stones.Length==0 || soils.Length==0) throw new InvalidDataException("No stone/soil materials for the chisel fixture.");
        var models=FindModels(api);
        var readFaces=models.GetType().GetMethod("ReadFaces",Members)!;
        var missingFacesProperty=models.GetType().GetProperty("MissingFaces",Members)!;
        int missingFacesBefore=(int)missingFacesProperty.GetValue(models)!;
        uint Cuboid(int x0,int y0,int z0,int x1,int y1,int z1,int material)=>(uint)toUint.Invoke(null,[x0,y0,z0,x1,y1,z1,material])!;
        uint[] original=[Cuboid(0,0,0,16,16,16,0)];
        var fixture=new List<uint>
        {
            Cuboid(2,0,2,14,8,14,0),
            Cuboid(4,8,4,12,16,12,1)
        };
        var blockIds=new[]{stones[0].Id,soils[0].Id};
        // The native microblock builder reads neighbouring voxel materials
        // when a world position is supplied. Without it, the synthetic mesh's
        // material references do not match the native ref-list layout.
        var pos=new BlockPos(2553,121,2570);
        var mesh=(MeshData)create.Invoke(null,[api,fixture,blockIds,Array.Empty<int>(),0,original,pos])!;
        var faceEnumerable=(IEnumerable)readFaces.Invoke(models,[chiseled,mesh,false])!;
        int faces=0,invalidUvs=0,zeroUvs=0,invalidTextureIndices=0;
        var pages=new Dictionary<int,int>();
        int faceCount=mesh.IndicesCount/(mesh.IndicesPerFace>0?mesh.IndicesPerFace:3);
        if(mesh.TextureIndices!=null)
            for(int face=0;face<Math.Min(faceCount,mesh.TextureIndicesCount);face++)
                if(mesh.TextureIds==null || (uint)mesh.TextureIndices[face]>=(uint)mesh.TextureIds.Length)
                    invalidTextureIndices++;
        foreach(var face in faceEnumerable)
        {
            faces++;
            int flags=(int)face!.GetType().GetProperty("Flags")!.GetValue(face)!;
            int page=(flags>>18)&7;
            pages[page]=pages.GetValueOrDefault(page)+1;
            var corners=(Array)face.GetType().GetProperty("Corners")!.GetValue(face)!;
            foreach(var corner in corners)
            {
                var uv=(System.Numerics.Vector2)corner!.GetType().GetProperty("Uv")!.GetValue(corner)!;
                if(!float.IsFinite(uv.X)||!float.IsFinite(uv.Y)||uv.X<0||uv.X>1||uv.Y<0||uv.Y>1) invalidUvs++;
                if(uv==System.Numerics.Vector2.Zero) zeroUvs++;
            }
        }
        var report=new
        {
            ChiseledBlock=chiseled.Code.ToString(),
            MaterialIds=blockIds,
            MeshVertices=mesh.VerticesCount,
            MeshIndices=mesh.IndicesCount,
            TextureIds=mesh.TextureIds,
            TextureIndexCount=mesh.TextureIndicesCount,
            RenderPassCount=mesh.RenderPassCount,
            ColorMapCount=mesh.ColorMapIdsCount,
            XyzFaceCount=mesh.XyzFacesCount,
            CapturedFaces=faces,
            FacesByAtlasPage=pages,
            InvalidUvCount=invalidUvs,
            ZeroUvComponentCount=zeroUvs,
            InvalidTextureIndexCount=invalidTextureIndices,
            MissingFaceCount=(int)missingFacesProperty.GetValue(models)!-missingFacesBefore
        };
        File.WriteAllText(output,JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
        if(mesh.VerticesCount==0 || faces==0 || invalidUvs>0 || invalidTextureIndices>0 || report.MissingFaceCount>0)
            throw new InvalidDataException($"Native chisel material/UV capture failed. See {output}");
    }

    private static object FindModels(ICoreClientAPI api)
    {
        var system=api.ModLoader.Systems.First(s=>s.GetType().FullName=="TerraVista.TerraVistaSystem");
        object? Read(object? instance,string field)=>instance?.GetType().GetField(field,Members)?.GetValue(instance);
        return Read(Read(system,"horizon"),"models") ?? throw new InvalidOperationException("TerraVista model cache is unavailable.");
    }
}

public sealed class ChiselMeshDiagnosticSystem : ModSystem
{
    private bool completed;

    public override void StartClientSide(ICoreClientAPI api)
    {
        if(Environment.GetEnvironmentVariable("TERRAVISTA_CHISEL_DIAGNOSTICS") is not {Length:>0} output) return;
        api.Event.RegisterGameTickListener(_=>
        {
            var game=(ClientMain)api.World;
            if(completed || !game.BlocksReceivedAndLoaded) return;
            completed=true;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                ChiselMeshDiagnostics.Run(api,output);
                OverviewProbe.ExitAfterSave(game,
                    ()=>File.WriteAllText(output+".result","PASS native chisel mesh/material capture"));
            }
            catch(Exception e)
            {
                File.WriteAllText(output+".result","FAIL "+e);
                OverviewProbe.ExitAfterSave(game,()=>{});
            }
        },500);
    }
}
