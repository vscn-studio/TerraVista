#version 330 core
in vec3 relativePos;
in vec3 eyePos;
in vec3 shadowWorldPos;
in vec3 albedo;
in vec3 localPos;
flat in int faceMaterial;
flat in vec3 faceNormal;
in vec3 eyeNormal;
uniform sampler2D materialTable;
uniform sampler2D horizonDepth;
uniform int depthPass;
#ifndef TV_MODEL
#define TV_MODEL(test) (test)
#endif
uniform int shadowRender;
uniform sampler2D colorAtlas;
uniform sampler2D atlas0;
uniform sampler2D atlas1;
uniform sampler2D atlas2;
uniform sampler2D atlas3;
uniform sampler2D atlas4;
uniform sampler2D atlas5;
uniform sampler2D atlas6;
uniform sampler2D atlas7;
uniform vec4 cacheSettings; // published slots, maximum reduction level, mip filtering, final level
uniform float textureNativeDetail;
uniform float textureAverageAllowed;
uniform vec4 textureRange; // maximum (0 = native), minimum, adaptive, blend mip levels
uniform int spriteTableRow;
flat in int modelFlags;
flat in vec2 modelOwner;
flat in float modelOwnerY;
flat in int modelShell;
flat in int faceMaps;
in vec3 nativeLight;
in float nativeFog;
#if SHADOWQUALITY > 0
in float nativeBlockBrightness;
#endif
in vec2 modelUv;
uniform sampler2D nativeSections;
uniform vec2 nativeCamera;
uniform vec2 depthProjection;
flat in int lodStep;
uniform vec4 fogColor;
#define rgbaFog fogColor
// Large merged faces cannot interpolate the native cascade fade from their
// corners: its nonlinear range check changes with the chosen triangulation.
// Keep the native sampler, but provide coordinates evaluated at each pixel.
#define in
#include fogandlight.fsh
#undef in
#include underwatereffects.fsh
#define out
#define shadowCoordsFar pixelShadowFar
#define shadowCoordsNear pixelShadowNear
#include shadowcoords.vsh
#undef shadowCoordsFar
#undef shadowCoordsNear
#undef out
in vec2 climateColorMapUv;
in vec2 seasonColorMapUv;
in float frostAlpha;
in float seasonWeight;
in float heretemp;
// Models interpolate the native vertex tints. Greedy terrain faces can
// span hundreds of blocks, so their climate still comes from each pixel.
#define climateColorMapUv surfaceClimateUv
#define seasonColorMapUv surfaceSeasonUv
#define seasonWeight surfaceSeasonWeight
#define frostAlpha surfaceFrostAlpha
#define heretemp surfaceTemp
#define out
#include colormap.vsh
#undef out
#undef climateColorMapUv
#undef seasonColorMapUv
#undef seasonWeight
#undef frostAlpha
#undef heretemp
#include terravistaclimate.ash
#include terravistalight.ash
vec4 sprite(int page,vec2 uv,vec2 dx,vec2 dy) {
    switch(page) {
        case 0: return textureGrad(atlas0,uv,dx,dy);
        case 1: return textureGrad(atlas1,uv,dx,dy);
        case 2: return textureGrad(atlas2,uv,dx,dy);
        case 3: return textureGrad(atlas3,uv,dx,dy);
        case 4: return textureGrad(atlas4,uv,dx,dy);
        case 5: return textureGrad(atlas5,uv,dx,dy);
        case 6: return textureGrad(atlas6,uv,dx,dy);
        case 7: return textureGrad(atlas7,uv,dx,dy);
    }
    return vec4(1);
}
uniform float fogMin;
uniform float fogDensity;
uniform float outdoorLight;
uniform vec3 waterPhase;
uniform float rainIntensity;
uniform vec2 waterWind;
uniform vec3 foamOrigin;
uniform vec3 playerpos;
uniform vec3 sunPosition;
uniform vec3 reflectColor;
uniform float sunSpecular;
uniform float windSpeed;
uniform float radius;
uniform float nativeRadius;
uniform int overview;
uniform vec4 worldBounds;
uniform float modelProjectionScale;
// The game binds different draw buffers for opaque terrain and OIT. The
// first four native OIT outputs occupy the same locations as the G-buffer.
#include oit.fsh

// Distant pixels cover a much larger world-space footprint than native chunks.
// Reuse the game's shadow maps, cascade weights and intensity, but use four
// bilinear taps outside the native view instead of the native 3x3 PCF kernel.
// Keep the native kernel intact through the hand-off distance.
float distantShadowBrightness() {
    float brightness=1.0;
#if SHADOWQUALITY > 0
    float totalFar=0.0;
    if (shadowCoordsFar.w>0.0) {
        for (int x=0;x<2;x++) for (int y=0;y<2;y++) {
            vec2 offset=(vec2(x,y)-0.5)*vec2(shadowMapWidthInv,shadowMapHeightInv);
            totalFar+=texture(shadowMapFar,vec3(shadowCoordsFar.xy+offset,shadowCoordsFar.z-0.0009));
        }
        brightness-=shadowIntensity*(1.0-totalFar*0.25)*shadowCoordsFar.w*0.5;
    }
#if SHADOWQUALITY > 1
    float totalNear=0.0;
    if (shadowCoordsNear.w>0.0) {
        for (int x=0;x<2;x++) for (int y=0;y<2;y++) {
            vec2 offset=(vec2(x,y)-0.5)*vec2(shadowMapWidthInv,shadowMapHeightInv);
            totalNear+=texture(shadowMapNear,vec3(shadowCoordsNear.xy+offset,shadowCoordsNear.z-0.0005));
        }
        brightness-=shadowIntensity*(1.0-totalNear*0.25)*shadowCoordsNear.w*0.5;
    }
#endif
    brightness=clamp(brightness+blockBrightness,0.0,1.0);
#endif
    return brightness;
}

