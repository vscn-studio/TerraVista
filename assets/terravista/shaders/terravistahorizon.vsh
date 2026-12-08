#version 330 core
layout(location = 0) in vec3 vertexPosition;
layout(location = 1) in vec2 vertexMaterial;
layout(location = 2) in vec4 vertexColor;
layout(location = 3) in int vertexFlagsIn;
layout(location = 4) in ivec3 tileInfo;
layout(location = 5) in int firstRecord;
uniform usamplerBuffer geometryPage;
uniform mat4 view;
uniform mat4 projection;
uniform vec3 origin;
uniform vec2 frameSize;
uniform vec4 worldBounds;
uniform int pooled;
uniform int depthPass;
uniform ivec2 cameraBlock;
uniform vec3 cameraOffset;
uniform float nativeRadius;
uniform int reversedDepth;
uniform int taauLow;
uniform vec2 taauJitter;
uniform vec2 nativePlanes;
uniform vec3 sun;
uniform vec2 terrainLight;
uniform float outdoorLight;
#include vertexflagbits.ash
#include vertexwarp.vsh
#include colormap.vsh
#include terravistaclimate.ash
#include shadowcoords.vsh
#if SHADOWQUALITY > 0
out float blockBrightness;
#endif
out vec3 relativePos;
out vec3 eyePos;
out vec3 albedo;
out vec3 localPos;
flat out int faceMaterial;
flat out vec3 faceNormal;
flat out vec3 eyeNormal;
flat out int modelFlags;
flat out vec2 modelOwner;
flat out float modelOwnerY;
flat out int modelShell;
flat out int faceMaps;
out float modelLight;
out vec2 modelUv;
flat out int lodStep;
uniform int tileStep;

