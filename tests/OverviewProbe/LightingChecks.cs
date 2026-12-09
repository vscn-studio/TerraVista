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

    public void Hold(ICoreClientAPI api)
    {
        if(anchor==null || restored || api.World.Player?.Entity is not {} player) return;
        player.Pos.SetPos(anchor);
        player.Pos.Motion.Set(0,0,0);
        player.Controls.StopAllMovement();
        api.Input.MousePitch=player.Pos.Pitch=pitch;
        api.Input.MouseYaw=player.Pos.Yaw=yaw;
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
        // Native shader shadow defines follow this setting at compile time.
        // This reload is outside measured gameplay, including its restoration.
        api.Shader.ReloadShaders();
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

    private static void Save(string output,string name)
    {
        var platform=ScreenManager.Platform;
        platform.LoadFrameBuffer((EnumFrameBuffer)(-1));
        try { platform.SaveScreenshot(output,Path.Combine(output,name),false,true,null); }
        finally { platform.UnloadFrameBuffer((EnumFrameBuffer)(-1)); }
    }
}
