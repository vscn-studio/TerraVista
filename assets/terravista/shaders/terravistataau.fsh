#version 330 core
in vec2 uv;
layout(location=0) out vec4 color;
layout(location=1) out vec4 glow;
layout(location=2) out vec4 normal;
layout(location=3) out vec4 position;
uniform sampler2D currentColor;
uniform sampler2D currentNormal;
uniform sampler2D currentPosition;
uniform sampler2D exactDepth;
uniform sampler2D history;
uniform sampler2D resolved;
uniform vec2 jitter;
uniform vec2 projectionScale;
uniform vec2 nativePlanes;
uniform float nativeRadius;
uniform mat4 inverseView;
uniform mat4 previousViewProjection;
uniform vec3 cameraDelta;
uniform int validHistory;
uniform int resolvePass;

// Match a lower-resolution sample to the authoritative full-resolution
// silhouette. Sky and newly missing terrain never inherit old geometry.
bool sampleCurrent(float depth,out vec4 sampleColor,out vec4 sampleNormal,out float fog,
                   out vec3 lo,out vec3 hi) {
    ivec2 size=textureSize(currentColor,0);
    vec2 p=(uv+jitter*0.5)*vec2(size)-0.5;
    ivec2 first=ivec2(floor(p));
    vec2 f=fract(p);
    float total=0.0,best=1e30;
    vec3 sum=vec3(0.0);
    lo=vec3(1e30); hi=vec3(-1e30);
    sampleNormal=vec4(0,1,0,0); fog=0.0;
    float tolerance=max(0.25,depth*2.0/(float(size.y)*projectionScale.y));
    for(int y=0;y<2;y++) for(int x=0;x<2;x++) {
        ivec2 q=clamp(first+ivec2(x,y),ivec2(0),size-1);
        vec4 c=texelFetch(currentColor,q,0);
        vec4 pos=texelFetch(currentPosition,q,0);
        float difference=abs(pos.x-depth);
        if(c.a<0.5 || difference>tolerance) continue;
        float w=(x==0?1.0-f.x:f.x)*(y==0?1.0-f.y:f.y);
        w=max(0.001,w)/(1.0+difference/max(0.01,tolerance));
        sum+=c.rgb*w; total+=w;
        lo=min(lo,c.rgb); hi=max(hi,c.rgb);
        if(difference<best) {
            best=difference; sampleNormal=texelFetch(currentNormal,q,0); fog=pos.y;
        }
    }
    // Thin leaves and silhouettes can miss all four jittered taps. The full
    // resolution depth still owns those pixels: use the nearest depth-compatible
    // local surface. Bound the 4x4 search by its projected pixel footprint so
    // a leaf cannot borrow a distant background mountain's colour.
    if(total==0.0) {
        float fallbackTolerance=tolerance*4.0;
        for(int y=-1;y<=2;y++) for(int x=-1;x<=2;x++) {
            ivec2 q=clamp(first+ivec2(x,y),ivec2(0),size-1);
            vec4 c=texelFetch(currentColor,q,0),pos=texelFetch(currentPosition,q,0);
            float difference=abs(pos.x-depth);
            if(c.a<0.5 || difference>fallbackTolerance || difference>=best) continue;
            best=difference; sum=c.rgb; total=1.0; lo=hi=c.rgb;
            sampleNormal=texelFetch(currentNormal,q,0); fog=pos.y;
        }
    }
    // A four-tap footprint can collapse to a single colour as jitter crosses
    // a thin leaf. A stable 3x3 depth-compatible neighbourhood gives history
    // room to converge instead of clamping it to a different texel each frame.
    ivec2 center=ivec2(floor(p+0.5));
    if(resolvePass==0) for(int y=-1;y<=1;y++) for(int x=-1;x<=1;x++) {
        ivec2 q=clamp(center+ivec2(x,y),ivec2(0),size-1);
        vec4 c=texelFetch(currentColor,q,0),pos=texelFetch(currentPosition,q,0);
        if(c.a<0.5 || abs(pos.x-depth)>tolerance) continue;
        lo=min(lo,c.rgb); hi=max(hi,c.rgb);
    }
    sampleColor=vec4(sum/max(total,0.00001),1.0);
    return total>0.0;
}