void main() {
    vec3 position=vertexPosition;
    vec2 material=vertexMaterial;
    vec4 color=vertexColor;
    int flags=vertexFlagsIn;
    if (pooled != 0) {
        bool nativeModel=firstRecord<0;
        bool sharedModel=nativeModel && ((~firstRecord)&0x40000000)!=0;
        int address=nativeModel ? ((~firstRecord)&0x3fffffff)+(sharedModel ? (gl_VertexID>>2)*2 : gl_VertexID) : firstRecord+(gl_VertexID>>2);
        uvec4 a=texelFetch(geometryPage,address);
        vec3 translation=vec3(0);
        int attributeAddress=address+(nativeModel ? int(a.w)>>5 : int(a.w));
        if(sharedModel) {
            translation=uintBitsToFloat(a.xyz);
            uint attributes=texelFetch(geometryPage,address+1)[gl_VertexID&3];
            attributeAddress=address+1+(int(attributes)>>5);
            address+=int(a.w)+(gl_VertexID&3);
            a=texelFetch(geometryPage,address);
            a.w=attributes;
        }
        uvec4 b=texelFetch(geometryPage,attributeAddress);
        flags=int(b.w);
        material=uintBitsToFloat(b.xy);
        color=vec4((uvec4(b.z)>>uvec4(0,8,16,24))&255u)/255.0;
        if (nativeModel) {
            position=uintBitsToFloat(a.xyz)+translation;
            flags|=int(((a.w&3u)<<26)|((a.w&28u)<<27));
        } else {
            int corner=gl_VertexID&3, axis=int(material.y)%6;
            bool middle=corner==1 || corner==2;
            bool latter=corner>=2;
            bool reversed=axis==1 || axis==4;
            bool end= reversed ? latter : middle;
            bool useX=axis==0 ? latter : axis==5 ? middle : end;
            bool useZ=axis==0 ? middle : axis==5 ? latter : end;
            bool low=axis!=0 && axis!=5 && (reversed ? middle : latter);
            int y=low ? ((int(a.y)>>24)<<16)|int(a.z>>16) : ((int(a.x)>>24)<<16)|int(a.z&65535u);
            position=vec3(float((useX?a.y:a.x)&4095u),float(y)*0.125,float(((useZ?a.y:a.x)>>12)&4095u));
        }
        ivec2 offset = tileInfo.xy - cameraBlock;
        relativePos = position + vec3(offset.x, 0.0, offset.y) - cameraOffset;
    } else {
        relativePos = position + origin;
    }
    localPos = position;
    lodStep = pooled!=0 ? tileInfo.z/32 : tileStep;
    modelFlags = flags;
    modelUv = material;
    bool model=(flags&(1<<28))!=0;
    if (model) {
        faceMaterial=0;
        if ((flags&(1<<24))!=0) {
            uvec2 bits=floatBitsToUint(material);
            uvec2 id=(((bits>>23u)&255u)-64u)|((bits>>31u)<<7u);
            faceMaterial=int(id.x|(id.y<<8u));
            modelUv=vec2(bits&8388607u)/8388607.0;
        }
    }
    int attributes=int(round(color.a*255.0));
    modelShell=attributes>>7;
    int side = model ? 0 : int(material.y);
    if (!model) faceMaterial=int(material.x);
    const vec3 normals[6] = vec3[6](vec3(0,1,0), vec3(-1,0,0), vec3(1,0,0),
        vec3(0,0,-1), vec3(0,0,1), vec3(0,-1,0));
    if ((flags & (1<<28)) != 0) {
        ivec3 components=ivec3(flags,flags>>4,flags>>8);
        faceNormal=normalize(vec3(((components>>1)&7)*(1-2*(components&1))));
        vec2 center=vec2((flags>>26)&3,(flags>>29)&3)*32.0+16.0;
        modelOwner=relativePos.xz-position.xz+center+128.0*round((position.xz-center)/128.0);
        float cy=float((flags>>31)&1)*32.0+16.0;
        modelOwnerY=cy+64.0*round((position.y-cy)/64.0);
    } else {
        faceNormal = normals[side%6];
        // All four vertices of an axis-aligned face lie on the same plane.
        // Cull its back before rasterization without changing foliage or water.
        if ((flags&(1<<18))!=0 && dot(faceNormal,relativePos)>=0.0) {
            gl_Position=vec4(0.0,0.0,2.0,1.0);
            return;
        }
        modelOwner=vec2(0.0);
        modelOwnerY=0.0;
    }
    vec4 truePos=vec4(relativePos,1.0);
    vec4 drawnPos=model && (attributes&15)!=0 ? applyVertexWarping((attributes&127)<<25,truePos) : truePos;
    // LOD liquid caps have different edge lengths. Displacing only their
    // corners creates different wave chords at T-junctions. Keep the measured
    // plane continuous; animate distant waves in the fragment normal instead.
    vec4 shadowPos=drawnPos;
    // Greedy faces meet at T-junctions at every tile size. Cover subpixel rounding
    // while sampling UVs, ownership and lighting at the original position.
    if (!model) {
        float guard=clamp(-(view*drawnPos).z/(32.0*frameSize.y*projection[1][1]),0.0,0.5);
        int corner=gl_VertexID&3, face=side%6;
        if (face==0 || face==5) {
            vec2 signXZ=vec2(corner>=2?1:-1,corner==1||corner==2?1:-1);
            drawnPos.xz+=guard*(face==0?signXZ:signXZ.yx);
        } else if (face>=1 && face<=4) {
            bool firstOrder=face==1 || face==4;
            bool endCorner=firstOrder ? corner>=2 : corner==1 || corner==2;
            bool topCorner=firstOrder ? corner==0 || corner==3 : corner<2;
            drawnPos.y+=topCorner ? guard : -guard;
            drawnPos.xz+=(face<=2 ? vec2(0,1) : vec2(1,0))*(endCorner ? guard : -guard);
        }
        drawnPos.xz=clamp(drawnPos.xz,worldBounds.xy,worldBounds.zw);
    }
    eyePos = (view * drawnPos).xyz;
    gl_Position = projection * vec4(eyePos, 1.0);
    // Bias only comparison depth along the viewing ray, keeping the original
    // screen silhouette. The existing native depth wins overlapping fragments.
    // For a perspective matrix this is the exact change in clip-space z
    // for moving the sampling depth away by bias while keeping w fixed.
    float bias=0.125*(1.0-smoothstep(nativeRadius,1.5*nativeRadius,length(relativePos.xz)));
    if (eyePos.z < -0.01) {
        // Match native depth within its frustum. Beyond it retain a small range of
        // representable depths below 1, without moving the native camera's far plane.
        float z=-eyePos.z+bias, n=nativePlanes.x, f=nativePlanes.y;
        float join=f*0.72;
        float zNdc=(f+n)/(f-n)-2.0*f*n/((f-n)*min(z,join));
        if (z>join) zNdc=1.0-(1.0-zNdc)*join/z;
        gl_Position.z=min(zNdc,0.99999976)*gl_Position.w;
        if ((flags & (1<<28))!=0 && gl_Position.z>-1.0)
            gl_Position.w+=float((flags>>15)&7)*0.00025/((gl_Position.z+3.0)*0.05);
    }
    if (depthPass==1) {
        // Zero-to-one reversed perspective depth preserves distant precision
        // and interpolation on sloped faces. The eye-depth colour attachment
        // remains in world units for water and the main colour pass.
        if(reversedDepth!=0) gl_Position.z=nativePlanes.x;
        return;
    }
    if (taauLow!=0) {
        gl_Position.xy+=taauJitter*gl_Position.w;
        gl_Position.z=nativePlanes.x;
    }
    eyeNormal = mat3(view) * faceNormal;
    modelLight=max(max(terrainLight.x,0.5+0.5*dot(faceNormal,sun)),faceNormal.y*0.95);
    if (!model && (flags&(1<<20))!=0) {
        int packedRise=attributes|(((flags>>24)&15)<<8);
        vec4 rise=vec4((ivec4(packedRise)>>ivec4(0,3,6,9))&7)/7.0;
        rise*=rise;
        vec3 slopeNormal=normalize(vec3(rise.x-rise.y,1.0,rise.z-rise.w));
        float relief=clamp(0.95+0.55*(dot(slopeNormal,sun)-sun.y),0.55,1.05);
        modelLight=mix(modelLight,relief,smoothstep(nativeRadius,nativeRadius+256.0,length(relativePos.xz)));
    }
    calcShadowMapCoords(view,shadowPos);
#if SHADOWQUALITY > 0
    shadowCoordsFar.w*=smoothstep(0.0,0.03,shadowCoordsFar.z);
    blockBrightness=0.0;
#endif
#if SHADOWQUALITY > 1
    shadowCoordsNear.w*=smoothstep(0.0,0.03,shadowCoordsNear.z);
#endif
    bool texturedModel=model && ((flags>>12)&7)!=7;
    albedo=texturedModel ? vec3(color.r) : color.rgb;
    faceMaps=model ? (texturedModel ? int(round(color.g*255.0))|(int(round(color.b*255.0))<<8) : 0) : flags&65535;
    if (model && faceMaps!=0) {
        // Native seasonal noise and frost use the game's floating shader origin.
        calcColorMapUvs(horizonClimate(faceMaps,relativePos.xz,position.y),truePos+vec4(playerpos,1.0),albedo.r,(attributes&15)!=0);
    } else {
        climateColorMapUv=seasonColorMapUv=vec2(-1.0);
        frostAlpha=seasonWeight=heretemp=0.0;
    }
}
