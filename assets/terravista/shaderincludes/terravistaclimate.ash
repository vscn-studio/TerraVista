uniform sampler2D coverageMap;
uniform vec2 coverageCamera;
uniform vec2 fallbackClimate;

int horizonClimate(int maps,vec2 relativeXZ,float worldY) {
    vec2 uv=(relativeXZ+coverageCamera)/(32.0*vec2(textureSize(coverageMap,0)));
    vec4 patch=textureLod(coverageMap,uv,0.0);
    vec2 weather=patch.a>0.001 ? patch.gb*(255.0/patch.a) : fallbackClimate;
    int dh=int(floor(worldY))-int(seaLevel);
    int temperature=int(clamp(weather.x-float(dh)/1.5,0.0,255.0));
    int rain=clamp(int(weather.y)+dh/2+5*clamp(8-dh,0,8),0,255);
    return maps|(temperature<<16)|(rain<<24);
}