void main() {
    float depth=texelFetch(exactDepth,ivec2(gl_FragCoord.xy),0).r;
    if(depth<=0.0 || depth>1e20) {
        if(resolvePass==0) { color=vec4(0); return; }
        discard;
    }
    vec3 eye=vec3((uv*2.0-1.0)*depth/projectionScale,-depth);
    // Vintage Story's origin view still contains eye-height/bobbing
    // translation. Reconstruct a position, not a direction: ignoring it
    // offsets every history lookup and invalidates otherwise static depths.
    vec3 relative=(inverseView*vec4(eye,1)).xyz;
    vec4 c,n; vec3 lo,hi; float fog;
    bool available=sampleCurrent(depth,c,n,fog,lo,hi);
    if(resolvePass==0) {
        if(!available) { color=vec4(0); return; }
        vec4 prev=previousViewProjection*vec4(relative+cameraDelta,1);
        vec2 oldUv=prev.xy/max(0.00001,prev.w)*0.5+0.5;
        if(validHistory!=0 && prev.w>0.0 && all(greaterThan(oldUv,vec2(0))) && all(lessThan(oldUv,vec2(1)))) {
            // Validate each bilinear tap. Validating one depth and then
            // filtering four colours mixes clear sky or an occluder into
            // the silhouette, producing a periodic pulse with the jitter.
            ivec2 size=textureSize(history,0);
            vec2 p=oldUv*size-0.5,f=fract(p);
            ivec2 first=ivec2(floor(p));
            vec3 old=vec3(0); float total=0.0;
            float tolerance=max(0.25,prev.w*0.001);
            for(int y=0;y<2;y++) for(int x=0;x<2;x++) {
                vec4 tap=texelFetch(history,clamp(first+ivec2(x,y),ivec2(0),size-1),0);
                // History alpha stores 1024/depth in half precision. Compare
                // without dividing each tap; zero remains the invalid marker.
                if(tap.a<=0.0 || abs(1024.0-tap.a*prev.w)>tap.a*tolerance) continue;
                float w=(x==0?1.0-f.x:f.x)*(y==0?1.0-f.y:f.y);
                old+=tap.rgb*w; total+=w;
            }
            if(total>0.01) {
                // Neighbourhood clipping rejects changed lighting/materials;
                // wind-animated cutouts and motion use less temporal history.
                float motion=length((oldUv-uv)*vec2(textureSize(history,0)));
                float weight=mix(0.96,0.2,clamp(motion/8.0,0.0,1.0));
                // Static cutouts need accumulated jitter samples too. Reducing
                // history unconditionally makes a still leaf pulse every frame.
                // Depth validation rejects moved silhouettes; reduce cutout
                // history further only while its projected position is moving.
                float reactive=mod(n.w,2.0)*clamp(motion/2.0,0.0,1.0);
                weight=mix(weight,min(weight,0.15),reactive);
                // A one-texel neighbourhood must not force history to exactly
                // that jittered colour. A small bounded range lets static thin
                // surfaces converge while clipping real lighting changes.
                vec3 margin=max(vec3(0.025),(hi-lo)*0.05);
                c.rgb=mix(c.rgb,clamp(old/total,lo-margin,hi+margin),weight);
            }
        }
        color=vec4(c.rgb,1024.0/max(depth,0.02));
        return;
    }
    vec4 result=texelFetch(resolved,ivec2(gl_FragCoord.xy),0);
    if(result.a<=0.0 || !available) discard;
    float z=depth+0.125*(1.0-smoothstep(nativeRadius,1.5*nativeRadius,length(relative.xz)));
    float near=nativePlanes.x,far=nativePlanes.y,join=far*0.72;
    float ndc=(far+near)/(far-near)-2.0*far*near/((far-near)*min(z,join));
    if(z>join) ndc=1.0-(1.0-ndc)*join/z;
    gl_FragDepth=min(ndc,0.99999976)*0.5+0.5;
    color=vec4(result.rgb,1);
    glow=vec4(0,0,0,1);
    normal=vec4(n.xyz,step(1.5,n.w));
    position=vec4(eye,fog);
}
