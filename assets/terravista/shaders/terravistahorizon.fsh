#version 330 core
in vec3 relativePos;
in vec3 eyePos;
in vec3 shadowWorldPos;
in vec3 albedo;
in vec3 localPos;
flat in int faceMaterial;
flat in vec3 faceNormal;
flat in vec3 eyeNormal;
uniform sampler2D materialTable;
uniform sampler2D horizonDepth;
uniform int depthPass;
uniform int taauLow;
uniform vec2 taauJitter;
uniform vec2 renderSize;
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
in float modelLight;
in vec2 modelUv;
uniform sampler2D liquidDepth;
uniform sampler2D nativeSections;
uniform vec2 nativeCamera;
uniform vec2 depthProjection;
uniform float underwater;
uniform vec2 frameSize;
uniform vec2 skySize;
flat in int lodStep;
uniform vec4 fogColor;
#define rgbaFog fogColor
// Large merged faces cannot interpolate the native cascade fade from their
// corners: its nonlinear range check changes with the chosen triangulation.
// Keep the native sampler, but provide coordinates evaluated at each pixel.
#define in
#include fogandlight.fsh
#undef in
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
uniform vec2 fogLayer;
uniform vec3 ambientLight;
uniform float outdoorLight;
#if DYNLIGHTS > 0
const float lightContrast=1.05;
#else
const float lightContrast=1.0;
#endif
uniform vec3 waterPhase;
uniform float rainIntensity;
uniform vec2 waterWind;
uniform vec3 foamOrigin;
uniform vec3 playerpos;
uniform vec3 sunPosition;
uniform vec3 reflectColor;
uniform vec3 murkColor;
uniform float sunSpecular;
uniform float windSpeed;
uniform vec2 terrainLight;
uniform vec3 sun;
uniform float radius;
uniform float nativeRadius;
uniform int overview;
uniform vec4 worldBounds;
uniform float modelProjectionScale;
// The game binds different draw buffers for opaque terrain and OIT. The
// first four native OIT outputs occupy the same locations as the G-buffer.
#include oit.fsh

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
    // At fractional LOD both bilinear footprints must stay inside this cell.
    float inset=0.5*exp2(ceil(level))/cell;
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

