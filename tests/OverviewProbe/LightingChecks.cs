using System.Diagnostics;
using System.Reflection;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client;

namespace TerraVista.Tests;

// Optional screenshot audit after all movement timings have been finalized.
// Pinning the final camera here never changes a measured movement route.
internal sealed class LightingChecks
{
    private readonly Stopwatch wait=new();
    private Vec3d? anchor;
    private float pitch,yaw;
    private int stage,frames,originalShadows;
    private bool initialized,restored,hourReady,originalSmooth;
    private byte[]? originalSunlight;
    private ushort[]? beforeFar,afterFar;
    private int farWidth, farHeight;
    private bool sampleNextShadow;

    public void Hold(ICoreClientAPI api)
    {
        if(anchor==null || restored || api.World.Player?.Entity is not {} player) return;
        player.Pos.SetPos(anchor);
        player.Pos.Motion.Set(0,0,0);
        player.Controls.StopAllMovement();
        api.Input.MousePitch=player.Pos.Pitch=pitch;
        api.Input.MouseYaw=player.Pos.Yaw=yaw;
    }

    internal void CaptureFarShadowMap(ICoreClientAPI api,bool after)
    {
        // Read each pair after timing, with a stationary daylight camera. Only
        // TerraVista's far shadow renderer runs between these two callbacks.
        if (!sampleNextShadow || afterFar!=null) return;
        var map=api.Render.FrameBuffers[(int)EnumFrameBuffer.ShadowmapFar];
        if (map.DepthTextureId<=0 || map.FboId!=GL.GetInteger(GetPName.DrawFramebufferBinding)) return;
        int previous=GL.GetInteger(GetPName.ReadFramebufferBinding);
        try
        {
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,map.FboId);
            if (GL.CheckFramebufferStatus(FramebufferTarget.ReadFramebuffer)!=FramebufferErrorCode.FramebufferComplete) return;
            farWidth=map.Width; farHeight=map.Height;
            var depths=new ushort[farWidth*farHeight];
            GL.ReadPixels(0,0,farWidth,farHeight,PixelFormat.DepthComponent,PixelType.UnsignedShort,depths);
            if (after) afterFar=depths; else beforeFar=depths;
        }
        finally { GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,previous); }
    }

    public bool Step(ICoreClientAPI api,string output)
    {
        if(!initialized)
        {
            var player=api.World.Player.Entity;
            anchor=player.Pos.XYZ.Clone();
            pitch=api.Input.MousePitch; yaw=api.Input.MouseYaw;
            originalShadows=api.Settings.Int["shadowMapQuality"];
            originalSmooth=api.Settings.Bool["smoothShadows"];
            initialized=true;
            File.WriteAllText(Path.Combine(output,"lighting-audit.txt"),FormattableString.Invariant(
                $"Camera fixed after timed route: feet={anchor.X:F4},{anchor.Y:F4},{anchor.Z:F4} pitch={pitch:F7} yaw={yaw:F7}; original_shadows={originalShadows}\n"));
            SetStage(api,12,2);
            return false;
        }
        Hold(api);
        double expectedHour=stage==1 ? 0 : 12;
        double hour=api.World.Calendar.HourOfDay;
        double hourError=Math.Min(Math.Abs(hour-expectedHour),24-Math.Abs(hour-expectedHour));
        if(hourError>.1)
        {
            if(wait.Elapsed.TotalSeconds>15) throw new InvalidOperationException($"Lighting time command did not settle: expected {expectedHour}, actual {hour}.");
            hourReady=false;
            return false;
        }
        if(!hourReady)
        {
            hourReady=true;
            frames=0;
            wait.Restart();
            return false;
        }
        frames++;
        if(wait.Elapsed.TotalSeconds<1.5 || frames<8) return false;
        if ((stage==0 || stage==4 && originalShadows==1) && !sampleNextShadow)
        {
            beforeFar=afterFar=null;
            sampleNextShadow=true;
            return false;
        }
        if (sampleNextShadow && (beforeFar==null || afterFar==null))
        {
            if (wait.Elapsed.TotalSeconds>8)
                throw new InvalidOperationException("No complete far shadow framebuffer was available for both caster samples.");
            return false;
        }
        string name=stage switch { 0=>"day",1=>"night",2=>"day-no-shadows",3=>"day-flat-lighting",_=>"day-restored" };
        Record(api,output,name,wait.Elapsed.TotalSeconds,frames);
        Save(output,$"lighting-{name}.png");
        switch(stage++)
        {
            case 0: SetStage(api,0,2); return false;
            case 1: SetStage(api,12,0); return false;
            case 2:
                api.Settings.Bool["smoothShadows"]=false;
                SetStage(api,12,originalShadows); return false;
            case 3:
                api.Settings.Bool["smoothShadows"]=originalSmooth;
                SetStage(api,12,originalShadows); return false;
            default:
                restored=true;
                File.AppendAllText(Path.Combine(output,"lighting-audit.txt"),"Complete: daylight and original shadow setting restored.\n");
                return true;
        }
    }

    private void SetStage(ICoreClientAPI api,int hour,int shadows)
    {
        api.SendChatMessage($"/time set {hour}");
        SetShadows(api,shadows);
        frames=0;
        hourReady=false;
        wait.Restart();
    }

    private static void SetShadows(ICoreClientAPI api,int shadows)
    {
        if(api.Settings.Int["shadowMapQuality"]==shadows) return;
        api.Settings.Int["shadowMapQuality"]=shadows;
        // Follow the native graphics settings dialog. Quality 2 allocates
        // a second depth target that does not exist at startup on quality 1.
        ScreenManager.Platform.RebuildFrameBuffers();
        api.Shader.ReloadShaders();
        int previous=GL.GetInteger(GetPName.ReadFramebufferBinding);
        try
        {
            if (shadows>=1) Validate(EnumFrameBuffer.ShadowmapFar);
            if (shadows>=2) Validate(EnumFrameBuffer.ShadowmapNear);
        }
        finally { GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,previous); }

        void Validate(EnumFrameBuffer cascade)
        {
            var map=api.Render.FrameBuffers[(int)cascade];
            if (map.FboId<=0 || map.DepthTextureId<=0)
                throw new InvalidOperationException($"Missing {cascade} depth target after switching to quality {shadows}.");
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,map.FboId);
            if (GL.CheckFramebufferStatus(FramebufferTarget.ReadFramebuffer)!=FramebufferErrorCode.FramebufferComplete)
                throw new InvalidOperationException($"Incomplete {cascade} framebuffer at quality {shadows}.");
        }
    }

    public void Restore(ICoreClientAPI api)
    {
        if(!initialized || restored) return;
        api.SendChatMessage("/time set 12");
        try { api.Settings.Bool["smoothShadows"]=originalSmooth; SetShadows(api,originalShadows); }
        finally { restored=true; }
    }

    private void Record(ICoreClientAPI api,string output,string name,double elapsed,int frames)
    {
        var uniforms=api.Render.ShaderUniforms;
        string Vector(Vec3f v)=>FormattableString.Invariant($"{v.X:F6},{v.Y:F6},{v.Z:F6}");
        const BindingFlags members=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        object? Field(object? o,string field)=>o?.GetType().GetField(field,members)?.GetValue(o);
        var system=api.ModLoader.Systems.Single(s=>s.GetType().FullName=="TerraVista.TerraVistaSystem");
        var renderer=Field(Field(system,"horizon"),"renderer");
        var models=Field(renderer,"models");
        var sampledCurve=Field(models,"sunLevels") as byte[] ?? throw new InvalidOperationException("The model's native skylight curve is unavailable.");
        originalSunlight??=(byte[])sampledCurve.Clone();
        if(!sampledCurve.SequenceEqual(originalSunlight))
            throw new InvalidOperationException("Changing native lighting settings changed the sampled skylight curve.");
        int openLevel=(int)(models?.GetType().GetProperty("OpenSkyLevel",members)?.GetValue(models)??-1);
        if(openLevel!=Math.Clamp(api.World.SunBrightness,0,31))
            throw new InvalidOperationException("Fallback models do not use the native world's open-sky level.");
        var shader=Field(renderer,"shader") as IShaderProgram;
        var modelShader=Field(renderer,"modelColorShader") as IShaderProgram;
        if (sampleNextShadow && beforeFar!=null && afterFar!=null && shader!=null)
        {
            var depth=Field(renderer,"depth");
            int texture=(int)depth!.GetType().GetProperty("Texture")!.GetValue(depth)!;
            RecordFarReceivers(api,output,texture,shader.ProgramId);
            beforeFar=afterFar=null;
        }
        sampleNextShadow=false;
        float Read(IShaderProgram? program,string uniform)
        {
            if(program==null || program.ProgramId<=0) return float.NaN;
            int location=GL.GetUniformLocation(program.ProgramId,uniform);
            if(location<0) return float.NaN;
            GL.GetUniform(program.ProgramId,location,out float value);
            return value;
        }
        File.AppendAllText(Path.Combine(output,"lighting-audit.txt"),FormattableString.Invariant(
            $"model_open_sky_level={openLevel} sampled_skylight_unchanged=true\n"));
        File.AppendAllText(Path.Combine(output,"lighting-audit.txt"),FormattableString.Invariant(
            $"stage={name} settled_seconds={elapsed:F3} settled_frames={frames} hour={api.World.Calendar.HourOfDay:F6} gameSunBrightness={api.World.SunBrightness} daylight={api.World.Calendar.DayLightStrength:F6} shadows={api.Settings.Int["shadowMapQuality"]} smoothShadows={api.Settings.Bool["smoothShadows"]} ssaoQuality={api.Settings.Int["ssaoQuality"]} shader_program={shader?.ProgramId??0} shader_outdoorLight={Read(shader,"outdoorLight"):F6} model_outdoorLight={Read(modelShader,"outdoorLight"):F6} shader_shadowIntensity={Read(shader,"shadowIntensity"):F6} ambient={Vector(api.Ambient.BlendedAmbientColor)} light_vector={Vector(uniforms.LightPosition3D)} sun_vector={Vector(uniforms.SunPosition3D)} sun_normalized={Vector(api.World.Calendar.SunPositionNormalized)} native_shadowIntensity={uniforms.DropShadowIntensity:F6}\n"));
    }

    private void RecordFarReceivers(ICoreClientAPI api,string output,int texture,int colorProgram)
    {
        var fb=api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary];
        float[] depths=new float[fb.Width*fb.Height], view=new float[16], projection=new float[16];
        int previous=GL.GetInteger(GetPName.TextureBinding2D);
        try
        {
            GL.BindTexture(TextureTarget.Texture2D,texture);
            GL.GetTexImage(TextureTarget.Texture2D,0,PixelFormat.Red,PixelType.Float,depths);
        }
        finally { GL.BindTexture(TextureTarget.Texture2D,previous); }
        GL.GetUniform(colorProgram,GL.GetUniformLocation(colorProgram,"view"),view);
        GL.GetUniform(colorProgram,GL.GetUniformLocation(colorProgram,"projection"),projection);
        float[] inverse=Mat4f.Invert(new float[16],view);
        float[] eye=new float[4],world=new float[4],shadow=new float[4];
        var uniforms=api.Render.ShaderUniforms;
        int native=api.Settings.Int["viewDistance"], eligible=0,shadowed=0,castByLod=0;
        float farthest=0;
        for(int y=4;y<fb.Height;y+=8)
        for(int x=4;x<fb.Width;x+=8)
        {
            float d=depths[y*fb.Width+x];
            if (!(d>0 && d<uniforms.ShadowRangeFar)) continue;
            eye[0]=(2f*(x+.5f)/fb.Width-1+projection[8])*d/projection[0];
            eye[1]=(2f*(y+.5f)/fb.Height-1+projection[9])*d/projection[5];
            eye[2]=-d; eye[3]=1;
            Mat4f.MulWithVec4(inverse,eye,world);
            float radius=MathF.Sqrt(world[0]*world[0]+world[2]*world[2]);
            if (radius<=native+32 || world[0]*world[0]+world[1]*world[1]+world[2]*world[2]>=.8f*.8f*uniforms.ShadowRangeFar*uniforms.ShadowRangeFar) continue;
            Mat4f.MulWithVec4(uniforms.ToShadowMapSpaceMatrixFar,world,shadow);
            if (shadow[0] is <.03f or >.97f || shadow[1] is <.03f or >.97f || shadow[2] is <=0f or >=.98f) continue;
            eligible++;
            int texel=(int)(shadow[1]*farHeight)*farWidth+(int)(shadow[0]*farWidth);
            float reference=(shadow[2]-.0009f)*ushort.MaxValue;
            if (afterFar![texel]+1>=reference) continue;
            shadowed++;
            if (beforeFar![texel]-1<=reference) continue;
            castByLod++;
            farthest=Math.Max(farthest,radius);
        }
        File.AppendAllText(Path.Combine(output,"lighting-audit.txt"), FormattableString.Invariant(
            $"far_shadow_probe quality={api.Settings.Int["shadowMapQuality"]} native={native} map={farWidth}x{farHeight} shader_range={uniforms.ShadowRangeFar:F0} covered_lod_receivers={eligible} occluded_center_taps={shadowed} newly_shadowed_by_lod={castByLod} farthest_newly_shadowed_blocks={farthest:F1}\n"));
    }

    private static void Save(string output,string name)
    {
        var platform=ScreenManager.Platform;
        platform.LoadFrameBuffer((EnumFrameBuffer)(-1));
        try { platform.SaveScreenshot(output,Path.Combine(output,name),false,true,null); }
        finally { platform.UnloadFrameBuffer((EnumFrameBuffer)(-1)); }
    }
}
