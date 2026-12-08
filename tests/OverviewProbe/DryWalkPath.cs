using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace TerraVista.Tests;

internal sealed class DryWalkPath(IBlockAccessor blocks)
{
    private readonly BlockPos pos=new(0);
    private static readonly int[] Turns=[0,1,-1,2,-2,3,-3,4];

    public bool Wet(EntityPlayer player)
    {
        var feet=player.Pos;
        if (player.FeetInLiquid || player.Swimming) return true;
        if (feet.Y>=blocks.MapSizeY) return false;
        pos.Set((int)Math.Floor(feet.X),(int)Math.Floor(feet.Y+.02),(int)Math.Floor(feet.Z));
        return blocks.GetBlock(pos,BlockLayersAccess.Fluid).IsLiquid();
    }

    public bool ChooseHeading(EntityPlayer player,ref float yaw,out bool waterAhead)
    {
        var feet=player.Pos;
        double half=Math.Max(.35,player.CollisionBox.XSize*.5+.05);
        waterAhead=false;
        foreach (int turn in Turns)
        {
            float direction=yaw+turn*MathF.PI/4;
            if (Clear(feet.X,feet.Y,feet.Z,direction,half,out bool water))
            { yaw=direction; return true; }
            if (turn==0) waterAhead=water;
        }
        return false;
    }

    // Check both edges of the player's footprint, including the entire jump
    // and landing distance. Unknown columns, tall walls and drops block a route.
    private bool Clear(double x,double y,double z,float yaw,double half,out bool water)
    {
        double dx=Math.Sin(yaw),dz=Math.Cos(yaw);
        water=false;
        for (int lane=-1;lane<=1;lane++)
        {
            double floor=y;
            for (int i=1;i<=8;i++)
            {
                double px=x+dx*(.5*i)+lane*half*dz, pz=z+dz*(.5*i)-lane*half*dx;
                if (!TryFloor(px,pz,floor,i==1?2.25:1.1,out floor,out bool wet))
                { water=wet; return false; }
            }
        }
        return true;
    }

    private bool TryFloor(double x,double z,double previous,double drop,out double floor,out bool water)
    {
        floor=previous; water=false;
        int bx=(int)Math.Floor(x),bz=(int)Math.Floor(z);
        double fx=x-bx,fz=z-bz;
        if ((uint)bx>=blocks.MapSizeX || (uint)bz>=blocks.MapSizeZ) return false;
        for (int y=(int)Math.Floor(previous+1.01);y>=Math.Max(0,(int)Math.Floor(previous-drop)-1);y--)
        {
            pos.Set(bx,y,bz);
            if (blocks.GetChunkAtBlockPos(pos) is not IClientChunk {LoadedFromServer:true}) return false;
            if (blocks.GetBlock(pos,BlockLayersAccess.Fluid).IsLiquid()) { water=true; return false; }
            var solid=blocks.GetBlock(pos,BlockLayersAccess.Solid);
            var boxes=solid.GetCollisionBoxes(blocks,pos);
            if (boxes==null) continue;
            double top=double.NegativeInfinity;
            foreach (var box in boxes)
                if (fx>=box.X1 && fx<=box.X2 && fz>=box.Z1 && fz<=box.Z2) top=Math.Max(top,y+box.Y2);
            if (!double.IsFinite(top)) continue;
            if (top>previous+1.05 || top<previous-drop) return false;
            // Reject a low ceiling or water over the landing surface, allowing
            // solid bridges above a river and the actual height of ground slabs.
            for (int head=(int)Math.Floor(top+.01);head<=Math.Floor(top+1.8);head++)
            {
                pos.Set(bx,head,bz);
                if (blocks.GetChunkAtBlockPos(pos) is not IClientChunk {LoadedFromServer:true}) return false;
                if (blocks.GetBlock(pos,BlockLayersAccess.Fluid).IsLiquid()) { water=true; return false; }
                var above=blocks.GetBlock(pos,BlockLayersAccess.Solid).GetCollisionBoxes(blocks,pos);
                if (above!=null)
                    foreach (var box in above)
                        if (fx>=box.X1 && fx<=box.X2 && fz>=box.Z1 && fz<=box.Z2 &&
                            head+box.Y2>top+.01 && head+box.Y1<top+1.8) return false;
            }
            floor=top; return true;
        }
        return false;
    }

    public Vec3d? FindDryStart(EntityPlayer player)
    {
        int cx=(int)Math.Floor(player.Pos.X),cz=(int)Math.Floor(player.Pos.Z);
        for (int radius=2;radius<=40;radius+=2)
        for (int i=-radius;i<=radius;i+=2)
        for (int side=0;side<4;side++)
        {
            int x=cx+(side<2?i:side==2?radius:-radius),z=cz+(side<2?(side==0?radius:-radius):i);
            if ((uint)x>=blocks.MapSizeX || (uint)z>=blocks.MapSizeZ) continue;
            pos.Set(x,0,z);
            int surface=blocks.GetTerrainMapheightAt(pos)+1;
            if (surface<=1 || !TryFloor(x+.5,z+.5,surface,1.1,out double floor,out _)) continue;
            if (Clear(x+.5,floor,z+.5,player.Pos.Yaw,.4,out _)) return new(x+.5,floor+.01,z+.5);
        }
        return null;
    }
}