// RGB and coverage are independent. Native alpha still shapes leaves, ice,
// grass and water, including when their entire colour texture is a single texel.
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
        axis=aa>=cc ? dx : dy;
        axis*=min(1.0,1.0/max(length(axis),0.0001));
    }
    return footprint;
}
bool cutoutHole(vec2 uv,vec2 dx,vec2 dy) {
    int index=abs(faceMaterial)*16+terrainSide(faceNormal)*2;
    ivec2 at=ivec2(index&255,index>>8);
    if (faceMaterial==0 || at.y>=spriteTableRow) return false;
    int flags=int(texelFetch(materialTable,at+ivec2(1,0),0).w), page=(flags&15)-1;
    if ((flags&16)==0 || page<0) return false;
    vec4 rect=texelFetch(materialTable,at,0);
    vec2 gx,gy,axis; float minor;
    faceGradients(dx,dy,gx,gy,axis,minor);
    return sampleFace(page,rect.xy,rect.zw-rect.xy,uv,gx,gy,axis).a<0.25;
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
        vec2 flow=texelFetch(materialTable,ivec2((index&240)+14,at.y),0).xy;
        if (normal.y<0.5) flow=vec2(0,-min(0.65,length(flow)));
        float detail=1.0-smoothstep(1.0,3.0,max(length(dx),length(dy)));
        vec3 pos=relativePos+foamOrigin;
        vec4 tex=vec4(0.0);
        float waterSourceWidth=max(size.x*textureSize(atlas0,0).x,size.y*textureSize(atlas0,0).y);
        bool useMean=textureRange.x>=0.0 && sub>0 && requestedWidth(waterFootprint,waterSourceWidth)<=1.0;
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
        tex.rgb=regionColor(sub,0,page,rect.xy,size,uv,waterFootprint,tex.rgb);
        if (flow==vec2(0.0)) {
            vec4 reverse=sprite(page,rect.xy+(1.0-uv)*size,-gx,-gy);
            reverse.rgb=regionColor(sub,0,page,rect.xy,size,1.0-uv,waterFootprint,reverse.rgb);
            tex=mix(reverse,tex,weight);
        }
        }
        vec4 tint=getColorMapped(colorAtlas,vec4(1.0));
        vec3 eye=normalize(relativePos-vec3(0,3.5,0));
        float fresnel=max(0.2,0.01+4.5*pow(max(0.0,1.0+dot(eye,normal)),3.0));
        float mappedAlpha=tex.a*tint.a;
        float viewAlpha=min(1.5,fresnel)*0.8*(normal.y<0.5 ? 1.0/3.0 : 1.0);
        vec3 sunlight=ambientLight*(outdoorLight*lightContrast);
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
        water=mix(water,mix(reflectColor,fogColor.rgb,haze),weightSpec);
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
        vec3 surface=mix(water,fogColor.rgb,haze);
        if (normal.y>0.5 && underwater<0.7) {
            float bed=texelFetch(horizonDepth,ivec2(gl_FragCoord.xy),0).r;
            float murk=clamp((bed+eyePos.z)*350.0/zFar,0.0,1.0);
            float absorbed=(1.0-opacity)*murk;
            surface=(surface*opacity+murkColor*0.4*absorbed)/max(0.00001,opacity+absorbed);
            opacity+=absorbed;
        }
        return surface;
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
    float nativeWeight=0.0;
    if (cached && textureNativeDetail>0.0) {
        float cell=float(textureSize(atlas7,0).x/16);
        nativeWeight=1.0-smoothstep(0.5,1.0,cell*footprint);
    }
    vec4 tex;
    // The per-face material table also covers opaque sprites outside the cache.
    // A fixed 1x1 selection needs no private atlas or source texture fetch.
    if ((flags&1024)!=0 && sourceWidth>4.0 && wanted<=4.0 && sub>0 && texelFetch(materialTable,spriteAddress(sub)+ivec2(1,0),0).w>0.5) tex=vec4(average,1.0);
    else if ((flags&1024)!=0 && (textureAverageAllowed>1.5 || textureAverageAllowed>0.0 && footprint>=1.8)) tex=vec4(average,1.0);
    else if (!cached || nativeWeight>=1.0) tex=sampleFace(page,rect.xy,size,worldUV,gx,gy,axis);
    else {
        tex=cachedFace(flags,worldUV,footprint,axis);
        if (nativeWeight>0.0) tex=mix(tex,sampleFace(page,rect.xy,size,worldUV,gx,gy,axis),nativeWeight);
    }
    opacity=tex.a;
    if ((flags&16)!=0 && tex.a<0.25) discard;
    vec3 filtered=mix(tex.rgb,average,smoothstep(0.85,1.8,minor));
    if (textureRange.x>=0.0) {
        // The private opaque atlas handles the intermediate levels. Other
        // materials can use their native rectangle all the way to this palette.
        if (!cached || wanted<8.0)
            filtered=regionColor(sub,0,page,rect.xy,size,fract(worldUV),footprint,tex.rgb);
        else filtered=tex.rgb;
    }
    if ((flags & 16384)!=0 && (modelFlags & (1<<19))==0) {
        // Vintage Story stores the grass side and top side by side, over a
        // separate soil texture. The bottom remains the base soil material.
        ivec2 overlayAt=ivec2((index & 240)+12,at.y);
        vec4 layer=texelFetch(materialTable,overlayAt,0);
        vec4 overlayInfo=texelFetch(materialTable,overlayAt+ivec2(1,0),0);
        int grassPage=int(overlayInfo.w)-1;
        vec2 extent=(layer.zw-layer.xy)*vec2(0.5,1.0);
        vec2 uv0=layer.xy+vec2(side==0?extent.x:0.0,0.0);
        vec4 grass=sampleGrass(grassPage,uv0,extent,worldUV,gx,gy,axis);
        grass.rgb=regionColor(int(overlayInfo.x)>>8,side==0 ? 2 : 1,grassPage,uv0,extent,fract(worldUV),footprint,grass.rgb);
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
    bool model=(modelFlags & (1<<28))!=0;
    vec3 worldPos=relativePos+playerpos;
    vec2 uv=model ? modelUv : abs(faceNormal.y)>0.5 ? vec2(-worldPos.x,-faceNormal.y*worldPos.z) :
        (abs(faceNormal.x)>abs(faceNormal.z) ? vec2(-faceNormal.x*worldPos.z,-worldPos.y) : vec2(faceNormal.z*worldPos.x,-worldPos.y));
    vec2 dx=dFdx(uv),dy=dFdy(uv);
    // The short-range native projection can quantize a far cave floor,
    // ceiling and ground to the same depth. Compare their actual distances.
    float eyeDepth=-eyePos.z;
    float invZ=1.0/max(0.01,eyeDepth);
    vec2 depthGradient=vec2(dFdx(invZ),dFdy(invZ));
    if (depthPass==1 && eyeDepth<256.0 && underwater>=0.7) discard;
    if (depthPass!=1 && taauLow==0 && eyeDepth>=256.0 &&
        eyeDepth>texelFetch(horizonDepth,ivec2(gl_FragCoord.xy),0).r+max(0.001,eyeDepth*0.000001)) discard;
    vec2 owner=model ? modelOwner : relativePos.xz-faceNormal.xz*0.003;
    if (any(lessThan(owner,worldBounds.xy)) || any(greaterThanEqual(owner,worldBounds.zw))) discard;
    ivec2 cell=ivec2(floor((owner+coverageCamera)/32.0));
    if (any(lessThan(cell,ivec2(0))) || any(greaterThanEqual(cell,textureSize(coverageMap,0)))) discard;
    int ownerCode=int(round(texelFetch(coverageMap,cell,0).r*65535.0))&7;
    if (ownerCode==0 || (1<<(ownerCode-1))!=lodStep) discard;
    bool waterTop=!model && (modelFlags&(1<<17))!=0 && faceNormal.y>0.5 && underwater<0.7;
    // Opaque chunk pools may be ready while the water pool is still missing.
    // Only the actual liquid prepass may take ownership of these pixels.
    if (!waterTop && nativeOwns(owner,model ? modelOwnerY : localPos.y-faceNormal.y*0.003,model)) discard;
    bool nativeWaterRange=length(relativePos.xz)<2.0*nativeRadius+64.0;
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
    float d = length(relativePos.xz);
    float edge=overview!=0 ? max(abs(relativePos.x),abs(relativePos.z)) : d;
    if (edge > radius) discard;
    float coverage = overview!=0 ? 1.0 : 1.0 - smoothstep(0.97 * radius, radius, d);
    float noise = fract(52.9829189 * fract(dot(floor(gl_FragCoord.xy), vec2(0.06711056, 0.00583715))));
    if (coverage < noise) discard;
    vec3 surface;
    bool isWater=false;
    float opacity=1.0;
    int cut=(modelFlags>>12)&7;
    bool texturedModel=model && cut!=7;
    vec4 modelTex=vec4(1.0);
    vec4 modelRect=vec4(0.0);
    bool knownSprite=texturedModel && textureRange.x>=0.0 && faceMaterial>0;
    if (model) {
        int page=(modelFlags>>18)&7;
        if (texturedModel) {
            if (knownSprite) {
                modelRect=texelFetch(materialTable,spriteAddress(faceMaterial),0);
                vec2 extent=modelRect.zw-modelRect.xy;
                vec2 localDx=dx/extent, localDy=dy/extent;
                float span=max(length(localDx),length(localDy));
                vec2 sampleUv=uv;
                float scale=1.0;
                if (span>0.25) {
                    scale=0.25/span;
                    vec2 inset=min(0.49*extent,(abs(dx)+abs(dy))*scale);
                    sampleUv=clamp(uv,modelRect.xy+inset,modelRect.zw-inset);
                }
                modelTex=sprite(page,sampleUv,dx*scale,dy*scale);
            } else modelTex=sprite(page,uv,dx,dy);
        }
        const float cuts[8]=float[8](0.001,0.25,0.42,0.20,0.0625,0.105,0.05,0.001);
        float fade=(modelFlags&(1<<21))!=0 ? 1.0-smoothstep(1.0,2.0,modelProjectionScale/max(1.0,length(relativePos))) : 0.0;
        if (modelTex.a-fade<cuts[cut]) discard;
    }
    if (depthPass==1) {
        if (!model && (modelFlags&(1<<16))!=0 && cutoutHole(uv,dx,dy)) discard;
        OITreveal=vec4(eyeDepth);
        return;
    }
    // The low-resolution TAAU colour pass must preserve cutout holes too;
    // otherwise a leaf can write opaque colour where exact full-res depth is sky.
    if (depthPass==2 && taauLow!=0 && !model && (modelFlags&(1<<16))!=0 && cutoutHole(uv,dx,dy)) discard;
    float distanceToEye=length(eyePos);
    float depth = min(distanceToEye, 250.0);
    float opticalDepth = depth * (fogDensity + max(0.0, -fogLayer.x * fogLayer.y / 60.0));
    float layerDepth = (relativePos.y - fogLayer.y) * fogLayer.x;
    float weather = 1.0 - exp(-max(0.0, max(opticalDepth, layerDepth)));
    float proximity=clamp((8.0-depth)/8.0,0.0,0.9);
    float nativeFog=clamp(fogMin+max(min(0.04,weather),weather-proximity),0.0,1.0);
    setFaceClimate(model);
    calcShadowMapCoords(mat4(1.0),vec4(shadowWorldPos,1.0));
#if SHADOWQUALITY > 0
    shadowCoordsFar=pixelShadowFar;
    shadowCoordsFar.w*=smoothstep(0.0,0.03,shadowCoordsFar.z);
    blockBrightness=0.0;
#endif
#if SHADOWQUALITY > 1
    shadowCoordsNear=pixelShadowNear;
    shadowCoordsNear.w*=smoothstep(0.0,0.03,shadowCoordsNear.z);
#endif
    float shadow=getBrightnessFromShadowMap();
#if SHADOWQUALITY > 0
    float cascades=shadowCoordsFar.w;
#if SHADOWQUALITY > 1
    cascades+=shadowCoordsNear.w;
#endif
    shadow=min(shadow,terrainVisibility(relativePos.xz,localPos.y,sun,cascades));
#endif
    if (model) {
        if (knownSprite) {
            vec2 extent=modelRect.zw-modelRect.xy;
            modelTex.rgb=regionColor(faceMaterial,0,(modelFlags>>18)&7,modelRect.xy,extent,
                (uv-modelRect.xy)/extent,spriteFootprint(dx/extent,dy/extent),modelTex.rgb);
        }
        vec4 mapped=getColorMapped(colorAtlas,modelTex);
        surface=texturedModel ? mapped.rgb*albedo : albedo;
        opacity=mapped.a;
    } else surface=surfaceColor(faceNormal,uv,dx,dy,nativeFog,shadow,isWater,opacity);
    // Model vertex red stores skylight normalized against the brightest curve
    // value, so current day/night brightness is applied just like terrain.
    float sunlight=outdoorLight;
    vec3 normal=eyeNormal;
    float light=modelLight;
    vec3 lit=isWater ? surface : surface*ambientLight*(sunlight*lightContrast*min(light,shadow)*terrainLight.y);
    vec3 color=isWater ? lit : mix(lit,fogColor.rgb,nativeFog);
    if (depthPass==2 && underwater<0.7 && nativeWaterRange) {
        vec2 screenUv=gl_FragCoord.xy/renderSize-taauJitter*0.5;
        float liquid=max(texture(liquidDepth,screenUv).r,
            texture(liquidDepth,screenUv+vec2(0,3)/frameSize).r);
        float nativeZ=depthProjection.y/(liquid*2.0-1.0+depthProjection.x);
        if (liquid<1.0) color=mix(color,murkColor*0.4,clamp((eyeDepth-nativeZ)*350.0/zFar,0.0,1.0));
    }
    float extra=distanceToEye-max(nativeRadius,250.0);
    if (overview==0 && underwater<0.7 && extra>0.0 && skySize.x>0.0) {
        vec2 tableSize=vec2(textureSize(materialTable,0));
        vec2 skyPixel=clamp((gl_FragCoord.xy/renderSize-taauJitter*0.5)*skySize,vec2(0.5),skySize-0.5);
        skyPixel.y+=tableSize.y-skySize.y;
        vec3 sky=textureLod(materialTable,skyPixel/tableSize,0.0).rgb;
        float extinction=0.000055+0.025*max(0.0,fogDensity);
        float air=1.0-exp(-extra*extinction);
        color=mix(color,sky,air);
        nativeFog+=(1.0-nativeFog)*air;
    }
    if (depthPass==3) {
        if (opacity<=0.001) discard;
        float clipDepth=(gl_FragCoord.z*2.0-1.0)/gl_FragCoord.w;
        OIT(vec4(color,opacity),0.0,horizonBlendDepth(clipDepth));
    } else {
        OITreveal=vec4(color,1.0);
        outReveal=vec4(0.0,0.0,0.0,1.0);
        float reactive=0.0;
        if (taauLow!=0) {
            int modelCut=(modelFlags>>12)&7;
            reactive=model ? (((modelFlags&(1<<22))!=0 || modelCut>0 && modelCut<7) ? 1.0 : 0.0) :
                ((modelFlags&(1<<16))!=0 ? 1.0 : 0.0);
        }
        float leaves=model && (modelFlags&(1<<22))!=0 ? 1.0 : 0.0;
        // Private TAAU target carries both flags; the final resolve restores
        // the native leaves marker so cutout reactivity cannot alter SSAO.
        outGlow=vec4(normal,taauLow!=0 ? reactive+2.0*leaves : leaves);
        // TAAU reconstructs eye X/Y from the full-resolution depth. Its
        // private RG32F target stores only positive eye depth and fog.
        OITaccumulation0=taauLow!=0 ? vec4(eyeDepth,2.0*nativeFog,0,0) : vec4(eyePos,2.0*nativeFog);
    }
}