void setFaceClimate(bool model) {
    if (model) {
        surfaceClimateUv=climateColorMapUv; surfaceSeasonUv=seasonColorMapUv;
        surfaceFrostAlpha=frostAlpha; surfaceSeasonWeight=seasonWeight; surfaceTemp=heretemp;
        return;
    }
    surfaceClimateUv=surfaceSeasonUv=vec2(-1.0);
    surfaceFrostAlpha=surfaceSeasonWeight=surfaceTemp=0.0;
    if (faceMaps==0) return;
    vec3 pos=floor(relativePos+playerpos-faceNormal*0.003)+0.5;
    calcColorMapUvs(horizonClimate(faceMaps,pos.xz-playerpos.xz,pos.y),vec4(pos,1.0),outdoorLight,(modelFlags&(1<<16))!=0);
}

vec4 getColorMapped(sampler2D atlas,vec4 color) {
    bool mapped=surfaceClimateUv.x>=0.0 || (surfaceSeasonUv.x>=0.0 && surfaceSeasonWeight>0.0);
    vec4 tint=surfaceClimateUv.x>=0.0 ? textureLod(atlas,surfaceClimateUv,0.0) : vec4(1.0);
    if (surfaceSeasonUv.x>=0.0 && surfaceSeasonWeight>0.0)
        tint=mix(tint,textureLod(atlas,surfaceSeasonUv,0.0),surfaceSeasonWeight);
    if (surfaceFrostAlpha>0.0) {
        float amount=clamp((0.333-surfaceTemp)*15.0,0.0,1.0)*surfaceFrostAlpha;
        if (mapped) tint.rgb=mix(tint.rgb,vec3(1.0),amount);
        else color.rgb=mix(color.rgb,vec3(dot(color.rgb,vec3(1.0/3.0))+0.2*surfaceFrostAlpha),amount);
    }
    return color*tint;
}

vec4 sampleFace(int page,vec2 origin,vec2 extent,vec2 uv,vec2 gx,vec2 gy,vec2 axis) {
    if (axis==vec2(0.0)) return sprite(page,origin+fract(uv)*extent,gx*extent,gy*extent);
    vec4 color=vec4(0.0);
    for (int i=0;i<4;i++) {
        vec2 tap=origin+fract(uv+axis*((float(i)-1.5)*0.25))*extent;
        color+=sprite(page,tap,gx*extent,gy*extent);
    }
    return color*0.25;
}
vec4 sampleGrass(int page,vec2 origin,vec2 extent,vec2 uv,vec2 gx,vec2 gy,vec2 axis) {
    // The left and right halves are different sprites. Keep every filter
    // tap inside this block face, including along the transparent lower edge.
    vec2 inset=min(vec2(0.49),max(0.5/(extent*vec2(textureSize(atlas0,0))),0.5*(abs(gx)+abs(gy))));
    vec2 local=fract(uv);
    if (axis==vec2(0.0))
        return sprite(page,origin+clamp(local,inset,1.0-inset)*extent,gx*extent,gy*extent);
    vec4 grass=vec4(0.0);
    for (int i=0;i<4;i++) {
        vec2 tap=clamp(local+axis*((float(i)-1.5)*0.25),inset,1.0-inset);
        grass+=sprite(page,origin+tap*extent,gx*extent,gy*extent);
    }
    return grass*0.25;
}
vec4 cachedFace(int flags,vec2 uv,float footprint,vec2 axis) {
    const int grid=16;
    float cell=float(textureSize(atlas7,0).x/grid);
    // Derivatives account for distance, FOV, zoom and the face's screen area.
    float level=cacheSettings.y>0.0 ? clamp(log2(max(1.0,cell*footprint)),0.0,cacheSettings.y) : 0.0;
    level=max(level,float((flags>>6)&15));
    if (cacheSettings.z>0.0)
        level=clamp(max(level,log2(max(1.0,cell*footprint))),0.0,cacheSettings.w);
    else level=floor(level+0.5);
    // Mips are aligned to the power-of-two cell grid and use the native
    // nearest-within-mip sampler. Keep coordinates at base-level texel centres;
    // a ceil(level) inset made UVs jump whenever the selected mip changed.
    float inset=0.5/cell;
    int slot=(flags>>15)-1;
    vec2 origin=vec2(slot%grid,slot/grid);
    int taps=axis==vec2(0.0) || level>=cacheSettings.w ? 1 : 4;
    vec4 color=vec4(0.0);
    for (int i=0;i<taps;i++) {
        vec2 local=fract(uv+axis*((float(i)+0.5)/float(taps)-0.5));
        color+=textureLod(atlas7,(origin+clamp(local,vec2(inset),vec2(1.0-inset)))/float(grid),level);
    }
    return color/float(taps);
}

