// Reserve the game's near transparency weights. Compress only the distant
// weighting coordinate so even a 0.001-alpha layer survives the OIT resolve.
float horizonBlendDepth(float clipDepth) {
    float tail=max(clipDepth-128.0,0.0);
    return min(max(clipDepth,0.0),128.0)+72.0*(tail/(tail+72.0));
}

uniform float terrainHeightScale;
float terrainVisibility(vec2 relativeXZ,float worldY,vec3 lightDir,float cascadeWeight) {
#if SHADOWQUALITY > 0
    float intensity=clamp(shadowIntensity,0.0,1.0)*(1.0-clamp(cascadeWeight,0.0,1.0));
    if (intensity<0.01 || lightDir.y<=0.01 || lightDir.y>=0.995) return 1.0;
    vec2 size=vec2(textureSize(coverageMap,0));
    vec2 cell=(relativeXZ+coverageCamera)/32.0;
    float blocked=0.0;
    for (int i=0;i<4;i++) {
        float travel=float(48<<i);
        vec2 uv=(cell+lightDir.xz*(travel/32.0))/size;
        if (any(lessThan(uv,vec2(0.0))) || any(greaterThanEqual(uv,vec2(1.0)))) break;
        // Linear filtering interpolates the 13 height bits across column centres.
        // The bias also covers the three low ownership bits and quantization.
        float h=textureLod(coverageMap,uv,0.0).r*(65535.0/8.0)*terrainHeightScale;
        float rise=h-worldY-lightDir.y*travel-2.0*terrainHeightScale;
        blocked=max(blocked,smoothstep(0.0,6.0+travel*0.02,rise));
    }
    return 1.0-0.5*intensity*blocked;
#else
    return 1.0;
#endif
}