ivec2 spriteAddress(int sub) {
    return ivec2((sub&31)*8,spriteTableRow+(sub>>5));
}
vec3 unpackColor(float value) {
    return vec3((ivec3(int(value))>>ivec3(0,8,16))&255)/255.0;
}
float spriteFootprint(vec2 dx,vec2 dy) {
    float a=dot(dx,dx), b=dot(dx,dy), c=dot(dy,dy);
    float major=sqrt(max(0.00000001,0.5*(a+c+length(vec2(a-c,2.0*b)))));
    float minor=abs(dx.x*dy.y-dx.y*dy.x)/major;
    return max(minor,0.25*major);
}
float requestedWidth(float footprint,float width) {
    float upper=textureRange.x>0.0 ? min(textureRange.x,width) : width;
    return textureRange.z>0.0 ? clamp(1.0/max(0.000001,footprint),min(textureRange.y,upper),upper) : upper;
}

// With an uncapped texture setting, keep the original atlas through the native
// view edge and hand detail to the distant cache over two tile widths. This
// avoids a hard blur step at the first pixel outside native chunks. Explicit
// texture caps remain authoritative and skip this quality override.
float nativeTextureWeight(float distance) {
    if (textureRange.x!=0.0) return 0.0;
    float band=max(64.0,nativeRadius*0.25);
    return 1.0-smoothstep(nativeRadius,nativeRadius+band,distance);
}

// Keep resolved cutout holes, then fade to four measured coverage values
// and finally one area average as a sprite shrinks below a screen pixel.
vec4 foliageSwatch(int sub,vec2 local,float footprint,float nativeWeight,out float weight) {
    weight=0.0;
    if (textureAverageAllowed==0.0 || sub<=0 || nativeWeight>=1.0 || footprint<=0.125) return vec4(0.0);
    vec4 swatch=texelFetch(materialTable,spriteAddress(sub)+ivec2(3,0),0);
    if (swatch.w<0.5) return vec4(0.0);
    weight=(1.0-nativeWeight)*smoothstep(0.125,0.5,footprint);
    float alpha=swatch.y;
    if (footprint<1.0) {
        vec4 quadrants=vec4((ivec4(int(swatch.z))>>ivec4(0,6,12,18))&63)/63.0;
        vec2 t=clamp(local*2.0-0.5,0.0,1.0);
        float localAlpha=mix(mix(quadrants.x,quadrants.y,t.x),mix(quadrants.z,quadrants.w,t.x),t.y);
        alpha=mix(localAlpha,alpha,smoothstep(0.5,1.0,footprint));
    }
    return vec4(unpackColor(swatch.x),alpha);
}

// part selects the whole sprite (0) or one of the two grass overlays (1,2).
vec3 regionColor(int sub,int part,int page,vec2 origin,vec2 extent,vec2 local,float footprint,vec3 native) {
    if (textureRange.x<0.0 || sub<=0) return native;
    vec2 atlasSize=vec2(textureSize(atlas0,0));
    vec2 size=max(vec2(1.0),ceil((origin+extent)*atlasSize)-floor(origin*atlasSize));
    float width=max(size.x,size.y), wanted=requestedWidth(footprint,width);
    if ((textureRange.x==0.0 || textureRange.x>=width) && width*footprint<=1.0) return native;
    if (textureRange.w<0.5) wanted=clamp(exp2(floor(log2(wanted)+0.5)),1.0,width);
    // Native mips already serve readable uncapped sprites. A manually selected
    // cap uses a stable texel grid inside the particular face or overlay.
    bool capped=textureRange.x>0.0 && textureRange.x<width && footprint*textureRange.x<1.0;
    bool atMinimum=textureRange.y>1.0 && footprint*textureRange.y>1.0;
    if ((wanted>4.0 || part!=0 && wanted>2.0) && (capped || atMinimum)) {
        vec2 grid=max(vec2(1.0),round(size*(wanted/width)));
        vec2 center=(clamp(floor(local*grid),vec2(0.0),grid-1.0)+0.5)/grid;
        vec2 grad=extent/grid*0.5;
        vec4 cap=sprite(page,origin+center*extent,vec2(grad.x,0.0),vec2(0.0,grad.y));
        if (cap.a>0.01) native=cap.rgb;
        else {
            vec4 swatch=texelFetch(materialTable,spriteAddress(sub)+ivec2(1,0),0);
            if (swatch.w>0.5) native=unpackColor(swatch[part]);
        }
    }
    if (wanted>=8.0 || part!=0 && wanted>=4.0) return native;
    ivec2 address=spriteAddress(sub);
    vec4 means=texelFetch(materialTable,address+ivec2(1,0),0);
    if (means.w<0.5) return native;
    vec3 mean=unpackColor(means[part]);
    if (wanted<=1.0) return mean;
    ivec2 cell=clamp(ivec2(floor(local*4.0)),ivec2(0),ivec2(3)), halfCell=cell/2;
    vec3 two;
    if (part==0) two=unpackColor(texelFetch(materialTable,address+ivec2(2,0),0)[halfCell.y*2+halfCell.x]);
    else {
        int x=(part-1)*2+halfCell.x, row=4+2*halfCell.y;
        two=0.5*(unpackColor(texelFetch(materialTable,address+ivec2(row,0),0)[x])+
                 unpackColor(texelFetch(materialTable,address+ivec2(row+1,0),0)[x]));
    }
    if (wanted<=2.0) return mix(mean,two,log2(wanted));
    if (part!=0) return mix(two,native,log2(wanted*0.5));
    vec3 four=unpackColor(texelFetch(materialTable,address+ivec2(4+cell.y,0),0)[cell.x]);
    if (wanted<=4.0) return mix(two,four,log2(wanted*0.5));
    return mix(four,native,log2(wanted*0.25));
}

int terrainSide(vec3 normal) {
    return normal.y>0.5 ? 0 : normal.y < -0.5 ? 5 : normal.x < -0.5 ? 1 : normal.x > 0.5 ? 2 : normal.z < 0.0 ? 3 : 4;
}
float faceGradients(vec2 dx,vec2 dy,out vec2 gx,out vec2 gy,out vec2 axis,out float minor) {
    float aa=dot(dx,dx), bb=dot(dx,dy), cc=dot(dy,dy);
    float major=sqrt(max(0.000001,0.5*(aa+cc+length(vec2(aa-cc,2.0*bb)))));
    minor=abs(dx.x*dy.y-dx.y*dy.x)/major;
    bool oblique=major>0.16 && minor<0.55*major && minor<1.5;
    float footprint=oblique ? max(minor,major*0.25) : major;
    float scale=min(0.8*footprint,0.16)/major;
    gx=dx*scale; gy=dy*scale; axis=vec2(0.0);
    if (oblique) {
        // Four area samples must span the screen pixel's major-axis
        // footprint. A unit vector samples only a fraction of a block at any
        // distance, so distant repeating textures alias into visible noise.
        float angle=0.5*atan(2.0*bb,aa-cc);
        axis=(dx*cos(angle)+dy*sin(angle))*1.3333333;
    }
    return footprint;
}
bool cutoutHole(vec2 uv,vec2 dx,vec2 dy) {
    int index=abs(faceMaterial)*16+terrainSide(faceNormal)*2;
    ivec2 at=ivec2(index&255,index>>8);
    if (faceMaterial==0 || at.y>=spriteTableRow) return false;
    vec4 info=texelFetch(materialTable,at+ivec2(1,0),0);
    int flags=int(info.w), page=(flags&15)-1;
    if ((flags&16)==0 || page<0) return false;
    vec4 rect=texelFetch(materialTable,at,0);
    vec2 gx,gy,axis; float minor;
    float footprint=faceGradients(dx,dy,gx,gy,axis,minor);
    float weight;
    vec4 coarse=foliageSwatch(int(info.x)>>8,fract(uv),footprint,nativeTextureWeight(length(relativePos.xz)),weight);
    float alpha=coarse.a;
    if (weight<1.0) alpha=mix(sampleFace(page,rect.xy,rect.zw-rect.xy,uv,gx,gy,axis).a,alpha,weight);
    return alpha<0.25;
}
vec3 surfaceColor(vec3 normal,vec2 worldUV,vec2 dx,vec2 dy,float haze,float shadow,out bool isWater,out float opacity) {
    isWater=false;
    opacity=1.0;
    if (faceMaterial == 0) return albedo;
    int side=terrainSide(normal);
    int index = abs(faceMaterial) * 16 + side*2;
    ivec2 at = ivec2(index & 255, index >> 8);
    if (at.y >= spriteTableRow) return albedo;
    vec4 rect = texelFetch(materialTable, at, 0);
    vec4 info = texelFetch(materialTable, at + ivec2(1,0), 0);
    int sub=int(info.x)>>8;
    vec3 average=vec3(float(int(info.x)&255)/255.0,info.yz);
    int page = (int(info.w)&15) - 1;
    if (page < 0) return albedo;
    vec2 size = rect.zw - rect.xy;
    int flags=int(info.w);
#if !defined(depthPass) || depthPass == 3
    if ((flags&32)!=0) {
        isWater=true;
        float waterFootprint=spriteFootprint(dx,dy);
        float nativeWeight=nativeTextureWeight(length(relativePos.xz));
        vec2 flow=texelFetch(materialTable,ivec2((index&240)+14,at.y),0).xy;
        if (normal.y<0.5) flow=vec2(0,-min(0.65,length(flow)));
        float detail=1.0-smoothstep(1.0,3.0,max(length(dx),length(dy)));
        vec3 pos=relativePos+foamOrigin;
        vec4 tex=vec4(0.0);
        float waterSourceWidth=max(size.x*textureSize(atlas0,0).x,size.y*textureSize(atlas0,0).y);
        bool useMean=nativeWeight<=0.0 && textureRange.x>=0.0 && sub>0 && requestedWidth(waterFootprint,waterSourceWidth)<=1.0;
        if (useMean) {
            vec4 mean=texelFetch(materialTable,spriteAddress(sub)+ivec2(3,0),0);
            useMean=mean.w>0.5;
            tex=vec4(unpackColor(mean.x),mean.y);
        }
        if (!useMean) {
        vec2 border=1.0/(vec2(textureSize(atlas0,0))*size);
        // A grazing ray intersects the wave before it reaches the mean plane.
        // Offset UVs on the greedy surface without opening gaps at its edges.
        vec2 waveUv=worldUV;
        if (normal.y>0.5 && detail>0.0 && waterWind.y>0.0) {
            float height=gnoise(vec3((relativePos.xz+playerpos.xz)/3.0,waterPhase.z/8.0+waterWind.x/4.0))*waterWind.y*0.2;
            waveUv+=clamp(relativePos.xz/max(1.0,abs(relativePos.y)),vec2(-8.0),vec2(8.0))*height*detail;
        }
        vec2 uv=clamp(fract(waveUv+flow*waterPhase.y),border,1.0-border);
        float weight=smoothstep(0.0,1.0,abs(mod(waterPhase.x+length(relativePos.xz+playerpos.xz)/3.0,2.0)-1.0));
        // Keep the grazing footprint inside this sprite's padded mip levels.
        float stretch=min(1.0,0.5/max(0.0001,max(length(dx),length(dy))));
        vec2 gx=dx*size*stretch,gy=dy*size*stretch;
        tex=sprite(page,rect.xy+uv*size,gx,gy);
        if (nativeWeight<1.0) {
            vec3 reducedTex=regionColor(sub,0,page,rect.xy,size,uv,waterFootprint,tex.rgb);
            tex.rgb=mix(reducedTex,tex.rgb,nativeWeight);
        }
        if (flow==vec2(0.0)) {
            vec4 reverse=sprite(page,rect.xy+(1.0-uv)*size,-gx,-gy);
            if (nativeWeight<1.0) {
                vec3 reducedReverse=regionColor(sub,0,page,rect.xy,size,1.0-uv,waterFootprint,reverse.rgb);
                reverse.rgb=mix(reducedReverse,reverse.rgb,nativeWeight);
            }
            tex=mix(reverse,tex,weight);
        }
        }
        vec4 tint=getColorMapped(colorAtlas,vec4(1.0));
        vec3 eye=normalize(relativePos-vec3(0,3.5,0));
        float fresnel=max(0.2,0.01+4.5*pow(max(0.0,1.0+dot(eye,normal)),3.0));
        float mappedAlpha=tex.a*tint.a;
        float viewAlpha=min(1.5,fresnel)*0.8*(normal.y<0.5 ? 1.0/3.0 : 1.0);
        vec3 sunlight=nativeLight;
        vec3 water=tex.rgb*tint.rgb*sunlight*shadow;
#if FOAMEFFECT > 0
        float alpha=mappedAlpha*(viewAlpha+max(0.0,mappedAlpha-0.4));
        vec3 ripple=vec3(pos.x+pos.y,pos.z,waterPhase.y);
        float noise=0.0, scatter=0.25, slope=0.0;
        if (detail>0.0) {
            noise=gnoise(ripple)*detail;
            scatter+=(gnoise(vec3(ripple.xy*0.4,ripple.z))*detail+noise)*0.25;
            slope=noise/20.0+max(0.0,gnoise(vec3(pos.xz,waterPhase.z/8.0+waterWind.x/6.0))/10.0)*detail;
        }
        float bright=dot(sunlight,vec3(1.0/3.0));
        water+=bright*max(0.0,scatter)*0.1;
        vec3 reflected=reflect(sunPosition,normalize(vec3(slope,1.0,-slope)));
        float spec=pow(max(0.0,dot(reflected,eye)),50.0)*clamp(sunPosition.y*10.0,0.0,1.0)*
            clamp(1.5-sunPosition.y,0.0,1.0)*sunSpecular*max(normal.y,0.0);
        float weightSpec=clamp(spec,0.0,1.0);
#if SHADOWQUALITY > 0
        weightSpec*=pow(shadow,4.0)*clamp(1.5*shadowIntensity,0.0,1.0);
#endif
        water=mix(water,applyFog(vec4(reflectColor,1.0),haze).rgb,weightSpec);
        alpha+=max(0.0,scatter/((12.0-8.0*min(1.0,windSpeed))*clamp(fresnel,0.5,1.0)))+weightSpec*spec*0.5;
        if (rainIntensity>0.001 && normal.y>0.5 && detail>0.0) {
            vec2 rp=pos.xz*(5.0*rainIntensity), cell=floor(rp);
            float splash=0.0;
            for (int j=-1;j<=1;j++) for (int i=-1;i<=1;i++) {
                vec2 ij=vec2(i,j)+cell;
                vec2 drop=fract(sin(vec2(dot(ij,vec2(12.71,31.17)),dot(ij,vec2(26.95,18.33))))*43758.5453);
                float dist=length(vec2(i,j)+drop-fract(rp));
                splash+=smoothstep(0.99,0.999,max(0.0,cos(dist-waterPhase.z*2.7)))*(1.0-min(1.0,dist));
            }
            water*=1.0+splash*detail;
            alpha+=max(0.0,0.5-alpha)*0.5*splash*detail;
        }
#else
        float alpha=mappedAlpha*(viewAlpha+mappedAlpha);
#endif
        if (flow!=vec2(0.0)) alpha*=1.2*length(flow);
        opacity=clamp(alpha+haze,0.0,1.0);
        return applySpheresFog(applyFog(vec4(water,opacity),haze),haze,relativePos).rgb;
    }
#endif
    // Explicit derivatives preserve tiling on greedy quads. Limit the far mip footprint
    // to the tile's own texels so adjacent sprites never bleed into the horizon.
    vec2 gx,gy,axis; float minor;
    float footprint=faceGradients(dx,dy,gx,gy,axis,minor);
    bool cached=(flags>>15)>0 && cacheSettings.x>0.0;
    vec2 sourceSize=size*vec2(textureSize(atlas0,0));
    float sourceWidth=max(sourceSize.x,sourceSize.y);
    float wanted=textureRange.x<0.0 ? 1e5 : requestedWidth(footprint,sourceWidth);
    float nativeWeight=nativeTextureWeight(length(relativePos.xz));
    // A subpixel opaque face only needs its measured colour and normal.
    // Keep topsoil's independent overlay and foliage coverage on their own paths.
    if (nativeWeight==0.0 && wanted<=1.0 && sub>0 && (flags&(1024|16384|16))==1024) {
        vec4 swatch=texelFetch(materialTable,spriteAddress(sub)+ivec2(3,0),0);
        if (swatch.w>0.5) return getColorMapped(colorAtlas,vec4(unpackColor(swatch.x),1.0)).rgb;
    }
    float foliageWeight=0.0;
    vec4 coarse=vec4(0.0);
    if ((flags&16)!=0) {
        coarse=foliageSwatch(sub,fract(worldUV),footprint,nativeWeight,foliageWeight);
        if (foliageWeight==1.0 && (flags&16384)==0) {
            opacity=coarse.a;
            if (opacity<0.25) discard;
            return getColorMapped(colorAtlas,vec4(coarse.rgb,1.0)).rgb;
        }
    }
    if (cached && textureNativeDetail>0.0) {
        float cell=float(textureSize(atlas7,0).x/16);
        nativeWeight=max(nativeWeight,1.0-smoothstep(0.5,1.0,cell*footprint));
    }
    vec4 tex, nativeTex=vec4(average,1.0);
    if (nativeWeight>=1.0) {
        tex=sampleFace(page,rect.xy,size,worldUV,gx,gy,axis);
        nativeTex=tex;
    } else {
        // Opaque palette levels need no atlas fetch. Select the complete distant
        // representation independently of the blend weight, including in the band.
        bool paletteOnly=(flags&1024)!=0 &&
            ((sourceWidth>4.0 && wanted<=4.0 && sub>0 && texelFetch(materialTable,spriteAddress(sub)+ivec2(1,0),0).w>0.5) ||
             textureAverageAllowed>1.5 || textureAverageAllowed>0.0 && footprint>=1.8);
        if (paletteOnly) tex=vec4(average,1.0);
        else if (cached) tex=cachedFace(flags,worldUV,footprint,axis);
        else tex=sampleFace(page,rect.xy,size,worldUV,gx,gy,axis);
        if (nativeWeight>0.0)
            nativeTex=!cached && !paletteOnly ? tex : sampleFace(page,rect.xy,size,worldUV,gx,gy,axis);
    }
    opacity=mix(mix(tex.a,nativeTex.a,nativeWeight),coarse.a,foliageWeight);
    if ((flags&16)!=0 && opacity<0.25) discard;
    vec3 filtered=tex.rgb;
    if (nativeWeight<1.0) {
        filtered=mix(tex.rgb,average,smoothstep(0.85,1.8,minor));
        if (textureRange.x>=0.0) {
            // Complete the palette/average reduction before mixing. Skipping it
            // for any nonzero native weight made its final colour pop at zero.
            filtered=(!cached || wanted<8.0) ?
                regionColor(sub,0,page,rect.xy,size,fract(worldUV),footprint,tex.rgb) : tex.rgb;
        }
        if (nativeWeight>0.0) filtered=mix(filtered,nativeTex.rgb,nativeWeight);
    }
    filtered=mix(filtered,coarse.rgb,foliageWeight);
    if ((flags & 16384)!=0 && (modelFlags & (1<<19))==0) {
        // Vintage Story stores the grass side and top side by side, over a
        // separate soil texture. The bottom remains the base soil material.
        ivec2 overlayAt=ivec2((index & 240)+12,at.y);
        vec4 layer=texelFetch(materialTable,overlayAt,0);
        vec4 overlayInfo=texelFetch(materialTable,overlayAt+ivec2(1,0),0);
        int grassPage=int(overlayInfo.w)-1;
        vec2 extent=(layer.zw-layer.xy)*vec2(0.5,1.0);
        vec2 uv0=layer.xy+vec2(side==0?extent.x:0.0,0.0);
        int grassSub=int(overlayInfo.x)>>8;
        float meanWeight=textureAverageAllowed>0.0 && grassSub>0 ?
            (1.0-nativeWeight)*smoothstep(0.5,1.0,footprint) : 0.0;
        float meanAlpha=0.0;
        if (meanWeight>0.0) {
            ivec2 address=spriteAddress(grassSub);
            int coverage=int(texelFetch(materialTable,address+ivec2(3,0),0).w);
            if (coverage==0) meanWeight=0.0;
            else {
                meanAlpha=float((coverage>>(side==0 ? 9 : 1))&255)/255.0;
                if (meanWeight==1.0) {
                    vec4 means=texelFetch(materialTable,address+ivec2(1,0),0);
                    vec3 tint=getColorMapped(colorAtlas,vec4(unpackColor(side==0 ? means.z : means.y),1.0)).rgb;
                    return mix(filtered,tint,meanAlpha);
                }
            }
        }
        vec4 grass=sampleGrass(grassPage,uv0,extent,worldUV,gx,gy,axis);
        grass.a=mix(grass.a,meanAlpha,meanWeight);
        if (nativeWeight<1.0) {
            vec3 reduced=regionColor(grassSub,side==0 ? 2 : 1,grassPage,uv0,extent,fract(worldUV),footprint,grass.rgb);
            grass.rgb=mix(reduced,grass.rgb,nativeWeight);
        }
        return mix(filtered,getColorMapped(colorAtlas,grass).rgb,grass.a);
    }
    return getColorMapped(colorAtlas,vec4(filtered,1.0)).rgb;
}
bool nativeOwns(vec2 owner,float height,bool model) {
    ivec2 block=ivec2(floor(owner+nativeCamera));
    ivec2 at=block>>5, size=textureSize(nativeSections,0);
    int y=int(floor(height)), cy=y>>5;
    if (cy<0 || any(lessThan(at,ivec2(0))) || any(greaterThanEqual(at,ivec2(size.x)))) return false;
    ivec3 cell=ivec3(block.x,y,block.y)&31;
    bool shell=model ? modelShell!=0 : any(equal(cell,ivec3(0))) || any(equal(cell,ivec3(31)));
    at.y+=((cy>>5)*2+int(shell))*size.x;
    if (at.y>=size.y) return false;
    int bits=int(round(texelFetch(nativeSections,at,0)[(cy>>3)&3]*255.0));
    return (bits&(1<<(cy&7)))!=0;
}
void main() {
    // Derivatives require a complete fragment quad. Defer atlas fetches until
    // ownership and native depth have eliminated the occluded fragments.
    bool model=TV_MODEL((modelFlags & (1<<28))!=0);
    vec3 worldPos=relativePos+playerpos;
    vec2 uv=model ? modelUv : abs(faceNormal.y)>0.5 ? vec2(-worldPos.x,-faceNormal.y*worldPos.z) :
        (abs(faceNormal.x)>abs(faceNormal.z) ? vec2(-faceNormal.x*worldPos.z,-worldPos.y) : vec2(faceNormal.z*worldPos.x,-worldPos.y));
    vec2 dx=dFdx(uv),dy=dFdy(uv);
    // As in native chunkopaque, derivatives for unshaded model SSAO must be
    // evaluated before any depth/ownership/alpha discard diverges the quad.
    vec3 normal=eyeNormal;
#if !defined(depthPass) || depthPass == 2
    if (model && (modelFlags&(1<<25))!=0)
        normal=normalize(cross(dFdx(eyePos),dFdy(eyePos)));
#endif
    // The short-range native projection can quantize a far cave floor,
    // ceiling and ground to the same depth. Compare their actual distances.
    float eyeDepth=-eyePos.z;
    float invZ=1.0/max(0.01,eyeDepth);
    vec2 depthGradient=vec2(dFdx(invZ),dFdy(invZ));
    if (shadowRender==0 && depthPass==1 && eyeDepth<256.0 && cameraUnderwater>=0.7) discard;
    if (shadowRender==0 && depthPass!=1 && eyeDepth>=256.0 &&
        eyeDepth>texelFetch(horizonDepth,ivec2(gl_FragCoord.xy),0).r+max(0.001,eyeDepth*0.000001)) discard;
    vec2 owner=model ? modelOwner : relativePos.xz-faceNormal.xz*0.003;
    bool nativeWaterRange=length(relativePos.xz)<2.0*nativeRadius+64.0;
    // Each step-1 tile owns a single 32x32 column and is only submitted when
    // it owns that column. Broader tiles may survive for a few uncovered
    // columns while finer owners already supply the rest, including shadows.
    if(shadowRender==0 || lodStep>1)
    {
        if (any(lessThan(owner,worldBounds.xy)) || any(greaterThanEqual(owner,worldBounds.zw))) discard;
        ivec2 cell=ivec2(floor((owner+coverageCamera)/32.0));
        if (any(lessThan(cell,ivec2(0))) || any(greaterThanEqual(cell,textureSize(coverageMap,0)))) discard;
        int ownerStep=int(round(texelFetch(coverageMap,cell,0).r*255.0));
        if (ownerStep!=lodStep) discard;
    }
    if(shadowRender==0)
    {
        bool waterTop=!model && (modelFlags&(1<<17))!=0 && faceNormal.y>0.5 && cameraUnderwater<0.7;
        // Opaque chunk pools may be ready while the water pool is still missing.
        // Only the actual liquid prepass may take ownership of these pixels.
        if (!waterTop && nativeOwns(owner,model ? modelOwnerY : localPos.y-faceNormal.y*0.003,model)) discard;
        if (waterTop && nativeWaterRange) {
            vec2 scale=frameSize/vec2(textureSize(liquidDepth,0));
            ivec2 p=ivec2(gl_FragCoord.xy/scale);
            float depth=texelFetch(liquidDepth,p,0).r;
            float nativeZ=depthProjection.y/(depth*2.0-1.0+depthProjection.x);
            // Compare both surfaces on the ray through the native depth texel.
            // At a grazing angle the next quarter-resolution texel can be on shore.
            vec2 offset=(vec2(p)+0.5)*scale-gl_FragCoord.xy;
            float ratio=nativeZ*(invZ+dot(depthGradient,offset));
            if (depth<1.0 && abs(ratio-1.0)<0.10 && abs((ratio-1.0)*relativePos.y)<0.6) discard;
        }
    }
    float d = length(relativePos.xz);
    float edge=overview!=0 ? max(abs(relativePos.x),abs(relativePos.z)) : d;
    if (edge > radius) discard;
    vec3 surface;
    bool isWater=false;
    float opacity=1.0;
    int cut=(modelFlags>>12)&7;
    bool texturedModel=model && cut!=7;
    vec4 modelTex=vec4(1.0);
    vec4 modelRect=vec4(0.0);
    bool knownSprite=texturedModel && textureRange.x>=0.0 && faceMaterial>0;
    float foliageWeight=0.0;
    float modelFootprint=0.0;
    float modelNativeWeight=nativeTextureWeight(d);
    if (model) {
        int page=(modelFlags>>18)&7;
        if (texturedModel) {
            if (knownSprite) {
                modelRect=texelFetch(materialTable,spriteAddress(faceMaterial),0);
                vec2 extent=modelRect.zw-modelRect.xy;
                vec2 localDx=dx/extent, localDy=dy/extent;
                vec4 coarse=vec4(0.0);
                if ((modelFlags&(1<<22))!=0 || depthPass!=1)
                    modelFootprint=spriteFootprint(localDx,localDy);
                if ((modelFlags&(1<<22))!=0)
                    coarse=foliageSwatch(faceMaterial,(uv-modelRect.xy)/extent,modelFootprint,modelNativeWeight,foliageWeight);
                if (foliageWeight==1.0) modelTex=coarse;
                else {
                    float span=max(length(localDx),length(localDy));
                    vec2 sampleUv=uv;
                    float scale=1.0;
                    if (span>0.25) {
                        scale=0.25/span;
                        vec2 inset=min(0.49*extent,(abs(dx)+abs(dy))*scale);
                        sampleUv=clamp(uv,modelRect.xy+inset,modelRect.zw-inset);
                    }
                    modelTex=mix(sprite(page,sampleUv,dx*scale,dy*scale),coarse,foliageWeight);
                }
            } else modelTex=sprite(page,uv,dx,dy);
        }
        const float cuts[8]=float[8](0.001,0.25,0.42,0.20,0.0625,0.105,0.05,0.001);
        float fade=(modelFlags&(1<<21))!=0 ? 1.0-smoothstep(1.0,2.0,modelProjectionScale/max(1.0,length(relativePos))) : 0.0;
        float cutoff=mix(cuts[cut],clamp(cuts[cut],0.125,0.25),foliageWeight);
        if (modelTex.a-fade<cutoff) discard;
    }
    if (depthPass==1) {
        if (!model && (modelFlags&(1<<16))!=0 && cutoutHole(uv,dx,dy)) discard;
        // Native cascade framebuffers store only fixed-function depth. The
        // separate eye-depth attachment is consumed only by the camera pass.
        if (shadowRender==0) OITreveal=vec4(eyeDepth);
        return;
    }
    // surfaceColor applies the same rectangle alpha test as the prepass.
    setFaceClimate(model);
    calcShadowMapCoords(mat4(1.0),vec4(shadowWorldPos,1.0));
#if SHADOWQUALITY > 0
    shadowCoordsFar=pixelShadowFar;
    blockBrightness=nativeBlockBrightness;
#endif
#if SHADOWQUALITY > 1
    shadowCoordsNear=pixelShadowNear;
#endif
    float shadow=length(relativePos.xz)<=nativeRadius ? getBrightnessFromShadowMap() : distantShadowBrightness();
    if (model) {
        if (knownSprite && modelNativeWeight<1.0 && foliageWeight<1.0) {
            vec2 extent=modelRect.zw-modelRect.xy;
            vec3 nativeTex=modelTex.rgb;
            vec3 reducedTex=regionColor(faceMaterial,0,(modelFlags>>18)&7,modelRect.xy,extent,
                (uv-modelRect.xy)/extent,modelFootprint,modelTex.rgb);
            modelTex.rgb=mix(reducedTex,nativeTex,max(modelNativeWeight,foliageWeight));
        }
        vec4 mapped=getColorMapped(colorAtlas,modelTex);
        surface=texturedModel ? mapped.rgb*albedo : albedo;
        opacity=mapped.a;
    } else surface=surfaceColor(faceNormal,uv,dx,dy,nativeFog,shadow,isWater,opacity);
    // Match chunkopaque's directional brightness and fog/shadow helper. The
    // game controls ambient light, dynamic lights, night vision and contrast.
#if SHADOWQUALITY > 0
    float minNormalShade=0.34+(1.0-shadowIntensity)/8.0;
#else
    float minNormalShade=0.45;
#endif
    float normalBrightness=model && (modelFlags&(1<<25))!=0 ? 1.0 :
        getBrightnessFromNormal(faceNormal,1.0,minNormalShade);
    float murkiness=0.0;
    if (depthPass==2 && cameraUnderwater<0.7 && nativeWaterRange) {
        vec2 screenUv=gl_FragCoord.xy/frameSize;
        float liquid=max(texture(liquidDepth,screenUv).r,
            texture(liquidDepth,screenUv+vec2(0,3)/frameSize).r);
        // Native murkiness uses depth normalized by zFar. The distant depth
        // range is compressed, so supply its exact eye depth to that calculation.
        if (liquid<1.0) murkiness=clamp(max(0.0,eyeDepth/zFar-linearDepth(liquid))*350.0,0.0,1.0);
    }
    vec3 color=isWater ? surface : applyFogAndShadowFromBrightness(
        vec4(surface*nativeLight,opacity),clamp(nativeFog-50.0*murkiness,0.0,1.0),min(normalBrightness,shadow),shadowWorldPos).rgb;
    color=applyUnderwaterEffects(color,murkiness);
    if (depthPass==3) {
        if (opacity<=0.001) discard;
        float clipDepth=(gl_FragCoord.z*2.0-1.0)/gl_FragCoord.w;
        OIT(vec4(color,opacity),0.0,horizonBlendDepth(clipDepth));
    } else {
        OITreveal=vec4(color,1.0);
        outReveal=vec4(0.0,0.0,0.0,1.0);
        float leaves=model && (modelFlags&(1<<22))!=0 ? 1.0 : 0.0;
        outGlow=vec4(normal,leaves);
        OITaccumulation0=vec4(eyePos,2.0*nativeFog+murkiness);
    }
}
